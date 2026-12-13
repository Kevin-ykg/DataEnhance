using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DataEnhance.Annotations;

internal sealed record AnnotationOptions(string Source, string Labels, string Classes, AnnotationTask Task,
                                         bool Recursive, bool Degrees, bool AngleOutput)
{
    internal static AnnotationOptions Default { get; } = new("", "", "", AnnotationTask.Det, true, false, false);
}
internal sealed record AnnotationInputs(string Root, string Labels, AnnotationImage[] Images);
internal sealed class AnnotationClassFileException(string path, string message, Exception? inner = null)
    : IOException(message, inner)
{
    internal string FilePath { get; } = path;
}

internal enum AnnotationImageState { Unlabeled, Unchecked, Labeled, Negative, Error }

internal sealed class AnnotationImage(string path, string label, string name, int index) : INotifyPropertyChanged
{
    internal string Path { get; } = path;
    internal string Label { get; } = label;
    internal int Index { get; } = index;
    internal int Revision { get; private set; }
    internal AnnotationImageState State { get; private set; } =
        File.Exists(label) ? AnnotationImageState.Unchecked : AnnotationImageState.Unlabeled;
    internal BatchReviewHeader? BatchReview { get; private set; }
    public string Name { get; } = name;
    public string Status => State switch
    {
        AnnotationImageState.Unlabeled => "未标注",
        AnnotationImageState.Unchecked => "有标签",
        AnnotationImageState.Labeled => "已标注",
        AnnotationImageState.Negative => "负样本",
        _ => "异常"
    };
    public event PropertyChangedEventHandler? PropertyChanged;
    public string ReviewStatus => BatchReview?.State switch
    {
        BatchReviewState.Pending => $"待审 {BatchReview.Count}",
        BatchReviewState.Reviewed => "已复核",
        BatchReviewState.Empty => "无候选",
        BatchReviewState.Failed => "预标注失败",
        _ => ""
    };
    public string ReviewToolTip => BatchReview is { } review
        ? review.Error ?? $"{review.ModelName} · 置信度 {review.Confidence:G}"
        : "";

    internal void SetBatchReview(BatchReviewHeader? review)
    {
        if (Equals(BatchReview, review))
            return;
        BatchReview = review;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ReviewStatus)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ReviewToolTip)));
    }

    internal bool SetState(AnnotationImageState value)
    {
        Revision++;
        if (State == value)
            return false;
        State = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
        return true;
    }
}

internal sealed class AnnotationDataset
{
    private AnnotationFileSnapshot _classSnapshot;
    private string? _textClassPath;

    private AnnotationDataset(AnnotationOptions options, string labels, AnnotationImage[] images,
                              AnnotationFileSnapshot classSnapshot, Dictionary<int, string> classes,
                              string? textClassPath)
    {
        Options = options;
        Labels = labels;
        Images = images;
        _classSnapshot = classSnapshot;
        ClassNames = classes;
        _textClassPath = textClassPath;
    }

    internal AnnotationOptions Options { get; }
    internal string Labels { get; }
    internal AnnotationImage[] Images { get; }
    internal IReadOnlyDictionary<int, string> ClassNames { get; private set; }
    internal string ClassPath => _textClassPath ?? _classSnapshot.Path;

