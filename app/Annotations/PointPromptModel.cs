using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace DataEnhance.Annotations;

internal readonly record struct SamPrompt(Point Pixel, bool Foreground);
internal sealed record PromptMask(float[] Logits, int Width, int Height, int ScaledWidth, int ScaledHeight,
                                 Point Seed, Int32Rect Region);

/// <summary>本地 SAM 点提示推理。同一图像或局部窗口内反复提示时复用编码结果。</summary>
internal sealed class PointPromptModel : IDisposable
{
    internal const int InputSize = 1024;
    // 限制单次解码和 worker 命令行的体积。固定点数模型还受自身输入尺寸约束。
    private const int MaxPromptCount = 128;
    private const int DetailSize = 256;
    private const int ReuseInset = 48;
    private static readonly float[] Mean = [.485f, .456f, .406f];
    private static readonly float[] Std = [.229f, .224f, .225f];
    private readonly InferenceSession _encoder, _decoder;
    private float[]? _inputBuffer;
    private byte[]? _rgbBuffer;
    internal double EncodeMs { get; private set; }
    internal double DecodeMs { get; private set; }
    private readonly object _sessionLock = new();
    private readonly string[] _featureNames;
    private readonly bool _sam2;
    private readonly bool _integerLabels;
    private readonly NamedOnnxValue? _emptyBoxes;
    private WeakReference<BitmapSource>? _cachedPhoto;
    private NamedOnnxValue[] _features = [];
    private Int32Rect _region;
    private bool _smallTarget;
    private int _width, _height;
    private bool _disposed;

    internal string Folder { get; }
    internal int PromptCapacity { get; }
    internal string Name => Path.GetFileName(Path.TrimEndingDirectorySeparator(Folder));
    internal static string ModelsRoot => Path.Combine(AppContext.BaseDirectory, "Models");
    internal static readonly string[] BundledNames = ["SAM2.1-Tiny", "SAM2.1-Small", "SlimSAM"];

    internal PointPromptModel(string folder) : this(folder, null, default) { }

