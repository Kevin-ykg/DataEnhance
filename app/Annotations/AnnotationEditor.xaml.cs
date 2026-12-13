using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DataEnhance.Annotations;

public partial class AnnotationEditor : UserControl
{
    private sealed record ImageLoad(BitmapSource? Photo, YoloAnnotationFile? Labels, string? Error, BatchImageStamp? Stamp = null, BitmapSource? Overview = null);
    private sealed record Category(int Id, string Name)
    {
        public string Caption => $"{Id} · {Name}";
    }
    private sealed class ObjectRow(int index, string caption, Brush swatch)
    {
        public int Index { get; } = index;
        public string Caption { get; } = caption;
        public Brush Swatch { get; } = swatch;
    }
    private sealed record EditState(AnnotationShape[] Shapes, ModelCandidate[]? Candidates, int CandidateRound);

    private AnnotationDataset? _dataset;
    private ImageLoad? _image;
    private AnnotationFileSnapshot? _snapshot;
    private AnnotationShape[] _shapes = [], _saved = [];
    private readonly List<EditState> _undo = new();
    private readonly Stack<EditState> _redo = new();
    private int _imageIndex = -1, _selected = -1, _classId;
    private bool _loading, _synchronizing, _useAngles;
    private bool Dirty => !ReferenceEquals(_shapes, _saved) && (_shapes.Length != 0 || _saved.Length != 0);
    private bool CanEdit => !_loading && _snapshot != null;
    private Size ImageSize => new(_image!.Photo!.PixelWidth, _image.Photo.PixelHeight);

