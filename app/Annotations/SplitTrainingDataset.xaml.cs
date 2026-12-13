using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace DataEnhance.Annotations;

/// <summary>管理划分来源、参数和任务状态。分组、校验与磁盘写入由 TrainingSplit 执行。</summary>
public partial class SplitTrainingDataset : UserControl
{
    private sealed record Source(AnnotationOptions Options)
    {
        public string Caption => $"{Options.Task} · {Options.Source}";
        public string Details => $"{Options.Source}\n标签：{PathOrAuto(Options.Labels)}\n类别：{PathOrAuto(Options.Classes)}";
        private static string PathOrAuto(string path) => path.Length == 0 ? "按目录自动查找" : path;
    }

    private readonly ObservableCollection<Source> _sources = [];
    private Func<AnnotationOptions?>? _currentAnnotation;
    private CancellationTokenSource? _run;
    internal Func<bool>? ConfirmSource { get; set; }
    private (AnnotationOptions[] Sources, TrainingSplitOptions Settings, TrainingSplit.Overview Plan)? _preview;
    private bool _available = true;
    internal bool IsRunning => _run != null;
    internal event Action? RunningChanged;

    public SplitTrainingDataset()
    {
        InitializeComponent();
        ScopePicker.SelectionChanged += (_, _) =>
        {
            _preview = null;
            Overview.Text = "";
            Status.Text = "验证集范围已更改，请重新预览分布。";
        };
        SourceList.ItemsSource = _sources;
        SourceList.SelectionChanged += (_, _) => RefreshActions();
        Loaded += (_, _) => RefreshActions();
        RefreshActions();
    }

    internal void SetAnnotationSource(Func<AnnotationOptions?> currentAnnotation)
    {
        _currentAnnotation = currentAnnotation;
        RefreshActions();
    }

    internal void SetAvailable(bool available)
    {
        _available = available;
        RefreshActions();
    }

    private void RefreshActions()
    {
        bool editable = _available && !IsRunning;
        Form.IsEnabled = editable;
        ScopePicker.IsEnabled = editable;
        PreviewSplit.IsEnabled = editable;
        ExportSplit.IsEnabled = editable;
        UseCurrent.IsEnabled = editable && _currentAnnotation?.Invoke() != null;
        RemoveSource.IsEnabled = editable && SourceList.SelectedItem != null;
        CancelSplit.IsEnabled = _run is { IsCancellationRequested: false };
    }

    internal void Add(AnnotationOptions options)
    {
        if (_sources.Count > 0 && options.Task != _sources[0].Options.Task)
        {
            Status.Text = "同一次划分中的标注类型须一致。";
            return;
        }
        var existing = _sources.FirstOrDefault(source => source.Options == options);
        if (existing != null)
        {
            SourceList.SelectedItem = existing;
            Status.Text = "该来源已在列表中。";
            return;
        }
        var source = new Source(options);
        _sources.Add(source);
        SourceList.SelectedItem = source;
        Status.Text = "";
    }

    private void AddSource_Click(object sender, RoutedEventArgs e)
    {
        var defaults = _sources.FirstOrDefault()?.Options ?? AnnotationOptions.Default;
        var dialog = new OpenAnnotationDataset(defaults with { Source = "", Labels = "", Classes = "" },
                                               showOutputFormat: false)
        {
            Owner = Window.GetWindow(this),
            Title = "添加划分来源"
        };
        if (dialog.ShowDialog() == true && dialog.Options is AnnotationOptions options)
            Add(options);
    }

    private void UseCurrent_Click(object sender, RoutedEventArgs e)
    {
        if (_currentAnnotation?.Invoke() is AnnotationOptions options && ConfirmSource?.Invoke() != false)
            Add(options);
    }

