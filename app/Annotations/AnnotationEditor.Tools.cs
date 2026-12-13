using System.IO;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace DataEnhance.Annotations;

public partial class AnnotationEditor
{
    private sealed record CopiedShape(AnnotationShape Shape, Size ImageSize, int ImageIndex);
    private readonly SmartLabel _smart = new();
    private CopiedShape? _copied;
    private AnnotationTool _tool;
    private int _toolRevision;
    private bool _loadingModel, _closed;
    private CancellationTokenSource? _modelLoad;

    private CancellationTokenSource BeginModelLoad(string stage)
    {
        _loadingModel = true;
        _modelLoad = new();
        ModelLoadingStage.Text = stage;
        ModelLoadingPanel.Visibility = Visibility.Visible;
        CancelModelLoad.IsEnabled = true;
        UpdateButtons();
        return _modelLoad;
    }

    private IProgress<string> ModelProgress(CancellationTokenSource load) => new Progress<string>(stage =>
    {
        if (ReferenceEquals(_modelLoad, load) && !load.IsCancellationRequested && !_closed)
            ModelLoadingStage.Text = stage;
    });

    private void FinishModelLoad()
    {
        _modelLoad = null;
        _loadingModel = false;
        ModelLoadingPanel.Visibility = Visibility.Collapsed;
        if (!_closed)
            UpdateButtons();
    }

    private void CancelModelLoad_Click(object sender, RoutedEventArgs e)
    {
        _modelLoad?.Cancel();
        CancelModelLoad.IsEnabled = false;
        ModelLoadingStage.Text = "正在取消加载并释放资源…";
    }

    private void UpdateToolbar()
    {
        bool hasPhoto = !_loading && _image?.Photo != null;
        SelectTool.IsEnabled = DrawTool.IsEnabled = CanEdit;
        PanTool.IsEnabled = ActualSize.IsEnabled = FitView.IsEnabled = hasPhoto;
        LoadModel.IsEnabled = !_loading && !_loadingModel && !_predicting;
        SmartTool.IsEnabled = CanEdit && !_loadingModel;
        CopyShape.IsEnabled = CutShape.IsEnabled = CanEdit && _selected >= 0;
        PasteShape.IsEnabled = CanEdit && _copied != null;
        NextUnlabeled.IsEnabled = !_loading && _dataset != null && _imageIndex + 1 < _dataset.Images.Length;
        Brush ColorFor(AnnotationTool tool) => (Brush)FindResource(_tool == tool ? "Blue" : "IdleTool");
        SelectTool.Background = ColorFor(AnnotationTool.Select);
        DrawTool.Background = ColorFor(AnnotationTool.Draw);
        PanTool.Background = ColorFor(AnnotationTool.Pan);
        SmartTool.Background = ColorFor(AnnotationTool.Smart);
        PredictTool.Background = ColorFor(AnnotationTool.Model);
        LoadModel.ToolTip = _trainedModel?.Path ?? _smart.Model?.Folder ?? "加载训练模型或点提示模型";
        SmartOptions.Visibility = _tool == AnnotationTool.Smart ? Visibility.Visible : Visibility.Collapsed;
        SmartModelName.Text = _smart.Model?.Name ?? "";
        SmartModelName.ToolTip = $"{_smart.Model?.Folder}\n{_smart.Timing}";
        UpdateSmartPromptActions();
        foreach (var entry in PointPromptModels.Items.OfType<MenuItem>())
            if (entry.Tag is string name)
                entry.IsEnabled = PointPromptModel.ModelAvailable(Path.Combine(PointPromptModel.ModelsRoot, name));
        UpdatePredictionActions();
    }

    private void SetTool(AnnotationTool tool, bool focus = true)
    {
        if (_loading || _image?.Photo == null || (tool != AnnotationTool.Pan && !CanEdit))
            return;
        if (_tool != tool)
        {
            ToolStripScroll.ScrollToLeftEnd();
            ResetSmartPrompts();
        }
        _toolRevision++;
        if (tool != AnnotationTool.Model)
        {
            PauseBatchReview();
            if (ImageFilter.SelectedIndex is 5 or 6) ImageFilter.SelectedIndex = 0;
        }
        _tool = tool;
        if (tool != AnnotationTool.Model)
            ObjectTabs.SelectedItem = ObjectsTab;
        Surface.SetTool(tool);
        if (focus)
            Surface.Focus();
        UpdateButtons();
        ShowModeHint();
    }

