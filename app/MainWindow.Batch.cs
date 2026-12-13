using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace DataEnhance;

public sealed partial class MainWindow
{
    private static Exception FieldError(TextBox input, Exception error)
    {
        if (input.Tag == null) input.TextChanged += ClearError;
        input.Tag = error.Message;
        for (DependencyObject? parent = input; parent != null; parent = System.Windows.Media.VisualTreeHelper.GetParent(parent))
            if (parent is Expander section) section.IsExpanded = true;
        input.BringIntoView();
        input.Focus();
        input.SelectAll();
        return error;

        static void ClearError(object sender, TextChangedEventArgs e)
        {
            var field = (TextBox)sender;
            field.Tag = null;
            field.TextChanged -= ClearError;
        }
    }

    // 在 UI 线程读取表单快照。数字按固定区域格式写入，确保 native worker 在不同区域设置下得到相同值。
    private Dictionary<string, string> Collect(Page p)
    {
        var a = new Dictionary<string, string> { { "task", p.TaskName },
                                                 { "degrees", p.TaskSettings.Degrees ? "1" : "0" },
                                                 { "angleOutput", p.TaskSettings.AngleOutput ? "1" : "0" } };
        foreach (var (k, b) in p.Fields)
        {
            string s = b.Text.Trim();
            if (p.Rules.TryGetValue(k, out var rule))
            {
                if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ||
                    !double.IsFinite(v) || v < rule.Min || v > rule.Max || (rule.Int && v != Math.Truncate(v)))
                    throw FieldError(b, new ArgumentException($"「{rule.Title}」须填写 {rule.Min}～{rule.Max} 范围内的{(rule.Int ? "整数" : "数值")}。"));
                s = v.ToString(CultureInfo.InvariantCulture);
            }
            a[k] = s;
        }
        foreach (var (k, b) in p.Checks)
            a[k] = b.IsChecked == true ? "1" : "0";
        return a;
    }
    // 创建输出目录前检查路径组合与参数范围，避免失败后留下半配对的数据。
    private void Validate(Dictionary<string, string> a, string op)
    {
        void Check(string key, Func<string, string> verify)
        {
            try { a[key] = verify(a[key]); }
            catch (Exception error) { throw FieldError(_pages[op].Fields[key], error); }
        }
        if (op == "export")
        {
            Check("hdict", path => DatasetFiles.RequireFile(path));
            Check("output", path => DatasetFiles.NormalizeOutputPath(path));
            if (a["imageOverride"] != "")
                Check("imageOverride", path => DatasetFiles.RequireDirectory(path));
            DatasetFiles.RequirePlainPath(a["output"]);
            if (a["imageOverride"] != "" && DatasetFiles.Overlaps(a["imageOverride"], a["output"]))
                throw new ArgumentException("导出目录不能与原始图像目录重叠。");
            Directory.CreateDirectory(a["output"]);
            return;
        }
        Check("images", path => DatasetFiles.RequireDirectory(path));
        Check("labels", path => DatasetFiles.RequireDirectory(path));
        if (op == "import")
        {
            Check("classes", path => DatasetFiles.RequireFile(path));
            if (!a["classes"].EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("类别信息文件必须为 JSON 格式（class_info.json）。");
            Check("classes", path => { DatasetFiles.ReadClassInfo(path); return path; });
            Check("output", path => DatasetFiles.NormalizeOutputPath(path));
            if (!a["output"].EndsWith(".hdict", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("输出文件扩展名必须为 .hdict");
            if (File.Exists(a["output"]))
                throw new IOException("输出文件已存在，请指定新文件名。");
            DatasetFiles.RequirePlainPath(a["output"]);
            Directory.CreateDirectory(Path.GetDirectoryName(a["output"])!);
            return;
        }
        Check("outImages", path => DatasetFiles.NormalizeOutputPath(path));
        Check("outLabels", path => DatasetFiles.NormalizeOutputPath(path));
        DatasetFiles.ValidateOutputDirectories(a["images"], a["labels"], a["outImages"], a["outLabels"]);
        if (op == "tile")
        {
            int w = int.Parse(a["width"], CultureInfo.InvariantCulture),
                h = int.Parse(a["height"], CultureInfo.InvariantCulture);
            int ox = int.Parse(a["overlapX"], CultureInfo.InvariantCulture),
                oy = int.Parse(a["overlapY"], CultureInfo.InvariantCulture);
            if (ox >= w || oy >= h)
                throw FieldError(_pages[op].Fields[ox >= w ? "overlapX" : "overlapY"], new ArgumentException("重叠必须小于对应的裁切尺寸。"));
        }
        if (op == "augment")
        {
            foreach (var k in new[] { "brightness", "contrast" })
                if (double.Parse(a[k + "Min"], CultureInfo.InvariantCulture) >
                    double.Parse(a[k + "Max"], CultureInfo.InvariantCulture))
                    throw FieldError(_pages[op].Fields[k+"Min"], new ArgumentException("因子最小值不能大于最大值。"));
            if (!new[] { "rotate", "perspective", "shift", "flip", "brightness", "contrast", "noise", "cutout" }.Any(
                    k => a[k] == "1" && double.Parse(a[k + "Rate"], CultureInfo.InvariantCulture) > 0))
                throw new ArgumentException("至少开启一种概率大于零的增强。");
        }
    }
    // 磁盘记录完整日志，界面只保留限长且限频刷新的尾部。日志写入失败时仍可处理图像。
    private void Append(string msg, bool force = false)
    {
        _writer?.Write($"{DateTime.Now:HH:mm:ss.fff} {msg}");
        _visible.Enqueue($"{DateTime.Now:HH:mm:ss} {msg}");
        while (_visible.Count > 180)
            _visible.Dequeue();
        if (force || (DateTime.UtcNow - _lastPaint).TotalMilliseconds >= 120)
        {
            _writer?.Flush();
            _log.Text = string.Join(Environment.NewLine, _visible);
            _log.ScrollToEnd();
            _lastPaint = DateTime.UtcNow;
        }
    }
    private void SetBusy(bool busy, Page? page = null)
    {
        _busy = busy;
        _activePage = busy ? page : null;
        UpdateInteractionState();
    }
    private void BeginLoggedRun(Page page, Dictionary<string, string> arguments, string op, string? mode = null)
    {
        arguments["op"] = op;
        UserStorage.EnsureLogs();
        _currentLog = Path.Combine(LogFolder, $"{DateTime.Now:yyyyMMdd_HHmmss_fff}_{arguments["task"]}_{op}.log");
        _writer = new BatchLog(_currentLog);
        _cancelPath = Path.Combine(LogFolder, Guid.NewGuid() + ".cancel");
        arguments["cancel"] = _cancelPath;
        _visible.Clear();
        _progress.Value = 0;
        _stopping = false;
        SetBusy(true, page);
        _status.Text = "正在检查输入…";
        Append($"{arguments["task"]} / {op}{mode}，日志：{Path.GetFileName(_currentLog)}", true);
    }

    private async Task EndLoggedRun()
    {
        var log = _writer;
        _writer = null;
        if (log != null)
        {
            try { await log.CompleteAsync(); }
            catch (Exception ex) { Append("日志写入失败：" + ex.Message, true); }
        }
        if (_cancelPath != null)
        {
            try { File.Delete(_cancelPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        _cancelPath = null;
        SetBusy(false);
    }

    private Task Run(Page page, string op) => op is "tile" or "augment"
        ? RunBatch(page, op, BatchMode.Full) : RunConversion(page, op);

    private void Classes_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var map = DatasetFiles.ReadClassInfo(_pages["import"].Fields["classes"].Text);
            MessageBox.Show(this,string.Join("\n",map.Select(k=>$"{k.Key}   {k.Value}")), "YOLO → HALCON · 类别 ID 保持不变");
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private async Task RunConversion(Page page, string op)
    {
        if (!CanStartOperation || page.ExecutedTasks.Contains(page.TaskName))
            return;
        string runTask = page.TaskName;
        bool executed = false;
        var timer = Stopwatch.StartNew();
        try
        {
            var a = Collect(page);
            Validate(a, op);
            BeginLoggedRun(page, a, op);
            page.Reports.Remove(runTask);
            var failures = new List<BatchFailure>();
            int ok = 0, bad = 0;
            string? environmentError = null;
            int runtime = await WorkerClient.RunAsync(HalconRuntime.Worker,
                new Dictionary<string,string> { ["op"] = "runtime" }, line =>
                {
                    if (line.StartsWith("ERROR ")) environmentError = line[6..];
                    Append(line);
                });
            if (runtime != 0) throw new IOException(HalconRuntime.FailureMessage(runtime, environmentError));
            if (_stopping) { _status.Text = "已停止"; return; }
            if (op == "import")
            {
                _status.Text = "正在检查标注数据类型...";
                var files = await Task.Run(() => DatasetFiles.ListImages(a["images"]));
                if (files.Count == 0)
                    throw new ArgumentException("未找到支持的图像文件");
                bool ambiguous = await Task.Run(() => CheckDatasetAnnotationTypes(a, files));
                if (ambiguous)
                    Append("提示：" + FourPointNotice, true);
                if (_stopping)
                {
                    _status.Text = "已停止";
                    Append("已停止标注类型检查，未开始处理。", true);
                    return;
                }
            }
            string? mismatch = null, diagnostic = null;
            executed = true;
            int exit = await WorkerClient.RunAsync(HalconRuntime.Worker, a, line =>
            {
                if (line.StartsWith("TASK_MISMATCH "))
                {
                    var parts = line.Split(' ', 4);
                    if (parts.Length == 4)
                        mismatch = AnnotationMismatch(parts[1], parts[2], parts[3]);
                }
                else if (line.StartsWith("PROGRESS "))
                {
                    var parts = line.Split(' ');
                    if (parts.Length == 3 && int.TryParse(parts[1], out int i) &&
                        int.TryParse(parts[2], out int total) && total > 0)
                    {
                        _progress.Value = 100.0 * i / total;
                        _status.Text = $"已处理 {i}/{total}";
                    }
                }
                else
                {
                    if (line.StartsWith("FILE_OK "))
                        ok++;
                    if (line.StartsWith("FILE_ERROR "))
                    {
                        bad++;
                        var detail = line[11..].Split(": ", 2);
                        failures.Add(new("", detail[0], detail.Length == 2 ? detail[1] : line, 0));
                    }
                    if (line.StartsWith("ERROR "))
                        diagnostic = line[6..];
                    Append(line);
                }
            });
            if (mismatch != null)
            {
                executed = false;
                throw new ArgumentException(mismatch);
            }
            if (exit != 0 && !_stopping)
            {
                if (bad > 0)
                    page.Reports[runTask] = new($"转换失败 · {bad} 条错误", runTask, false, "", "", _currentLog!, failures, []);
                Append($"转换进程退出码：{exit}。请检查日志及输出文件。", true);
                if (exit < 0 || diagnostic?.StartsWith("HALCON:") == true ||
                    diagnostic?.StartsWith("当前转换程序未链接") == true)
                    executed = false;
                throw new IOException(HalconRuntime.FailureMessage(exit, diagnostic));
            }
            var directory = a["output"];
            string title = (_stopping ? "已停止 · " : "") + $"转换 {runTask} · 成功 {ok} · 失败 {bad} · {timer.Elapsed.TotalSeconds:F2} 秒";
            WorkspaceHistory.Current.Record(title + "  " + directory);
            if (op == "export")
                page.Reports[runTask] = new(title,runTask,a["degrees"]=="1",Path.Combine(directory,"images"),
                    Path.Combine(directory,"labels"),_currentLog!,failures,[],Path.Combine(directory,"class_info.json"),a["angleOutput"]=="1");
            else
                page.Reports[runTask] = new(title, runTask, false, Path.GetDirectoryName(directory)!, "", _currentLog!, failures, []);
            if (bad > 0) Append("失败清单见转换报告或日志 " + _currentLog,true);
            _status.Text = _stopping ? "已停止" : $"结束：成功 {ok}，失败 {bad}";
            Append($"{_status.Text}；耗时 {timer.Elapsed.TotalSeconds:F2} 秒；详细日志保留在日志目录。", true);
        }
        catch (Exception e)
        {
            Append("任务错误：" + e.Message, true);
            _status.Text = "任务失败";
            MessageBox.Show(e.Message, "处理错误", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            if (executed)
                page.ExecutedTasks.Add(runTask);
            await EndLoggedRun();
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _cancel.IsEnabled = false;
        _status.Text = "正在停止（等待安全检查点）";
        if (_cancelPath == null)
        {
            _stopping = true;
            return;
        }
        try
        {
            // 各个 worker 在样本边界读取同一个标记，允许完成正在提交的图像与标签。
            File.WriteAllText(_cancelPath, "cancel");
            _stopping = true;
        }
        catch (Exception ex)
        {
            _cancel.IsEnabled = true;
            _status.Text = "停止请求失败，请重试";
            Append("停止标记写入失败：" + ex.Message, true);
        }
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            UserStorage.EnsureLogs();
            Process.Start(new ProcessStartInfo(LogFolder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "日志目录");
        }
    }
}
