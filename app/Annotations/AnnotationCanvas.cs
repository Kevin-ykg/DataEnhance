using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DataEnhance.Annotations;

internal enum AnnotationTool { Select, Draw, Pan, Smart, Model }

public sealed class AnnotationCanvas : FrameworkElement
{
    private static readonly Brush BackgroundBrush = BrushFrom(0x17, 0x23, 0x33);
    private static readonly Brush CaptionBrush = BrushFrom(0x10, 0x19, 0x27);
    private static readonly Typeface CaptionFont = new("Microsoft YaHei UI");
    private static readonly SolidColorBrush[] Palette =
    [
        BrushFrom(0x41, 0xDF, 0xD0), BrushFrom(0xFF, 0xC1, 0x62), BrushFrom(0xBD, 0xA6, 0xFF),
        BrushFrom(0x63, 0xC0, 0xFF), BrushFrom(0xFF, 0x8E, 0xB4), BrushFrom(0xBB, 0xDE, 0x73)
    ];
    private const double HandleRadius = 4;
    private const double HitRadius = 8;

    private enum DragKind { Pan, Draw, Move, Vertex, Turn }
    private sealed record Drag(DragKind Kind, Point Start, MouseButton Button, int Shape = -1,
                               int Vertex = -1, bool Rectangle = false);

    private BitmapSource? _photo;
    internal BitmapSource? DisplayOverview { private get; set; }
    private ImageSource? _staticLayer;
    private (Rect Photo, Size View, double Dpi, int Drag) _lastView;
    private readonly HashSet<AnnotationShape> _hidden = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<AnnotationShape> _locked = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<int> _hiddenClasses = [], _lockedClasses = [];
    private byte _fill = 43;
    private void ResetLayer() { _staticLayer = null; InvalidateVisual(); }
    internal bool Protected(int index) => index >= 0 && (_locked.Contains(_shapes[index]) || _lockedClasses.Contains(_shapes[index].ClassId));
    internal bool Hidden(int index) => _hidden.Contains(_shapes[index]) || _hiddenClasses.Contains(_shapes[index].ClassId);
    internal void ChangeDisplay(string mode, int[] indices, int category)
    {
        static void Flip<T>(HashSet<T> set, T key) { if (!set.Add(key)) set.Remove(key); }
        if (mode == "show") { _hidden.Clear(); _locked.Clear(); _hiddenClasses.Clear(); _lockedClasses.Clear(); }
        if (mode == "hideClass") Flip(_hiddenClasses, category);
        if (mode == "lockClass") Flip(_lockedClasses, category);
        if (mode is "hide" or "lock")
            foreach (int index in indices) Flip(mode == "hide" ? _hidden : _locked, _shapes[index]);
        if (mode == "opacity") _fill = (byte)((_fill + 43) % 129);
        ResetLayer();
    }

    internal void Locate(int index)
    {
        if (index < 0 || index >= _shapes.Length || _photo == null) return;
        Rect bounds = Rect.Empty;
        foreach (var point in _shapes[index].Vertices) bounds.Union(point);
        _fit = false;
        _scale = Math.Min(32, .68 * Math.Min(RenderSize.Width / Math.Max(bounds.Width,1), RenderSize.Height / Math.Max(bounds.Height,1)));
        _origin = new Point(RenderSize.Width/2, RenderSize.Height/2) - (Vector)AnnotationGeometry.Center(bounds.TopLeft,bounds.BottomRight)*_scale;
        ReportZoom();
        InvalidateVisual();
    }
    private AnnotationTask _task;
    private AnnotationShape[] _shapes = [];
    private IReadOnlyDictionary<int, string> _names = new Dictionary<int, string>();
    private int _selected = -1, _classId;
    private AnnotationTool _tool;
    private bool _editable, _fit = true, _showShapes = true, _showLabels = true, _crosshair, _hovering;
    private double _scale = 1;
    private Point _origin, _pointer;
    private readonly List<Point> _draft = new();
    private Drag? _drag;
    private Point[]? _dragPreview;
    private Point[]? _proposal;
    private bool _multiPrompt;
    private SamPrompt[] _promptMarkers = [];
    private ModelCandidate[] _modelCandidates = [];
    private int _selectedCandidate = -1;