    internal static AnnotationDataset Open(AnnotationOptions options)
    {
        var input = ReadInputs(options);
        var labelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var image in input.Images)
            if (!labelPaths.Add(image.Label))
                throw new InvalidDataException($"多张同名图像会使用同一个标签文件：{image.Label}");
        var (classSnapshot, classes, textClassPath) = ReadClasses(options, input, labelPaths);
        return new(options, input.Labels, input.Images, classSnapshot, classes, textClassPath);
    }

    internal static AnnotationInputs ReadInputs(AnnotationOptions options)
    {
        string source = Path.GetFullPath(options.Source);
        DatasetFiles.RequirePlainPath(source);
        bool isDirectory = Directory.Exists(source);
        string root = isDirectory ? source : Path.GetDirectoryName(source)!;
        if (!isDirectory && (!File.Exists(source) || !DatasetFiles.IsImage(source)))
            throw new IOException("请选择有效的图像目录或 JPG、PNG、BMP、TIFF 图像。");
        var files = isDirectory
            ? DatasetFiles.ListImages(root, options.Recursive).Where(file => !DatasetFiles.IsWorkerTemporaryImage(file)).ToArray()
            : new[] { source };
        if (files.Length == 0)
            throw new IOException("目录中没有可标注的图像。");

        string labels = options.Labels.Length == 0 ? DefaultLabels(root) : Path.GetFullPath(options.Labels);
        DatasetFiles.RequirePlainPath(labels);
        if (File.Exists(labels))
            throw new IOException("标签目录指向了文件。");
        // 图像和标签按相对目录配对，保留 train/val 等层级，避免同名文件在不同子目录间串用。
        var stems = options.Recursive && isDirectory
            ? files.CountBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(StringComparer.OrdinalIgnoreCase) : null;
        var images = files.Select((path, index) =>
        {
            string relative = Path.GetRelativePath(root, path);
            string label = DatasetFiles.ResolveLabel(root, labels, path, stems);
            return new AnnotationImage(path, label, relative, index);
        }).ToArray();
        return new(root, labels, images);
    }

    internal static (AnnotationFileSnapshot Snapshot, Dictionary<int, string> Classes, string? TextClassPath)
        ReadClasses(AnnotationOptions options, AnnotationInputs input, HashSet<string> labelPaths)
    {
        string root = input.Root, labels = input.Labels;
        string? datasetRoot = DatasetRoot(root);
        var directories = new[] { labels, Path.GetDirectoryName(labels), root, Path.GetDirectoryName(root),
                                  datasetRoot }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase);
        string classDirectory = options.Labels.Length == 0 ? datasetRoot ?? labels : labels;
        var (classSnapshot, classes, textClassPath) = LoadClasses(options.Classes, classDirectory, directories, labelPaths);
        if (textClassPath != null && labelPaths.Contains(textClassPath))
            throw new AnnotationClassFileException(textClassPath, $"图像标签与类别列表同名：{textClassPath}。请选择不同的标签目录或类别文件。");
        return (classSnapshot, classes, textClassPath);
    }

    private static DirectoryInfo? ImagesAncestor(string root)
    {
        for (DirectoryInfo? directory = new(root); directory != null; directory = directory.Parent)
            if (directory.Name.Equals("images", StringComparison.OrdinalIgnoreCase))
                return directory;
        return null;
    }

    private static string? DatasetRoot(string root) => ImagesAncestor(root)?.Parent?.FullName;

    private static string DefaultLabels(string root)
    {
        var images = ImagesAncestor(root);
        return images?.Parent is DirectoryInfo dataset
            ? Path.GetFullPath(Path.Combine(dataset.FullName, "labels", Path.GetRelativePath(images.FullName, root)))
            : Path.Combine(root, "labels");
    }

    private static (AnnotationFileSnapshot Snapshot, Dictionary<int, string> Classes, string? TextClassPath)
        LoadClasses(string explicitPath, string classDirectory, IEnumerable<string> directories, HashSet<string> labelPaths)
    {
        if (explicitPath.Length > 0)
        {
            var source = ReadClassFile(Path.GetFullPath(explicitPath));
            if (source.Text == null)
                throw new AnnotationClassFileException(source.Path, $"类别文件不存在：{source.Path}");
            return Path.GetExtension(source.Path).ToLowerInvariant() switch
            {
                ".json" => (source, ReadJsonClasses(source), null),
                ".txt" => (ReadClassFile(Path.Combine(classDirectory, "class_info.json")),
                           ReadTextClasses(source.Text), source.Path),
                _ => throw new AnnotationClassFileException(source.Path, "类别文件须为 JSON 或 TXT。")
            };
        }

        string? jsonPath = directories.Select(dir => Path.Combine(dir, "class_info.json")).FirstOrDefault(File.Exists);
        if (jsonPath != null)
        {
            var source = ReadClassFile(jsonPath);
            return (source, ReadJsonClasses(source), null);
        }

        var target = ReadClassFile(Path.Combine(classDirectory, "class_info.json"));
        string? textPath = directories.Select(dir => Path.Combine(dir, "classes.txt"))
            .FirstOrDefault(path => !labelPaths.Contains(path) && File.Exists(path));
        return textPath == null ? (target, [], null) :
               (target, ReadTextClasses(ReadClassFile(textPath).Text ?? ""), textPath);
    }

    private static AnnotationFileSnapshot ReadClassFile(string path)
    {
        try { return AnnotationFileSnapshot.Read(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            throw new AnnotationClassFileException(path, $"无法读取类别文件：{path}\n{ex.Message}", ex);
        }
    }

    private static Dictionary<int, string> ReadJsonClasses(AnnotationFileSnapshot snapshot)
    {
        try { return DatasetFiles.ParseClassInfo(snapshot.Text ?? ""); }
        catch (Exception ex) { throw new AnnotationClassFileException(snapshot.Path, $"类别文件无效：{snapshot.Path}\n{ex.Message}", ex); }
    }

    internal static Dictionary<int, string> ReadTextClasses(string text)
    {
        using var reader = new StringReader(text);
        var classes = new Dictionary<int, string>();
        for (int id = 0; reader.ReadLine() is string line; id++)
            if (!string.IsNullOrWhiteSpace(line))
                classes.Add(id, line.Trim());
        return classes;
    }

    internal void SaveClassName(int id, string name)
    {
        SaveClasses(new SortedDictionary<int, string>(new Dictionary<int, string>(ClassNames)) { [id] = name });
    }

    internal void SaveMissingClassNames(IEnumerable<KeyValuePair<int, string>> missing)
    {
        var classes = new SortedDictionary<int, string>(new Dictionary<int, string>(ClassNames));
        bool changed = false;
        foreach (var (id, name) in missing)
        {
            if (!classes.TryGetValue(id, out string? existing) || string.IsNullOrWhiteSpace(existing))
            {
                classes[id] = name;
                changed = true;
            }
        }
        if (changed)
            SaveClasses(classes);
    }

    private void SaveClasses(SortedDictionary<int, string> classes)
    {
        if (_textClassPath != null && _classSnapshot.Text != null)
            throw new IOException($"请重新打开数据并选择现有类别 JSON：{_classSnapshot.Path}");
        var json = JsonNode.Parse(_classSnapshot.Text ?? "{}")!.AsObject();
        json["class_ids"] = JsonSerializer.SerializeToNode(classes.Keys);
        json["class_names"] = JsonSerializer.SerializeToNode(classes.Values);
        var settings = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        _classSnapshot = _classSnapshot.Save(json.ToJsonString(settings) + "\n");
        _textClassPath = null;
        ClassNames = classes;
    }
}