    internal PointPromptModel(string folder, IProgress<string>? progress, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        Folder = folder;
        using var options = new SessionOptions { IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4) };
        progress?.Report("加载点提示图像编码器");
        _encoder = new InferenceSession(ModelFile(folder, "vision_encoder"), options);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            progress?.Report("加载点提示掩码解码器");
            _decoder = new InferenceSession(ModelFile(folder, "prompt_encoder_mask_decoder"), options);
            try
            {
                cancellation.ThrowIfCancellationRequested();
                progress?.Report("验证点提示模型接口");
                Validate(_encoder.InputMetadata, "pixel_values", typeof(float), 4);
                _sam2 = _encoder.OutputMetadata.ContainsKey("image_embeddings.0");
                _featureNames = _sam2
                    ? ["image_embeddings.0", "image_embeddings.1", "image_embeddings.2"]
                    : ["image_embeddings", "image_positional_embeddings"];
                foreach (string name in _featureNames)
                {
                    Validate(_encoder.OutputMetadata, name, typeof(float), 4);
                    Validate(_decoder.InputMetadata, name, typeof(float), 4);
                }
                Validate(_decoder.InputMetadata, "input_points", typeof(float), 4);
                _integerLabels = _decoder.InputMetadata.TryGetValue("input_labels", out var labels) &&
                                 labels.ElementType == typeof(long);
                Validate(_decoder.InputMetadata, "input_labels", _integerLabels ? typeof(long) : typeof(int), 3);
                int pointCount = _decoder.InputMetadata["input_points"].Dimensions[2];
                int labelCount = _decoder.InputMetadata["input_labels"].Dimensions[2];
                if (pointCount > 1 || labelCount > 1 || pointCount == 0 || labelCount == 0)
                    throw new InvalidDataException("点提示模型须接受单点输入。多点修正需要可变点数输入。");
                PromptCapacity = pointCount == 1 || labelCount == 1 ? 1 : MaxPromptCount;
                if (_decoder.InputMetadata.ContainsKey("input_boxes"))
                {
                    Validate(_decoder.InputMetadata, "input_boxes", typeof(float), 3);
                    // 箱提示支路接受空维度。零坐标的实框仍会改变点提示的预测。
                    _emptyBoxes = NamedOnnxValue.CreateFromTensor("input_boxes", new DenseTensor<float>([1, 0, 4]));
                }
                Validate(_decoder.OutputMetadata, "iou_scores", typeof(float), 3);
                Validate(_decoder.OutputMetadata, "pred_masks", typeof(float), 5);
                cancellation.ThrowIfCancellationRequested();
            }
            catch
            {
                _decoder.Dispose();
                throw;
            }
        }
        catch
        {
            _encoder.Dispose();
            throw;
        }
    }

    private static string ModelFile(string folder, string name)
    {
        string quantized = Path.Combine(folder, name + "_quantized.onnx");
        string full = Path.Combine(folder, name + ".onnx");
        return File.Exists(full) ? full : File.Exists(quantized) ? quantized :
            throw new FileNotFoundException($"模型目录缺少 {name}.onnx 或 {name}_quantized.onnx。");
    }

    internal static bool ModelAvailable(string folder) => Directory.Exists(folder) &&
        (File.Exists(Path.Combine(folder, "vision_encoder_quantized.onnx")) ||
         File.Exists(Path.Combine(folder, "vision_encoder.onnx"))) &&
        (File.Exists(Path.Combine(folder, "prompt_encoder_mask_decoder_quantized.onnx")) ||
         File.Exists(Path.Combine(folder, "prompt_encoder_mask_decoder.onnx")));

    private static void Validate(IReadOnlyDictionary<string, NodeMetadata> metadata, string name, Type elementType, int rank)
    {
        if (!metadata.TryGetValue(name, out var node) || !node.IsTensor || node.ElementType != elementType ||
            node.Dimensions.Length != rank)
            throw new InvalidDataException($"模型接口不匹配：{name}。请选择 SlimSAM 或 SAM 2.1 的兼容 ONNX 编码器和解码器。");
    }

    internal PromptMask? Predict(BitmapSource photo, Point target, bool smallTarget) =>
        PredictCore(photo, [new(target, true)], smallTarget, usePinnedRegion: false);

    internal PromptMask? PredictPrompts(BitmapSource photo, SamPrompt[] prompts, bool smallTarget) =>
        PredictCore(photo, prompts, smallTarget, usePinnedRegion: true);

    private PromptMask? PredictCore(BitmapSource photo, SamPrompt[] prompts, bool smallTarget, bool usePinnedRegion)
    {
        if (prompts.Length == 0 || !prompts[0].Foreground || prompts.Length > PromptCapacity)
            throw new ArgumentException("点提示须以前景点开始，并符合模型支持的点数。", nameof(prompts));
        lock (_sessionLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EncodeMs = DecodeMs = 0;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            Point anchor = prompts[0].Pixel;
            var region = smallTarget
                ? usePinnedRegion ? PromptRegion(photo, prompts) : DetailRegion(photo, anchor)
                : new Int32Rect(0, 0, photo.PixelWidth, photo.PixelHeight);
            if (_cachedPhoto == null || !_cachedPhoto.TryGetTarget(out var cached) || !ReferenceEquals(cached, photo) ||
                _smallTarget != smallTarget ||
                (smallTarget && (usePinnedRegion ? _region != region : !InCachedDetailRegion(photo, anchor))))
            {
                Encode(photo, region, smallTarget);
                EncodeMs = timer.Elapsed.TotalMilliseconds;
            }
            timer.Restart();

            var mapped = new Point[prompts.Length];
            var coordinates = new float[prompts.Length * 2];
            for (int i = 0; i < prompts.Length; i++)
            {
                Point pixel = prompts[i].Pixel;
                mapped[i] = new(Math.Clamp((pixel.X - _region.X) * _width / _region.Width, 0, _width - .001),
                                Math.Clamp((pixel.Y - _region.Y) * _height / _region.Height, 0, _height - .001));
                coordinates[i * 2] = (float)mapped[i].X;
                coordinates[i * 2 + 1] = (float)mapped[i].Y;
            }
            var points = new DenseTensor<float>(coordinates, [1, 1, prompts.Length, 2]);
            var labels = _integerLabels
                ? NamedOnnxValue.CreateFromTensor("input_labels",
                    new DenseTensor<long>(prompts.Select(p => p.Foreground ? 1L : 0L).ToArray(), [1, 1, prompts.Length]))
                : NamedOnnxValue.CreateFromTensor("input_labels",
                    new DenseTensor<int>(prompts.Select(p => p.Foreground ? 1 : 0).ToArray(), [1, 1, prompts.Length]));
            var inputs = new List<NamedOnnxValue>([
                NamedOnnxValue.CreateFromTensor("input_points", points),
                labels,
                .. _features
            ]);
            if (_emptyBoxes != null)
                inputs.Add(_emptyBoxes);
            using var outputs = _decoder.Run(inputs);
            DecodeMs = timer.Elapsed.TotalMilliseconds;
            var masks = outputs.Single(o => o.Name == "pred_masks").AsTensor<float>();
            float[] scores = outputs.Single(o => o.Name == "iou_scores").AsTensor<float>().ToArray();
            int width = masks.Dimensions[4], height = masks.Dimensions[3];
            if (masks.Dimensions[0] != 1 || masks.Dimensions[1] != 1 ||
                scores.Length != masks.Dimensions[2] || width != 256 || height != 256)
                throw new InvalidDataException("模型返回了不支持的掩码尺寸。");
            ReadOnlySpan<float> allMasks = masks is DenseTensor<float> dense ? dense.Buffer.Span : masks.ToArray();
            int area = width * height;
            // 与 OpenCV 的线性上采样对齐，在点击所在像素检查前景。
            Point[] pixels = mapped.Select(p => new Point((Math.Floor(p.X) + .5) * width / InputSize - .5,
                                                         (Math.Floor(p.Y) + .5) * height / InputSize - .5)).ToArray();
            var candidates = new List<(int Index, float Score, int Foreground)>();
            for (int i = 0; i < scores.Length; i++)
            {
                var logits = allMasks.Slice(i * area, area);
                if (!float.IsFinite(scores[i]))
                    continue;
                bool matches = true;
                for (int j = 0; j < prompts.Length && matches; j++)
                {
                    double sample = Sample(logits, pixels[j].X, pixels[j].Y, width, height);
                    matches = double.IsFinite(sample) && (sample > 0) == prompts[j].Foreground;
                }
                if (!matches)
                    continue;
                int foreground = SeedComponentArea(logits, width, height, pixels[0].X, pixels[0].Y);
                candidates.Add((i, scores[i], foreground));
            }
            if (candidates.Count == 0)
                return null;
            float best = candidates.Max(candidate => candidate.Score);
            // 分数接近时优先点所在的较小实例，避免把相邻主体一直当作唯一候选。
            float gap = smallTarget ? .18f : .045f;
            var choice = candidates.Where(candidate => candidate.Score >= best - gap)
                .OrderBy(candidate => candidate.Foreground).ThenByDescending(candidate => candidate.Score).First();
            return new(allMasks.Slice(choice.Index * area, area).ToArray(), width, height, _width, _height, mapped[0], _region);
        }
    }

    private int SeedComponentArea(ReadOnlySpan<float> logits, int width, int height, double x, double y)
    {
        int validWidth = Math.Clamp((int)Math.Round((double)_width * width / InputSize), 1, width);
        int validHeight = Math.Clamp((int)Math.Round((double)_height * height / InputSize), 1, height);
        int seed = Math.Clamp((int)Math.Round(x), 0, validWidth - 1) +
                   width * Math.Clamp((int)Math.Round(y), 0, validHeight - 1);
        if (logits[seed] <= 0)
            return int.MaxValue;
        var visited = new bool[logits.Length];
        var queue = new int[logits.Length];
        visited[seed] = true;
        queue[0] = seed;
        int count = 1;
        for (int head = 0; head < count; head++)
        {
            int cell = queue[head], col = cell % width, row = cell / width;
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = col + dx, ny = row + dy;
                    if (nx < 0 || nx >= validWidth || ny < 0 || ny >= validHeight)
                        continue;
                    int next = ny * width + nx;
                    if (visited[next] || !(logits[next] > 0))
                        continue;
                    visited[next] = true;
                    queue[count++] = next;
                }
        }
        return count;
    }

    private static double Sample(ReadOnlySpan<float> mask, double x, double y, int width, int height)
    {
        x = Math.Clamp(x, 0, width - 1);
        y = Math.Clamp(y, 0, height - 1);
        int x0 = (int)x, y0 = (int)y;
        int x1 = Math.Min(x0 + 1, width - 1), y1 = Math.Min(y0 + 1, height - 1);
        double horizontal = x - x0, vertical = y - y0;
        double top = mask[y0 * width + x0] * (1 - horizontal) + mask[y0 * width + x1] * horizontal;
        double bottom = mask[y1 * width + x0] * (1 - horizontal) + mask[y1 * width + x1] * horizontal;
        return top * (1 - vertical) + bottom * vertical;
    }

    internal static Int32Rect DetailRegion(BitmapSource photo, Point target)
    {
        int width = Math.Min(DetailSize, photo.PixelWidth), height = Math.Min(DetailSize, photo.PixelHeight);
        return new(Math.Clamp((int)target.X - width / 2, 0, photo.PixelWidth - width),
            Math.Clamp((int)target.Y - height / 2, 0, photo.PixelHeight - height), width, height);
    }

    internal static Int32Rect PromptRegion(BitmapSource photo, SamPrompt[] prompts)
    {
        var region = DetailRegion(photo, prompts[0].Pixel);
        int x0 = region.X, y0 = region.Y, x1 = x0 + region.Width, y1 = y0 + region.Height;
        // 新点越出首个局部窗口时才扩展。原窗口内连续点击复用同一次图像编码。
        foreach (var prompt in prompts)
        {
            int x = Math.Clamp((int)prompt.Pixel.X, 0, photo.PixelWidth - 1);
            int y = Math.Clamp((int)prompt.Pixel.Y, 0, photo.PixelHeight - 1);
            if (x < region.X)
                x0 = Math.Min(x0, Math.Max(0, x - ReuseInset));
            if (y < region.Y)
                y0 = Math.Min(y0, Math.Max(0, y - ReuseInset));
            if (x >= region.X + region.Width)
                x1 = Math.Max(x1, (int)Math.Min(photo.PixelWidth, x + (long)ReuseInset + 1));
            if (y >= region.Y + region.Height)
                y1 = Math.Max(y1, (int)Math.Min(photo.PixelHeight, y + (long)ReuseInset + 1));
        }
        return new(x0, y0, x1 - x0, y1 - y0);
    }

    private bool InCachedDetailRegion(BitmapSource photo, Point point) =>
        point.X >= (_region.X == 0 ? 0 : _region.X + ReuseInset) &&
        point.Y >= (_region.Y == 0 ? 0 : _region.Y + ReuseInset) &&
        point.X < (_region.X + _region.Width == photo.PixelWidth ? photo.PixelWidth : _region.X + _region.Width - ReuseInset) &&
        point.Y < (_region.Y + _region.Height == photo.PixelHeight ? photo.PixelHeight : _region.Y + _region.Height - ReuseInset);

    private void Encode(BitmapSource photo, Int32Rect region, bool smallTarget)
    {
        BitmapSource source = smallTarget ? new CroppedBitmap(photo, region) : photo;
        double ratio = (double)InputSize / Math.Max(region.Width, region.Height);
        int width = _sam2 ? InputSize : Math.Max(1, (int)(region.Width * ratio + .5));
        int height = _sam2 ? InputSize : Math.Max(1, (int)(region.Height * ratio + .5));
        BitmapSource resized = new TransformedBitmap(source,
            new ScaleTransform((double)width / region.Width, (double)height / region.Height));
        resized = new FormatConvertedBitmap(resized, PixelFormats.Rgb24, null, 0);
        width = Math.Min(resized.PixelWidth, InputSize);
        height = Math.Min(resized.PixelHeight, InputSize);
        var pixels = _rgbBuffer ??= new byte[InputSize * InputSize * 3];
        resized.CopyPixels(new Int32Rect(0, 0, width, height), pixels, width * 3, 0);
        // SAM 2.1 缩放到正方形。SlimSAM 保持比例并对归一化后的右侧和底部补零。
        const int plane = InputSize * InputSize;
        var input = _inputBuffer ??= new float[3 * plane];
        if (width != InputSize || height != InputSize) Array.Clear(input);
        for (int channel = 0; channel < 3; channel++)
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    input[channel * plane + y * InputSize + x] =
                        (pixels[(y * width + x) * 3 + channel] / 255f - Mean[channel]) / Std[channel];
        using var outputs = _encoder.Run([
            NamedOnnxValue.CreateFromTensor("pixel_values", new DenseTensor<float>(input, [1, 3, InputSize, InputSize]))
        ]);
        NamedOnnxValue Copy(string name)
        {
            var tensor = outputs.Single(o => o.Name == name).AsTensor<float>();
            return NamedOnnxValue.CreateFromTensor(name, new DenseTensor<float>(tensor.ToArray(), tensor.Dimensions));
        }
        _features = _featureNames.Select(Copy).ToArray();
        _width = width;
        _height = height;
        _region = region;
        _smallTarget = smallTarget;
        _cachedPhoto = new(photo);
    }

    public void Dispose()
    {
        lock (_sessionLock)
        {
            _rgbBuffer = null;
            _inputBuffer = null;
            if (_disposed)
                return;
            _disposed = true;
            _encoder.Dispose();
            _decoder.Dispose();
        }
    }
}
