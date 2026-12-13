using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DataEnhance.Annotations;

namespace DataEnhance;

// 只缓存图像头，索引中不保存解码图像。文件变化后重新探测。
internal sealed record ImageHeader(int Width, int Height, bool HighDepth, long Bytes)
{
    private static readonly ConcurrentDictionary<string, (BatchImageStamp Stamp, ImageHeader Header)> Cache = new();
    internal static ImageHeader Read(string path)
    {
        var stamp = BatchImageStamp.Read(path);
        if (Cache.TryGetValue(path, out var item) && item.Stamp == stamp) return item.Header;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
        Span<byte> prefix = stackalloc byte[1024];
        int bytes = stream.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream: false);
        var header = ReadPrefix(prefix[..bytes], stamp.Length);
        if (header == null)
        {
            stream.Position = 0;
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            var f = frame.Format;
            header = new ImageHeader(frame.PixelWidth, frame.PixelHeight,
                f.BitsPerPixel > 32 || f == PixelFormats.Gray16 || f == PixelFormats.Gray32Float || f == PixelFormats.Bgr101010,
                stamp.Length);
        }
        if (Cache.Count >= 16384) Cache.Clear();
        Cache[path] = (stamp, header);
        return header;
    }

    // 仅估算内存和提示精度变化。头不完整或不常见的编码交回 WIC，逐图处理仍由 OpenCV 完整解码。
    private static ImageHeader? ReadPrefix(ReadOnlySpan<byte> bytes, long length)
    {
        if (bytes.Length > 32 && BinaryPrimitives.ReadUInt64BigEndian(bytes) == 0x89504E470D0A1A0A &&
            bytes.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            int w = BinaryPrimitives.ReadInt32BigEndian(bytes[16..]), h = BinaryPrimitives.ReadInt32BigEndian(bytes[20..]);
            if (w > 0 && h > 0) return new(w, h, bytes[24] > 8, length);
        }
        if (bytes.Length < 12 || bytes[0] != 0xff || bytes[1] != 0xd8) return null;
        for (int offset = 2; offset <= bytes.Length - 10 && bytes[offset] == 0xff;)
        {
            int marker = bytes[offset + 1];
            int segment = BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 2)..]);
            if (segment < 2 || marker is 0xda or 0xd9) break;
            if (marker is 0xc0 or 0xc1 or 0xc2 && segment >= 8)
            {
                int h = BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 5)..]);
                int w = BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 7)..]);
                if (w > 0 && h > 0) return new(w, h, bytes[offset + 4] > 8, length);
                break;
            }
            offset += segment + 2;
        }
        return null;
    }
}

internal sealed class BatchResources
{
    internal List<string> Lossy { get; } = [];
    private long _peak = 64L << 20;
    private readonly long _budget = Available() * 6 / 10;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus memory);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public long Total, Free, TotalPage, FreePage, TotalVirtual, FreeVirtual, Extended;
    }

    private static long Available()
    {
        var status = new MemoryStatus { Length = 64 };
        if (GlobalMemoryStatusEx(ref status)) return Math.Min(status.Free, status.FreePage);
        var memory = GC.GetGCMemoryInfo();
        return Math.Max(0, memory.TotalAvailableMemoryBytes - memory.MemoryLoadBytes);
    }

    internal static BatchResources Inspect(IReadOnlyList<string> files, Dictionary<string,string> settings, Func<bool> stop)
    {
        var result = new BatchResources();
        bool tile = settings["op"] == "tile";
        long padding = tile ? 8L * int.Parse(settings["width"]) * int.Parse(settings["height"]) : 0;
        var headers = new (long Bytes, string? Risk)[files.Count];
        Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 4) },
            () => new HashSet<string>(StringComparer.OrdinalIgnoreCase), (index, loop, checkedPaths) =>
        {
            if (stop()) { loop.Stop(); return checkedPaths; }
            var file = files[index];
            try
            {
                DatasetFiles.RequirePlainPath(file, checkedPaths);
                var h = ImageHeader.Read(file);
                if (h.HighDepth) headers[index].Risk = file;
                // BGR 原图、变换双缓冲、编码区和可选的有符号噪声缓冲和类型转换空间。
                long perPixel = tile ? 4 : settings.GetValueOrDefault("noise") == "1" ? 26 : 14;
                headers[index].Bytes = checked((64L << 20) + h.Bytes + perPixel*h.Width*h.Height + padding);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // 损坏文件交由逐图容错，无法判定位深时也需用户确认。
                if (Path.GetExtension(file).ToLowerInvariant() is ".png" or ".tif" or ".tiff") headers[index].Risk = file + "（无法识别位深）";
            }
            return checkedPaths;
        }, _ => { });
        foreach (var header in headers)
        {
            if (header.Risk != null) result.Lossy.Add(header.Risk);
            result._peak = Math.Max(result._peak, header.Bytes);
        }
        return result;
    }

    internal int Limit(int requested, bool automatic, int active = 0)
    {
        int cpu = Math.Max(1, Math.Min(requested, Environment.ProcessorCount));
        if (!automatic) return cpu;
        long free = Math.Min(_budget, Available() * 6 / 10 + active * _peak);
        return (int)Math.Clamp(free / _peak, 1, cpu);
    }
}
