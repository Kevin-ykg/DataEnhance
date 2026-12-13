using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace DataEnhance;

public partial class BatchResultsWindow : Window
{
    private readonly BatchReport _report;
    private readonly bool _selectForRetry;
    private bool _loading, _closed;

    internal IReadOnlyList<string> SelectedFailures { get; private set; } = [];

    internal BatchResultsWindow(BatchReport report, bool selectForRetry = false)
    {
        _report = report;
        _selectForRetry = selectForRetry;
        InitializeComponent();
        LinkViews();
        Summary.Text = report.Summary;
        Failures.ItemsSource = report.Failures;
        Failed.Header = $"失败项 · {report.Failures.Count}";
        Comparison.Visibility = report.Samples.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ReportTabs.SelectedItem = report.Samples.Count > 0 ? Comparison : Failed;
        Samples.ItemsSource = report.Samples;
        if (report.OutLabels.Length == 0) OpenImages.Content = "打开输出目录";
        OpenImages.IsEnabled = report.OutImages.Length > 0;
        OpenImages.ToolTip = report.OutImages;
        OpenLabels.IsEnabled = report.OutLabels.Length > 0;
        OpenLabels.ToolTip = report.OutLabels;
        ConfirmRetry.Visibility = selectForRetry ? Visibility.Visible : Visibility.Collapsed;
        ConfirmRetry.IsEnabled = false;
        RetryHint.Text = selectForRetry ? "用 Ctrl 或 Shift 选中文件。重试沿用原任务参数并写入新目录。" : "";
        Loaded += (_, _) =>
        {
            if (report.Samples.Count > 0)
                Samples.SelectedIndex = 0;
        };
        Closed += (_, _) => _closed = true;
    }

    private void LinkViews()
    {
        var zoom = new System.Windows.Media.ScaleTransform();
        var pan = new System.Windows.Media.TranslateTransform();
        var transform = new System.Windows.Media.TransformGroup { Children = { zoom, pan } };
        Point origin = default;
        foreach (var image in new[] { SourceImage, OutputImage })
        {
            image.RenderTransformOrigin = new(.5, .5);
            image.RenderTransform = transform;
            var frame = (Border)image.Parent;
            frame.ClipToBounds = true;
            frame.ToolTip = "滚轮同步缩放 · 左键拖动 · 双击还原";
            frame.MouseWheel += (_, e) =>
            {
                double factor = Math.Clamp(zoom.ScaleX * (e.Delta > 0 ? 1.2 : 1/1.2), 1, 16) / zoom.ScaleX;
                var p = e.GetPosition(frame);
                pan.X = (pan.X - p.X + frame.ActualWidth/2) * factor + p.X - frame.ActualWidth/2;
                pan.Y = (pan.Y - p.Y + frame.ActualHeight/2) * factor + p.Y - frame.ActualHeight/2;
                zoom.ScaleX = zoom.ScaleY = zoom.ScaleX * factor;
                if (zoom.ScaleX <= 1) pan.X = pan.Y = 0;
                e.Handled = true;
            };
            frame.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ClickCount == 2) { zoom.ScaleX = zoom.ScaleY = 1; pan.X = pan.Y = 0; return; }
                origin = e.GetPosition(frame);
                frame.CaptureMouse();
            };
            frame.MouseMove += (_, e) =>
            {
                if (!frame.IsMouseCaptured) return;
                var p = e.GetPosition(frame);
                pan.X += p.X - origin.X;
                pan.Y += p.Y - origin.Y;
                origin = p;
            };
            frame.MouseLeftButtonUp += (_, _) => frame.ReleaseMouseCapture();
        }
    }

    private void Failure_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_selectForRetry && ConfirmRetry != null)
            ConfirmRetry.IsEnabled = Failures.SelectedItems.Count > 0;
    }

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        SelectedFailures = Failures.SelectedItems.Cast<BatchFailure>().Select(failure => failure.Image).ToArray();
        if (SelectedFailures.Count > 0)
            DialogResult = true;
    }

    private void OpenImages_Click(object sender, RoutedEventArgs e) => OpenFolder(_report.OutImages);
    private void OpenLabels_Click(object sender, RoutedEventArgs e) => OpenFolder(_report.OutLabels);
    private void OpenLog_Click(object sender, RoutedEventArgs e) => OpenFolder(Path.GetDirectoryName(_report.Log)!);

    private void OpenFolder(string path)
    {
        try { Process.Start(new ProcessStartInfo(DatasetFiles.RequireDirectory(path)) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "打开目录"); }
    }

    private async void Sample_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && Samples.SelectedItem is TrialSample sample)
            await Compare(sample, reloadSource: true);
    }

    private async void Output_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && Samples.SelectedItem is TrialSample sample && Outputs.SelectedItem != null)
            await Compare(sample, reloadSource: false);
    }

    private async Task Compare(TrialSample sample, bool reloadSource)
    {
        _loading = true;
        Samples.IsEnabled = Outputs.IsEnabled = false;
        if (reloadSource)
        {
            SourceImage.Source = null;
            SourceStatus.Text = "正在渲染原图…";
        }
        OutputImage.Source = null;
        OutputStatus.Text = "正在检查输出…";
        try
        {
            if (reloadSource)
            {
                var names = await Task.Run(() => Directory.Exists(sample.OutImages)
                    ? DatasetFiles.ListImages(sample.OutImages).Where(file => !DatasetFiles.IsWorkerTemporaryImage(file))
                                  .Select(Path.GetFileName).ToArray()
                    : []);
                if (_closed)
                    return;
                Outputs.ItemsSource = names;
                Outputs.SelectedIndex = names.Length > 0 ? 0 : -1;
            }
            Task original = reloadSource ? ShowImage(sample.Image, sample.Label, SourceImage, SourceStatus) : Task.CompletedTask;
            if (Outputs.SelectedItem is string name)
                await Task.WhenAll(original, ShowImage(Path.Combine(sample.OutImages, name),
                    Path.Combine(sample.OutLabels, Path.ChangeExtension(name, ".txt")), OutputImage, OutputStatus));
            else
            {
                OutputStatus.Text = "该图没有产生输出。可检查空图筛选、参数或失败原因。";
                await original;
            }
        }
        catch (Exception ex)
        {
            if (!_closed)
                OutputStatus.Text = ex.Message;
        }
        finally
        {
            _loading = false;
            if (!_closed)
            {
                Samples.IsEnabled = true;
                Outputs.IsEnabled = Outputs.Items.Count > 0;
            }
        }
    }

    private async Task ShowImage(string image, string label, Image target, Controls.CopyableText status)
    {
        try
        {
            var result = await PreviewRenderer.Render(image, label, _report.Task, _report.Degrees);
            if (_closed)
                return;
            target.Source = result.Image;
            status.Text = $"{Path.GetFileName(image)} · {result.Objects} 个对象";
            if (!File.Exists(label))
                status.Text += " · 标签缺失";
        }
        catch (Exception ex)
        {
            if (!_closed)
                status.Text = ex.Message;
        }
    }
}
