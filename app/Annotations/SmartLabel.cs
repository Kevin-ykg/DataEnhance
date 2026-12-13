using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DataEnhance.Annotations;

internal sealed class SmartLabel
{
    private sealed record Request(PointPromptModel Model, BitmapSource Image, AnnotationTask Task, Point Target,
                                  bool SmallTarget, int Offset, SamPrompt[]? Prompts = null);

    private readonly DispatcherTimer _settle = new() { Interval = TimeSpan.FromMilliseconds(95) };
    private Request? _latest;
    private bool _ready, _running;
    private Point[]? _proposal;
    internal PointPromptModel? Model { get; private set; }
    internal string Timing { get; private set; } = "";
    internal Point[]? CurrentProposal => _proposal;
    internal event Action<Point[]?>? ProposalChanged;
    internal event Action<string>? Failed;
    internal event Action<string>? StatusChanged;

    internal SmartLabel() => _settle.Tick += (_, _) =>
    {
        _settle.Stop();
        _ready = true;
        _ = RunLatest();
    };

    internal void SetModel(PointPromptModel? next)
    {
        Reset();
        var previous = Model;
        Model = next;
        if (previous != null)
            _ = Task.Run(previous.Dispose);
    }

    private static bool SamePixel(Point a, Point b) => (int)a.X == (int)b.X && (int)a.Y == (int)b.Y;

    internal void Aim(BitmapSource image, AnnotationTask task, Point point, bool smallTarget, int offset)
    {
        if (Model == null)
            return;
        if (_latest is Request old && ReferenceEquals(old.Image, image) && old.SmallTarget == smallTarget &&
            old.Offset == offset && (smallTarget ? SamePixel(old.Target, point) : (old.Target - point).LengthSquared < 4))
            return;
        Reset();
        _latest = new(Model, image, task, point, smallTarget, offset);
        _settle.Start();
    }

    internal void Refine(BitmapSource image, AnnotationTask task, SamPrompt[] prompts, bool smallTarget, int offset)
    {
        Reset();
        if (Model == null || prompts.Length == 0)
            return;
        _latest = new(Model, image, task, prompts[0].Pixel, smallTarget, offset, prompts);
        _ready = true;
        _ = RunLatest();
    }

    internal bool Reset()
    {
        bool hadTarget = _latest != null;
        _settle.Stop();
        _latest = null;
        _ready = false;
        if (_proposal != null)
        {
            _proposal = null;
            ProposalChanged?.Invoke(null);
        }
        return hadTarget;
    }

    internal Point[]? At(Point point, double tolerance)
    {
        if (_latest is not Request request || _proposal == null)
            return null;
        // 内缩后原悬停点可能落在轮廓之外。仍允许采纳原像素位置对应的候选。
        bool hit = request.Offset != 0 ? SamePixel(request.Target, point) :
            (request.Target - point).Length <= tolerance && AnnotationGeometry.Hits(_proposal, point, 0);
        return hit ? _proposal : null;
    }

