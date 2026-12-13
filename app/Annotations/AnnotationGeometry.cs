using System.Windows;

namespace DataEnhance.Annotations;

internal enum AnnotationTask { Det, Seg, Obb }

// 顶点使用原图像素边界坐标，原点在左上角。画布缩放和平移只改变显示。
internal sealed record AnnotationShape(int ClassId, Point[] Vertices, bool AngleFormat = false,
                                       string? OriginalCoordinates = null);

internal static class AnnotationGeometry
{
    private const double Epsilon = 1e-6;

    internal static Point[] Box(Point a, Point b)
    {
        var bounds = new Rect(a, b);
        return [bounds.TopLeft, bounds.TopRight, bounds.BottomRight, bounds.BottomLeft];
    }

    internal static Point[] RotatedBox(Point center, double width, double height, double radians)
    {
        var halfWidth = new Vector(Math.Cos(radians), Math.Sin(radians)) * (width / 2);
        var halfHeight = new Vector(-Math.Sin(radians), Math.Cos(radians)) * (height / 2);
        return [center - halfWidth - halfHeight, center + halfWidth - halfHeight,
                center + halfWidth + halfHeight, center - halfWidth + halfHeight];
    }

    internal static Point[] BoxFromEdge(Point a, Point b, Point cursor, Size image)
    {
        Vector edge = b - a;
        if (edge.Length < Epsilon)
            return [];
        var perpendicular = new Vector(-edge.Y, edge.X) / edge.Length;
        double height = (cursor - a) * perpendicular;
        if (height < 0)
            perpendicular = -perpendicular;
        // 限制整条边的平移距离，避免在图像边缘逐点裁剪而破坏直角。
        double limit = Math.Min(RayLimit(a, perpendicular, image), RayLimit(b, perpendicular, image));
        Vector side = perpendicular * Math.Min(Math.Abs(height), limit);
        return [a, b, b + side, a + side];
    }

    private static double RayLimit(Point p, Vector direction, Size image)
    {
        double x = direction.X == 0 ? double.PositiveInfinity :
                   ((direction.X > 0 ? image.Width : 0) - p.X) / direction.X;
        double y = direction.Y == 0 ? double.PositiveInfinity :
                   ((direction.Y > 0 ? image.Height : 0) - p.Y) / direction.Y;
        return Math.Min(x, y);
    }

    internal static Point Center(Point a, Point b) => a + (b - a) / 2;

    internal static Point[] Move(Point[] points, Vector delta, Size image)
    {
        // 保留导入的框尺寸。若既有标注宽于图像，该轴仍可拖动以便修正位置。
        double minX = -points.Min(p => p.X), maxX = image.Width - points.Max(p => p.X);
        double minY = -points.Min(p => p.Y), maxY = image.Height - points.Max(p => p.Y);
        if (minX <= maxX)
            delta.X = Math.Clamp(delta.X, minX, maxX);
        if (minY <= maxY)
            delta.Y = Math.Clamp(delta.Y, minY, maxY);
        return points.Select(p => p + delta).ToArray();
    }

    internal static Point[] Rotate(Point[] points, Point start, Point cursor)
    {
        var center = new Point(points.Average(p => p.X), points.Average(p => p.Y));
        Vector a = start - center, b = cursor - center;
        double angle = Math.Atan2(Vector.CrossProduct(a, b), a * b);
        double cos = Math.Cos(angle), sin = Math.Sin(angle);
        return points.Select(p => center + new Vector((p.X - center.X) * cos - (p.Y - center.Y) * sin,
                                                       (p.X - center.X) * sin + (p.Y - center.Y) * cos)).ToArray();
    }

    internal static bool IsRectangle(Point[] p)
    {
        Vector a = p[1] - p[0], b = p[3] - p[0];
        return Math.Abs(a * b) <= 1e-5 * a.Length * b.Length &&
               (p[2] - (p[1] + b)).Length <= 1e-5 * Math.Max(a.Length, b.Length);
    }

    internal static Point[] ResizeRectangle(Point[] points, int corner, Point cursor)
    {
        int next = (corner + 1) % 4, opposite = (corner + 2) % 4, previous = (corner + 3) % 4;
        Point anchor = points[opposite];
        Vector u = points[next] - anchor, v = points[previous] - anchor;
        u.Normalize();
        v.Normalize();
        double width = (cursor - anchor) * u, height = (cursor - anchor) * v;
        if (width <= Epsilon || height <= Epsilon)
            return [];
        var result = (Point[])points.Clone();
        result[next] = anchor + u * width;
        result[previous] = anchor + v * height;
        result[corner] = result[next] + v * height;
        return result;
    }

