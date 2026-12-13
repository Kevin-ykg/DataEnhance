using System.Diagnostics;
using System.IO;

namespace DataEnhance.Annotations;

internal sealed record BatchPredictionResult(int Total, int Processed, int Cached, int Failed, bool Canceled,
    bool WorkerStopped, TimeSpan Elapsed, BatchReviewHeader?[] Headers);

internal static class BatchPrediction
{
    /// <summary>复用单个模型进程，完成一张图后检查停止请求。只写入待审缓存。</summary>
    internal static async Task<BatchPredictionResult> Run(AnnotationDataset dataset, BatchPredictionStore store,
        TrainedModel model, double confidence, HashSet<int> retry, IProgress<DatasetProgress> progress, CancellationToken cancellation)
    {
        if (model.Task != dataset.Options.Task)
            throw new InvalidOperationException("当前模型与数据集的标注类型不同。");

        var timer = Stopwatch.StartNew();
        int total = dataset.Images.Length, processed = 0, cached = 0, failed = 0;
        string modelName = Path.GetFileName(model.Path);
        string modelKey = model.CacheKey;
        using var writeLock = store.LockWrites();
        // 只复用本次会话已生成或用户明确恢复的记录。取消时未处理部分不会混入旧批次。
        var headers = dataset.Images.Select(image => image.BatchReview).ToArray();
        progress.Report(new("逐图推理", 0, total));
        TimeSpan lastUpdate = timer.Elapsed;
        void Advance()
        {
            processed++;
            TimeSpan now = timer.Elapsed;
            if (processed != total && now - lastUpdate < TimeSpan.FromMilliseconds(50))
                return;
            lastUpdate = now;
            progress.Report(new("逐图推理", processed, total));
        }

        foreach (var image in dataset.Images)
        {
            if (cancellation.IsCancellationRequested || !model.IsRunning)
                break;
            BatchImageStamp stamp = default;
            ModelPrediction? prediction = null;
            string? error = null;
            try
            {
                stamp = BatchImageStamp.Read(image.Path);
                if (!retry.Contains(image.Index) && headers[image.Index] is { } known &&
                    known.Matches(modelKey, confidence, stamp) && store.ReadHeader(image.Index)?.Version == known.Version)
                {
                    cached++;
                    Advance();
                    continue;
                }
                prediction = await model.PredictFrame(image.Path, confidence);
                if (BatchImageStamp.Read(image.Path) != stamp)
                    throw new IOException("推理期间图像已修改。请重新运行。");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
            {
                prediction = null;
                error = ex.Message.Split('\n', 2)[0].Trim();
                failed++;
            }

            var candidates = prediction?.Candidates ?? [];
            var state = error != null ? BatchReviewState.Failed :
                candidates.Length == 0 ? BatchReviewState.Empty : BatchReviewState.Pending;
            var header = new BatchReviewHeader(Guid.NewGuid(), modelKey, modelName, confidence, stamp,
                prediction?.Width ?? 0, prediction?.Height ?? 0, state, candidates.Length, error);
            // 如果重跑某一帧失败，原来可用的待审缓存仍可继续复核。
            if (state != BatchReviewState.Failed || headers[image.Index] is not { State: BatchReviewState.Pending })
            {
                store.Write(image.Index, header, candidates);
                headers[image.Index] = header;
            }
            Advance();
        }
        return new(total, processed, cached, failed, cancellation.IsCancellationRequested && processed < total,
            !model.IsRunning && processed < total, timer.Elapsed, headers);
    }
}
