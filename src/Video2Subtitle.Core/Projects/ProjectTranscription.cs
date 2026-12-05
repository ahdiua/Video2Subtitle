using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Video2Subtitle.Core.Asr;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Projects;

public sealed record TranscriptionOptions(long TargetChunkMs = ChunkPlanner.DefaultTargetMs, int Concurrency = 3,
    Preset? Preset = null, string? Language = null, string? Style = null, string[]? Keyterms = null,
    bool Force = false, VadOptions? Vad = null);

public sealed record TranscriptionProgress(StageName Stage, int Completed = 0, int Total = 0, AudioChunk? Chunk = null,
    bool Cached = false, TimeSpan Elapsed = default, decimal Cost = 0, decimal TotalCost = 0);

public sealed record TranscriptionResult(ProjectPaths Paths, Token[] Tokens, int ChunkCount, int CachedCount,
    decimal Cost, int DuplicateCount, TimeSpan VadElapsed, TimeSpan SttElapsed, TimeSpan Elapsed);

internal sealed record VadInputs(string AudioHash, string Model, VadOptions Options);
internal sealed record TranscribeInputs(string VadHash, long TargetChunkMs, SttOptions Options, int Version);

public sealed class ProjectTranscription(ProjectStore store, AudioExtractor extractor, SileroVad vad,
    ITranscriber transcriber, AppSettings settings)
{
    public async Task<TranscriptionResult> TranscribeAsync(string videoPath, TranscriptionOptions options,
        IProgress<TranscriptionProgress>? progress, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.TargetChunkMs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.Concurrency);
        var total = Stopwatch.StartNew();
        var source = ProjectStore.SourceFile(videoPath);
        var paths = store.GetPaths(source.FullName, source.Length);
        using var lease = ProjectStore.Lock(paths);
        var project = await store.OpenAsync(source, paths, ct);
        progress?.Report(new(StageName.Extract));
        await new ProjectExtraction(store, extractor).ExtractLockedAsync(source, project, paths, null, false, null, ct);
        string audioHash = project.Stages[StageName.Extract].InputHash!;
        var preset = options.Preset ?? project.Options.Preset;
        var style = options.Style ?? (preset == Preset.Anime ? settings.Anime : settings.Lecture).TranscribeStyle;
        var language = options.Language ?? project.Options.SourceLanguage;
        if (style is not ("verbatim" or "clean")) throw new ArgumentException("转写风格必须是 verbatim 或 clean");
        var stt = new SttOptions(project.Options.Stt.Model, language, style,
            options.Keyterms?.Where(k => !string.IsNullOrWhiteSpace(k)).ToArray() ?? []);
        project.Options = project.Options with { Preset = preset, SourceLanguage = language };

        var vadOptions = options.Vad ?? new();
        var vadHash = Hash(new VadInputs(audioHash, SileroVad.ModelVersion, vadOptions), SttJsonContext.Default.VadInputs);
        var clock = Stopwatch.StartNew();
        bool reuseVad = IsDone(StageName.Vad, vadHash) && File.Exists(paths.Vad);
        VadResult? analysis = null;
        if (reuseVad)
        {
            try
            {
                var cached = await AtomicJson.ReadAsync(paths.Vad, SttJsonContext.Default.VadResult, ct);
                if (cached.IsComplete()) analysis = cached;
            }
            catch (JsonException) { /* 从项目音轨重新计算损坏的缓存。 */ }
            reuseVad = analysis is not null;
        }
        if (analysis is null)
        {
            progress?.Report(new(StageName.Vad));
            analysis = await RunStageAsync(StageName.Vad, vadHash, true, async () =>
            {
                var result = await vad.AnalyzeAsync(paths.Audio, vadOptions, ct);
                await AtomicJson.WriteAsync(paths.Vad, result, SttJsonContext.Default.VadResult, ct);
                return result;
            });
        }
        var vadElapsed = clock.Elapsed;
        progress?.Report(new(StageName.Vad, 1, 1, Cached: reuseVad, Elapsed: vadElapsed));
        clock.Restart();
        var hash = Hash(new TranscribeInputs(vadHash, options.TargetChunkMs, stt, 1), SttJsonContext.Default.TranscribeInputs);
        var plan = ChunkPlanner.Plan(analysis, options.TargetChunkMs);
        var worker = new ChunkTranscription(paths, audioHash, stt, analysis, options, extractor, transcriber, progress);
        var merged = await RunStageAsync(StageName.Transcribe, hash, !IsDone(StageName.Transcribe, hash) || !File.Exists(paths.Tokens), async () =>
        {
            var result = await worker.RunAsync(plan, ct);
            if (worker.CachedCount < worker.ChunkCount) ResetFollowing(StageName.Transcribe);
            await store.WriteTokensAsync(project, result.Tokens, ct);
            return result;
        });
        return new(paths, merged.Tokens, worker.ChunkCount, worker.CachedCount, worker.Cost,
            merged.DuplicateCount, vadElapsed, clock.Elapsed, total.Elapsed);

        bool IsDone(StageName stage, string input) => !options.Force && project.Stages.TryGetValue(stage, out var state)
            && state.Status == StageStatus.Done && state.InputHash == input;

        void ResetFollowing(StageName stage)
        {
            foreach (var later in Enum.GetValues<StageName>().Where(s => s > stage))
                project.Stages[later] = new(StageStatus.Pending, DateTimeOffset.UtcNow);
        }

        async Task<T> RunStageAsync<T>(StageName stage, string input, bool reset, Func<Task<T>> work)
        {
            if (reset) ResetFollowing(stage);
            try
            {
                project.Stages[stage] = new(StageStatus.Running, DateTimeOffset.UtcNow, input);
                await store.SaveLockedAsync(project, ct);
                var result = await work();
                project.Stages[stage] = new(StageStatus.Done, DateTimeOffset.UtcNow, input);
                await store.SaveLockedAsync(project, ct);
                return result;
            }
            catch (Exception ex)
            {
                bool cancelled = ex is OperationCanceledException;
                project.Stages[stage] = new(cancelled ? StageStatus.Pending : StageStatus.Failed,
                    DateTimeOffset.UtcNow, input, cancelled ? null : ex.Message);
                ResetFollowing(stage);
                await store.SaveLockedAsync(project, CancellationToken.None);
                throw;
            }
        }
    }

    private static string Hash<T>(T value, JsonTypeInfo<T> type) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, type)));
}