    internal static Point[] OrderCorners(Point[] points)
    {
        var center = new Point(points.Average(p => p.X), points.Average(p => p.Y));
        return points.OrderBy(p => Math.Atan2(p.Y - center.Y, p.X - center.X)).ToArray();
    }

    internal static bool HasArea(Point[] points)
    {
        double twiceArea = 0;
        for (int i = 1; i + 1 < points.Length; i++)
            twiceArea += Vector.CrossProduct(points[i] - points[0], points[i + 1] - points[0]);
        return Math.Abs(twiceArea) > 2 * Epsilon;
    }

    internal static bool IsConvexQuad(Point[] p)
    {
        if (p.Length != 4 || !HasArea(p))
            return false;
        double first = Cross(p[0], p[1], p[2]);
        for (int i = 1; i < 4; i++)
            if (first * Cross(p[i], p[(i + 1) % 4], p[(i + 2) % 4]) <= 0)
                return false;
        return true;
    }

    internal static bool IsEditableShape(AnnotationTask task, Point[] points, Size image)
    {
        if (!HasArea(points) || points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y) ||
                                               p.X < -Epsilon || p.X > image.Width + Epsilon ||
                                               p.Y < -Epsilon || p.Y > image.Height + Epsilon))
            return false;
        return task switch
        {
            AnnotationTask.Det => points.Length == 4,
            AnnotationTask.Obb => IsConvexQuad(points),
            _ => IsSimplePolygon(points)
        };
    }

    internal static bool IsSimplePolygon(Point[] points)
    {
        for (int i = 0; i < points.Length; i++)
        {
            int next = (i + 1) % points.Length;
            if ((points[i] - points[next]).Length < Epsilon)
                return false;
            for (int j = i + 2; j < points.Length; j++)
            {
                int end = (j + 1) % points.Length;
                if (end != i && Intersects(points[i], points[next], points[j], points[end]))
                    return false;
            }
        }
        return true;
    }

    private static double Cross(Point a, Point b, Point c) => Vector.CrossProduct(b - a, c - a);

    private static bool Intersects(Point a, Point b, Point c, Point d)
    {
        static bool Between(Point p, Point u, Point v) =>
            p.X >= Math.Min(u.X, v.X) - Epsilon && p.X <= Math.Max(u.X, v.X) + Epsilon &&
            p.Y >= Math.Min(u.Y, v.Y) - Epsilon && p.Y <= Math.Max(u.Y, v.Y) + Epsilon;
        double abC = Cross(a, b, c), abD = Cross(a, b, d), cdA = Cross(c, d, a), cdB = Cross(c, d, b);
        return (abC * abD < 0 && cdA * cdB < 0) ||
               (Math.Abs(abC) <= Epsilon && Between(c, a, b)) ||
               (Math.Abs(abD) <= Epsilon && Between(d, a, b)) ||
               (Math.Abs(cdA) <= Epsilon && Between(a, c, d)) ||
               (Math.Abs(cdB) <= Epsilon && Between(b, c, d));
    }

    internal static bool Hits(Point[] points, Point cursor, double tolerance)
    {
        bool inside = false;
        for (int i = 0, j = points.Length - 1; i < points.Length; j = i++)
        {
            Point a = points[j], b = points[i];
            if (EdgeDistanceSquared(a, b, cursor) <= tolerance * tolerance)
                return true;
            if ((a.Y > cursor.Y) != (b.Y > cursor.Y) && cursor.X < a.X + (b.X - a.X) * (cursor.Y - a.Y) / (b.Y - a.Y))
                inside = !inside;
        }
        return inside;
    }

    internal static double BoundaryDistanceSquared(Point[] points, Point cursor)
    {
        double nearest = double.PositiveInfinity;
        for (int i = 0, j = points.Length - 1; i < points.Length; j = i++)
            nearest = Math.Min(nearest, EdgeDistanceSquared(points[j], points[i], cursor));
        return nearest;
    }

    private static double EdgeDistanceSquared(Point a, Point b, Point cursor)
    {
        Vector edge = b - a;
        double lengthSquared = edge.LengthSquared;
        Point nearest = lengthSquared > 0 ? a + edge * Math.Clamp(((cursor - a) * edge) / lengthSquared, 0, 1) : a;
        return (cursor - nearest).LengthSquared;
    }
}
