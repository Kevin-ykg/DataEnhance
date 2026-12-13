using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;

namespace DataEnhance.Annotations;

internal sealed record DatasetAuditRecord(string Kind, string ImageName, string? Image, string? File, int? Line,
                                          string Detail, string? LineText = null, bool IsProblem = true);
internal sealed record DatasetAuditReport(int Images, int Missing, int Empty, int NonEmpty, int Clean,
    string ImageSource, string LabelRoot, AnnotationTask Task, string? ClassPath, bool ClassesChecked,
    IReadOnlyDictionary<string, int> PixelFormats, IReadOnlyList<DatasetAuditRecord> Records, string Statistics);

internal static class DatasetAudit
{
    /// <summary>扫描磁盘图像头和标签。记录可以按图或按行返回，空标签及正常标签用于说明扫描覆盖范围。</summary>
    internal static DatasetAuditReport Inspect(AnnotationOptions options, IProgress<DatasetProgress>? progress,
                                               CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var inputs = AnnotationDataset.ReadInputs(options);
        var records = new List<DatasetAuditRecord>();
        var formats = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var labelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var conflicts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var image in inputs.Images)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!labelPaths.Add(image.Label))
                conflicts.Add(image.Label);
        }
        string? categoryPath = null;
        IReadOnlyDictionary<int, string>? classes = null;
        try
        {
            var result = AnnotationDataset.ReadClasses(options, inputs, labelPaths);
            categoryPath = result.TextClassPath ?? result.Snapshot.Path;
            if (result.TextClassPath != null || result.Snapshot.Text != null)
                classes = result.Classes;
            else
                records.Add(new("类别表缺失", "数据集", null, categoryPath, null, "未找到类别表，无法核对类别 ID 是否有对应名称。"));
        }
        catch (Exception ex) when (IsReadError(ex))
        {
            categoryPath = ex is AnnotationClassFileException classError ? classError.FilePath :
                options.Classes.Length > 0 ? options.Classes : null;
            records.Add(new("类别表异常", "数据集", null, categoryPath, null, ex.Message));
        }

        var classesSeen = new SortedDictionary<int, int>();
        var sizes = new Dictionary<string,int>();
        var density = new SortedDictionary<int,int>();
        long objects = 0;
        double minWidth = double.MaxValue, minHeight = double.MaxValue, maxWidth = 0, maxHeight = 0;
        int missing = 0, empty = 0, nonEmpty = 0, clean = 0, scanned = 0;
        var refresh = Stopwatch.StartNew();
        progress?.Report(new("正在扫描磁盘图像和标签", 0, inputs.Images.Length));
        foreach (var image in inputs.Images)
        {
            cancellation.ThrowIfCancellationRequested();
            InspectPair(image);
            scanned++;
            if (scanned == inputs.Images.Length || refresh.ElapsedMilliseconds >= 100)
            {
                progress?.Report(new("正在扫描磁盘图像和标签", scanned, inputs.Images.Length));
                refresh.Restart();
            }
        }
        if (Directory.Exists(options.Source) && Directory.Exists(inputs.Labels))
        {
            foreach (string file in Directory.EnumerateFiles(inputs.Labels, "*.txt", new EnumerationOptions
                { RecurseSubdirectories = options.Recursive, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }))
            {
                cancellation.ThrowIfCancellationRequested();
                if (!labelPaths.Contains(file) && !string.Equals(file, categoryPath, StringComparison.OrdinalIgnoreCase)
                    && !Path.GetFileName(file).Equals("classes.txt", StringComparison.OrdinalIgnoreCase))
                    records.Add(new("疑似孤立标签", Path.GetRelativePath(inputs.Labels, file), null, file, null, "当前扫描范围没有对应图像。"));
            }
        }
        string statistics = $"非空 {nonEmpty/(double)inputs.Images.Length:P1} · 负样本 {empty/(double)inputs.Images.Length:P1} · {objects} 个有效对象 · {classesSeen.Count} 类" +
            (objects == 0 ? "" : $" · 外接框宽 {minWidth:F1}～{maxWidth:F1} px，高 {minHeight:F1}～{maxHeight:F1} px") +
            "\n类别分布  " + string.Join("   ", classesSeen.Select(x => $"{x.Key} {classes?.GetValueOrDefault(x.Key)} × {x.Value}")) +
            "\n图像尺寸  " + string.Join("   ", sizes.OrderByDescending(x=>x.Value).Select(x => $"{x.Key} × {x.Value}")) +
            "\n每图对象数  " + string.Join("   ", density.Select(x => $"{x.Key} 个 × {x.Value} 张"));
        return new(inputs.Images.Length, missing, empty, nonEmpty, clean, Path.GetFullPath(options.Source),
            inputs.Labels, options.Task, categoryPath, classes != null, formats, records, statistics);

        void InspectPair(AnnotationImage image)
        {
            int firstRecord = records.Count;
            void Add(string kind, string path, string message, int? line = null, string? text = null, bool problem = true) =>
                records.Add(new(kind, image.Name, image.Path, path, line, message, text, problem));

            if (conflicts.Contains(image.Label))
                Add("同名冲突", image.Label, "多张图像映射至同一个标签。");
            Size? size = null;
            try
            {
                DatasetFiles.RequirePlainPath(image.Path);
                using var stream = File.OpenRead(image.Path);
                var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
                size = new(frame.PixelWidth, frame.PixelHeight);
                string dimensionsKey = $"{frame.PixelWidth}×{frame.PixelHeight}";
                sizes[dimensionsKey] = sizes.GetValueOrDefault(dimensionsKey) + 1;
                var format = frame.Format;
                string name = $"{format} · {format.BitsPerPixel} 位/像素";
                formats[name] = formats.GetValueOrDefault(name) + 1;
                if (format.BitsPerPixel > 32 || format == System.Windows.Media.PixelFormats.Gray16 ||
                    format == System.Windows.Media.PixelFormats.Gray32Float || format == System.Windows.Media.PixelFormats.Bgr101010)
                    Add("高位深图像", image.Path, $"{name}。常规裁切和增强以 8 位 BGR 处理。");
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                Add("图像头异常", image.Path, ex.Message);
            }

            string? labels;
            try { labels = AnnotationFileSnapshot.Read(image.Label).Text; }
            catch (Exception ex) when (IsReadError(ex))
            {
                Add("标签不可读", image.Label, ex.Message);
                return;
            }
            if (labels == null)
            {
                missing++;
                Add("标签缺失", image.Label, "缺少对应的 TXT。");
                return;
            }
            if (string.IsNullOrWhiteSpace(labels))
            {
                empty++;
                density[0] = density.GetValueOrDefault(0)+1;
                Add("空标签", image.Label, "已有空白 TXT，按 YOLO 约定表示负样本。", problem: false);
                return;
            }
            nonEmpty++;
            using var reader = new StringReader(labels);
            int lineNumber = 0, valid = 0;
            var seen = new HashSet<string>();
            bool checkEmptyName = Path.GetFileNameWithoutExtension(image.Path).EndsWith("_empty", StringComparison.OrdinalIgnoreCase);
            while (reader.ReadLine() is string line)
            {
                cancellation.ThrowIfCancellationRequested();
                lineNumber++;
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                string display = line.Length <= 2048 ? line : line[..2048] + "…";
                if (checkEmptyName)
                {
                    Add("_empty 内容冲突", image.Label, "文件名带 _empty，标签中仍有内容。", lineNumber, display);
                    checkEmptyName = false;
                }
                // 原图尺寸决定归一化坐标到像素的换算，图像头不可读时跳过依赖该尺寸的几何检查。
                if (size is not Size dimensions)
                    continue;
                try
                {
                    var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    var shape = YoloAnnotationFile.Parse(fields, dimensions, options);
                    if (classes != null && (!classes.TryGetValue(shape.ClassId, out string? name) || string.IsNullOrWhiteSpace(name)))
                        Add("未知类别", image.Label, $"类别 ID {shape.ClassId} 没有对应名称。", lineNumber, display);
                    if (!seen.Add(string.Join(" ", fields)))
                        Add("重复标注", image.Label, "同一标签中存在完全相同的记录。", lineNumber, display);
                    valid++;
                    objects++;
                    classesSeen[shape.ClassId] = classesSeen.GetValueOrDefault(shape.ClassId) + 1;
                    var bounds = Rect.Empty;
                    foreach (var vertex in shape.Vertices) bounds.Union(vertex);
                    minWidth = Math.Min(minWidth, bounds.Width); maxWidth = Math.Max(maxWidth, bounds.Width);
                    minHeight = Math.Min(minHeight, bounds.Height); maxHeight = Math.Max(maxHeight, bounds.Height);
                    const double tolerance = 1e-7;
                    if (shape.Vertices.Any(p => p.X / dimensions.Width < -tolerance || p.X / dimensions.Width > 1 + tolerance ||
                                                p.Y / dimensions.Height < -tolerance || p.Y / dimensions.Height > 1 + tolerance))
                        Add("轮廓越界", image.Label, $"目标顶点超出 {dimensions.Width} × {dimensions.Height} 的原图范围。",
                            lineNumber, display);
                }
                catch (DegenerateAnnotationException ex)
                {
                    Add("轮廓退化", image.Label, ex.Message, lineNumber, display);
                }
                catch (FormatException ex)
                {
                    Add(ex.Message.Contains("自交") ? "轮廓自交或重合" : "标签格式异常", image.Label, ex.Message, lineNumber, display);
                }
            }
            // 每张正常的非空标签图也保留一条记录，用户可以定位文件，并确认扫描覆盖了正样本。
            if (valid > 0) density[valid] = density.GetValueOrDefault(valid)+1;
            if (records.Count == firstRecord)
            {
                clean++;
                Add("正常标签", image.Label, classes != null ? "图像头、标签格式、类别和轮廓检查通过。" :
                    "图像头、标签格式和轮廓检查通过，类别 ID 未核对。", problem: false);
            }
        }
    }

    private static bool IsReadError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or NotSupportedException or FormatException or ArgumentException or InvalidOperationException
        or System.Runtime.InteropServices.COMException;
}
