using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace DataEnhance;

public sealed partial class MainWindow
{
    private const int TileChunkSize = 192;
    private sealed record ImageJob(int Id, string Key, string Image, string Label, string OutImages, string OutLabels);
    private sealed record BatchRunResult(int Ok, int Outputs, List<BatchFailure> Failures, List<TrialSample> Samples,
                                         HashSet<string> Recovered);

    /// <summary>有界分块调度。每条队列同时运行一个 worker，每个 worker 同时解码一张图像。</summary>
    private async Task<BatchRunResult> RunImageBatches(Dictionary<string, string> a, BatchInputs inputs, BatchMode mode, BatchResources resources)
    {
        var files = inputs.Files;
        var failures = new List<BatchFailure>();
        var samples = new List<TrialSample>();
        var recovered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int next = 0, completed = 0, ok = 0, outputs = 0;
        int requested = int.Parse(a["workers"], CultureInfo.InvariantCulture);
        bool automatic = a.GetValueOrDefault("autoWorkers") != "0";
        int limit = resources.Limit(requested, automatic);
        int activeLanes = 0;
        int currentLimit = limit;
        Append(automatic ? $"自动并行 · 60% 内存预算 · {(limit < Math.Min(requested,Environment.ProcessorCount) ? "内存限制" : "CPU 或配置上限")}" : "手动并行");
        Append(
            $"并行数：配置 {requested}，实际 {Math.Min(limit,files.Count)}（逻辑处理器 {Environment.ProcessorCount}）。");
        // 小批量也均分给各条队列，避免启动多个 worker 后只让一个处理所有任务。
        int maxChunk = a["op"] == "augment" ? 32 : TileChunkSize;
        int chunkSize = Math.Clamp((files.Count + limit - 1) / limit, 1, maxChunk);
        var refresh = Stopwatch.StartNew();
        void Report(bool force = false)
        {
            if (!force && refresh.ElapsedMilliseconds < 100)
                return;
            _progress.Value = completed * 100.0 / files.Count;
            if (!_stopping)
                _status.Text = $"已处理 {completed}/{files.Count}，成功 {ok}，失败 {failures.Count} · 并行 {activeLanes}/{currentLimit}";
            refresh.Restart();
        }
        void Fail(string image, string key, string reason, int produced = 0)
        {
            failures.Add(new(image, key, reason, produced));
            completed++;
            Append($"失败：{key}，已输出 {produced} 对：{reason}");
            Report();
        }

        async Task Lane()
        {
            while (!_stopping && next < files.Count)
            {
                int allowed = resources.Limit(requested, automatic, activeLanes);
                if (allowed != currentLimit)
                {
                    currentLimit = allowed;
                    Append($"内存预算更新 · 并行上限 {allowed}，运行中 {activeLanes}，已开始的分块继续处理。");
                }
                if (activeLanes >= allowed) { await Task.Delay(75); continue; }
                activeLanes++;
                try
                {
                    int begin = next, end = Math.Min(files.Count, next + chunkSize);
                    next = end;
                    var pending = new List<ImageJob>(end - begin);
                    var trialSamples = new List<TrialSample>();
                    var rejected = new List<(string File, string Relative, string Reason)>();
                    await Task.Run(() =>
                    {
                        // 每个分块核查目录链一次，每个输入文件本身仍单独检查。
                        var checkedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        void EnsureOutputDirectory(string path)
                        {
                            if (checkedDirectories.Contains(path))
                                return;
                            DatasetFiles.RequirePlainPath(path, checkedDirectories);
                            Directory.CreateDirectory(path);
                            checkedDirectories.Add(path);
                        }
                        for (int i = begin; i < end && !_stopping; i++)
                        {
                            string img = files[i], relative = Path.GetRelativePath(a["images"], img);
                            string key = Path.ChangeExtension(relative, null);
                            try
                            {
                                if (inputs.Duplicates.Contains(key))
                                    throw new IOException("同路径存在同名不同扩展图像，标签关联不明确");
                                string label = ResolveImageLabel(a, img, inputs.StemCounts);
                                string folder = Path.GetDirectoryName(relative) ?? "";
                                if (mode == BatchMode.Trial)
                                    folder = Path.Combine((i + 1).ToString("D2", CultureInfo.InvariantCulture), folder);
                                string oi = Path.Combine(a["outImages"], folder), ol = Path.Combine(a["outLabels"], folder);
                                if (mode == BatchMode.Trial)
                                    trialSamples.Add(new(i, relative, img, label, oi, ol));
                                DatasetFiles.RequirePlainPath(img, checkedDirectories);
                                DatasetFiles.RequirePlainPath(label, checkedDirectories);
                                EnsureOutputDirectory(oi);
                                EnsureOutputDirectory(ol);
                                pending.Add(new ImageJob(i, key, img, label, oi, ol));
                            }
                            catch (Exception e)
                            {
                                rejected.Add((img, relative, e.Message));
                            }
                        }

                    });
                    samples.AddRange(trialSamples);
                    foreach (var item in rejected) Fail(item.File, item.Relative, item.Reason);
                    // 原生进程异常退出时，FILE_BEGIN 定位可能已写出部分结果的图像。
                    // 下一次分块从尚未开始的行恢复，避免同一图像重复生成输出。
                    while (pending.Count > 0 && !_stopping)
                    {
                        string manifest = Path.Combine(LogFolder, Guid.NewGuid() + ".batch");
                        var finished = new HashSet<int>();
                        var jobs = pending.ToDictionary(x => x.Id);
                        int? active = null;
                        int exit = -1;
                        string? failure = null;
                        try
                        {
                            await File.WriteAllLinesAsync(
                                manifest,
                                pending.Select(j => string.Join('\t', j.Id.ToString(CultureInfo.InvariantCulture), j.Image,
                                                                j.Label, j.OutImages, j.OutLabels)),
                                new UTF8Encoding(false));
                            if (_stopping)
                                break;
                            var cmd = new Dictionary<string, string>(a) { { "manifest", manifest } };
                            exit = await WorkerClient.RunAsync(
                                "VisionWorker.exe", cmd,
                                line =>
                                {
                                    if (line.StartsWith("FILE_BEGIN ") && int.TryParse(line[11..], out int id) &&
                                        jobs.ContainsKey(id))
                                    {
                                        active = id;
                                        return;
                                    }
                                    if (line.StartsWith("FILE_RESULT "))
                                    {
                                        var parts = line.Split(' ', 5);
                                        if (parts.Length >= 4 && int.TryParse(parts[1], out int done) &&
                                            jobs.TryGetValue(done, out var job) && int.TryParse(parts[3], out int made) &&
                                            made >= 0 && (parts[2] is "OK" or "ERROR" or "CANCEL") && finished.Add(done))
                                        {
                                            outputs += made;
                                            if (parts[2] == "OK")
                                            {
                                                completed++;
                                                ok++;
                                                if (mode == BatchMode.Retry)
                                                    recovered.Add(job.Image);
                                                Append($"成功：{job.Key}，输出 {made}");
                                            }
                                            else if (parts[2] == "ERROR")
                                                Fail(job.Image, Path.GetRelativePath(a["images"], job.Image),
                                                     parts.Length == 5 ? parts[4] : "处理失败", made);
                                            else
                                            {
                                                completed++;
                                                Append($"已取消：{job.Key}，已输出 {made} 对");
                                            }
                                            if (active == done)
                                                active = null;
                                            Report();
                                            return;
                                        }
                                    }
                                    if (line != "BATCH_DONE")
                                        Append(active.HasValue && jobs.TryGetValue(active.Value, out var current)
                                                   ? $"{current.Key}: {line}"
                                                   : line);
                                });
                        }
                        catch (Exception ex)
                        {
                            failure = ex.Message;
                        }
                        finally
                        {
                            try
                            {
                                File.Delete(manifest);
                            }
                            catch
                            {
                            }
                        }
                        if (_stopping)
                            break;
                        if (active.HasValue && jobs.TryGetValue(active.Value, out var crashed) &&
                            finished.Add(active.Value))
                            Fail(crashed.Image, Path.GetRelativePath(a["images"], crashed.Image),
                                $"处理进程异常退出（{exit}），可能已有部分输出。");
                        if (finished.Count == 0)
                        {
                            // 连首个 FILE_BEGIN 都未收到时，按启动或协议错误处理本分块，避免无界重试。
                            foreach (var job in pending)
                                Fail(job.Image, Path.GetRelativePath(a["images"], job.Image),
                                    failure ?? $"批处理进程启动或协议错误（退出码 {exit}）");
                            break;
                        }
                        pending.RemoveAll(j => finished.Contains(j.Id));
                        if (pending.Count > 0)
                            Append($"处理进程结束（{exit}），重新启动处理剩余 {pending.Count} 张图像。");
                    }
                }
                finally { activeLanes--; }
            }
        }
        await Task.WhenAll(Enumerable.Range(0, Math.Min(limit, files.Count))
                               .Select(
                                   _ => Lane()));
        Report(true);
        return new(ok, outputs, failures, samples, recovered);
    }
}