    private async Task RunLatest()
    {
        if (_running || !_ready || _latest is not Request request)
            return;
        _running = true;
        _ready = false;
        try
        {
            StatusChanged?.Invoke("正在生成候选轮廓…");
            (Point[]? Shape, bool Removed) result = default;
            if (request.SmallTarget)
            {
                var region = request.Prompts == null ? PointPromptModel.DetailRegion(request.Image, request.Target) :
                    PointPromptModel.PromptRegion(request.Image, request.Prompts);
                if (region.Width <= 256 && region.Height <= 256)
                {
                    byte[] rgb = await Task.Run(() => ReadRgb(request.Image, region));
                    if (!ReferenceEquals(_latest, request))
                        return;
                    result = await Trace(request, region, null, rgb);
                }
            }
            if (!ReferenceEquals(_latest, request))
                return;
            Timing = "局部像素轮廓";
            // 稳定的高对比度小目标可直接用源像素提取。其余目标交给局部或整图的点提示模型。
            if (result.Shape == null && !result.Removed)
            {
                var mask = await Task.Run(() => request.Prompts == null
                    ? request.Model.Predict(request.Image, request.Target, request.SmallTarget)
                    : request.Model.PredictPrompts(request.Image, request.Prompts, request.SmallTarget));
                if (!ReferenceEquals(_latest, request))
                    return;
                if (mask != null)
                {
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    result = await Trace(request, mask.Region, mask, null);
                    Timing = $"编码 {request.Model.EncodeMs:F1} ms（0 表示特征命中） · 解码 {request.Model.DecodeMs:F1} ms · 轮廓 {timer.Elapsed.TotalMilliseconds:F1} ms";
                }
            }
            // 每次只跑一个请求。鼠标移动、切图或换模型后，旧结果不进入画布。
            if (ReferenceEquals(_latest, request))
            {
                _proposal = result.Shape;
                if (_proposal != null)
                    ProposalChanged?.Invoke(_proposal);
                else
                    StatusChanged?.Invoke(result.Removed ? "内缩后没有剩余轮廓，请减小内缩像素数。" :
                        request.Prompts == null ? "当前位置没有可用的标注轮廓。" :
                        "当前提示没有形成可用的单一轮廓。可撤回、补点或调整局部范围。");
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_latest, request))
                Failed?.Invoke(ex.Message);
        }
        finally
        {
            _running = false;
            if (_ready)
                _ = RunLatest();
        }
    }

    private static byte[] ReadRgb(BitmapSource image, Int32Rect region)
    {
        var pixels = new byte[region.Width * region.Height * 3];
        var source = new CroppedBitmap(image, region);
        new FormatConvertedBitmap(source, PixelFormats.Rgb24, null, 0).CopyPixels(pixels, region.Width * 3, 0);
        return pixels;
    }

    private static async Task<(Point[]? Shape, bool Removed)> Trace(Request request, Int32Rect region, PromptMask? mask, byte[]? rgb)
    {
        string path = Path.Combine(Path.GetTempPath(), $"DataEnhance_mask_{Guid.NewGuid():N}.bin");
        try
        {
            var args = new Dictionary<string, string>
            {
                ["op"] = "maskShape", ["task"] = request.Task.ToString(),
                ["width"] = Format(region.Width), ["height"] = Format(region.Height),
                ["smallTarget"] = request.SmallTarget ? "1" : "0"
            };
            if (request.Prompts is { Length: > 1 } prompts)
                args["promptPoints"] = string.Join(' ', prompts.Select(prompt =>
                    $"{Format(prompt.Pixel.X - region.X)} {Format(prompt.Pixel.Y - region.Y)} {(prompt.Foreground ? 1 : 0)}"));
            if (request.Offset != 0)
            {
                args["contourOffset"] = Format(request.Offset);
                args["regionX"] = Format(region.X);
                args["regionY"] = Format(region.Y);
                args["imageWidth"] = Format(request.Image.PixelWidth);
                args["imageHeight"] = Format(request.Image.PixelHeight);
            }
            if (rgb != null || request.Offset != 0)
            {
                args["sourceSeedX"] = Format(Math.Clamp((int)request.Target.X - region.X, 0, region.Width - 1));
                args["sourceSeedY"] = Format(Math.Clamp((int)request.Target.Y - region.Y, 0, region.Height - 1));
            }
            if (rgb != null)
            {
                await File.WriteAllBytesAsync(path, rgb);
                args["detailRgb"] = path;
            }
            else if (mask != null)
            {
                // 掩码存为 float32 小端值，worker 将点所在的掩码区域换成轮廓。
                await Task.Run(() =>
                {
                    using var stream = File.Create(path);
                    stream.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(mask.Logits.AsSpan()));
                });
                args["mask"] = path;
                args["maskWidth"] = Format(mask.Width);
                args["maskHeight"] = Format(mask.Height);
                args["scaledWidth"] = Format(mask.ScaledWidth);
                args["scaledHeight"] = Format(mask.ScaledHeight);
                args["seedX"] = Format(mask.Seed.X);
                args["seedY"] = Format(mask.Seed.Y);
            }
            string? row = null, error = null;
            bool removed = false;
            int exit = await WorkerClient.RunAsync("VisionWorker.exe", args, line =>
            {
                if (line.StartsWith("SHAPE ")) row = line[6..];
                if (line.StartsWith("ERROR ")) error = line[6..];
                if (line == "OFFSET_EMPTY") removed = true;
            });
            if (exit != 0)
                throw new IOException(error ?? $"掩码处理进程退出，代码为 {exit}。");
            if (row == null)
                return (null, removed);
            double[] coords = row.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(value => double.Parse(value, CultureInfo.InvariantCulture)).ToArray();
            var points = new Point[coords.Length / 2];
            for (int i = 0; i < points.Length; i++)
                points[i] = new(coords[2 * i] + region.X, coords[2 * i + 1] + region.Y);
            if (!AnnotationGeometry.IsEditableShape(request.Task, points,
                new Size(request.Image.PixelWidth, request.Image.PixelHeight)))
                return (null, false);
            // YOLO Seg 只保留外轮廓，孔洞或简化后的边界不能覆盖相反提示。
            if (request.Task == AnnotationTask.Seg && request.Offset == 0 &&
                request.Prompts is { Length: > 1 } polygonPrompts &&
                polygonPrompts.Any(prompt => AnnotationGeometry.Hits(points, prompt.Pixel, 0) != prompt.Foreground))
                return (null, false);
            return (points, false);
        }
        finally
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string Format(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}
