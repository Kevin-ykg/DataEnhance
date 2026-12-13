using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace DataEnhance.Annotations;

public partial class AnnotationEditor
{
    private sealed record CandidateRow(ModelCandidate Candidate, string Caption);
    private TrainedModel? _trainedModel;
    private ModelCandidate[] _candidates = [];
    private bool _predicting, _predictNext;
    // 切图和清除候选会递增版本号，使已在运行的旧推理不能覆盖当前画布。
    private int _predictionRevision;
    private int _candidateRound, _reviewTotal;
    private string? _predictionTiming;

    private void UpdatePredictionActions()
    {
        bool usable = CanEdit && (_batchReview != null || _trainedModel?.Task == _dataset?.Options.Task);
        PredictTool.IsEnabled = CanEdit && !_loadingModel;
        PredictAll.IsEnabled = usable && _tool == AnnotationTool.Model && _visibleCandidates.Length > 0 && !_predicting;
        AcceptCandidate.IsEnabled = RejectCandidate.IsEnabled = usable && _tool == AnnotationTool.Model &&
            !_predicting && CandidateList.SelectedIndex >= 0;
        ClearPredictions.IsEnabled = !_loading && (_candidates.Length > 0 || _predicting);
        PredictionConfidence.IsEnabled = !_loading && !_predicting;
        ClearPredictions.Content = _batchReview != null ? "拒绝剩余" : "清除候选";
        PredictOptions.Visibility = _tool != AnnotationTool.Model || (_trainedModel == null && _batchReview == null) ? Visibility.Collapsed : Visibility.Visible;
        ModelStatus.Text = _batchReview is { } review ? $"{review.ModelName} · 批量候选" :
            _trainedModel is { } model ? $"{Path.GetFileName(model.Path)} · {(_predicting ? "推理中…" : $"{_candidates.Length} 个候选")}" : "";
        ModelStatus.ToolTip = _batchReview is { } batch ? $"生成置信度 {batch.Confidence:G}" :
            _trainedModel is { } active ? $"{active.Path}\n{active.Runtime}\n{_predictionTiming}" : "";
        UpdateBatchPredictionActions();
    }

