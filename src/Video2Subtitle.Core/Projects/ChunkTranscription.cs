using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Video2Subtitle.Core.Asr;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Serialization;

namespace Video2Subtitle.Core.Projects;

internal sealed record SttLogEntry(DateTimeOffset Time, string Chunk, string Model, long ElapsedMs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? StatusCode,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] decimal? Cost, decimal Seconds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? GenerationId, string Status);

internal sealed class ChunkTranscription(ProjectPaths paths, string audioHash, SttOptions stt, VadResult vad,
    TranscriptionOptions options, AudioExtractor extractor, ITranscriber transcriber, IProgress<TranscriptionProgress>? progress, bool allowPaidRequests)
{
    internal Guid CacheGeneration { get; init; }
    internal int ChunkCount { get; private set; }
    internal int CachedCount { get; private set; }
    internal int UnknownCostRequests { get; private set; }
    internal decimal Cost { get; private set; }

    internal async Task<MergeResult> RunAsync(AudioChunk[] plan, CancellationToken ct)
    {
        using var slots = new SemaphoreSlim(options.Concurrency);
        using var logLock = new SemaphoreSlim(1);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = stop.Token;
        var finished = new ConcurrentBag<ChunkTokens>();
        var sync = new object();
        ChunkCount = plan.Length;
        progress?.Report(new(StageName.Transcribe, Total: ChunkCount));
        try { await Task.WhenAll(plan.Select(ProcessAsync)); }
        catch
        {
            progress?.Report(new(StageName.Transcribe, finished.Count, ChunkCount, TotalCost: Cost, UnknownCostRequests: UnknownCostRequests));
            throw;
        }
        return ChunkMerger.Merge(finished);

        async Task ProcessAsync(AudioChunk chunk)
        {
            try
            {
                await slots.WaitAsync(token);
                AudioChunk[] children;
                try { children = await ProcessChunkAsync(chunk); }
                finally { slots.Release(); }
                if (children.Length > 0) await Task.WhenAll(children.Select(ProcessAsync));
            }
            catch
            {
                await stop.CancelAsync();
                throw;
            }
        }

        async Task<AudioChunk[]> ProcessChunkAsync(AudioChunk chunk)
        {
            var clock = Stopwatch.StartNew();
            var cache = new ChunkCache(paths.Stt, audioHash, stt, chunk, CacheGeneration);
            var (split, parsed) = options.Force ? default : await cache.ReadAsync(token);
            bool knownSplit = split;
            bool cached = parsed is not null;
            // 没有缓存、且整块（含前后余量）没有一帧人声时不发请求，按没有台词处理，例如片尾只剩音乐。
            // 全片都没有人声时 VAD 多半不适应这段音频，不据此跳过。
            if (!split && parsed is null && vad.Speech.Length > 0 && !vad.Speech.Any(s => s.StartMs < chunk.EndMs && s.EndMs > chunk.StartMs))
            {
                await LogAsync(chunk.Index, new(DateTimeOffset.UtcNow, stt.Model, 0, null, 0, 0, null, "无人声"));
                lock (sync)
                {
                    finished.Add(new(chunk, []));
                    progress?.Report(new(StageName.Transcribe, finished.Count, ChunkCount, chunk, false, clock.Elapsed, 0, Cost, UnknownCostRequests));
                }
                return [];
            }
            if (!split && parsed is null)
            {
                if (!allowPaidRequests) throw new Llm.LlmBudgetException(Messages.TheCostLimitIsZeroPaidTranscriptionRequests);
                string audio = Path.Combine(paths.DirectoryPath, $"{Guid.NewGuid():N}.flac");
                try
                {
                    await extractor.ExtractRangeAsync(paths.Audio, chunk.StartMs, chunk.EndMs - chunk.StartMs, audio, token);
                    bool reported = false;
                    var request = stt with { OnAttempt = async attempt =>
                    {
                        reported = true;
                        RecordCost(attempt.Cost);
                        await LogAsync(chunk.Index, attempt);
                    } };
                    var response = await transcriber.TranscribeAsync(audio, request, token);
                    if (!reported) RecordCost(response.Parsed.Usage?.Cost);
                    // 服务端已计费，先原子保存该响应，再处理取消。
                    await cache.SaveAsync(response.Raw, CancellationToken.None);
                    parsed = response.Parsed;
                }
                catch (ChunkSplitException)
                {
                    split = true;
                }
                finally { File.Delete(audio); }
            }
            if (split)
            {
                var children = ChunkPlanner.Split(vad, chunk);
                if (children.Length == 0)
                    throw new IOException(UiCulture.Format(Messages.ChunkStillCannotBeTranscribedAtTheMinimum, chunk.Index));
                if (!knownSplit) await cache.MarkSplitAsync(token);
                lock (sync) ChunkCount++;
                return children;
            }

            var tokens = TokenNormalizer.Normalize(parsed!, chunk.StartMs);
            decimal? cost = cached ? 0 : parsed!.Usage?.Cost;
            lock (sync)
            {
                finished.Add(new(chunk, tokens));
                if (cached) CachedCount++;
                progress?.Report(new(StageName.Transcribe, finished.Count, ChunkCount, chunk, cached, clock.Elapsed, cost, Cost, UnknownCostRequests));
            }
            return [];
        }

        void RecordCost(decimal? cost)
        {
            lock (sync)
            {
                if (cost.HasValue) Cost += cost.Value;
                else UnknownCostRequests++;
            }
        }

        async Task LogAsync(string index, SttAttempt attempt)
        {
            var entry = new SttLogEntry(attempt.Time, index, attempt.Model, attempt.ElapsedMs, attempt.StatusCode,
                attempt.Cost, attempt.Seconds, attempt.GenerationId, attempt.Status);
            string line = JsonSerializer.Serialize(entry, LogJson.Stt.SttLogEntry) + "\n";
            // 每次尝试都记一行，包括已取消的请求。
            await logLock.WaitAsync(CancellationToken.None);
            try { await File.AppendAllTextAsync(paths.SttLog, line, CancellationToken.None); }
            finally { logLock.Release(); }
        }
    }
}