    private void CopySelected()
    {
        if (!CanEdit || _selected < 0)
            return;
        _copied = new(_shapes[_selected], ImageSize, _imageIndex);
        try
        {
            Clipboard.SetText(YoloAnnotationFile.Serialize([_copied.Shape], ImageSize, _dataset!.Options).TrimEnd());
        }
        catch (ExternalException) { /* 当前数据集内的对象剪贴板仍可使用。 */ }
        UpdateButtons();
        ShowNote("已复制对象，可在当前数据集的其他图像中粘贴。");
    }

    private void CutSelected()
    {
        if (ShapeList.SelectedItems.Count > 1) { ShowNote("剪切一次只能操作一个对象。", true); return; }
        if (Surface.Protected(_selected)) { ShowNote("请先解锁对象。", true); return; }
        CopySelected();
        DeleteSelected();
    }

    private void PasteCopied()
    {
        if (!CanEdit || _copied is not CopiedShape copy)
            return;
        var shape = copy.Shape;
        Size size = ImageSize;
        double scale = Math.Min(size.Width / copy.ImageSize.Width, size.Height / copy.ImageSize.Height);
        var center = new Point(shape.Vertices.Average(p => p.X), shape.Vertices.Average(p => p.Y));
        var target = new Point(center.X / copy.ImageSize.Width * size.Width, center.Y / copy.ImageSize.Height * size.Height);
        if (_imageIndex == copy.ImageIndex)
            target += new Vector(8, 8);
        Point[] points = shape.Vertices.Select(p => target + (p - center) * scale).ToArray();
        points = AnnotationGeometry.Move(points, new Vector(), size);
        if (!AnnotationGeometry.IsEditableShape(_dataset!.Options.Task, points, size))
        {
            ShowNote("复制的轮廓在当前图像尺寸下无效。", true);
            return;
        }
        Surface.CancelDraft();
        var added = shape with { Vertices = points, AngleFormat = _useAngles, OriginalCoordinates = null };
        Commit([.. _shapes, added], _shapes.Length);
        SetTool(AnnotationTool.Select);
    }

    private async Task ActivateSmartLabel()
    {
        if (!CanEdit || _loadingModel)
            return;
        if (_smart.Model != null)
        {
            SetTool(AnnotationTool.Smart);
            return;
        }
        string? bundled = PointPromptModel.BundledNames.Select(name => Path.Combine(PointPromptModel.ModelsRoot, name))
            .FirstOrDefault(PointPromptModel.ModelAvailable);
        if (bundled != null)
            await PrepareModel(bundled);
        else
            await BrowseModel();
    }

    private async Task BrowseModel()
    {
        var dialog = new OpenFolderDialog { Title = "选择点提示模型目录（SAM 2.1 或 SlimSAM ONNX）" };
        string? last = _smart.Model?.Folder;
        if (last != null)
            dialog.InitialDirectory = last;
        else if (Directory.Exists(PointPromptModel.ModelsRoot))
            dialog.InitialDirectory = PointPromptModel.ModelsRoot;
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            await PrepareModel(dialog.FolderName);
    }

    private async Task PrepareModel(string folder)
    {
        if (_loadingModel)
            return;
        int requestedRevision = _toolRevision;
        using var load = BeginModelLoad("准备点提示模型");
        ResetSmartPrompts();
        var progress = ModelProgress(load);
        try
        {
            var model = await Task.Run(() => new PointPromptModel(folder, progress, load.Token), load.Token);
            if (_closed || load.IsCancellationRequested)
            {
                model.Dispose();
                load.Token.ThrowIfCancellationRequested();
                return;
            }
            _smart.SetModel(model);
            if (_toolRevision != requestedRevision)
                return;
            SetTool(AnnotationTool.Smart);
            if (CanEdit)
                ShowModeHint();
            else
                ShowNote($"已加载 {model.Name}。打开图像即可使用智能标注。");
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
            if (!_closed)
                ShowNote("已取消模型加载。");
        }
        catch (Exception ex)
        {
            if (!_closed)
                ShowNote("加载模型失败 · " + ex.Message, true);
        }
        finally
        {
            FinishModelLoad();
        }
    }

