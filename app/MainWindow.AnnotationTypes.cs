using System.Globalization;
using System.IO;

namespace DataEnhance;

public sealed partial class MainWindow
{
    private sealed class AnnotationTypeMismatchException(string message) : ArgumentException(message);

    private static string AnnotationTypeName(string task) => task switch
    {
        "Det" => "Det（目标检测）",
        "Seg" => "Seg（实例分割）",
        "Obb" => "Obb（旋转框）",
        _ => task
    };

    private static string AnnotationMismatch(string selected, string actual, string location) =>
        $"标注数据类型与本页选择的任务类型不一致！\n当前选择：{AnnotationTypeName(selected)}\n" +
        $"检测到：{(actual == "Seg/Obb" ? "Seg 或 Obb（四点标注）" : AnnotationTypeName(actual))}\n" +
        $"位置：{location}\n请切换任务类型或检查标注数据后重试。";

    // Seg 与 Obb 都能写成四组坐标。字段数相同时保留用户选择的任务类型，并返回歧义提示。
    private static bool CheckAnnotationType(string label, string selected, Func<bool>? stopping = null)
    {
        bool quadrilateral = false;
        try
        {
            using var stream = File.OpenRead(label);
            if (stream.Length > 64L * 1024 * 1024)
                return false;
            using var reader = new StreamReader(stream);
            int lineNumber = 0;
            while (reader.ReadLine() is string line)
            {
                if (stopping?.Invoke() == true)
                    return false;
                ++lineNumber;
                var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length == 0)
                    continue;
                string? actual = fields.Length switch
                {
                    5 => "Det",
                    6 => "Obb",
                    9 => "Seg/Obb",
                    >= 7 when fields.Length % 2 == 1 => "Seg",
                    _ => null
                };
                if (actual == null || actual == selected)
                    continue;
                // 只为需要报错或提示的候选行解析数字。坏行和缺失文件仍由 worker 报告。
                if (!fields.All(f => double.TryParse(f, NumberStyles.Float, CultureInfo.InvariantCulture, out double n)
                                     && double.IsFinite(n)))
                    continue;
                if (actual == "Seg/Obb")
                {
                    if (selected is "Seg" or "Obb")
                    {
                        quadrilateral = true;
                        continue;
                    }
                }
                throw new AnnotationTypeMismatchException(AnnotationMismatch(selected, actual, $"{label}，第 {lineNumber} 行"));
            }
        }
        catch (IOException) { /* existing per-file parser reports unreadable labels */ }
        catch (UnauthorizedAccessException) { }
        return quadrilateral;
    }

    private static string ResolveImageLabel(Dictionary<string, string> a, string image,
                                            IReadOnlyDictionary<string, int> stemCounts)
    {
        return DatasetFiles.ResolveLabel(a["images"], a["labels"], image, a.GetValueOrDefault("recursive") == "1" ? stemCounts : null);
    }

    private bool CheckDatasetAnnotationTypes(Dictionary<string, string> a, List<string> files,
                                             IReadOnlyDictionary<string, int>? stemCounts = null)
    {
        stemCounts ??= CountImageStems(files);
        bool ambiguous = false;
        Func<bool> stopping = () => _stopping;
        foreach (string image in files)
        {
            if (_stopping)
                break;
            string label = ResolveImageLabel(a, image, stemCounts);
            ambiguous |= CheckAnnotationType(label, a["task"], stopping);
        }
        return ambiguous;
    }

    private static Dictionary<string, int> CountImageStems(IEnumerable<string> files) =>
        files.GroupBy(x => Path.GetFileNameWithoutExtension(x), StringComparer.OrdinalIgnoreCase)
             .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

    private const string FourPointNotice = "四点标注可同时属于 Seg 或 Obb，仅凭 TXT 格式无法区分，请确认本页任务类型。";
}
