using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DataEnhance;

/// <summary>管理主窗口与应用生命周期。表单、布局、批处理和预览分别放在对应的 partial 文件中。</summary>
public sealed partial class MainWindow : Window
{
    private bool _busy, _previewBusy;
    private volatile bool _stopping;
    private bool _checkingHalcon;
    private Page? _activePage;
    private bool CanBrowseDuringBatch => !_busy || _activePage == _pages.GetValueOrDefault("tile") ||
                                         _activePage == _pages.GetValueOrDefault("augment");
    private bool CanPreview => CanBrowseDuringBatch && !_previewBusy && !_splitPage.IsRunning;
    private bool CanStartOperation => !_busy && !_previewBusy && !_checkingHalcon && !_splitPage.IsRunning;
    private string? _cancelPath;
    private BatchLog? _writer;
    private string? _currentLog;
    private readonly Queue<string> _visible = new();
    private DateTime _lastPaint;
    private static string LogFolder => UserStorage.LogDirectory;
    public MainWindow()
    {
        InitializeComponent();
        Rect work = SystemParameters.WorkArea;
        Width = Math.Min(1150, work.Width * 0.94);
        Height = Math.Min(930, work.Height * 0.94);
        MinWidth = Math.Min(620, Width);
        MinHeight = Math.Min(400, Height);
        RegisterPages();
        _recursivePreview.Click += (_,_) => ClearPreview("扫描范围已修改，请重新加载。");
        _splitPage.ConfirmSource = _annotationEditor.AllowDiskRead;
        _splitPage.SetAnnotationSource(() => _annotationEditor.ActiveDataset?.Options);
        _splitPage.RunningChanged += UpdateInteractionState;
        _annotationEditor.ActiveDatasetChanged += UpdateInteractionState;
        _tabs.SelectionChanged += (_, e) =>
        {
            // 子页内部的列表和下拉框也会冒泡 SelectionChanged，只处理主导航本身。
            if (ReferenceEquals(e.Source, _tabs))
            {
                if (e.RemovedItems.Contains(_annotationTab) && !_annotationEditor.ConfirmTabDeparture())
                    _tabs.SelectedItem = _annotationTab;
                UpdateWorkspaceLayout();
                RefreshAllActions();
            }
        };
        UpdateWorkspaceLayout();

        Loaded += (_, _) => ApplyResponsiveLayout();
        SizeChanged += (_, _) => ApplyResponsiveLayout();
        PreviewKeyDown += async (_, e) =>
        {
            if (_tabs.SelectedItem is TabItem { Tag: "preview" } && CanBrowseDuringBatch && !_splitPage.IsRunning && Keyboard.FocusedElement is not TextBox &&
                !_pages["preview"].TaskSettings.IsKeyboardFocusWithin &&
                (e.Key == Key.A || e.Key == Key.D || e.Key == Key.Left || e.Key == Key.Right))
            {
                e.Handled = true;
                await MovePreview(e.Key == Key.A || e.Key == Key.Left ? -1 : 1);
            }
        };
        Closing += (_, e) =>
        {
            if (!CanStartOperation)
            {
                e.Cancel = true;
                MessageBox.Show("请先停止任务并等待当前操作结束。", "任务正在运行");
            }
            else
            {
                e.Cancel = !_annotationEditor.ConfirmLeave();
            }
        };
        Closed += (_, _) => { WorkspaceHistory.Current.Flush(); _annotationEditor.ReleaseSmartLabel(); };
        Append("就绪。", true);
    }

    private async void HalconCheck_Click(object sender, RoutedEventArgs e)
    {
        if (!CanStartOperation)
            return;
        void Status(string text) => _halconExportStatus.Text = _halconImportStatus.Text = text;
        _checkingHalcon = true;
        UpdateInteractionState();
        Status("正在检查 HALCON 转换环境…");
        string? version = null, module = null, diagnostic = null;
        try
        {
            int result = await WorkerClient.RunAsync(HalconRuntime.Worker, new Dictionary<string, string> { ["op"] = "runtime" },
                line =>
                {
                    if (line.StartsWith("RUNTIME ")) version = line[8..];
                    if (line.StartsWith("MODULE ")) module = line[7..];
                    if (line.StartsWith("ERROR ")) diagnostic = line[6..];
                });
            Status(result == 0 ? $"HALCON {version} 可用\n{module}" : HalconRuntime.FailureMessage(result, diagnostic));
        }
        catch (Exception ex)
        {
            Status(ex.Message);
        }
        finally
        {
            _checkingHalcon = false;
            UpdateInteractionState();
        }
    }
}
