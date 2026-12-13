using System.IO;
using System.Text.Json;

namespace DataEnhance;

/// <summary>集中处理数据集路径、图像文件和类别 JSON，供批处理、预览与标注共用。</summary>
internal static class DatasetFiles
{
    private static readonly HashSet<string> ImageExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff" };

    internal static bool IsImage(string path) => ImageExtensions.Contains(Path.GetExtension(path));

    internal static string RequireDirectory(string s)
    {
        if (string.IsNullOrWhiteSpace(s) || !Directory.Exists(s))
            throw new DirectoryNotFoundException("目录不存在：" + s);
        return Path.GetFullPath(s);
    }
    internal static string RequireFile(string s)
    {
        if (string.IsNullOrWhiteSpace(s) || !File.Exists(s))
            throw new FileNotFoundException("文件不存在：" + s);
        return Path.GetFullPath(s);
    }
    internal static string NormalizeOutputPath(string s)
    {
        if (string.IsNullOrWhiteSpace(s))
            throw new ArgumentException("请填写输出路径");
        return Path.GetFullPath(s);
    }
    private static bool SamePath(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(a),
                                                                  Path.TrimEndingDirectorySeparator(b),
                                                                  StringComparison.OrdinalIgnoreCase);
    // 按完整路径组件比较，兼顾盘符根目录，避免把同一前缀的兄弟目录误判成子目录。
    private static bool ContainsPath(string parent, string child)
    {
        if (SamePath(parent, child))
            return true;
        return child.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
                                StringComparison.OrdinalIgnoreCase);
    }
    internal static bool Overlaps(string a, string b) => ContainsPath(a, b) || ContainsPath(b, a);
    // 即使目标尚未创建，也要检查现有父目录是否通过联接或符号链接指向其他位置。
    // 相对路径优先。递归数据仅在图像名全局唯一时兼容扁平标签目录。
    internal static string ResolveLabel(string images, string labels, string image, IReadOnlyDictionary<string, int>? stemCounts)
    {
        string relative = Path.GetDirectoryName(Path.GetRelativePath(images, image)) ?? "";
        string stem = Path.GetFileNameWithoutExtension(image);
        string label = Path.Combine(labels, relative, stem + ".txt");
        if (stemCounts != null && relative.Length > 0 && !File.Exists(label))
        {
            string flat = Path.Combine(labels, stem + ".txt");
            if (File.Exists(flat) && stemCounts.GetValueOrDefault(stem) == 1)
                label = flat;
        }
        return label;
    }

    internal static void RequirePlainPath(string path, HashSet<string>? checkedDirectories = null)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        List<string>? verified = null;
        for (string? current = full; current != null;
             current = Path.GetDirectoryName(current))
        {
            if (current != full && checkedDirectories?.Contains(current) == true)
                break;
            try
            {
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("不支持通过符号链接或目录联接处理数据：" + current);
                if (checkedDirectories != null && (attributes & FileAttributes.Directory) != 0)
                    (verified ??= []).Add(current);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        if (verified != null)
            checkedDirectories!.UnionWith(verified);
    }
    internal static void ValidateOutputDirectories(string images, string labels, string outImages, string outLabels)
    {
        foreach (string path in new[] { images, labels, outImages, outLabels })
            RequirePlainPath(path);
        foreach (string output in new[] { outImages, outLabels })
            foreach (string input in new[] { images, labels })
                if (Overlaps(output, input))
                    throw new ArgumentException("输入和输出目录不能相同或互相包含：" + output);
        if (Overlaps(outImages, outLabels))
            throw new ArgumentException("图像和标签输出目录必须分离，不能互相包含。");
    }
    internal static List<string> ListImages(string dir, bool recursive = false) =>
        Directory
            .EnumerateFiles(dir, "*",
                            new EnumerationOptions { RecurseSubdirectories = recursive,
                                                     AttributesToSkip = FileAttributes.ReparsePoint,
                                                     IgnoreInaccessible = false })
            .Where(x => IsImage(x))
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();

    internal static bool IsWorkerTemporaryImage(string path)
    {
        string stem = Path.GetFileNameWithoutExtension(path);
        int marker = stem.LastIndexOf(".partial-", StringComparison.OrdinalIgnoreCase);
        return marker >= 0 && Guid.TryParse(stem[(marker + 9)..], out _);
    }

    internal static Dictionary<int, string> ReadClassInfo(string path)
    {
        try
        {
            return ParseClassInfo(File.ReadAllText(path));
        }
        catch (Exception e)
        {
            throw new ArgumentException("类别信息 JSON 无效：" + e.Message, e);
        }
    }

    internal static Dictionary<int, string> ParseClassInfo(string text)
    {
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        var ids = root.GetProperty("class_ids");
        var names = root.GetProperty("class_names");
        if (ids.ValueKind != JsonValueKind.Array ||
            names.ValueKind != JsonValueKind.Array || ids.GetArrayLength() == 0 ||
            ids.GetArrayLength() != names.GetArrayLength())
            throw new ArgumentException("class_ids 与 class_names 必须是非空且等长的数组。");
        var result = new Dictionary<int, string>();
        for (int i = 0; i < ids.GetArrayLength(); i++)
        {
            if (!ids[i].TryGetInt32(out int v) || v < 0 || result.ContainsKey(v))
                throw new ArgumentException("class_ids 必须为非负、不重复的整数。");
            if (names[i].ValueKind != JsonValueKind.String)
                throw new ArgumentException("class_names 必须为字符串数组。");
            result.Add(v, names[i].GetString()!);
        }
        return result;
    }
}
