using System.Diagnostics;
using System.IO;
using System.Windows;

namespace DataEnhance;

internal sealed record BatchFailure(string Image, string Name, string Reason, int PartialOutputs);
internal sealed record TrialSample(int Index, string Name, string Image, string Label, string OutImages, string OutLabels);
internal sealed record BatchReport(string Summary, string Task, bool Degrees, string OutImages, string OutLabels, string Log,
                                  IReadOnlyList<BatchFailure> Failures, IReadOnlyList<TrialSample> Samples, string Classes = "", bool AngleOutput = false);

public sealed partial class MainWindow
{
    private enum BatchMode { Full, Trial, Retry }
    private sealed record BatchInputs(List<string> Files, int Skipped, HashSet<string> Duplicates,
                                      Dictionary<string, int> StemCounts);
    private sealed record RetryBatch(Dictionary<string, string> Settings, Dictionary<string, BatchFailure> Failures);

    private static BatchInputs PrepareBatchInputs(Dictionary<string, string> settings, BatchMode mode,
                                                 IReadOnlyList<string>? selected)
    {
        var all = DatasetFiles.ListImages(settings["images"], settings.GetValueOrDefault("recursive") == "1");
        all.RemoveAll(DatasetFiles.IsWorkerTemporaryImage);
        if (all.Count == 0 && mode != BatchMode.Retry)
            throw new ArgumentException("未找到支持的图像文件。");
        var files = mode == BatchMode.Retry ? selected!.ToList() : all;
        int skipped = 0;
        if (mode != BatchMode.Retry && settings["op"] == "augment" && settings["keepEmpty"] == "0")
        {
            files = all.Where(path => !Path.GetFileNameWithoutExtension(path).EndsWith("_empty", StringComparison.OrdinalIgnoreCase))
                       .ToList();
            skipped = all.Count - files.Count;
        }
        if (mode == BatchMode.Trial)
        {
            if (selected != null && (selected.Count is < 1 or > 3 || selected.Any(f => !files.Contains(f,StringComparer.OrdinalIgnoreCase))))
                throw new ArgumentException("请选择输入范围内符合空图规则的 1～3 张图像。");
            files = selected?.ToList() ?? files.Take(3).ToList();
        }

        // 子集仍使用整套输入的名称关系，避免试跑或重试误配同名的扁平标签。
        var complete = mode == BatchMode.Retry ? all.Union(files, StringComparer.OrdinalIgnoreCase).ToList() : all;
        var duplicates = complete.GroupBy(path => Path.ChangeExtension(Path.GetRelativePath(settings["images"], path), null),
                                           StringComparer.OrdinalIgnoreCase)
                                 .Where(group => group.Skip(1).Any()).Select(group => group.Key)
                                 .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new(files, skipped, duplicates, CountImageStems(complete));
    }

