using System.IO;
using System.Windows;
using System.Windows.Controls;
using DataEnhance.Controls;

namespace DataEnhance;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, Page> _pages = new();

    private sealed class Page
    {
        public readonly Dictionary<string,string> Defaults = new();
        public readonly List<Button> ResultLinks = [];
        public readonly List<UIElement> Inputs = new();
        public readonly Dictionary<string, TextBox> Fields = new();
        public readonly Dictionary<string, CheckBox> Checks = new();
        public readonly Dictionary<string, (string Title, double Min, double Max, bool Int)> Rules = new();
        // 每个处理页注册自己的选项。收集参数、查找结果和重试都使用同一个页实例。
        public LabelTaskSettings TaskSettings = null!;
        public string TaskName => TaskSettings.Task.ToString();
        // Det、Seg、Obb 分别记录执行状态。重载路径会清除该页所有任务类型的记录。
        public readonly HashSet<string> ExecutedTasks = new(StringComparer.Ordinal);
        public string SourceClasses = "";
        public Button? StartButton;
        public Button? TrialButton, ResultsButton, RetryButton, UseDatasetButton;
        public TextBox? ExecutionStatus;
        public readonly Dictionary<string, BatchReport> Reports = new(StringComparer.Ordinal);
        public readonly Dictionary<string, RetryBatch> Retry = new(StringComparer.Ordinal);
    }

    /// <summary>从 XAML 的 Tag 注册表单字段。字段名直接对应 worker 参数，卡片和容器仅影响布局。</summary>
    private void RegisterPages()
    {
        foreach (TabItem tab in _tabs.Items)
        {
            if (tab.Tag is not string key)
                continue;
            var page = new Page();
            _pages.Add(key, page);
            Visit((DependencyObject)tab.Content, page, key);
            if (page.TaskSettings == null)
                throw new InvalidOperationException($"处理页 {key} 缺少任务类型控件。");
            if (page.StartButton != null)
                page.StartButton.Click += async (_, _) => await Run(page, key);
            if (page.TrialButton != null)
                page.TrialButton.Click += async (_, _) => await RunBatch(page, key, BatchMode.Trial);
            if (page.ResultsButton != null)
                page.ResultsButton.Click += (_, _) => ShowBatchReport(page.Reports[page.TaskName]);
            if (page.RetryButton != null)
                page.RetryButton.Click += async (_, _) => await RetryBatchFailures(page, key);
            if (page.UseDatasetButton != null)
                page.UseDatasetButton.Click += (_, _) => UseAnnotationDataset(page, key);
        }
        RefreshAllActions();
    }

    private void Visit(DependencyObject node, Page page, string op)
    {
        if (node is LabelTaskSettings settings)
        {
            page.TaskSettings = settings;
            page.Inputs.Add(settings);
            settings.Changed += () =>
            {
                if (op == "preview")
                    ClearPreview("标注设置已更改，请重新加载数据");
                RefreshAction(page);
            };
            return;
        }
        if (node is PathField path)
        {
            string pathKey = (string)path.Tag;
            page.Inputs.Add(path);
            page.Fields.Add(pathKey, path.Editor);
            path.PathReloaded += (_, _) =>
            {
                if (pathKey is "images" or "labels") page.SourceClasses = "";
                page.ExecutedTasks.Clear();
                RefreshAction(page);
                if (op == "preview")
                    ClearPreview("数据路径已更改，请重新加载数据");
                else if ((op is "tile" or "augment") && (pathKey is "images" or "labels"))
                    TryAutoOutputs(page, op);
            };
            return;
        }
        if (node is NumberField number)
        {
            string key = (string)number.Tag;
            page.Inputs.Add(number);
            page.Fields.Add(key, number.Editor);
            page.Defaults[key] = number.Value;
            var reset = new MenuItem { Header="恢复默认值 " + number.Value };
            reset.Click += (_,_) => number.Editor.Text = page.Defaults[key];
            number.Editor.ContextMenu = new ContextMenu();
            number.Editor.ContextMenu.Items.Add(reset);
            foreach (var command in new[]{System.Windows.Input.ApplicationCommands.Copy,System.Windows.Input.ApplicationCommands.Paste})
                number.Editor.ContextMenu.Items.Add(new MenuItem { Command=command,CommandTarget=number.Editor });
            page.Rules.Add(key, (number.Title, number.Minimum, number.Maximum, number.Whole));
            return;
        }
        if (node is CheckBox check && check.Tag is string checkKey)
        {
            page.Inputs.Add(check);
            page.Checks.Add(checkKey, check);
            page.Defaults[checkKey] = check.IsChecked == true ? "1" : "0";
        }
        else if (node is Button button && Equals(button.Tag, "start"))
            page.StartButton = button;
        else if (node is Button action)
        {
            if (action.Tag is "reset" or "loadPreset" or "savePreset") page.Inputs.Add(action);
            switch (action.Tag)
            {
                case "trial": page.TrialButton = action; break;
                case "viewResult": case "splitResult": page.ResultLinks.Add(action); break;
                case "results": page.ResultsButton = action; break;
                case "retry": page.RetryButton = action; break;
                case "useDataset": page.UseDatasetButton = action; break;
            }
        }
        else if (node is TextBox text && Equals(text.Tag, "executionStatus"))
            page.ExecutionStatus = text;

        if (op == "preview" && node is UIElement input && (node is Button || node is TextBox and not Controls.CopyableText))
            page.Inputs.Add(input);

        foreach (var child in LogicalTreeHelper.GetChildren(node))
            if (child is DependencyObject obj)
                Visit(obj, page, op);
    }

    /// <summary>两个源目录有效时创建同级输出目录。手动输出路径保留到下次重载输入。</summary>
    private void TryAutoOutputs(Page page, string op)
    {
        string img = page.Fields["images"].Text.Trim(), lbl = page.Fields["labels"].Text.Trim();
        if (!Path.IsPathFullyQualified(img) || !Path.IsPathFullyQualified(lbl) || !Directory.Exists(img) ||
            !Directory.Exists(lbl))
            return;
        try
        {
            img = Path.TrimEndingDirectorySeparator(Path.GetFullPath(img));
            lbl = Path.TrimEndingDirectorySeparator(Path.GetFullPath(lbl));
            string? ip = Directory.GetParent(img)?.FullName, lp = Directory.GetParent(lbl)?.FullName;
            if (ip == null || lp == null)
                throw new IOException("原始目录为磁盘根目录，无法自动生成同级输出目录。");
            string suffix = op == "tile" ? "crop" : "aug";
            string oi = Path.Combine(ip, "images_" + suffix), ol = Path.Combine(lp, "labels_" + suffix);
            try { DatasetFiles.ValidateOutputDirectories(img, lbl, oi, ol); }
            catch (Exception ex) { throw new IOException("自动输出目录与原始数据冲突或不安全：" + ex.Message, ex); }
            Directory.CreateDirectory(oi);
            Directory.CreateDirectory(ol);
            page.Fields["outImages"].Text = oi;
            page.Fields["outLabels"].Text = ol;
        }
        catch (Exception ex)
        {
            page.Fields["outImages"].Text = "";
            page.Fields["outLabels"].Text = "";
            // 日志默认折叠。路径冲突时展开，用户可以继续填写独立的输出目录。
            if (!_busy)
                _logExpander.IsExpanded = true;
            Append("自动生成输出目录失败：" + ex.Message + " 可手动指定输出目录。", true);
        }
    }

    private void RefreshAction(Page page)
    {
        if (page.UseDatasetButton != null) page.UseDatasetButton.IsEnabled = CanStartOperation && _annotationEditor.ActiveDataset != null;
        if (page.StartButton == null)
            return;
        string task = page.TaskName;
        bool executed = page.TrialButton == null && page.ExecutedTasks.Contains(task);
        bool idle = CanStartOperation;
        foreach (var link in page.ResultLinks)
        {
            link.IsEnabled = idle && page.Reports.ContainsKey(task);
            link.ToolTip = page.Reports.GetValueOrDefault(task)?.OutImages ?? "完成处理后可使用本次结果";
        }
        page.StartButton.IsEnabled = !executed && idle;
        page.StartButton.ToolTip = _busy ? "已有任务在执行，请等待完成或停止后再启动。" :
            executed ? "已执行过。重新选择或修改路径后才能再次执行。" : null;
        if (page.ResultsButton != null) page.ResultsButton.IsEnabled = idle && page.Reports.ContainsKey(task);
        if (page.ExecutionStatus != null)
        {
            bool running = _busy && ReferenceEquals(page, _activePage);
            string summary = page.Reports.TryGetValue(task, out var report) ? report.Summary : "";
            page.ExecutionStatus.Text = running ? "任务执行中 · 参数已锁定" :
                executed ? summary + " · 重新选择路径后可再次执行" : summary;
            page.ExecutionStatus.Visibility = page.ExecutionStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        if (page.TrialButton != null)
        {
            page.TrialButton.IsEnabled = idle;
            page.RetryButton!.IsEnabled = idle && page.Retry.TryGetValue(task, out var retry) && retry.Failures.Count > 0;
            page.UseDatasetButton!.IsEnabled = idle && _annotationEditor.ActiveDataset != null;
            page.UseDatasetButton.ToolTip = "带入当前标注的目录和任务类型。单张图像使用所在目录。";
        }
    }

    private void UseAnnotationDataset(Page page, string op)
    {
        if (_annotationEditor.ActiveDataset is not { } current)
            return;
        if (!_annotationEditor.AllowDiskRead()) return;
        var options = current.Options;
        if (op == "preview")
        {
            _paths.IsExpanded = true;
            page.Fields["single"].Text = Directory.Exists(options.Source) ? "" : options.Source;
            page.Fields["classes"].Text = _annotationEditor.CurrentClasses;
        }
        else if (!Directory.Exists(options.Source) && MessageBox.Show("已打开单张图像，将处理其所在目录的全部图像。继续？",
            "确认处理范围",MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        page.TaskSettings.SetOptions(options);
        page.Fields["images"].Text = Directory.Exists(options.Source)
            ? options.Source : Path.GetDirectoryName(options.Source)!;
        page.Fields["labels"].Text = current.Labels;
        page.Checks["recursive"].IsChecked = options.Recursive && Directory.Exists(options.Source);
        page.SourceClasses = _annotationEditor.CurrentClasses;
        if (op != "preview") TryAutoOutputs(page, op);
    }

    // 同时考虑批处理和预览的状态，避免一方结束时解锁另一方正在使用的输入。
    private void UpdateInteractionState()
    {
        _tabs.IsEnabled = CanBrowseDuringBatch;
        _annotationTab.IsEnabled = !_busy && !_splitPage.IsRunning;
        _splitPage.SetAvailable(!_busy && !_previewBusy && !_checkingHalcon);
        _cancel.IsEnabled = _busy && !_stopping;
        foreach (var (key, page) in _pages)
        {
            bool locked = (_busy && ReferenceEquals(page, _activePage)) ||
                          (_previewBusy && key == "preview");
            foreach (UIElement input in page.Inputs)
                input.IsEnabled = !locked;
        }
        UpdateWorkspaceLayout();
        RefreshAllActions();
    }

    private void RefreshAllActions()
    {
        foreach (var page in _pages.Values)
            RefreshAction(page);
    }
}