    private void OnPointer(Point? point)
    {
        if (ShowCrosshair.IsChecked == true)
            CursorValue.Text = point.HasValue ? $"{point.Value.X:F0}, {point.Value.Y:F0} px" : "";
        if (_tool != AnnotationTool.Smart || _loadingModel || !CanEdit || MultiPromptActive)
            return;
        bool smallTarget = SmallTarget.IsChecked == true;
        if (point is Point position && _image?.Photo != null)
        {
            if (TryGetSmartOffset(out int offset))
                _smart.Aim(_image.Photo, _dataset!.Options.Task, position, smallTarget, offset);
        }
        else if (_smart.Reset())
            ShowModeHint();
    }

    private void AcceptSmartLabel(Point point, double tolerance)
    {
        if (!CanEdit || _tool != AnnotationTool.Smart || MultiPromptActive)
            return;
        if (_smart.At(point, tolerance) is Point[] shape)
        {
            _smart.Reset();
            UpdateGeometry(-1, shape);
        }
        else
        {
            ShowNote("在目标上悬停，候选轮廓出现后单击采纳。");
            OnPointer(point);
        }
    }

    internal void ReleaseSmartLabel()
    {
        _closed = true;
        _modelLoad?.Cancel();
        CancelPhotoPrefetch();
        _imageInspection?.Cancel();
        _smart.SetModel(null);
        _trainedModel?.Dispose();
    }

    private void Visibility_Click(object sender, RoutedEventArgs e)
    {
        Surface.SetVisibilityOptions(ShowShapes.IsChecked == true, ShowLabels.IsChecked == true, ShowCrosshair.IsChecked == true);
        if (ShowCrosshair.IsChecked != true)
            CursorValue.Text = "";
    }

    private async void NextUnlabeled_Click(object sender, RoutedEventArgs e)
    {
        if (_dataset == null)
            return;
        int index = Array.FindIndex(_dataset.Images, _imageIndex + 1, image => image.State == AnnotationImageState.Unlabeled);
        if (index < 0)
            ShowNote("后续图像均已有标签。");
        else
            await Navigate(index);
    }

    private async void SmartTool_Click(object sender, RoutedEventArgs e) => await ActivateSmartLabel();
    private async void LoadModel_Click(object sender, RoutedEventArgs e) => await BrowseModel();
    private async void SelectPointPromptModel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string name })
            await PrepareModel(Path.Combine(PointPromptModel.ModelsRoot, name));
    }

    private void SmallTarget_Click(object sender, RoutedEventArgs e)
    {
        if (MultiPromptActive)
        {
            RefreshSmartPrompts();
            return;
        }
        _smart.Reset();
        ShowNote(SmallTarget.IsChecked == true
            ? "小目标细化已启用。将鼠标停在目标内部，看到轮廓后单击采纳。"
            : "已切回整图点提示。");
    }

    private void ContourOffset_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && _tool == AnnotationTool.Smart && SmallTarget.IsChecked == true)
        {
            if (MultiPromptActive)
                RefreshSmartPrompts();
            else
                _smart.Reset();
        }
    }
    private void PanTool_Click(object sender, RoutedEventArgs e) => SetTool(AnnotationTool.Pan);
    private void ActualSize_Click(object sender, RoutedEventArgs e) => Surface.ZoomActualSize();
    private void CopyShape_Click(object sender, RoutedEventArgs e) => CopySelected();
    private void CutShape_Click(object sender, RoutedEventArgs e) => CutSelected();
    private void PasteShape_Click(object sender, RoutedEventArgs e) => PasteCopied();
}