    private string? PickPython(string? existing)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择已安装 Ultralytics 的 Python 环境",
            Filter = "Python (python.exe)|python.exe|可执行文件 (*.exe)|*.exe",
            FileName = existing ?? "python.exe"
        };
        if (existing != null)
            dialog.InitialDirectory = Path.GetDirectoryName(existing);
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return null;
        TrainedModel.StorePython(dialog.FileName);
        return dialog.FileName;
    }

    private void ConfigurePython_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? path = PickPython(TrainedModel.ConfiguredPython());
            if (path != null)
                ShowNote("训练模型的 Python 环境 · " + path);
        }
        catch (Exception ex)
        {
            ShowNote("配置 Python 失败 · " + ex.Message, true);
        }
    }

    private async Task BrowseTrainedModel()
    {
        if (!CanEdit || _loadingModel || _predicting)
        {
            if (!CanEdit)
                ShowNote("打开可编辑的图像后，可按当前标注任务加载训练模型。");
            return;
        }
        var dialog = new OpenFileDialog
        {
            Title = "加载训练好的 YOLO 模型",
            Filter = "YOLO ONNX 或 TensorRT (*.onnx;*.engine)|*.onnx;*.engine|ONNX (*.onnx)|*.onnx|TensorRT (*.engine)|*.engine"
        };
        if (_trainedModel != null)
            dialog.InitialDirectory = Path.GetDirectoryName(_trainedModel.Path);
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;

        var dataset = _dataset!;
        int requestedRevision = _predictionRevision;
        using var load = BeginModelLoad("检查 Python 环境");
        try
        {
            string? python = TrainedModel.ConfiguredPython() ?? PickPython(null);
            if (python == null)
                return;
            var model = await TrainedModel.OpenCancelable(python, dialog.FileName, dataset.Options.Task,
                ModelProgress(load), load.Token);
            if (_closed || load.IsCancellationRequested || !ReferenceEquals(_dataset, dataset))
            {
                model.Dispose();
                load.Token.ThrowIfCancellationRequested();
                return;
            }
            _trainedModel?.Dispose();
            _trainedModel = model;
            if (requestedRevision != _predictionRevision)
            {
                ShowNote("模型已加载，保留当前标注工具。");
                return;
            }
            if (BatchDecisionsChanged) return;
            PauseBatchReview();
            if (ImageFilter.SelectedIndex is 5 or 6) ImageFilter.SelectedIndex = 0;
            ClearModelCandidates();
            ShowNote("已加载 " + model.Runtime);
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
            if (!_closed)
                ShowNote("已取消模型加载。");
            return;
        }
        catch (Exception ex)
        {
            if (!_closed)
                ShowNote("加载训练模型失败 · " + ex.Message, true);
            return;
        }
        finally
        {
            FinishModelLoad();
        }
        if (!_closed && CanEdit && _trainedModel?.Task == _dataset!.Options.Task)
        {
            SetTool(AnnotationTool.Model);
            await RunModelPrediction();
        }
    }

    private async Task ActivateDetector()
    {
        if (!CanEdit || _loadingModel)
            return;
        if (BatchDecisionsChanged)
        {
            ShowNote("请先完成当前图的复核，再进行单图推理。", true);
            return;
        }
        PauseBatchReview();
        if (ImageFilter.SelectedIndex is 5 or 6) ImageFilter.SelectedIndex = 0;
        UpdateButtons();
        if (_trainedModel?.Task != _dataset!.Options.Task)
        {
            await BrowseTrainedModel();
            return;
        }
        SetTool(AnnotationTool.Model);
        await RunModelPrediction();
    }

    private void StartAutomaticPrediction()
    {
        if (_tool == AnnotationTool.Model && AutoPredict.IsChecked == true && _dataset != null &&
            (_pauseBatchReview || _dataset.Images[_imageIndex].BatchReview == null))
            _ = RunModelPrediction();
    }

    private async Task RunModelPrediction()
    {
        if (_closed || _loadingModel || !CanEdit || _batchReview != null || _tool != AnnotationTool.Model || _trainedModel is not TrainedModel model ||
            model.Task != _dataset!.Options.Task)
            return;
        if (_predicting)
        {
            // 同一个 Python 进程按行串行收发。积压时只保留当前图像的一次待处理请求。
            _predictNext = true;
            return;
        }
        if (!TryGetPredictionConfidence(out double confidence))
            return;
        ClearModelCandidates();
        int revision = _predictionRevision;
        string image = _dataset.Images[_imageIndex].Path;
        Size size = ImageSize;
        _predicting = true;
        UpdateButtons();
        ShowNote("正在推理当前图像…");
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var candidates = await model.Predict(image, size, confidence);
            double predictMs = watch.Elapsed.TotalMilliseconds;
            if (_closed || revision != _predictionRevision || _tool != AnnotationTool.Model)
                return;
            _candidates = WithoutExactMatches(candidates);
            _reviewTotal = _candidates.Length;
            RefreshCandidateList();
            if (_candidates.Length > 0)
                ObjectTabs.SelectedItem = CandidatesTab;
            _predictionTiming = $"推理及传输 {predictMs:F1} ms · 候选整理 {watch.Elapsed.TotalMilliseconds - predictMs:F1} ms";
            ShowNote(_candidates.Length > 0 ? $"待复核 {_candidates.Length} 个候选 · Enter 采纳 · Delete 拒绝" :
                candidates.Length == 0 ? "当前置信度下没有有效候选。" : "候选均与已标对象重复。");
        }
        catch (Exception ex)
        {
            if (!_closed && revision == _predictionRevision)
                ShowNote("模型推理失败 · " + ex.Message, true);
        }
        finally
        {
            _predicting = false;
            if (!_closed)
            {
                UpdateButtons();
                if (_predictNext)
                {
                    _predictNext = false;
                    _ = RunModelPrediction();
                }
            }
        }
    }

    private bool TryGetPredictionConfidence(out double confidence)
    {
        if (double.TryParse(PredictionConfidence.Text, NumberStyles.Float, CultureInfo.InvariantCulture,
                            out confidence) && confidence >= 0 && confidence <= 1)
            return true;
        ShowNote("请填写 0～1 之间的置信度，例如 0.25。", true);
        return false;
    }

    private ModelCandidate[] WithoutExactMatches(ModelCandidate[] candidates)
    {
        if (_shapes.Length == 0)
            return candidates;
        var unique = candidates.Where(candidate => ResolveClass(candidate, []) is not int id ||
            MatchCandidate(candidate.Vertices, id, _shapes, exactOnly: true) != CandidateMatch.Exact).ToArray();
        return unique.Length == candidates.Length ? candidates : unique;
    }

    private void ClearModelCandidates()
    {
        _predictionRevision++;
        _candidateRound++;
        _reviewTotal = 0;
        _predictionTiming = null;
        _predictNext = false;
        _candidates = [];
        RefreshCandidateList();
    }

    private enum CandidateMatch { None, Overlap, Exact }

    private CandidateMatch MatchCandidate(Point[] points, int classId, IEnumerable<AnnotationShape> shapes,
                                          bool exactOnly = false)
    {
        var match = CandidateMatch.None;
        Rect bounds = CandidateBounds(points);
        foreach (var shape in shapes)
        {
            if (shape.ClassId != classId)
                continue;
            Rect other = CandidateBounds(shape.Vertices);
            if (!bounds.IntersectsWith(other))
                continue;
            if (SameContour(points, shape.Vertices))
                return CandidateMatch.Exact;
            if (!exactOnly && match == CandidateMatch.None && ContourOverlap(points, shape.Vertices, bounds, other) >= .75)
                match = CandidateMatch.Overlap;
        }
        return match;
    }

    private static bool SameContour(Point[] a, Point[] b)
    {
        // 允许 YOLO 小数往返误差，以及起点不同或走向相反的同一轮廓。
        const double toleranceSquared = 1e-8; // (0.0001 原图像素)²
        if (a.Length != b.Length)
            return false;
        for (int start = 0; start < b.Length; start++)
        {
            if ((a[0] - b[start]).LengthSquared > toleranceSquared)
                continue;
            bool forward = true, backward = true;
            for (int i = 1; i < a.Length && (forward || backward); i++)
            {
                forward &= (a[i] - b[(start + i) % b.Length]).LengthSquared <= toleranceSquared;
                backward &= (a[i] - b[(start - i + b.Length) % b.Length]).LengthSquared <= toleranceSquared;
            }
            if (forward || backward)
                return true;
        }
        return false;
    }

    private static Rect CandidateBounds(Point[] points) => new(
        new Point(points.Min(p => p.X), points.Min(p => p.Y)),
        new Point(points.Max(p => p.X), points.Max(p => p.Y)));

    private double ContourOverlap(Point[] a, Point[] b, Rect bounds, Rect other)
    {
        Rect intersection = Rect.Intersect(bounds, other);
        double areaA = bounds.Width * bounds.Height, areaB = other.Width * other.Height;
        double shared = intersection.Width * intersection.Height;
        if (_dataset!.Options.Task != AnnotationTask.Det)
        {
            static StreamGeometry Polygon(Point[] points)
            {
                var geometry = new StreamGeometry();
                using (var path = geometry.Open())
                {
                    path.BeginFigure(points[0], isFilled: true, isClosed: true);
                    path.PolyLineTo(points[1..], isStroked: true, isSmoothJoin: false);
                }
                return geometry;
            }
            var first = Polygon(a);
            var second = Polygon(b);
            areaA = first.GetArea();
            areaB = second.GetArea();
            if (shared < .75 * Math.Max(areaA, areaB))
                return 0;
            shared = Geometry.Combine(first, second, GeometryCombineMode.Intersect, null).GetArea();
        }
        double union = areaA + areaB - shared;
        return union > 0 ? shared / union : 0;
    }

    private ModelCandidate[] _visibleCandidates = [];
    private int ActualIndex(int i) => i < 0 || i >= _visibleCandidates.Length ? -1 :
        Array.FindIndex(_candidates, c => ReferenceEquals(c, _visibleCandidates[i]));
    private void FilterCandidates(object sender, TextChangedEventArgs e)
    {
        if (CandidateList != null) { RefreshCandidateList(); UpdatePredictionActions(); }
    }

    private void RefreshCandidateList()
    {
        var filter = CandidateClass.Text.Trim();
        double score = 0;
        bool valid = string.IsNullOrWhiteSpace(MinScore.Text) ||
            double.TryParse(MinScore.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out score) && score is >= 0 and <= 1;
        if (!valid) score = double.PositiveInfinity;
        ReviewProgress.Text = valid ? $"已审 {Math.Max(0, _reviewTotal - _candidates.Length)}/{_reviewTotal}" : "分数须为 0～1";
        ReviewProgress.Foreground = valid ? System.Windows.Media.Brushes.SlateGray : System.Windows.Media.Brushes.Firebrick;
        _visibleCandidates = _candidates.Where(c => c.Score >= score && (filter.Length == 0 ||
            c.ClassId.ToString() == filter || c.Name?.Contains(filter,StringComparison.OrdinalIgnoreCase) == true)).ToArray();
        int index = CandidateList.SelectedIndex;
        var selected = (CandidateList.SelectedItem as CandidateRow)?.Candidate;
        bool synchronizing = _synchronizing;
        _synchronizing = true;
        CandidateList.ItemsSource = _visibleCandidates.Select(candidate =>
        {
            int? mapped = ResolveClass(candidate, []);
            var match = mapped is int id ? MatchCandidate(candidate.Vertices, id, _shapes) : CandidateMatch.None;
            string warning = mapped == null ? " · 类别冲突" : match switch
            {
                CandidateMatch.Exact => " · 已标重复",
                CandidateMatch.Overlap => " · 同类重叠",
                _ => ""
            };
            string name = candidate.Name ?? candidate.ClassId.ToString(CultureInfo.InvariantCulture);
            return new CandidateRow(candidate, $"{candidate.ScoreText} · {name}{warning}");
        }).ToArray();
        int previous = Array.FindIndex(_visibleCandidates, candidate => ReferenceEquals(candidate, selected));
        CandidateList.SelectedIndex = previous >= 0 ? previous : Math.Min(Math.Max(index, 0), _visibleCandidates.Length - 1);
        if (CandidateList.SelectedItem != null)
            CandidateList.ScrollIntoView(CandidateList.SelectedItem);
        _synchronizing = synchronizing;
        CandidateHeading.Text = _candidates.Length == 0 ? "模型候选" :
            _visibleCandidates.Length == _candidates.Length ? $"待复核候选 · {_candidates.Length}" : $"待复核 · {_visibleCandidates.Length}/{_candidates.Length}";
        Surface.SetModelCandidates(_visibleCandidates, CandidateList.SelectedIndex);
    }

    private void Candidate_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_synchronizing)
            return;
        if (_tool != AnnotationTool.Model && CandidateList.SelectedItem is CandidateRow)
            SetTool(AnnotationTool.Model, focus: false);
        Surface.SetModelCandidates(_visibleCandidates, CandidateList.SelectedIndex, center: true);
        UpdatePredictionActions();
    }

    private void ObjectTabs_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, ObjectTabs))
            return;
        bool reviewing = ReferenceEquals(ObjectTabs.SelectedItem, CandidatesTab);
        if (!reviewing || CandidateList?.SelectedIndex is not >= 0)
            return;
        if (_tool != AnnotationTool.Model)
            SetTool(AnnotationTool.Model, focus: false);
        Surface.SetModelCandidates(_visibleCandidates, CandidateList.SelectedIndex);
    }

    private void RejectSelectedCandidate()
    {
        int index = ActualIndex(CandidateList.SelectedIndex);
        if (!CanEdit || _tool != AnnotationTool.Model || _predicting || index < 0)
            return;
        Commit(_shapes, _selected, _candidates.Where((_, i) => i != index).ToArray());
        ShowNote("已拒绝候选 · Ctrl+Z 可撤销。");
    }

    private void AcceptModelCandidate(int index) => AcceptPredictions([ActualIndex(index)], allowOverlap: true);

    private void AcceptPredictions(IEnumerable<int> indices, bool allowOverlap)
    {
        if (!CanEdit || _tool != AnnotationTool.Model || _predicting)
            return;
        var selected = new HashSet<int>();
        var newShapes = new List<AnnotationShape>();
        var missing = new Dictionary<int, string>();
        int conflicts = 0, overlaps = 0, duplicates = 0;
        foreach (int index in indices)
        {
            if (index < 0 || index >= _candidates.Length)
                continue;
            var candidate = _candidates[index];
            if (ResolveClass(candidate, missing) is not int id)
            {
                conflicts++;
                continue;
            }
            var match = MatchCandidate(candidate.Vertices, id, _shapes.Concat(newShapes));
            if (match == CandidateMatch.Exact)
            {
                duplicates++;
                selected.Add(index);
                continue;
            }
            if (match == CandidateMatch.Overlap && !allowOverlap)
            {
                overlaps++;
                continue;
            }
            if (UseCurrentCategory.IsChecked != true && !string.IsNullOrWhiteSpace(candidate.Name) &&
                string.IsNullOrWhiteSpace(_dataset!.ClassNames.GetValueOrDefault(id)))
                missing.TryAdd(id, candidate.Name);
            newShapes.Add(new(id, candidate.Vertices, _useAngles));
            selected.Add(index);
        }
        string? classError = null;
        var remaining = _candidates.Where((_, index) => !selected.Contains(index)).ToArray();
        if (newShapes.Count > 0)
        {
            var acceptedClasses = newShapes.Select(shape => shape.ClassId).ToHashSet();
            var names = missing.Where(entry => acceptedClasses.Contains(entry.Key));
            try
            {
                if (_batchReview == null)
                    _dataset!.SaveMissingClassNames(names);
                else
                    foreach (var entry in names)
                        _batchClassNames[entry.Key] = entry.Value;
            }
            catch (Exception ex) { classError = ex.Message; }
            Surface.CancelDraft();
            Commit([.. _shapes, .. newShapes], _shapes.Length + newShapes.Count - 1, remaining);
        }
        else if (duplicates > 0)
            Commit(_shapes, _selected, remaining);
        string note = $"已采纳 {newShapes.Count} 个对象。";
        if (duplicates > 0)
            note += $" 已跳过 {duplicates} 个重复候选。";
        if (overlaps > 0)
            note += $" {overlaps} 个同类重叠候选待逐个确认。";
        if (conflicts > 0)
            note += $" {conflicts} 个候选类别冲突，可指定当前类别后采纳。";
        if (classError != null)
            note += " 类别名称保存失败 · " + classError;
        ShowNote(note, conflicts > 0 || classError != null);
    }

    // 优先按数据集中的同名类别匹配。模型 ID 已被其他名称占用时由用户决定归类。
    private int? ResolveClass(ModelCandidate candidate, Dictionary<int, string> missing)
    {
        if (UseCurrentCategory.IsChecked == true)
            return _classId;
        var names = _dataset!.ClassNames;
        if (string.IsNullOrWhiteSpace(candidate.Name))
            return candidate.ClassId;
        if (names.GetValueOrDefault(candidate.ClassId) == candidate.Name)
            return candidate.ClassId;
        var matching = names.Where(entry => entry.Value == candidate.Name).Select(entry => entry.Key).ToArray();
        if (matching.Length == 1)
            return matching[0];
        if (!string.IsNullOrWhiteSpace(names.GetValueOrDefault(candidate.ClassId)))
            return null;
        if (_batchClassNames.TryGetValue(candidate.ClassId, out string? staged) && staged != candidate.Name &&
            _shapes.Any(shape => shape.ClassId == candidate.ClassId))
            return null;
        if (missing.TryGetValue(candidate.ClassId, out string? previous) && previous != candidate.Name)
            return null;
        return candidate.ClassId;
    }

    private async void LoadTrainedModel_Click(object sender, RoutedEventArgs e) => await BrowseTrainedModel();
    private async void Predict_Click(object sender, RoutedEventArgs e) => await ActivateDetector();
    private void PredictAll_Click(object sender, RoutedEventArgs e) =>
        AcceptPredictions(Enumerable.Range(0, _visibleCandidates.Length).Select(ActualIndex), allowOverlap: false);
    private void AcceptCandidate_Click(object sender, RoutedEventArgs e) => AcceptModelCandidate(CandidateList.SelectedIndex);
    private void RejectCandidate_Click(object sender, RoutedEventArgs e) => RejectSelectedCandidate();
    private void UseCurrentCategory_Changed(object sender, RoutedEventArgs e) => RefreshCandidateList();
    private void ClearPredictions_Click(object sender, RoutedEventArgs e)
    {
        if (_batchReview != null)
        {
            if (CanEdit && _visibleCandidates.Length > 0)
            {
                Commit(_shapes, _selected, _candidates.Except(_visibleCandidates, ReferenceEqualityComparer.Instance).Cast<ModelCandidate>().ToArray());
                ShowNote("已拒绝筛选范围内的剩余候选 · Ctrl+Z 可撤销。");
            }
            return;
        }
        ClearModelCandidates();
        UpdateButtons();
        ShowModeHint();
    }
}