    internal event Action<int>? ShapeSelected;
    internal event Action<int, Point[]>? GeometryChanged;
    internal event Action<double>? ZoomChanged;
    internal event Action<string>? Note;
    internal event Action<Point?>? PointerChanged;
    internal event Action<Point, double>? AcceptProposal;
    internal event Action<Point, bool>? RefinePrompt;
    internal event Action<int>? AcceptModelCandidate;
    internal bool HasDraft => _draft.Count > 0 || _drag is { Kind: not DragKind.Pan };

    private Size PhotoSize => _photo == null ? new Size(0, 0) : new Size(_photo.PixelWidth, _photo.PixelHeight);
    private Rect PhotoRect => new(_origin, new Size(PhotoSize.Width * _scale, PhotoSize.Height * _scale));
    private Point ToView(Point pixel) => _origin + (Vector)pixel * _scale;
    private Point ToPixel(Point view) => (Point)((view - _origin) / _scale);
    private Point Clamp(Point pixel) => new(Math.Clamp(pixel.X, 0, PhotoSize.Width),
                                            Math.Clamp(pixel.Y, 0, PhotoSize.Height));

    public AnnotationCanvas()
    {
        Focusable = true;
        ClipToBounds = true;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    internal void SetPhoto(BitmapSource? bitmap, AnnotationTask task, bool editable)
    {
        CancelDraft();
        _photo = bitmap;
        DisplayOverview = null;
        ChangeDisplay("show", [], 0);
        _task = task;
        _editable = editable;
        SetProposal(null);
        Fit();
    }

    internal void SetOverlay(AnnotationShape[] shapes, int selected, IReadOnlyDictionary<int, string> names, int classId)
    {
        ResetLayer();
        _shapes = shapes;
        _selected = selected;
        _names = names;
        _classId = classId;
        InvalidateVisual();
    }

    internal void SetTool(AnnotationTool tool)
    {
        if (_tool == tool)
            return;
        CancelDraft();
        _tool = tool;
        SetProposal(null);
        UpdateCursor();
        if (tool == AnnotationTool.Smart && IsMouseOver)
            UpdatePointer(Mouse.GetPosition(this));
    }

    internal void SetProposal(Point[]? points)
    {
        _proposal = points;
        InvalidateVisual();
    }

    internal void SetPromptMode(bool enabled) => _multiPrompt = enabled;

    internal void SetPromptMarkers(SamPrompt[] prompts)
    {
        _promptMarkers = prompts;
        InvalidateVisual();
    }

    internal void PromptAt(Point view, bool foreground)
    {
        if (_editable && _photo != null && _tool == AnnotationTool.Smart && _multiPrompt && PhotoRect.Contains(view))
            RefinePrompt?.Invoke(Clamp(ToPixel(view)), foreground);
    }

    internal void SetModelCandidates(ModelCandidate[] candidates, int selected = -1, bool center = false)
    {
        _modelCandidates = candidates;
        _selectedCandidate = selected;
        if (center && !_fit && selected >= 0 && selected < candidates.Length)
        {
            var vertices = candidates[selected].Vertices;
            Point target = ToView(new Point(vertices.Average(p => p.X), vertices.Average(p => p.Y)));
            if (!new Rect(RenderSize).Contains(target))
                _origin += new Point(RenderSize.Width / 2, RenderSize.Height / 2) - target;
        }
        InvalidateVisual();
    }

    internal void SetVisibilityOptions(bool shapes, bool labels, bool crosshair)
    {
        ResetLayer();
        _showShapes = shapes;
        _showLabels = labels;
        _crosshair = crosshair;
        InvalidateVisual();
    }

    internal void Fit()
    {
        _fit = true;
        PointerChanged?.Invoke(null);
        if (_photo != null && RenderSize.Width > 0 && RenderSize.Height > 0)
        {
            _scale = FitScale();
            _origin = new Point((RenderSize.Width - PhotoSize.Width * _scale) / 2,
                                (RenderSize.Height - PhotoSize.Height * _scale) / 2);
            ReportZoom();
        }
        InvalidateVisual();
    }

    private double FitScale() => Math.Min(Math.Max(1, RenderSize.Width - 28) / PhotoSize.Width,
                                          Math.Max(1, RenderSize.Height - 28) / PhotoSize.Height);

    private void ReportZoom() => ZoomChanged?.Invoke(_scale * VisualTreeHelper.GetDpi(this).DpiScaleX);

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (_fit)
            Fit();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (_photo == null || _drag != null)
            return;
        _pointer = e.GetPosition(this);
        Zoom(_pointer, _scale * Math.Pow(1.18, e.Delta / 120d));
        e.Handled = true;
    }

