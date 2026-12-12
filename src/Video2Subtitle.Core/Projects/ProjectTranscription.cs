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
    bool Cached = false, TimeSpan Elapsed = default, decimal? Cost = 0, decimal TotalCost = 0, int UnknownCostRequests = 0);

public sealed record TranscriptionResult(ProjectPaths Paths, Token[] Tokens, int ChunkCount, int CachedCount,
    decimal Cost, int DuplicateCount, TimeSpan VadElapsed, TimeSpan SttElapsed, TimeSpan Elapsed)
{
    public int UnknownCostRequests { get; init; }
    public bool Skipped { get; init; }
}

internal sealed record VadInputs(string AudioHash, string Model, VadOptions Options);
internal sealed record TranscribeInputs(string VadHash, long TargetChunkMs, SttOptions Options, int Version);

public sealed class ProjectTranscription(ProjectStore store, AudioExtractor extractor, SileroVad vad,
    ITranscriber transcriber, AppSettings settings)
{
    internal bool AllowPaidRequests { get; init; } = true;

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
        var vadTimer = Stopwatch.StartNew();
        var (analysis, vadHash, cached) = await AnalyzeVadAsync(project, paths, options.Vad ?? new(), options.Force, progress, ct);
        progress?.Report(new(StageName.Vad, 1, 1, Cached: cached, Elapsed: vadTimer.Elapsed));
        return await TranscribeLockedAsync(project, paths, analysis, vadHash, options, progress, vadTimer.Elapsed, total, null, ct);
    }

    internal async Task<bool> RunVadAsync(string video, bool force, CancellationToken ct)
    {
        var source = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(source.FullName, source.Length);
        using var lease = ProjectStore.Lock(paths);
        var project = await store.OpenAsync(source, paths, ct);
        var result = await AnalyzeVadAsync(project, paths, new(), force, null, ct);
        return result.Cached;
    }

    private async Task<(VadResult Analysis, string Hash, bool Cached)> AnalyzeVadAsync(Project project, ProjectPaths paths,
        VadOptions options, bool force, IProgress<TranscriptionProgress>? progress, CancellationToken ct)
    {
        string audioHash = CompletedHash(project, StageName.Extract);
        var hash = VadHash(audioHash, options);
        if (!force && await ReadVadCacheAsync(project, paths, hash, ct) is { } cached) return (cached, hash, true);
        progress?.Report(new(StageName.Vad));
        var analysis = await store.RunStageAsync(project, StageName.Vad, hash, async token =>
        {
            var result = await vad.AnalyzeAsync(paths.Audio, options, token);
            await AtomicJson.WriteAsync(paths.Vad, result, SttJsonContext.Default.VadResult, token);
            return result;
        }, ct);
        return (analysis, hash, false);
    }

    internal async Task<TranscriptionResult> RunSttAsync(string video, bool force,
        IProgress<TranscriptionProgress>? progress, SttRoute? routeOverride, CancellationToken ct)
    {
        var total = Stopwatch.StartNew();
        var source = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(source.FullName, source.Length);
        using var lease = ProjectStore.Lock(paths);
        var project = await store.OpenAsync(source, paths, ct);
        string vadHash = CompletedHash(project, StageName.Vad);
        var analysis = await AtomicJson.ReadAsync(paths.Vad, SttJsonContext.Default.VadResult, ct);
        return await TranscribeLockedAsync(project, paths, analysis, vadHash, new(Force: force), progress, default, total, routeOverride, ct);
    }

    private async Task<TranscriptionResult> TranscribeLockedAsync(Project project, ProjectPaths paths, VadResult analysis,
        string vadHash, TranscriptionOptions options, IProgress<TranscriptionProgress>? progress,
        TimeSpan vadElapsed, Stopwatch total, SttRoute? routeOverride, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var (_, recordedHash) = SttInputs(project, settings, vadHash, options);
        if (!options.Force && await ReadTokenCacheAsync(project, paths, store, recordedHash, ct) is { } tokens)
        {
            if (options.Preset is { } preset && preset != project.Options.Preset)
            {
                project.Options = project.Options with { Preset = preset };
                await store.SaveLockedAsync(project, ct);
            }
            return new(paths, tokens, 0, 0, 0, 0, vadElapsed, clock.Elapsed, total.Elapsed) { Skipped = true };
        }
        var route = ProjectRoutes.SpeechRequest(settings, routeOverride);
        var (stt, hash) = SttInputs(project, settings, vadHash, options, route);
        project.Options = project.Options with { Preset = options.Preset ?? project.Options.Preset, SourceLanguage = stt.Language, Stt = route };
        var plan = ChunkPlanner.Plan(analysis, options.TargetChunkMs);
        // 缓存代与 Running 一起落盘，包括超限后递归分块的记录。
        if (options.Force) project.TranscriptionCacheGeneration = Guid.NewGuid();
        var worker = new ChunkTranscription(paths, CompletedHash(project, StageName.Extract), stt, analysis, options, extractor, transcriber, progress, AllowPaidRequests)
            { CacheGeneration = project.TranscriptionCacheGeneration };
        project.InvalidateAfter(StageName.Transcribe);
        try
        {
            project.Stages[StageName.Transcribe] = new(StageStatus.Running, DateTimeOffset.UtcNow, hash);
            await store.SaveLockedAsync(project, ct);
            var merged = await worker.RunAsync(plan, ct);
            await store.WriteTokensAsync(project, merged.Tokens, ct);
            project.Stages[StageName.Transcribe] = new(StageStatus.Done, DateTimeOffset.UtcNow, hash);
            await store.SaveLockedAsync(project, ct);
            return new(paths, merged.Tokens, worker.ChunkCount, worker.CachedCount, worker.Cost, merged.DuplicateCount,
                vadElapsed, clock.Elapsed, total.Elapsed) { UnknownCostRequests = worker.UnknownCostRequests };
        }
        catch (Exception ex)
        {
            bool cancelled = ex is OperationCanceledException;
            project.Stages[StageName.Transcribe] = new(cancelled ? StageStatus.Pending : StageStatus.Failed,
                DateTimeOffset.UtcNow, hash, cancelled ? null : ex.Message);
            project.InvalidateAfter(StageName.Transcribe);
            await store.SaveLockedAsync(project, CancellationToken.None);
            throw;
        }
    }

    internal static async Task<VadResult?> ReadVadCacheAsync(Project project, ProjectPaths paths, string hash, CancellationToken ct)
    {
        if (!IsDone(project, StageName.Vad, hash) || !File.Exists(paths.Vad)) return null;
        try
        {
            var vad = await AtomicJson.ReadAsync(paths.Vad, SttJsonContext.Default.VadResult, ct);
            return vad.IsComplete() ? vad : null;
        }
        catch (JsonException) { return null; }
    }

    internal static async Task<Token[]?> ReadTokenCacheAsync(Project project, ProjectPaths paths, ProjectStore store, string hash, CancellationToken ct)
    {
        if (!IsDone(project, StageName.Transcribe, hash) || !File.Exists(paths.Tokens)) return null;
        try { return await store.ReadTokensAsync(project, ct); }
        catch (JsonException) { return null; }
    }

    internal static string VadHash(string audioHash, VadOptions options) =>
        Hash(new VadInputs(audioHash, SileroVad.ModelVersion, options), SttJsonContext.Default.VadInputs);

    internal static (SttOptions Options, string Hash) SttInputs(Project project, AppSettings settings, string vadHash, TranscriptionOptions options,
        SttRoute? route = null)
    {
        var preset = options.Preset ?? project.Options.Preset;
        var style = options.Style ?? (preset == Preset.Anime ? settings.Anime : settings.Lecture).TranscribeStyle;
        if (style is not ("verbatim" or "clean")) throw new ArgumentException(Messages.TranscriptionStyleMustBeVerbatimOrClean);
        var language = options.Language ?? project.Options.SourceLanguage;
        var stt = new SttOptions((route ?? project.Options.Stt).Model, language, style,
            options.Keyterms?.Where(k => !string.IsNullOrWhiteSpace(k)).ToArray() ?? []);
        var hash = Hash(new TranscribeInputs(vadHash, options.TargetChunkMs, stt, 1), SttJsonContext.Default.TranscribeInputs);
        return (stt, hash);
    }

    internal static bool IsDone(Project project, StageName stage, string hash) =>
        project.Stages.GetValueOrDefault(stage) is { Status: StageStatus.Done } state && state.InputHash == hash;

    private static string CompletedHash(Project project, StageName stage) =>
        project.Stages.GetValueOrDefault(stage) is { Status: StageStatus.Done, InputHash: { } hash }
            ? hash : throw new InvalidOperationException(UiCulture.Format(Messages.CompleteTheStageFirst, stage));

    private static string Hash<T>(T value, JsonTypeInfo<T> type) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, type)));
}
