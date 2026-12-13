using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DataEnhance.Annotations;

internal enum BatchReviewState { Pending, Reviewed, Empty, Failed }

internal sealed record BatchReviewHeader(Guid Version, string ModelKey, string ModelName, double Confidence,
    BatchImageStamp Stamp, int Width, int Height, BatchReviewState State, int Count, string? Error)
{
    internal bool Matches(string modelKey, double confidence, BatchImageStamp stamp) =>
        ModelKey == modelKey && Confidence == confidence && Stamp == stamp && State != BatchReviewState.Failed;
}

internal readonly record struct BatchImageStamp(long Length, DateTime Modified, DateTime Created)
{
    internal static BatchImageStamp Read(string path)
    {
        var file = new FileInfo(path);
        return new(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
    }
}

/// <summary>每图一个原子更新的缓存文件。列表只读状态头，查看时才读取候选坐标。</summary>
internal sealed class BatchPredictionStore
{
    private readonly string _folder;
    private readonly string[] _files;

    internal BatchPredictionStore(AnnotationDataset dataset)
    {
        string scope = $"{Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataset.Options.Source)).ToUpperInvariant()}\n" +
                       $"{Path.TrimEndingDirectorySeparator(dataset.Labels).ToUpperInvariant()}\n{dataset.Options.Task}";
        _folder = Path.Combine(UserStorage.Root, "preannotations-v1", Hash(scope));
        _files = dataset.Images.Select(image => Path.Combine(_folder, Hash(image.Name.ToUpperInvariant()) + ".json")).ToArray();
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal FileStream LockWrites()
    {
        Directory.CreateDirectory(_folder);
        // 同一数据集的多个窗口可读。推理和确认复核共用这一把跨进程写锁。
        return File.Open(Path.Combine(_folder, "write.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    }

    internal BatchReviewHeader?[] ReadHeaders()
    {
        var headers = new BatchReviewHeader?[_files.Length];
        if (Directory.Exists(_folder))
            for (int i = 0; i < headers.Length; i++)
                if (File.Exists(_files[i]))
                    headers[i] = ReadHeader(i);
        return headers;
    }

    internal BatchReviewHeader?[] Restore(AnnotationDataset dataset, CancellationToken token)
    {
        var headers = new BatchReviewHeader?[_files.Length];
        for (int i = 0; i < headers.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(_files[i]) || ReadHeader(i) is not { } header) continue;
            var image = dataset.Images[i];
            headers[i] = File.Exists(image.Path) && BatchImageStamp.Read(image.Path) == header.Stamp
                ? header : header with { State = BatchReviewState.Failed, Error = "图像已变更，请重新运行批量预标注。" };
        }
        return headers;
    }

    internal int Clear(CancellationToken token)
    {
        if (!Directory.Exists(_folder)) return 0;
        DatasetFiles.RequirePlainPath(_folder);
        using var lease = LockWrites();
        int removed = 0;
        foreach (string path in _files)
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(path)) continue;
            DatasetFiles.RequirePlainPath(path);
            File.Delete(path);
            removed++;
        }
        return removed;
    }

    internal BatchReviewHeader? ReadHeader(int index)
    {
        try
        {
            using var reader = Open(index);
            return ReadHeader(reader);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return null;
        }
    }

    internal (BatchReviewHeader Header, ModelCandidate[] Candidates)? ReadPending(int index)
    {
        try
        {
            using var reader = Open(index);
            if (ReadHeader(reader) is not { State: BatchReviewState.Pending } header)
                return null;
            var candidates = JsonSerializer.Deserialize<ModelCandidate[]>(reader.ReadToEnd());
            if (candidates == null || candidates.Length == 0 || candidates.Length != header.Count)
                throw new InvalidDataException("待审候选缓存不完整。");
            return (header, candidates);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private StreamReader Open(int index) => new(new FileStream(_files[index], FileMode.Open, FileAccess.Read,
        FileShare.Read | FileShare.Delete), Encoding.UTF8);

    private static BatchReviewHeader? ReadHeader(StreamReader reader) =>
        reader.ReadLine() is string line ? JsonSerializer.Deserialize<BatchReviewHeader>(line) : null;

    // 调用方持有写锁。用新文件整体替换，进程中断后旧版本仍可复核。
    internal void Write(int index, BatchReviewHeader header, ModelCandidate[] candidates)
    {
        string target = _files[index];
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Create(temp))
            {
                stream.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(header) + "\n"));
                if (candidates.Length > 0)
                    JsonSerializer.Serialize(stream, candidates);
            }
            File.Move(temp, target, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