    internal void ZoomActualSize() =>
        Zoom(new Point(RenderSize.Width / 2, RenderSize.Height / 2), 1 / VisualTreeHelper.GetDpi(this).DpiScaleX);

    private void Zoom(Point anchor, double requestedScale)
    {
        if (_photo == null || _drag != null)
            return;
        Point pixel = ToPixel(anchor);
        double fit = FitScale();
        _scale = Math.Clamp(requestedScale, Math.Min(fit / 8, .05), Math.Max(24, fit));
        _origin = anchor - (Vector)pixel * _scale;
        _fit = false;
        PointerChanged?.Invoke(null);
        ReportZoom();
        InvalidateVisual();
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (_photo == null || _drag != null)
            return;
        _pointer = e.GetPosition(this);
        if (e.ChangedButton == MouseButton.Middle ||
            (e.ChangedButton == MouseButton.Left && (_tool == AnnotationTool.Pan || Keyboard.IsKeyDown(Key.Space))))
        {
            Focus();
            PointerChanged?.Invoke(null);
            StartDrag(new(DragKind.Pan, _pointer, e.ChangedButton));
        }
        else if (_editable && _tool == AnnotationTool.Smart && _multiPrompt &&
                 e.ChangedButton is MouseButton.Left or MouseButton.Right)
        {
            Focus();
            PromptAt(_pointer, e.ChangedButton == MouseButton.Left);
        }
        else if (_editable && _tool == AnnotationTool.Draw && _task == AnnotationTask.Seg && e.ChangedButton == MouseButton.Right)
        {
            FinishPolygon();
        }
        else if (_editable && e.ChangedButton == MouseButton.Left)
        {
            Focus();
            if (_tool == AnnotationTool.Select && _showShapes)
                SelectAt(_pointer, e.ClickCount);
            else if (PhotoRect.Contains(_pointer))
            {
                Point pixel = Clamp(ToPixel(_pointer));
                if (_tool == AnnotationTool.Draw)
                    DrawAt(pixel, e.ClickCount);
                else if (_tool == AnnotationTool.Smart)
                    AcceptProposal?.Invoke(pixel, HitRadius / _scale);
                else if (_tool == AnnotationTool.Model)
                {
                    int index = FindModelCandidate(pixel);
                    if (index >= 0)
                        AcceptModelCandidate?.Invoke(index);
                }
            }
        }
        else
        {
            return;
        }
        e.Handled = true;
    }

    private int FindModelCandidate(Point pixel)
    {
        // 单击轮廓时优先取最近的边，避免较大的重叠候选抢走小目标的点击。
        double tolerance = 4 / _scale;
        double nearest = tolerance * tolerance;
        int index = -1;
        for (int i = 0; i < _modelCandidates.Length; i++)
        {
            double distance = AnnotationGeometry.BoundaryDistanceSquared(_modelCandidates[i].Vertices, pixel);
            if (distance < nearest)
            {
                nearest = distance;
                index = i;
            }
        }
        return index >= 0 ? index : Array.FindIndex(_modelCandidates, candidate =>
            AnnotationGeometry.Hits(candidate.Vertices, pixel, 0));
    }

    private void DrawAt(Point pixel, int clickCount)
    {
        if (_task == AnnotationTask.Det)
        {
            StartDrag(new(DragKind.Draw, _pointer, MouseButton.Left));
            return;
        }
        if (_task == AnnotationTask.Seg &&
            (clickCount == 2 || (_draft.Count >= 3 && (ToView(_draft[0]) - _pointer).Length < HitRadius)))
        {
            FinishPolygon();
            return;
        }
        if (_task == AnnotationTask.Obb && _draft.Count == 2)
        {
            var points = AnnotationGeometry.BoxFromEdge(_draft[0], _draft[1], pixel, PhotoSize);
            if (CommitGeometry(-1, points))
                _draft.Clear();
        }
        else if (_draft.Count == 0 || (ToView(_draft[^1]) - _pointer).Length > 1)
        {
            _draft.Add(pixel);
        }
        InvalidateVisual();
    }