    // 一次任务使用固定的配置和成对的输出目录。重试使用当时的配置，输出单独保留。
    private async Task RunBatch(Page page, string op, BatchMode mode, RetryBatch? retry = null,
                                IReadOnlyList<string>? selected = null)
    {
        if (!CanStartOperation)
            return;
        BatchReport? report = null;
        var timer = Stopwatch.StartNew();
        try
        {
            var a = retry == null ? Collect(page) : new Dictionary<string, string>(retry.Settings);
            Validate(a, op);
            var snapshot = new Dictionary<string, string>(a);
            string title = mode switch { BatchMode.Trial => "试跑", BatchMode.Retry => "重试", _ => "整批" };
            BeginLoggedRun(page, a, op, $" / {title}");
            var inputs = await Task.Run(() => PrepareBatchInputs(a, mode, selected));
            if (_stopping)
            {
                Append(_status.Text = "已停止", true);
                return;
            }

            BatchRunResult result = new(0, 0, [], [], new(StringComparer.OrdinalIgnoreCase));
            string outImages = "", outLabels = "";
            if (inputs.Files.Count > 0)
            {
                _status.Text = "检查标注类型、图像尺寸、位深和内存预算…";
                // 两项检查只读取任务快照。等待两项结束后才允许确认和创建输出。
                var annotations = mode == BatchMode.Full
                    ? Task.Run(() => CheckDatasetAnnotationTypes(a, inputs.Files, inputs.StemCounts))
                    : Task.FromResult(false);
                var inspection = Task.Run(() => BatchResources.Inspect(inputs.Files, a, () => _stopping || annotations.IsFaulted));
                await Task.WhenAll(annotations, inspection);
                if (_stopping)
                {
                    Append(_status.Text = "已停止", true);
                    return;
                }
                if (await annotations) Append("提示：" + FourPointNotice, true);
                var resources = await inspection;
                if (resources.Lossy.Count > 0)
                {
                    foreach (var path in resources.Lossy) Append("位深风险 " + path);
                    if (MessageBox.Show(this, $"共 {resources.Lossy.Count} 张高位深或位深未知的图像，将按 8 位 BGR 处理，可能损失精度。完整列表见日志。\n" +
                        string.Join("\n", resources.Lossy.Take(5)) + "\n是否继续？", "确认位深转换",
                        MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                    { _status.Text = "已取消位深转换"; return; }
                }
                string prefix = mode switch { BatchMode.Trial => "trial", BatchMode.Retry => "retry", _ => "run" };
                string name = $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}";
                outImages = a["outImages"] = Path.Combine(a["outImages"], name);
                outLabels = a["outLabels"] = Path.Combine(a["outLabels"], name);
                DatasetFiles.ValidateOutputDirectories(a["images"], a["labels"], outImages, outLabels);
                Directory.CreateDirectory(outImages);
                Directory.CreateDirectory(outLabels);
                Append($"图像输出：{outImages}");
                Append($"标签输出：{outLabels}");
                result = await RunImageBatches(a, inputs, mode, resources);
            }

            if (!_stopping)
                _progress.Value = 100;
            if (inputs.Skipped > 0)
                Append($"跳过 _empty 后缀图像：{inputs.Skipped} 张。");
            string state = _stopping ? "已停止" : "结束";
            string count = inputs.Files.Count == 0
                ? $"全部 {inputs.Skipped} 张图像已跳过，无需增强"
                : $"成功 {result.Ok}，失败 {result.Failures.Count}" + (inputs.Skipped > 0 ? $"，跳过 {inputs.Skipped}" : "");
            _status.Text = $"{state}：{count}";
            double seconds = timer.Elapsed.TotalSeconds;
            string summary = $"{title} · {_status.Text} · 输出 {result.Outputs} 对 · {seconds:F2} 秒";
            Append($"{_status.Text}；输出 {result.Outputs} 对图像/标签；耗时 {seconds:F2} 秒；详细日志保留在日志目录。", true);

            var failures = result.Failures.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            report = new(summary, a["task"], a["degrees"] == "1", outImages, outLabels, _currentLog!,
                         failures, result.Samples.OrderBy(sample => sample.Index).ToArray(),
                page.SourceClasses, a["angleOutput"]=="1");
            WorkspaceHistory.Current.Record(summary + "  " + outImages);
            page.Reports[a["task"]] = report;
            if (retry == null)
                page.Retry[a["task"]] = new(snapshot, failures.ToDictionary(item => item.Image, StringComparer.OrdinalIgnoreCase));
            else
            {
                foreach (string recovered in result.Recovered)
                    retry.Failures.Remove(recovered);
                foreach (var failure in failures)
                    retry.Failures[failure.Image] = failure;
            }
        }
        catch (Exception ex)
        {
            Append("任务错误：" + ex.Message, true);
            _status.Text = "任务失败";
            MessageBox.Show(this, ex.Message, "处理错误", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            await EndLoggedRun();
        }
        if (mode == BatchMode.Trial && report != null && !_stopping &&
            _tabs.SelectedItem is System.Windows.Controls.TabItem tab && Equals(tab.Tag, op))
            ShowBatchReport(report);
    }

    private void ShowBatchReport(BatchReport report) => new BatchResultsWindow(report) { Owner = this }.ShowDialog();

    private async Task RetryBatchFailures(Page page, string op)
    {
        if (!page.Retry.TryGetValue(page.TaskName, out var retry) || retry.Failures.Count == 0)
            return;
        var report = page.Reports[page.TaskName] with
        {
            Failures = retry.Failures.Values.OrderBy(failure => failure.Name, StringComparer.OrdinalIgnoreCase).ToArray(),
            Samples = []
        };
        var dialog = new BatchResultsWindow(report, selectForRetry: true) { Owner = this };
        if (dialog.ShowDialog() == true)
            await RunBatch(page, op, BatchMode.Retry, retry, dialog.SelectedFailures);
    }
}
