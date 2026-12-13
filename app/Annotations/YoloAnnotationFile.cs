using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;

namespace DataEnhance.Annotations;

internal sealed class DegenerateAnnotationException(string message) : FormatException(message);

internal sealed record YoloAnnotationFile(AnnotationFileSnapshot Snapshot, AnnotationShape[] Shapes)
{
    internal static YoloAnnotationFile Read(string path, Size image, AnnotationOptions options, CancellationToken cancellation = default)
    {
        var snapshot = AnnotationFileSnapshot.Read(path);
        using var reader = new StringReader(snapshot.Text ?? "");
        var shapes = new List<AnnotationShape>();
        int lineNumber = 0;
        while (reader.ReadLine() is string line)
        {
            cancellation.ThrowIfCancellationRequested();
            lineNumber++;
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 0)
                continue;
            try
            {
                shapes.Add(Parse(fields, image, options));
            }
            catch (FormatException ex)
            {
                throw new InvalidDataException($"{Path.GetFileName(path)} 第 {lineNumber} 行 · {ex.Message}", ex);
            }
        }
        return new(snapshot, shapes.ToArray());
    }

    internal static AnnotationShape Parse(string[] fields, Size image, AnnotationOptions options)
    {
        // 与现有原生解析器一致，接受值为非负整数的类别 ID（也包括 0.0）。
        if (!double.TryParse(fields[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double id) ||
            !(id >= 0 && id <= int.MaxValue && id == Math.Truncate(id)))
            throw new FormatException("类别 ID 必须是非负整数。");

        int count = fields.Length - 1;
        bool angles = options.Task == AnnotationTask.Obb && count == 5;
        bool validCount = options.Task switch
        {
            AnnotationTask.Det => count == 4,
            AnnotationTask.Obb => angles || count == 8,
            _ => count >= 6 && count % 2 == 0
        };
        if (!validCount)
            throw new FormatException($"字段数与 {options.Task} 不匹配，请检查打开数据时的任务类型。");

        var numbers = new double[count];
        for (int i = 0; i < count; i++)
            if (!double.TryParse(fields[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out numbers[i]) ||
                !double.IsFinite(numbers[i]) || Math.Abs(numbers[i]) > 100_000)
                throw new FormatException("坐标或角度无效。");

        Point At(int i) => new(numbers[i] * image.Width, numbers[i + 1] * image.Height);
        Point[] points;
        if (options.Task == AnnotationTask.Det || angles)
        {
            Point center = At(0);
            Vector size = (Vector)At(2);
            if (size.X <= 0 || size.Y <= 0)
                throw new DegenerateAnnotationException("框的宽高必须大于零。");
            points = angles
                ? AnnotationGeometry.RotatedBox(center, size.X, size.Y,
                                                numbers[4] * (options.Degrees ? Math.PI / 180 : 1))
                : AnnotationGeometry.Box(center - size / 2, center + size / 2);
        }
        else
        {
            points = new Point[count / 2];
            for (int i = 0; i < points.Length; i++)
                points[i] = At(i * 2);
            if (options.Task == AnnotationTask.Obb)
                points = AnnotationGeometry.OrderCorners(points);
            else if (points.Length > 3 && points[0] == points[^1])
                points = points[..^1];
        }

        if (!AnnotationGeometry.HasArea(points) ||
            (options.Task == AnnotationTask.Obb && !AnnotationGeometry.IsConvexQuad(points)))
            throw new DegenerateAnnotationException("轮廓退化或旋转框的顶点无效。");
        if (options.Task == AnnotationTask.Seg && !AnnotationGeometry.IsSimplePolygon(points))
            throw new FormatException("分割轮廓自交或含重合边。");
        return new((int)id, points, angles, string.Join(" ", fields, 1, count));
    }

    internal static string Serialize(AnnotationShape[] shapes, Size image, AnnotationOptions options)
    {
        var text = new StringBuilder();
        foreach (var shape in shapes)
        {
            text.Append(shape.ClassId.ToString(CultureInfo.InvariantCulture)).Append(' ');
            // 只改类别时保留原坐标文本，兼容带有高精度或越界坐标的旧标签。
            text.Append(shape.OriginalCoordinates ?? string.Join(" ", Coordinates(shape, image, options)
                .Select(number => number.ToString("R", CultureInfo.InvariantCulture))));
            text.Append('\n');
        }
        return text.ToString();
    }

    private static IEnumerable<double> Coordinates(AnnotationShape shape, Size image, AnnotationOptions options)
    {
        Point[] p = shape.Vertices;
        if (options.Task == AnnotationTask.Det || shape.AngleFormat)
        {
            Point center = AnnotationGeometry.Center(p[0], p[2]);
            Vector width = p[1] - p[0], height = p[3] - p[0];
            yield return Math.Clamp(center.X / image.Width, 0, 1);
            yield return Math.Clamp(center.Y / image.Height, 0, 1);
            // 旋转框边长可大于图像在对应轴上的尺寸，按真实边长归一化。
            yield return width.Length / image.Width;
            yield return height.Length / image.Height;
            if (shape.AngleFormat)
                yield return Math.Atan2(width.Y, width.X) * (options.Degrees ? 180 / Math.PI : 1);
            yield break;
        }

        foreach (Point point in p)
        {
            yield return Math.Clamp(point.X / image.Width, 0, 1);
            yield return Math.Clamp(point.Y / image.Height, 0, 1);
        }
    }
}