    internal bool FinishPolygon()
    {
        if (_task != AnnotationTask.Seg || _draft.Count == 0)
            return false;
        if (CommitGeometry(-1, _draft.ToArray()))
            _draft.Clear();
        InvalidateVisual();
        return true;
    }

    internal bool RemoveDraftPoint()
    {
        if (_draft.Count == 0)
            return false;
        _draft.RemoveAt(_draft.Count - 1);
        InvalidateVisual();
        return true;
    }

    internal bool CancelDraft()
    {
        bool hadDraft = HasDraft;
        _draft.Clear();
        EndDrag();
        return hadDraft;
    }

    private void SelectAt(Point view, int clicks)
    {
        if (_selected >= 0 && !Protected(_selected) && !Hidden(_selected))
        {
            var points = _shapes[_selected].Vertices;
            if (_task == AnnotationTask.Obb && (RotationHandle(points) - view).Length <= HitRadius)
            {
                StartDrag(new(DragKind.Turn, view, MouseButton.Left, _selected));
                return;
            }
            for (int i = 0; i < points.Length; i++)
                if ((ToView(points[i]) - view).Length <= HitRadius)
                {
                    if (_task == AnnotationTask.Seg && (clicks == 2 || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)))
                    {
                        if (points.Length > 3)
                            CommitGeometry(_selected, [.. points[..i], .. points[(i + 1)..]]);
                        else
                            Note?.Invoke("分割多边形至少保留三个顶点。");
                        return;
                    }
                    StartDrag(new(DragKind.Vertex, view, MouseButton.Left, _selected, i,
                                  _task == AnnotationTask.Obb && AnnotationGeometry.IsRectangle(points)));
                    return;
                }
            if (_task == AnnotationTask.Seg && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) &&
                TryInsertVertex(points, view))
                return;
        }
        Point pixel = ToPixel(view);
        int hit = -1;
        if (PhotoRect.Contains(view))
            for (int i = _shapes.Length - 1; i >= 0; i--)
                if (!Hidden(i) && AnnotationGeometry.Hits(_shapes[i].Vertices, pixel, 5 / _scale)) { hit=i; break; }
        ShapeSelected?.Invoke(hit);
        if (hit >= 0 && !Protected(hit))
            StartDrag(new(DragKind.Move, view, MouseButton.Left, hit));
    }

    private bool TryInsertVertex(Point[] points, Point view)
    {
        double distance = HitRadius;
        int after = -1;
        Point chosen = default;
        for (int i = 0; i < points.Length; i++)
        {
            Point start = ToView(points[i]), end = ToView(points[(i + 1) % points.Length]);
            Vector edge = end - start;
            if (edge.LengthSquared == 0)
                continue;
            double position = Math.Clamp(((view - start) * edge) / edge.LengthSquared, 0, 1);
            Point onEdge = start + position * edge;
            double gap = (onEdge - view).Length;
            if (gap <= distance)
            {
                after = i;
                chosen = onEdge;
                distance = gap;
            }
        }
        if (after < 0)
            return false;
        CommitGeometry(_selected, [.. points[..(after + 1)], Clamp(ToPixel(chosen)), .. points[(after + 1)..]]);
        return true;
    }

    private void StartDrag(Drag drag)
    {
        _drag = drag;
        CaptureMouse();
        UpdateCursor();
    }

    private void EndDrag()
    {
        _drag = null;
        _dragPreview = null;
        if (IsMouseCaptured)
            ReleaseMouseCapture();
        UpdateCursor();
        InvalidateVisual();
    }

    private void UpdateCursor() => Cursor = _drag?.Kind switch
    {
        DragKind.Pan => Cursors.Hand,
        DragKind.Move => Cursors.SizeAll,
        _ => _tool switch
        {
            AnnotationTool.Pan => Cursors.Hand,
            AnnotationTool.Draw or AnnotationTool.Smart => Cursors.Cross,
            _ => Cursors.Arrow
        }
    };

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_drag != null)
            EndDrag();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        UpdatePointer(e.GetPosition(this));
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        if (_drag == null)
            UpdatePointer(e.GetPosition(this));
    }

    internal void UpdatePointer(Point next)
    {
        if (_drag is { Kind: DragKind.Pan })
        {
            _fit = false;
            _origin += next - _pointer;
        }
        else if (_drag is Drag drag)
        {
            _dragPreview = GeometryAt(drag, next);
        }
        _pointer = next;
        _hovering = _photo != null && PhotoRect.Contains(next);
        PointerChanged?.Invoke(_hovering && _drag == null ? Clamp(ToPixel(next)) : null);
        if (_drag != null || _draft.Count > 0 || _crosshair)
            InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hovering = false;
        PointerChanged?.Invoke(null);
        if (_crosshair)
            InvalidateVisual();
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (_drag is not Drag drag || e.ChangedButton != drag.Button)
            return;
        Point view = e.GetPosition(this);
        bool changed = drag.Kind != DragKind.Pan && (view - drag.Start).Length >= 2;
        Point[] points = changed ? GeometryAt(drag, view) : [];
        EndDrag();
        if (changed)
            CommitGeometry(drag.Shape, points);
        e.Handled = true;
    }

    private Point[] GeometryAt(Drag drag, Point view)
    {
        Point start = ToPixel(drag.Start), cursor = ToPixel(view);
        if (drag.Kind == DragKind.Draw)
            return AnnotationGeometry.Box(Clamp(start), Clamp(cursor));
        Point[] points = _shapes[drag.Shape].Vertices;
        if (drag.Kind == DragKind.Move)
            return AnnotationGeometry.Move(points, cursor - start, PhotoSize);
        if (drag.Kind == DragKind.Turn)
            return AnnotationGeometry.Rotate(points, start, cursor);

        Point vertex = Clamp(points[drag.Vertex] + (cursor - start));
        if (_task == AnnotationTask.Det)
            return AnnotationGeometry.Box(points[(drag.Vertex + 2) % 4], vertex);
        if (drag.Rectangle)
            return AnnotationGeometry.ResizeRectangle(points, drag.Vertex, vertex);
        var result = (Point[])points.Clone();
        result[drag.Vertex] = vertex;
        return result;
    }

    private bool CommitGeometry(int index, Point[] points)
    {
        if (Protected(index) || !AnnotationGeometry.IsEditableShape(_task, points, PhotoSize))
        {
            Note?.Invoke("轮廓无效。请让顶点位于图像内，并避免重合、自交或零面积。");
            return false;
        }
        if (index < 0 || !points.SequenceEqual(_shapes[index].Vertices))
            GeometryChanged?.Invoke(index, points);
        return true;
    }

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        context.DrawRectangle(BackgroundBrush, null, new Rect(RenderSize));
        if (_photo == null)
            return;
        Rect photo = PhotoRect;
        var density = VisualTreeHelper.GetDpi(this);
        var source = DisplayOverview is { } small && photo.Width * density.DpiScaleX <= small.PixelWidth &&
            photo.Height * density.DpiScaleY <= small.PixelHeight ? small : _photo;
        context.DrawImage(source, photo);
        context.PushClip(new RectangleGeometry(photo));
        if (_showShapes)
        {
            // 大量对象仅在视图或标注改变时栅格化，拖动对象与提示点保持矢量绘制。
            int moving = _drag?.Shape ?? -1;
            double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            var key = (photo, RenderSize, dpi, moving);
            if (_staticLayer == null || key != _lastView)
            {
                var group = new DrawingGroup();
                using (var draw = group.Open())
                {
                    for (int i = 0; i < _shapes.Length; i++)
                        if (i != _selected && i != moving && !Hidden(i)) DrawShape(draw, i);
                    if (_selected >= 0 && _selected != moving && !Hidden(_selected)) DrawShape(draw, _selected);
                }
                group.Freeze();
                var rect = new Rect(RenderSize);
                if (_shapes.Length >= 200 && rect.Width * rect.Height * dpi * dpi is > 0 and < 8400000)
                {
                    var visual = new DrawingVisual();
                    using (var dc = visual.RenderOpen()) dc.DrawDrawing(group);
                    var bitmap = new RenderTargetBitmap((int)Math.Ceiling(rect.Width*dpi), (int)Math.Ceiling(rect.Height*dpi),
                        96*dpi,96*dpi,PixelFormats.Pbgra32);
                    bitmap.Render(visual);
                    bitmap.Freeze();
                    _staticLayer = bitmap;
                }
                else _staticLayer = new DrawingImage(group);
                _lastView = key;
            }
            if (_staticLayer is DrawingImage drawing) context.DrawDrawing(drawing.Drawing);
            else context.DrawImage(_staticLayer, new Rect(0,0,_staticLayer.Width,_staticLayer.Height));
            if (moving >= 0 && !Hidden(moving)) DrawShape(context, moving);
        }
        DrawDraft(context);
        if (_proposal != null)
            DrawOutline(context, _proposal, ClassBrush(_classId), 2.5, true, dashed: true);
        if (_tool == AnnotationTool.Smart && _multiPrompt)
            DrawPromptMarkers(context);
        if (_tool == AnnotationTool.Model)
        {
            // 低分候选先绘制，高分候选覆盖在上方。
            for (int i = _modelCandidates.Length - 1; i >= 0; i--)
            {
                if (i == _selectedCandidate)
                    continue;
                var candidate = _modelCandidates[i];
                var brush = ClassBrush(candidate.ClassId);
                DrawOutline(context, candidate.Vertices, brush, 2.25, true, dashed: true);
                if (_showLabels)
                    DrawCaption(context, candidate.Vertices, brush, candidate.ScoreText, 1);
            }
            if (_selectedCandidate >= 0 && _selectedCandidate < _modelCandidates.Length)
            {
                var candidate = _modelCandidates[_selectedCandidate];
                var brush = ClassBrush(candidate.ClassId);
                DrawOutline(context, candidate.Vertices, Brushes.White, 5, true);
                DrawOutline(context, candidate.Vertices, brush, 3, true, dashed: true);
                if (_showLabels)
                    DrawCaption(context, candidate.Vertices, brush, candidate.ScoreText, 1.5);
            }
        }
        if (_crosshair && _hovering)
        {
            var pen = new Pen(Brushes.White, 1) { DashStyle = DashStyles.Dot };
            context.DrawLine(pen, new Point(photo.Left, _pointer.Y), new Point(photo.Right, _pointer.Y));
            context.DrawLine(pen, new Point(_pointer.X, photo.Top), new Point(_pointer.X, photo.Bottom));
        }
        context.Pop();
        if (_showShapes && _selected >= 0 && !Protected(_selected) && !Hidden(_selected) && _tool == AnnotationTool.Select)
            DrawHandles(context, _selected);
    }

    private static readonly Brush ForegroundMarker = BrushFrom(0x4A, 0xEF, 0xA1);
    private static readonly Brush BackgroundMarker = BrushFrom(0xFF, 0x8D, 0x94);

    private void DrawPromptMarkers(DrawingContext context)
    {
        var edge = new Pen(Brushes.White, 1.3);
        var glyph = new Pen(Brushes.Black, 1.45);
        foreach (var prompt in _promptMarkers)
        {
            Point marker = ToView(prompt.Pixel);
            context.DrawEllipse(prompt.Foreground ? ForegroundMarker : BackgroundMarker, edge, marker, 5.5, 5.5);
            context.DrawLine(glyph, marker - new Vector(2.6, 0), marker + new Vector(2.6, 0));
            if (prompt.Foreground)
                context.DrawLine(glyph, marker - new Vector(0, 2.6), marker + new Vector(0, 2.6));
        }
    }

    private void DrawShape(DrawingContext context, int index)
    {
        var shape = _shapes[index];
        Point[] points = DisplayedVertices(index);
        var bounds = Rect.Empty;
        foreach (var point in points) bounds.Union(ToView(point));
        bounds.Inflate(170, 26);
        if (!bounds.IntersectsWith(new Rect(RenderSize))) return;
        var brush = ClassBrush(shape.ClassId);
        bool selected = index == _selected;
        DrawOutline(context, points, brush, selected ? 2.4 : 1.5, true);
        if (!_showLabels)
            return;
        string name = _names.TryGetValue(shape.ClassId, out string? value) && value.Length > 0
            ? $"{shape.ClassId} · {value}" : shape.ClassId.ToString(CultureInfo.InvariantCulture);
        DrawCaption(context, points, brush, name, selected ? 1.2 : .65);
    }

    private void DrawCaption(DrawingContext context, Point[] points, Brush brush, string name, double stroke)
    {
        Rect photo = PhotoRect;
        if (photo.Width <= 12)
            return;
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var text = new FormattedText(name, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, CaptionFont, 12,
                                     Brushes.White, pixelsPerDip) { MaxTextWidth = Math.Min(165, photo.Width - 12), MaxLineCount = 1 };
        var size = new Size(text.Width + 10, text.Height + 4);
        Point at = ToView(new Point(points.Min(p => p.X), points.Min(p => p.Y)));
        at.X = Math.Clamp(at.X, photo.Left + 1, Math.Max(photo.Left + 1, photo.Right - size.Width - 1));
        at.Y = Math.Clamp(at.Y - size.Height - 1, photo.Top + 1, Math.Max(photo.Top + 1, photo.Bottom - size.Height - 1));
        context.DrawRoundedRectangle(CaptionBrush, new Pen(brush, stroke), new Rect(at, size), 3, 3);
        context.DrawText(text, at + new Vector(5, 2));
    }

    private Point[] DisplayedVertices(int index) =>
        _drag?.Shape == index && _dragPreview is { Length: > 0 } points ? points : _shapes[index].Vertices;

    private void DrawHandles(DrawingContext context, int index)
    {
        Point[] points = DisplayedVertices(index);
        var brush = ClassBrush(_shapes[index].ClassId);
        foreach (Point point in points)
            context.DrawEllipse(Brushes.White, new Pen(brush, 1.4), ToView(point), HandleRadius, HandleRadius);
        if (_task == AnnotationTask.Obb)
        {
            Point handle = RotationHandle(points);
            context.DrawLine(new Pen(brush, 1.4), ToView(AnnotationGeometry.Center(points[0], points[1])), handle);
            context.DrawEllipse(brush, new Pen(Brushes.White, 1.2), handle, HandleRadius + 1, HandleRadius + 1);
        }
    }

    private Point RotationHandle(Point[] points)
    {
        Point edge = ToView(AnnotationGeometry.Center(points[0], points[1]));
        Vector outward = edge - ToView(AnnotationGeometry.Center(points[2], points[3]));
        if (outward.LengthSquared > 0)
            outward.Normalize();
        return edge + outward * 19;
    }

    private void DrawDraft(DrawingContext context)
    {
        var brush = ClassBrush(_classId);
        if (_drag?.Kind == DragKind.Draw && _dragPreview is { Length: > 0 } box)
        {
            DrawOutline(context, box, brush, 2, true);
        }
        else if (_draft.Count > 0)
        {
            Point cursor = Clamp(ToPixel(_pointer));
            if (_task == AnnotationTask.Obb && _draft.Count == 2)
                DrawOutline(context, AnnotationGeometry.BoxFromEdge(_draft[0], _draft[1], cursor, PhotoSize), brush, 2, true);
            else
                DrawOutline(context, [.. _draft, cursor], brush, 2, false);
            foreach (Point vertex in _draft)
                context.DrawEllipse(brush, null, ToView(vertex), HandleRadius, HandleRadius);
        }
    }

    private void DrawOutline(DrawingContext context, Point[] points, SolidColorBrush color, double thickness, bool closed,
                             bool dashed = false)
    {
        if (points.Length < 2)
            return;
        var geometry = new StreamGeometry();
        using (var stream = geometry.Open())
        {
            stream.BeginFigure(ToView(points[0]), closed, closed);
            for (int i = 1; i < points.Length; i++)
                stream.LineTo(ToView(points[i]), true, false);
        }
        var pen = new Pen(color, thickness) { LineJoin = PenLineJoin.Round };
        if (dashed)
            pen.DashStyle = DashStyles.Dash;
        var body = closed ? new SolidColorBrush(Color.FromArgb(_fill, color.Color.R, color.Color.G, color.Color.B)) : null;
        context.DrawGeometry(body, pen, geometry);
    }

    private static SolidColorBrush BrushFrom(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    internal static SolidColorBrush ClassBrush(int id) => Palette[id % Palette.Length];
}