    public AnnotationEditor()
    {
        InitializeComponent();
        Surface.ShapeSelected += index => SelectShape(index, true);
        Surface.GeometryChanged += UpdateGeometry;
        Surface.Note += message => ShowNote(message, true);
        Surface.ZoomChanged += zoom => ZoomValue.Text = $"缩放 {zoom:P0}";
        Surface.PointerChanged += OnPointer;
        Surface.AcceptProposal += AcceptSmartLabel;
        Surface.RefinePrompt += AddSmartPrompt;
        Surface.AcceptModelCandidate += AcceptModelCandidate;
        _smart.ProposalChanged += points =>
        {
            Surface.SetProposal(points);
            if (points != null) SmartModelName.ToolTip = $"{_smart.Model?.Folder}\n{_smart.Timing}";
            UpdateSmartPromptActions();
            if (points != null)
                ShowNote(MultiPromptActive ? "已生成候选轮廓，可继续补点或按 Enter 采纳。" :
                    "已生成候选轮廓，单击采纳为当前类别。");
            else if (_tool == AnnotationTool.Smart && CanEdit)
                ShowModeHint();
        };
        _smart.StatusChanged += message => ShowNote(message);
        _smart.Failed += error => ShowNote("预标注失败 · " + error, true);
        Unloaded += (_, _) =>
        {
            ResetSmartPrompts();
            _predictionRevision++;
            _predictNext = false;
            UpdateButtons();
        };
        UpdateButtons();
    }

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenAnnotationDataset(_dataset?.Options ?? AnnotationOptions.Default) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true || dialog.Options is not AnnotationOptions options)
            return;

        await OpenSource(options);
    }

    internal bool AllowDiskRead()
    {
        if (_loading) return false;
        if (!Dirty && !Surface.HasDraft) return true;
        var choice = MessageBox.Show("当前修改尚未保存。选择“是”先保存，“否”仅使用磁盘版本并保留编辑。", "确认数据来源",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        return choice == MessageBoxResult.No || choice == MessageBoxResult.Yes && SaveCurrent();
    }

    internal async Task OpenSource(AnnotationOptions options, string? target = null, int? line = null)
    {
        if (!ConfirmLeave()) return;
        int firstIndex = 0;
        _modelLoad?.Cancel();
        CancelPhotoPrefetch();
        SetLoading(true, "正在扫描图像和读取标签…");
        bool opened = false;
        try
        {
            var (dataset, image) = await Task.Run(() =>
            {
                var next = AnnotationDataset.Open(options);
                if (target != null)
                {
                    firstIndex = Array.FindIndex(next.Images, item => string.Equals(item.Path,target,StringComparison.OrdinalIgnoreCase));
                    if (firstIndex < 0) throw new IOException("定位图像已移走，请重新选择数据。");
                }
                return (next, ReadImage(next, firstIndex));
            });
            _imageInspection?.Cancel();
            _imageInspection = null;
            _inspectedDataset = null;
            _dataset = dataset;
            // 打开数据只进入人工标注，不能继承上一数据集的模型工具或复核状态。
            _pauseBatchReview = true;
            _tool = options.Task == AnnotationTask.Seg && line == null
                ? AnnotationTool.Draw : AnnotationTool.Select;
            ObjectTabs.SelectedItem = ObjectsTab;
            _batchStore = null;
            _batchPending.Clear();
            _copied = null;
            _classId = dataset.ClassNames.Keys.Order().FirstOrDefault(image.Labels?.Shapes.FirstOrDefault()?.ClassId ?? 0);
            _synchronizing = true;
            ImageList.ItemsSource = dataset.Images;
            _synchronizing = false;
            ImageSearch.Clear();
            ImageFilter.SelectedIndex = 0;
            SetImage(firstIndex, image);
            if (line is int row && _snapshot?.Text is string labels)
            {
                int i = labels.Split('\n').Take(row).Count(s => !string.IsNullOrWhiteSpace(s)) - 1;
                SelectShape(i, true);
                if (_selected >= 0) Surface.Locate(_selected);
            }
            StartImageInspection();
            opened = true;
        }
        catch (Exception ex)
        {
            ShowNote("打开失败 · " + ex.Message, true);
        }
        finally
        {
            SetLoading(false);
        }
        if (opened)
        {
            ActiveDatasetChanged?.Invoke();
            PrefetchAdjacent(1);
            StartAutomaticPrediction();
        }
    }

    /// <summary>按原始像素和方向解码。完成后释放图像文件，标签解析失败时仍可查看图像。</summary>
    private static ImageLoad ReadImage(AnnotationDataset dataset, int index) => ReadImageWithPhoto(dataset, index, null);

    private static ImageLoad ReadImageWithPhoto(AnnotationDataset dataset, int index, PrefetchedPhoto? prefetched)
    {
        BitmapSource? photo = null;
        var file = dataset.Images[index];
        try
        {
            var stamp = BatchImageStamp.Read(file.Path);
            photo = prefetched != null && prefetched.Stamp == stamp
                ? prefetched.Photo : DecodePhoto(file.Path);
            if (BatchImageStamp.Read(file.Path) != stamp)
                throw new IOException("读取期间图像已修改，请重新打开。");
            var labels = YoloAnnotationFile.Read(file.Label, new Size(photo.PixelWidth, photo.PixelHeight), dataset.Options);
            return new(photo, labels, null, stamp, ReferenceEquals(photo, prefetched?.Photo) ? prefetched?.Overview : null);
        }
        catch (Exception ex)
        {
            string problem = photo == null ? "无法读取图像" : "标签只读";
            return new(photo, null, $"{problem} · {ex.Message}");
        }
    }

    private async Task Navigate(int index)
    {
        if (_dataset == null || index < 0 || index >= _dataset.Images.Length)
            return;
        if (_navigationIndex >= 0)
        {
            _navigationIndex = index;
            UpdateButtons();
            return;
        }
        if (_loading || index == _imageIndex)
            return;
        if (!ConfirmLeave())
        {
            SyncImageSelection();
            return;
        }
        var dataset = _dataset;
        int previousIndex = _imageIndex;
        var previous = _image;
        _navigationIndex = index;
        SetLoading(true, "正在读取图像…");
        int direction = 0;
        try
        {
            while (_navigationIndex != _imageIndex)
            {
                int target = _navigationIndex;
                var pending = _prefetch;
                var photo = pending != null && ReferenceEquals(pending.Dataset, dataset) && pending.Index == target
                    ? await pending.Work : null;
                if (_navigationIndex != target)
                    continue;
                CancelPhotoPrefetch();
                var image = await Task.Run(() => ReadImageWithPhoto(dataset, target, photo));
                if (_navigationIndex == target)
                {
                    direction = Math.Sign(target - _imageIndex);
                    SetImage(target, image);
                }
            }
        }
        finally
        {
            _navigationIndex = -1;
            SyncImageSelection();
            SetLoading(false);
        }
        if (direction != 0)
        {
            ScheduleAdjacent(direction, previousIndex, previous);
            StartAutomaticPrediction();
        }
    }

    private void SetImage(int index, ImageLoad image)
    {
        _image = image;
        _imageIndex = index;
        WorkspaceHistory.Current.Remember(_dataset!.Options, _dataset.Images[index].Path);
        _snapshot = image.Labels?.Snapshot;
        _shapes = _saved = image.Labels?.Shapes ?? [];
        _selected = -1;
        _undo.Clear();
        _redo.Clear();
        ClearBatchReview();
        ClearModelCandidates();
        var options = _dataset!.Options;
        // 既有文件为单一旋转框编码时，沿用该编码添加对象。
        _useAngles = options.Task == AnnotationTask.Obb &&
            (_shapes.Length > 0 && _shapes.All(s => s.AngleFormat == _shapes[0].AngleFormat)
                ? _shapes[0].AngleFormat : options.AngleOutput);
        bool stateChanged = _dataset.Images[index].SetState(GetImageState(image.Labels, image.Error != null));
        Surface.SetPhoto(image.Photo, options.Task, _snapshot != null);
        Surface.DisplayOverview = image.Overview;
        if ((_snapshot == null && _tool is AnnotationTool.Draw or AnnotationTool.Smart or AnnotationTool.Model) ||
            (_tool == AnnotationTool.Model && _trainedModel?.Task != options.Task))
            _tool = AnnotationTool.Select;
        Surface.SetTool(_tool);
        LoadBatchReview();
        CanvasPlaceholder.Visibility = image.Photo == null ? Visibility.Visible : Visibility.Collapsed;
        CanvasPlaceholder.Text = "图像无法打开";
        if (image.Photo == null)
            ZoomValue.Text = "";
        ClassForm.IsExpanded = false;
        ActiveTask.Text = options.Task switch
        {
            AnnotationTask.Det => "Det · 矩形框",
            AnnotationTask.Seg => "Seg · 多边形",
            _ => _useAngles ? $"Obb · 中心 + 角度（{(options.Degrees ? "deg" : "rad")}）" : "Obb · 四点"
        };
        ActiveTask.ToolTip = $"标签目录：{_dataset.Labels}";
        (string icon, string hint) = options.Task switch
        {
            AnnotationTask.Det => ("RectangleIcon", "矩形 · R"),
            AnnotationTask.Seg => ("PolygonIcon", "多边形 · P"),
            _ => ("RotationIcon", "旋转框 · O")
        };
        DrawIcon.Data = (Geometry)FindResource(icon);
        DrawTool.ToolTip = hint;
        RefreshImageFilter(updateButtons: false, refreshExisting: stateChanged);
        RefreshOverlay();
        if (image.Error is string error)
            ShowNote(error, true);
        else if (!_pauseBatchReview && _dataset.Images[index].BatchReview is { State: BatchReviewState.Failed, Error: string failure })
            ShowNote("批量预标注失败 · " + failure, true);
        else
            ShowModeHint();
    }

    private void SyncImageSelection()
    {
        bool synchronizing = _synchronizing;
        _synchronizing = true;
        try
        {
            ImageList.SelectedItem = _imageIndex >= 0 ? _dataset?.Images[_imageIndex] : null;
            if (ImageList.SelectedItem != null)
                ImageList.ScrollIntoView(ImageList.SelectedItem);
        }
        finally { _synchronizing = synchronizing; }
    }

    private void SetLoading(bool loading, string? message = null)
    {
        _loading = loading;
        if (loading)
            ResetSmartPrompts();
        Surface.IsEnabled = !loading;
        if (message != null)
            ShowNote(message);
        UpdateButtons();
    }

    private bool SaveCurrent() => PersistCurrent(markNegative: false);

    private bool PersistCurrent(bool markNegative)
    {
        if (!CanEdit)
            return false;
        if (Surface.HasDraft)
        {
            ShowNote("请先完成当前轮廓，或按 Esc 放弃草稿。", true);
            return false;
        }
        if (_shapes.Length == 0 && !markNegative)
        {
            ShowNote("请使用「标记负样本」确认当前图像没有对象。");
            return false;
        }
        if (BatchReviewIncomplete)
        {
            ShowNote("请完成当前图像的候选复核后再保存。");
            return false;
        }
        try
        {
            string? classError = null;
            SaveBatchDecisions(() =>
            {
                if (Dirty || _snapshot!.Text == null)
                    _snapshot = _snapshot!.Save(YoloAnnotationFile.Serialize(_shapes, ImageSize, _dataset!.Options));
                _saved = _shapes;
                _dataset!.Images[_imageIndex].SetState(_shapes.Length == 0 ? AnnotationImageState.Negative : AnnotationImageState.Labeled);
                if (_batchClassNames.Count > 0)
                {
                    try { _dataset.SaveMissingClassNames(BatchClassNamesToSave()); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                    {
                        classError = ex.Message;
                    }
                }
            });
            RefreshImageFilter(updateButtons: false);
            if (_batchClassNames.Count > 0 && classError == null)
            {
                _batchClassNames.Clear();
                RefreshOverlay();
            }
            string note = _shapes.Length == 0 ? "已保存空标签 · 当前图像已标记为负样本。" : "已保存到 " + _snapshot!.Path;
            ShowNote(classError == null ? note : $"{note}\n类别名称保存失败 · {classError}", classError != null);
            UpdateButtons();
            return true;
        }
        catch (Exception ex)
        {
            ShowNote("保存失败 · " + ex.Message, true);
            return false;
        }
    }

    internal bool ConfirmLeave()
    {
        if (_loading)
            return false;
        var owner = Window.GetWindow(this) ?? Application.Current.MainWindow;
        if (Surface.HasDraft)
        {
            var answer = MessageBox.Show(owner, "当前轮廓尚未完成。放弃草稿并继续？", "未完成的轮廓",
                                         MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
                return false;
            Surface.CancelDraft();
            ShowModeHint();
        }
        bool autosave = AutoSave.IsChecked == true;
        if (!Dirty)
            return SaveBatchDecisionsForLeave();
        if (BatchReviewIncomplete)
            return MessageBox.Show(owner, "当前图像还有候选待复核。放弃本图尚未保存的更改并离开？",
                "复核尚未完成", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        bool markNegative = _shapes.Length == 0;
        if (!autosave || markNegative)
        {
            string message = markNegative
                ? "已删除全部对象。将当前图像标记为负样本后继续？\n选择“否”将放弃本次修改。"
                : "当前图像的标注已修改。保存后继续？\n选择“否”将放弃本次修改。";
            var choice = MessageBox.Show(owner, message,
                                         "保存图像标注", MessageBoxButton.YesNoCancel, MessageBoxImage.Question,
                                         markNegative ? MessageBoxResult.Cancel : MessageBoxResult.Yes);
            if (choice == MessageBoxResult.No)
                return true;
            if (choice != MessageBoxResult.Yes)
                return false;
        }
        bool saved = PersistCurrent(markNegative);
        if (!saved)
            MessageBox.Show(owner, Notice.Text, "保存图像标注", MessageBoxButton.OK, MessageBoxImage.Warning);
        return saved;
    }

    internal bool ConfirmTabDeparture() => BatchReviewIncomplete || AutoSave.IsChecked != true || ConfirmLeave();

    private void UpdateGeometry(int index, Point[] points)
    {
        if (!CanEdit)
            return;
        if (index < 0)
        {
            Commit([.. _shapes, new AnnotationShape(_classId, points, _useAngles)], _shapes.Length);
        }
        else
        {
            var next = (AnnotationShape[])_shapes.Clone();
            next[index] = next[index] with { Vertices = points, OriginalCoordinates = null };
            Commit(next, index);
        }
        ShowModeHint();
    }

    private void Commit(AnnotationShape[] shapes, int selection, ModelCandidate[]? remaining = null)
    {
        _undo.Add(new(_shapes, remaining == null ? null : _candidates, _candidateRound));
        if (_undo.Count > 50)
            _undo.RemoveAt(0);
        _redo.Clear();
        _shapes = shapes;
        if (remaining != null)
            _candidates = remaining;
        SelectShape(selection, scroll: true, rebuild: true);
    }

    private EditState RestoreEdit(EditState edit)
    {
        // 新一轮推理有自己的候选，撤销旧编辑时只还原同一轮次的候选。
        bool restoreCandidates = edit.Candidates != null && edit.CandidateRound == _candidateRound;
        var previous = new EditState(_shapes, restoreCandidates ? _candidates : null, _candidateRound);
        _shapes = edit.Shapes;
        if (restoreCandidates)
            _candidates = edit.Candidates!;
        SelectShape(_selected, rebuild: true);
        return previous;
    }

    private void SelectShape(int index, bool scroll = false, bool rebuild = false)
    {
        _selected = index >= 0 && index < _shapes.Length ? index : -1;
        if (_selected >= 0)
            _classId = _shapes[_selected].ClassId;
        if (rebuild)
            RefreshOverlay();
        else
        {
            _synchronizing = true;
            if (ShapeList.SelectedItems.Count > 1) ShapeList.UnselectAll();
            ShapeList.SelectedIndex = _selected;
            CategoryList.SelectedValue = _classId;
            _synchronizing = false;
            Surface.SetOverlay(_shapes, _selected, _dataset!.ClassNames, _classId);
            UpdateButtons();
        }
        if (scroll && ShapeList.SelectedItem != null)
            ShapeList.ScrollIntoView(ShapeList.SelectedItem);
    }

    private void Undo()
    {
        if (!CanEdit || Surface.RemoveDraftPoint() || _undo.Count == 0)
            return;
        Surface.CancelDraft();
        _redo.Push(RestoreEdit(_undo[^1]));
        _undo.RemoveAt(_undo.Count - 1);
        UpdateButtons();
        ShowModeHint();
    }

    private void Redo()
    {
        if (!CanEdit || Surface.HasDraft || !_redo.TryPop(out var edit))
            return;
        _undo.Add(RestoreEdit(edit));
        UpdateButtons();
        ShowModeHint();
    }

    private void DeleteSelected()
    {
        if (!CanEdit || _selected < 0)
            return;
        Surface.CancelDraft();
        var remove = EditableSelection().ToHashSet();
        if (remove.Count == 0) return;
        Commit(_shapes.Where((_, i) => !remove.Contains(i)).ToArray(), -1);
        ShowModeHint();
    }

    private void RefreshOverlay()
    {
        var classes = _dataset!.ClassNames;
        string NameOf(int id) => classes.TryGetValue(id, out string? name) && !string.IsNullOrWhiteSpace(name)
            ? name : _batchClassNames.GetValueOrDefault(id, "未命名");
        _synchronizing = true;
        var ids = classes.Keys.Concat(_shapes.Select(s => s.ClassId)).Append(_classId).Distinct().Order();
        CategoryList.ItemsSource = ids.Select(id => new Category(id, NameOf(id))).ToArray();
        CategoryList.SelectedValue = _classId;
        CategoryList.ToolTip = _dataset.ClassPath;
        Surface.SetOverlay(_shapes, _selected, classes, _classId);
        ShapeList.ItemsSource = _shapes.Select((shape,i) => new ObjectRow(i,
            $"{(Surface.Protected(i) ? "锁定 · " : "")}{(Surface.Hidden(i) ? "隐藏 · " : "")}{shape.ClassId} · {NameOf(shape.ClassId)}", AnnotationCanvas.ClassBrush(shape.ClassId))).ToArray();
        ShapeList.SelectedIndex = _selected;
        _synchronizing = false;
        RefreshCandidateList();
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        OpenData.IsEnabled = !_loading;
        SaveLabels.IsEnabled = CanEdit && Dirty && _shapes.Length > 0 && !BatchReviewIncomplete;
        MarkNegative.IsEnabled = CanEdit && _shapes.Length == 0 &&
            !BatchReviewIncomplete &&
            (_snapshot!.Text == null || _saved.Length > 0);
        ExportLabels.IsEnabled = !_loading && _dataset != null;
        AuditData.IsEnabled = !_loading;
        UpdateToolbar();
        UndoEdit.IsEnabled = CanEdit && _undo.Count > 0;
        RedoEdit.IsEnabled = CanEdit && _redo.Count > 0;
        DeleteShape.IsEnabled = CanEdit && _selected >= 0;
        ApplyCategory.IsEnabled = CanEdit && _selected >= 0 && (ShapeList.SelectedItems.Count > 1 || _shapes[_selected].ClassId != _classId);
        CategoryList.IsEnabled = ClassForm.IsEnabled = _dataset != null && !_loading;
        ShapeList.IsEnabled = CanEdit;
        bool canNavigate = !_loading || _navigationIndex >= 0;
        ImageList.IsEnabled = canNavigate;
        PreviousImage.IsEnabled = canNavigate && FindAdjacentImage(-1) >= 0;
        NextImage.IsEnabled = canNavigate && FindAdjacentImage(1) >= 0;
        ObjectHeading.Text = $"已标对象 · {_shapes.Length}";
        if (_dataset == null)
            return;
        ImageHeading.Text = _imageInspection != null && ImageFilter.SelectedIndex > 0
            ? "正在检查图像…" : $"图像 · {ImageList.Items.Count}/{_dataset.Images.Length}";
        var file = _dataset.Images[_imageIndex];
        string dimensions = _image?.Photo is BitmapSource bitmap ? $"  ·  {bitmap.PixelWidth} × {bitmap.PixelHeight}" : "";
        string state = _snapshot == null ? "只读" : Dirty ? "未保存" : file.Status;
        FileStatus.Text = $"{_imageIndex + 1}/{_dataset.Images.Length}  ·  {file.Name}{dimensions}  ·  {state}";
        FileStatus.ToolTip = $"{file.Path}\n{file.Label}";
    }

    private void ShowModeHint()
    {
        if (_image?.Error is string error)
        {
            ShowNote(error, true);
            return;
        }
        string hint = _tool switch
        {
            AnnotationTool.Draw => _dataset!.Options.Task switch
            {
                AnnotationTask.Det => "按住左键拖出矩形框",
                AnnotationTask.Seg => "沿轮廓单击添加顶点，按 Enter 或单击起点闭合",
                _ => "依次单击同一条边的两个端点，再单击确定对边的位置"
            },
            AnnotationTool.Pan => "按住左键拖动画布",
            AnnotationTool.Smart when MultiPromptActive => "左键加前景点 · 右键加背景点 · Backspace 撤回 · Enter 采纳",
            AnnotationTool.Smart => "悬停显示候选轮廓，单击采纳为当前类别",
            AnnotationTool.Model when _batchReview != null => "批量候选 · Enter 采纳 · Delete 拒绝 · 完成后保存并前往下一张",
            AnnotationTool.Model => "单击训练模型的虚线候选，或选择「全部采纳」",
            _ => "单击选中对象，拖动对象或控制点"
        };
        ShowNote(hint + "  ·  滚轮缩放  ·  中键拖动平移");
    }

    private void ShowNote(string message, bool error = false)
    {
        Notice.Text = message;
        Notice.Foreground = error ? Brushes.Firebrick : Brushes.SlateGray;
    }

    private async void Image_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_synchronizing && ImageList.SelectedItem is AnnotationImage image)
            await Navigate(image.Index);
    }

    private int[] EditableSelection()
    {
        var ids = ShapeList.SelectedItems.Cast<ObjectRow>().Select(item => item.Index).Where(i => i >= 0).ToArray();
        if (ids.Any(Surface.Protected)) { ShowNote("选择中含锁定对象，请先解锁。", true); return []; }
        return ids;
    }

    private GridLength? _savedWidth;
    private void ToggleFocus()
    {
        bool hide = _savedWidth == null;
        if (hide) _savedWidth = SideColumn.Width;
        Inspector.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
        SideColumn.MinWidth = hide ? 0 : 206;
        SideColumn.Width = hide ? new GridLength(0) : _savedWidth!.Value;
        if (!hide) _savedWidth = null;
    }
    private void Display_Click(object sender, RoutedEventArgs e)
    {
        var mode = (string)((FrameworkElement)sender).Tag;
        if (mode == "focus") { ToggleFocus(); return; }
        if (!CanEdit) return;
        if (mode == "locate") { Surface.Locate(_selected); return; }
        var indices = ShapeList.SelectedItems.Cast<ObjectRow>().Select(item => item.Index).ToArray();
        Surface.ChangeDisplay(mode, indices, _classId);
        RefreshOverlay();
    }
    private void Help_Click(object sender, RoutedEventArgs e) =>
        MessageBox.Show("A / D 切图    1～9、0 选类别    W 绘制    V 选择    H 平移    F 适应    F11 专注\nM 智能标注    I 模型推理    Enter 采纳    Delete 删除或拒绝\nCtrl / Shift 多选列表    Ctrl+S 保存    Ctrl+Z 撤销    Esc 取消", "快捷键");

    private void Unload_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingModel || _predicting || _loading || !ConfirmLeaveForUnload()) return;
        _smart.SetModel(null);
        _trainedModel?.Dispose();
        _trainedModel = null;
        PauseBatchReview();
        if (_batchReview == null) ClearModelCandidates();
        SetTool(AnnotationTool.Select);
        UpdateButtons();
        ShowNote("已卸载模型，已缓存的批量待审记录保留。");
    }

    private bool ConfirmLeaveForUnload() => _batchReview != null || _candidates.Length == 0 ||
        MessageBox.Show("将清除本轮未采纳候选，继续？", "卸载模型", MessageBoxButton.YesNo) == MessageBoxResult.Yes;

    private void Recent_Open(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.OriginalSource)) return;
        var menu = (MenuItem)sender;
        menu.Items.Clear();
        foreach (var recent in WorkspaceHistory.Current.Datasets)
        {
            var item = new MenuItem { Header = $"{recent.Options.Task} · {recent.File}", ToolTip = recent.Options.Source };
            item.Click += async (_, _) => await OpenSource(recent.Options,recent.File);
            menu.Items.Add(item);
        }
        var runs = new MenuItem { Header = "最近任务" };
        foreach (var line in WorkspaceHistory.Current.Runs) runs.Items.Add(new MenuItem { Header=line, IsEnabled=false });
        menu.Items.Add(runs);
        var clear = new MenuItem { Header="清空记录及预设…" };
        clear.Click += (_,_) => { if (MessageBox.Show("清除最近数据、位置、任务摘要和参数预设？","本机记录",MessageBoxButton.YesNo)==MessageBoxResult.Yes) WorkspaceHistory.Clear(); };
        menu.Items.Add(clear);
    }

    private void Shape_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_synchronizing && CanEdit)
        {
            if (ShapeList.SelectedItems.Count > 1)
            {
                _selected = ShapeList.SelectedIndex;
                UpdateButtons();
                return;
            }
            SelectShape(ShapeList.SelectedIndex);
            SetTool(AnnotationTool.Select, focus: false);
        }
    }

    private void Category_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_synchronizing || _dataset == null || CategoryList.SelectedValue is not int id)
            return;
        _classId = id;
        Surface.SetOverlay(_shapes, _selected, _dataset.ClassNames, _classId);
        RefreshCandidateList();
        UpdateButtons();
    }

    private void ApplyCategory_Click(object sender, RoutedEventArgs e)
    {
        var next = (AnnotationShape[])_shapes.Clone();
        var indices = EditableSelection();
        if (indices.Length == 0) return;
        foreach (int i in indices) next[i] = next[i] with { ClassId = _classId };
        Commit(next, _selected);
        Surface.Focus();
    }

    private void ClassForm_Expanded(object sender, RoutedEventArgs e)
    {
        CategoryId.Text = _classId.ToString(CultureInfo.InvariantCulture);
        CategoryName.Text = _dataset?.ClassNames.GetValueOrDefault(_classId) ?? "";
    }

    private void SaveCategory_Click(object sender, RoutedEventArgs e)
    {
        string name = CategoryName.Text.Trim();
        if (!int.TryParse(CategoryId.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int id) ||
            name.Length == 0)
        {
            ShowNote("请输入非负整数类别 ID 和类别名称。", true);
            return;
        }
        try
        {
            _dataset!.SaveClassName(id, name);
            _classId = id;
            ClassForm.IsExpanded = false;
            RefreshOverlay();
            ShowNote("类别信息已保存到 " + _dataset.ClassPath);
        }
        catch (Exception ex)
        {
            ShowNote("类别保存失败 · " + ex.Message, true);
        }
    }

    private async void Editor_KeyDown(object sender, KeyEventArgs e)
    {
        if (_navigationIndex >= 0 && e.OriginalSource is not TextBox &&
            Keyboard.Modifiers == ModifierKeys.None && e.Key is Key.A or Key.D)
        {
            e.Handled = true;
            await Navigate(FindAdjacentImage(e.Key == Key.A ? -1 : 1));
            return;
        }
        if (_loading || e.OriginalSource is TextBox || CategoryList.IsDropDownOpen)
            return;
        var modifiers = Keyboard.Modifiers;
        if (modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.S: SaveCurrent(); break;
                case Key.E: SetTool(AnnotationTool.Select); break;
                case Key.C: CopySelected(); break;
                case Key.X: CutSelected(); break;
                case Key.V: PasteCopied(); break;
                case Key.Z when MultiPromptActive && _smartPrompts.Count > 0: UndoPrompt(); break;
                case Key.Z: Undo(); break;
                case Key.Y: Redo(); break;
                default: return;
            }
            e.Handled = true;
        }
        else if (modifiers == ModifierKeys.None)
        {
            if (e.Key == Key.F11) { ToggleFocus(); e.Handled = true; return; }
            if (CanEdit && e.Key >= Key.D0 && e.Key <= Key.D9)
            {
                int index = ((int)e.Key - (int)Key.D0 + 9) % 10;
                if (index < CategoryList.Items.Count) CategoryList.SelectedIndex = index;
                e.Handled = true;
                return;
            }
            if (_tool == AnnotationTool.Model && ObjectTabs.SelectedItem == CandidatesTab &&
                CandidateList.SelectedIndex >= 0 && (e.Key == Key.Enter || e.Key == Key.Delete))
            {
                if (e.Key == Key.Enter)
                    AcceptModelCandidate(CandidateList.SelectedIndex);
                else
                    RejectSelectedCandidate();
                e.Handled = true;
                return;
            }
            switch (e.Key)
            {
                case Key.A:
                case Key.D:
                    e.Handled = true;
                    await Navigate(FindAdjacentImage(e.Key == Key.A ? -1 : 1));
                    return;
                case Key.F: Surface.Fit(); break;
                case Key.V: SetTool(AnnotationTool.Select); break;
                case Key.H: SetTool(AnnotationTool.Pan); break;
                case Key.W:
                case Key.R when _dataset?.Options.Task == AnnotationTask.Det:
                case Key.P when _dataset?.Options.Task == AnnotationTask.Seg:
                case Key.O when _dataset?.Options.Task == AnnotationTask.Obb:
                    SetTool(AnnotationTool.Draw);
                    break;
                case Key.M:
                    e.Handled = true;
                    await ActivateSmartLabel();
                    return;
                case Key.I:
                    e.Handled = true;
                    await ActivateDetector();
                    return;
                case Key.Escape when _tool == AnnotationTool.Model:
                    if (_batchReview == null)
                        ClearModelCandidates();
                    UpdateButtons();
                    ShowModeHint();
                    break;
                case Key.Escape when _tool == AnnotationTool.Smart:
                    ResetSmartPrompts();
                    ShowModeHint();
                    break;
                case Key.Enter when MultiPromptActive: AcceptRefinedPrompt(); break;
                case Key.Back when MultiPromptActive: UndoPrompt(); break;
                case Key.Delete: DeleteSelected(); break;
                case Key.Escape when Surface.CancelDraft(): ShowModeHint(); break;
                case Key.Enter when Surface.FinishPolygon(): break;
                case Key.Back when Surface.RemoveDraftPoint(): break;
                default: return;
            }
            e.Handled = true;
        }
    }

    private async void Previous_Click(object sender, RoutedEventArgs e) => await Navigate(FindAdjacentImage(-1));
    private async void Next_Click(object sender, RoutedEventArgs e) => await Navigate(FindAdjacentImage(1));
    private void Save_Click(object sender, RoutedEventArgs e) => SaveCurrent();
    private void MarkNegative_Click(object sender, RoutedEventArgs e) => PersistCurrent(markNegative: true);
    private void Undo_Click(object sender, RoutedEventArgs e) => Undo();
    private void Redo_Click(object sender, RoutedEventArgs e) => Redo();
    private void Delete_Click(object sender, RoutedEventArgs e) => DeleteSelected();
    private void Fit_Click(object sender, RoutedEventArgs e) => Surface.Fit();
    private void SelectTool_Click(object sender, RoutedEventArgs e) => SetTool(AnnotationTool.Select);
    private void DrawTool_Click(object sender, RoutedEventArgs e) => SetTool(AnnotationTool.Draw);
}
