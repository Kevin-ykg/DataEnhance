using System.Windows;

namespace DataEnhance.Annotations;

public partial class AnnotationEditor
{
    private CancellationTokenSource? _datasetOperation;

    private Task<T?> RunDatasetOperation<T>(string name, Func<IProgress<DatasetProgress>, CancellationToken, T> operation)
        where T : class => RunDatasetOperationAsync(name, (progress, token) => Task.FromResult(operation(progress, token)));

    private async Task<T?> RunDatasetOperationAsync<T>(string name,
        Func<IProgress<DatasetProgress>, CancellationToken, Task<T>> operation, string cancelMessage = "正在取消…")
        where T : class
    {
        using var cancellation = new CancellationTokenSource();
        _datasetOperation = cancellation;
        DatasetOperationPanel.Visibility = Visibility.Visible;
        CancelDatasetOperation.IsEnabled = true;
        _datasetCancelMessage = cancelMessage;
        DatasetOperationStage.Text = $"正在准备{name}…";
        DatasetOperationProgress.IsIndeterminate = true;
        SetLoading(true);
        // 进度回调由 UI Dispatcher 执行；任务结束后仍排队的回调不得改写下一轮状态。
        var progress = new Progress<DatasetProgress>(state =>
        {
            if (!ReferenceEquals(_datasetOperation, cancellation) || cancellation.IsCancellationRequested)
                return;
            DatasetOperationProgress.IsIndeterminate = state.Total == 0;
            DatasetOperationProgress.Maximum = Math.Max(1, state.Total);
            DatasetOperationProgress.Value = state.Completed;
            DatasetOperationStage.Text = state.Total > 0 ? $"{state.Stage} · {state.Completed}/{state.Total}" : state.Stage;
        });
        try { return await Task.Run(() => operation(progress, cancellation.Token)); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            ShowNote($"已取消{name}。");
            return null;
        }
        catch (Exception ex)
        {
            ShowNote($"{name}失败 · {ex.Message}", true);
            return null;
        }
        finally
        {
            _datasetOperation = null;
            DatasetOperationPanel.Visibility = Visibility.Collapsed;
            SetLoading(false);
        }
    }

    private void CancelDatasetOperation_Click(object sender, RoutedEventArgs e)
    {
        _datasetOperation?.Cancel();
        CancelDatasetOperation.IsEnabled = false;
        DatasetOperationStage.Text = _datasetCancelMessage;
        DatasetOperationProgress.IsIndeterminate = true;
    }

    private string _datasetCancelMessage = "";

    private async void Audit_Click(object sender, RoutedEventArgs e)
    {
        if (_loading)
            return;
        var owner = Window.GetWindow(this);
        var dialog = new OpenAnnotationDataset(_dataset?.Options ?? AnnotationOptions.Default, showOutputFormat: false)
        {
            Owner = owner, Title = "选择要质检的数据"
        };
        if (dialog.ShowDialog() != true || dialog.Options is not AnnotationOptions options)
            return;
        await Audit(options);
    }

    private AnnotationOptions? _lastAudit;
    private async void AuditAgain_Click(object sender, RoutedEventArgs e)
    {
        if (_lastAudit != null && !_loading) await Audit(_lastAudit);
    }

    private async Task Audit(AnnotationOptions options)
    {
        if (!AllowDiskRead()) return;
        var owner = Window.GetWindow(this);
        var report = await RunDatasetOperation("质检", (progress, cancellation) => DatasetAudit.Inspect(options, progress, cancellation));
        if (report != null)
        {
            _lastAudit = options;
            AuditAgain.ToolTip = options.Source;
            AuditAgain.IsEnabled = true;
            WorkspaceHistory.Current.Record($"质检 · {report.Images} 张 · {report.Records.Count(record => record.IsProblem)} 条问题 · {options.Source}");
            ShowNote($"质检完成 · {report.Images} 张图像 · {report.Records.Count(record => record.IsProblem)} 条问题。");
            var dialogResult = new DatasetAuditWindow(report) { Owner = owner };
            if (dialogResult.ShowDialog() == true && dialogResult.Requested is { Image: string path } record)
                await OpenSource(options, path, record.Line);
        }
    }
}
