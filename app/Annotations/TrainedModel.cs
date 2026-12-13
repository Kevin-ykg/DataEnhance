using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace DataEnhance.Annotations;

internal sealed record ModelCandidate(int ClassId, string? Name, double Score, Point[] Vertices)
{
    internal string ScoreText => Score.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
}
internal sealed record ModelPrediction(int Width, int Height, ModelCandidate[] Candidates);

/// <summary>持有单个 YOLO 推理子进程。编辑器串行发送请求，返回点使用原图像素坐标。</summary>
internal sealed class TrainedModel : IDisposable
{
    private sealed record Prediction(int Id, string? Name, double Score, double[][] Points);
    private sealed record Reply(bool Ok, string? Error, string? Runtime, int Width, int Height, Prediction[]? Objects, string? Stage);
    private static readonly JsonSerializerOptions Protocol = new(JsonSerializerDefaults.Web);
    private const string Prefix = "DATAENHANCE ";
    private readonly Process _process;
    private readonly Queue<string> _log = new();
    private bool _disposed;

    internal string Path { get; }
    internal AnnotationTask Task { get; }
    internal string Runtime { get; private set; } = "";
    internal string CacheKey { get; private set; } = "";
    internal bool IsRunning => !_disposed && !_process.HasExited;
    private static string RuntimeFolder => System.IO.Path.Combine(AppContext.BaseDirectory, "Inference");
    private static string LegacyPythonSetting => System.IO.Path.Combine(RuntimeFolder, "python-path.txt");

    private TrainedModel(string path, AnnotationTask task, Process process)
    {
        Path = path;
        Task = task;
        _process = process;
        _process.ErrorDataReceived += (_, e) => { if (e.Data != null) Log(e.Data); };
    }

    internal static string? ConfiguredPython()
    {
        string? value = Environment.GetEnvironmentVariable("DATAENHANCE_YOLO_PYTHON");
        if (string.IsNullOrWhiteSpace(value))
            value = UserStorage.ReadPython(LegacyPythonSetting);
        if (!string.IsNullOrWhiteSpace(value) && File.Exists(value))
            return value;
        string? conda = Environment.GetEnvironmentVariable("CONDA_PREFIX");
        string? candidate = conda == null ? null : System.IO.Path.Combine(conda, "python.exe");
        return candidate != null && File.Exists(candidate) ? candidate : null;
    }

    internal static void StorePython(string executable) => UserStorage.StorePython(executable);

    internal static Task<TrainedModel> Open(string python, string path, AnnotationTask task) =>
        OpenCancelable(python, path, task, null, default);

    internal static async Task<TrainedModel> OpenCancelable(string python, string path, AnnotationTask task,
                                                          IProgress<string>? progress, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        progress?.Report("启动 Python 推理进程");
        string script = System.IO.Path.Combine(RuntimeFolder, "yolo_worker.py");
        if (!File.Exists(script))
            throw new FileNotFoundException("发布目录缺少 Inference/yolo_worker.py。");
        var modelStamp = BatchImageStamp.Read(path);
        var start = new ProcessStartInfo(python)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8, UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = RuntimeFolder
        };
        string pythonRoot = System.IO.Path.GetDirectoryName(python)!;
        start.Environment["PATH"] = System.IO.Path.Combine(pythonRoot, "Library", "bin") +
            System.IO.Path.PathSeparator + pythonRoot + System.IO.Path.PathSeparator + start.Environment["PATH"];
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        start.Environment["YOLO_CONFIG_DIR"] = UserStorage.EnsureYoloConfig();
        foreach (string arg in new[] { "-u", script, path, task == AnnotationTask.Seg ? "segment" :
                                       task == AnnotationTask.Obb ? "obb" : "detect" })
            start.ArgumentList.Add(arg);