    private void RemoveSource_Click(object sender, RoutedEventArgs e)
    {
        if (SourceList.SelectedItem is Source source)
            _sources.Remove(source);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _run?.Cancel();
        RefreshActions();
        Status.Text = "正在停止划分…";
        SplitProgress.IsIndeterminate = true;
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (!_available || IsRunning)
            return;
        string directory = Destination.Editor.Text.Trim();
        bool validRatio = double.TryParse(TrainPercent.Text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite |
            NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out double percent);
        bool validSeed = int.TryParse(Seed.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seed);
        if (_sources.Count == 0)
            Status.Text = "请至少添加一个来源。";
        else if (!Directory.Exists(directory))
            Status.Text = "请选择已存在的输出位置。";
        else if (!validRatio || !(percent > 0 && percent < 100))
            Status.Text = "训练集比例须大于 0 且小于 100，例如 80。";
        else if (!validSeed || seed < 0)
            Status.Text = "随机种子须为 0～2147483647 的整数。";
        else
        {
            await Export(new(directory, percent / 100, seed) { Scope = Enum.Parse<ValidationScope>((string)((ComboBoxItem)ScopePicker.SelectedItem).Tag) }, sender == PreviewSplit);
        }
    }

    private async Task Export(TrainingSplitOptions options, bool previewOnly)
    {
        // UI 线程取一次来源快照。切换主标签时仍保留运行状态，过期进度不会覆盖最终结果。
        var sources = _sources.Select(source => source.Options).ToArray();
        if (sources.Contains(_currentAnnotation?.Invoke()) && ConfirmSource?.Invoke() == false) return;
        using var cancellation = new CancellationTokenSource();
        _run = cancellation;
        Status.Text = "正在准备划分…";
        SplitProgress.Visibility = Visibility.Visible;
        SplitProgress.IsIndeterminate = true;
        RefreshActions();
        RunningChanged?.Invoke();
        var progress = new Progress<DatasetProgress>(state =>
        {
            if (!ReferenceEquals(_run, cancellation) || cancellation.IsCancellationRequested)
                return;
            SplitProgress.IsIndeterminate = state.Total == 0;
            SplitProgress.Maximum = Math.Max(1, state.Total);
            SplitProgress.Value = state.Completed;
            Status.Text = state.Total > 0 ? $"{state.Stage} · {state.Completed}/{state.Total}" : state.Stage;
        });
        try
        {
            Overview.Text = "";
            var plan = !previewOnly && _preview is { } cached && cached.Settings == options && cached.Sources.SequenceEqual(sources)
                ? cached.Plan
                : await Task.Run(() => TrainingSplit.Preview(sources, options, progress, cancellation.Token));
            _preview = (sources, options, plan);
            Overview.Text = plan.Text;
            if (previewOnly) { Status.Text = "预览完成 · 未写入文件"; Overview.BringIntoView(); return; }
            if (plan.Excluded > 0 && MessageBox.Show(Window.GetWindow(this),
                plan.Text + "\n继续导出？", "确认分组", MessageBoxButton.OKCancel) != MessageBoxResult.OK)
            { Status.Text = "已取消导出"; return; }
            options = options with { ExpectedFingerprint = plan.Fingerprint };
            var result = await Task.Run(() => TrainingSplit.Export(sources, options, progress, cancellation.Token));
            WorkspaceHistory.Current.Record($"划分 · 训练 {result.TrainImages} · 验证 {result.ValidationImages} · {result.Directory}");
            Status.Text = $"训练 {result.TrainImages} 张（{result.TrainGroups} 组） · 验证 {result.ValidationImages} 张" +
                $"（{result.ValidationGroups} 组） · 跳过未标注 {result.SkippedUnlabeled} 张\n" +
                Path.Combine(result.Directory, "data.yaml");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Status.Text = "已取消划分。";
        }
        catch (Exception ex)
        {
            Status.Text = $"划分失败 · {ex.Message}";
        }
        finally
        {
            _run = null;
            SplitProgress.Visibility = Visibility.Collapsed;
            RefreshActions();
            RunningChanged?.Invoke();
        }
    }
}