        var model = new TrainedModel(path, task, new Process { StartInfo = start });
        try
        {
            if (!model._process.Start())
                throw new IOException("无法启动所选 Python。");
            model._process.BeginErrorReadLine();
            Reply response = await model.ReadReply(cancellation, progress);
            model.Runtime = response.Runtime ?? throw new IOException("推理进程缺少运行时信息。");
            if (BatchImageStamp.Read(path) != modelStamp)
                throw new IOException("加载期间模型文件已修改。请重新加载。");
            model.CacheKey = $"{model.Path}\n{modelStamp}\n{model.Runtime}";
            return model;
        }
        catch
        {
            model.Dispose();
            throw;
        }
    }

    internal async Task<ModelCandidate[]> Predict(string image, Size size, double confidence)
        => (await PredictFrame(image, confidence, size)).Candidates;

    internal async Task<ModelPrediction> PredictFrame(string image, double confidence, Size? expectedSize = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            await _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { image, confidence }, Protocol));
            await _process.StandardInput.FlushAsync();
            Reply reply = await ReadReply();
            // 若图像在加载到画布后被替换，尺寸不匹配的检测框不能加入当前标签。
            if (reply.Width <= 0 || reply.Height <= 0 ||
                (expectedSize is Size size && (reply.Width != size.Width || reply.Height != size.Height)))
                throw new InvalidDataException("推理图像与画布尺寸不同。请重新打开图像并检查文件。");
            var candidates = await System.Threading.Tasks.Task.Run(() =>
                BuildCandidates(reply.Objects ?? [], new Size(reply.Width, reply.Height)));
            return new(reply.Width, reply.Height, candidates);
        }
        catch (IOException ex) when (_process.HasExited)
        {
            throw WorkerError(ex.Message);
        }
    }

    private ModelCandidate[] BuildCandidates(Prediction[] rows, Size image)
    {
        var result = new List<ModelCandidate>();
        foreach (var row in rows)
        {
            if (row.Id < 0 || !double.IsFinite(row.Score) || row.Points.Length < 3 ||
                row.Points.Any(p => p.Length != 2 || !p.All(double.IsFinite)))
                continue;
            Point[] points = row.Points.Select(p => new Point(p[0], p[1])).ToArray();
            if (Task == AnnotationTask.Obb && points.Length == 4)
                points = FitCorners(points, image);
            if (AnnotationGeometry.IsEditableShape(Task, points, image))
                result.Add(new(row.Id, row.Name, row.Score, points));
        }
        return result.OrderByDescending(candidate => candidate.Score).ToArray();
    }

    private static Point[] FitCorners(Point[] points, Size image)
    {
        points = AnnotationGeometry.OrderCorners(points);
        double width = points.Max(p => p.X) - points.Min(p => p.X), height = points.Max(p => p.Y) - points.Min(p => p.Y);
        double scale = Math.Min(1, Math.Min(image.Width / width, image.Height / height));
        if (scale < 1)
        {
            var center = new Point(points.Average(p => p.X), points.Average(p => p.Y));
            points = points.Select(p => center + (p - center) * scale).ToArray();
        }
        return AnnotationGeometry.Move(points, new Vector(), image);
    }

    private async Task<Reply> ReadReply(CancellationToken cancellation = default, IProgress<string>? progress = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            while (await _process.StandardOutput.ReadLineAsync(timeout.Token) is string line)
            {
                if (!line.StartsWith(Prefix, StringComparison.Ordinal))
                {
                    Log(line);
                    continue;
                }
                var reply = JsonSerializer.Deserialize<Reply>(line[Prefix.Length..], Protocol);
                if (reply?.Stage is string stage)
                {
                    progress?.Report(stage);
                    continue;
                }
                if (reply?.Ok == true)
                    return reply;
                string message = reply?.Error ?? "推理程序返回了无效的结果。";
                if (System.IO.Path.GetExtension(Path).Equals(".engine", StringComparison.OrdinalIgnoreCase))
                    message += "\n请确认 engine 与所选环境的 TensorRT、CUDA 和目标 GPU 匹配。";
                throw WorkerError(message);
            }
            throw WorkerError("推理进程已退出。");
        }
        catch (OperationCanceledException)
        {
            Stop();
            cancellation.ThrowIfCancellationRequested();
            throw WorkerError("推理进程响应超时。");
        }
    }

    private void Log(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        lock (_log)
        {
            _log.Enqueue(line.Length > 450 ? line[..450] : line);
            while (_log.Count > 5)
                _log.Dequeue();
        }
    }

    private IOException WorkerError(string message)
    {
        lock (_log)
            return new IOException(_log.Count == 0 ? message : message + "\n" + string.Join("\n", _log));
    }

    private void Stop()
    {
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop();
        _process.Dispose();
    }
}
