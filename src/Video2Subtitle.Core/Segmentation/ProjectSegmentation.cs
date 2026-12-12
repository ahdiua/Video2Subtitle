using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;

namespace Video2Subtitle.Core.Segmentation;

internal sealed record SplitModelInputs(LlmRoute Route, SplitFormat Format, string PromptHash);
internal sealed record SplitOptions(int SourceSoftLimit, int SourceHardLimit, long MinDurationMs, long MaxDurationMs,
    long PreSplitPauseMs, long SentenceEndPauseMs, long StartLeadMs, int MinGapFrames, long ChainingThresholdMs, int? LlmMinLength);
internal sealed record SplitInputs(string Tokens, string Vad, SplitOptions Options,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SplitModelInputs? Model,
    string BoundaryHash, MediaInfo Media, int Version);

// 仅读取旧指纹，避免升级时重新断句、丢失边界可能改变的人工条目。
internal sealed record SplitInputsV4(string Tokens, string Vad, Preset Preset, SegmentationOptions Options,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SplitModelInputs? Model,
    string BoundaryHash, MediaInfo Media, int Version);

public sealed record GroupWindow(int TokenStart, long StartMs, long EndMs);
public sealed record SplitResult(Cue[] Cues, Cue[] BeforeDp, BatchDecision[] Batches, GroupWindow[] Windows,
    long[] AddedBoundaryStarts, bool Skipped = false);

public sealed class ProjectSegmentation(ProjectStore store, AppSettings settings, ILlmClient? client = null)
{
    internal Func<SplitFormat, string> LoadPrompt { get; init; } = LlmSplitter.LoadPrompt;
    internal Action<int, int>? BatchProgress { get; init; }
    public IProgress<Pipeline.PipelineProgress>? LogProgress { get; init; }

    public async Task<SplitResult> RunAsync(string video, Preset? preset, bool noLlm, SplitFormat format,
        bool force, CancellationToken ct, bool evaluation = false, LlmRoute? routeOverride = null,
        LlmCostBudget? budget = null, string? correlationPrefix = null)
    {
        var file = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(file.FullName, file.Length);
        using var lease = ProjectStore.Lock(paths);
        var project = await store.OpenAsync(file, paths, ct);
        if (project.Stages.GetValueOrDefault(StageName.Transcribe)?.Status != StageStatus.Done)
            throw new InvalidOperationException(Messages.TranscribeTheVideoFirst);
        var selected = preset ?? project.Options.Preset;
        var options = selected == Preset.Anime ? settings.Anime : settings.Lecture;
        if (options.SourceSoftLimit < 1 || options.SourceHardLimit < options.SourceSoftLimit ||
            options.MinDurationMs < 1 || options.MaxDurationMs < options.MinDurationMs || options.MinGapFrames < 0 ||
            options.StartLeadMs < 0 || options.LlmSplitMinLength < 0) throw new ArgumentException(Messages.InvalidSegmentationSettings);
        var route = ProjectRoutes.Request(settings, StageName.Segment, routeOverride);
        var tokens = await store.ReadTokensAsync(project, ct);
        var vad = await AtomicJson.ReadAsync(paths.Vad, SttJsonContext.Default.VadResult, ct);
        if (!vad.IsComplete()) throw new InvalidDataException(Messages.TheVADCacheIsIncomplete);
        var groups = Groups(tokens, options);
        string? prompt = noLlm ? null : LoadPrompt(format);
        var inputs = Inputs(tokens, vad, options, prompt, project.Options.Split, format, groups, project.Media);
        string hash = InputHash(inputs);
        var state = project.Stages.GetValueOrDefault(StageName.Segment);
        if (!evaluation && !force && IsCurrent(state, paths, hash, inputs, selected, options))
        {
            bool presetChanged = selected != project.Options.Preset;
            if (presetChanged)
            {
                project.Options = project.Options with { Preset = selected };
                project.InvalidateAfter(StageName.Analyze);
            }
            if (state!.InputHash != hash || presetChanged) await SetState(StageStatus.Done, ct);
            return new(await store.ReadCuesAsync(project, ct), [], [], [], [], true);
        }

        if (!noLlm)
        {
            settings.OpenAiCompatible.CheckRoute(route, budget?.IsLimited == true);
            inputs = inputs with { Model = inputs.Model! with { Route = route } };
            hash = InputHash(inputs);
        }
        if (!evaluation)
        {
            // 合并时仍读最新版本。旧字幕已损坏时，在付费和更改阶段状态之前停止。
            await ReadMergeSourceAsync(paths, ct);
            if (force) project.SegmentationCacheGeneration = Guid.NewGuid();
            project.Options = project.Options with { Preset = selected };
            if (!noLlm) project.Options = ProjectRoutes.Record(project.Options, StageName.Segment, route);
            project.InvalidateAfter(StageName.Segment);
            await SetState(StageStatus.Running, ct);
        }
        try
        {
            BatchDecision[] batches = [];
            HashSet<int> shortGroups = [];
            if (!noLlm)
            {
                if (LogProgress != null) correlationPrefix ??= Guid.NewGuid().ToString("N");
                await using var callLog = LlmProgress.Start(settings, LogProgress, paths.Llm, LlmPurpose.Split, correlationPrefix ?? "");
                var llm = client ?? new LlmRouter(settings, paths);
                var splitter = new LlmSplitter(callLog?.Observe(llm) ?? llm, route, format, options, prompt, budget);
                foreach (var group in groups)
                    if (options.LlmSplitMinLength > 0 && SplitGroup.Length(group.Text) <= options.LlmSplitMinLength &&
                        new DpSplitter(tokens, group, options).Duration(group.Span) <= options.MaxDurationMs)
                        shortGroups.Add(group.Id);
                var jobs = LlmSplitter.Batches(groups.Where(g => !shortGroups.Contains(g.Id))).ToArray();
                batches = new BatchDecision[jobs.Length];
                int finished = 0;
                await Parallel.ForEachAsync(Enumerable.Range(0, jobs.Length), new ParallelOptions
                {
                    CancellationToken = ct,
                    MaxDegreeOfParallelism = Math.Max(1, settings.LlmMaxConcurrency)
                }, async (index, token) =>
                {
                    string path = Path.Combine(paths.DirectoryPath, "split", hash, $"{index:D4}.json");
                    if (!evaluation && !force && File.Exists(path))
                    {
                        try
                        {
                            var saved = await AtomicJson.ReadAsync(path, SplitJson.Default.BatchDecision, token);
                            if (saved.CacheGeneration == project.SegmentationCacheGeneration && CacheMatches(saved, jobs[index], format))
                            {
                                batches[index] = saved;
                                BatchProgress?.Invoke(Interlocked.Increment(ref finished), jobs.Length);
                                return;
                            }
                        }
                        catch (JsonException) { /* 重算损坏的批次。 */ }
                    }
                    batches[index] = await splitter.RunAsync(jobs[index], token, correlationPrefix);
                    if (!evaluation)
                    {
                        var entry = batches[index] with { CacheGeneration = project.SegmentationCacheGeneration };
                        await AtomicJson.WriteAsync(path, entry, SplitJson.Default.BatchDecision, CancellationToken.None);
                    }
                    BatchProgress?.Invoke(Interlocked.Increment(ref finished), jobs.Length);
                });
            }
            var choices = batches.SelectMany(b => b.Groups).ToDictionary(g => g.Id);
            var before = new List<Cue>();
            var cues = new List<Cue>();
            foreach (var group in groups)
            {
                ct.ThrowIfCancellationRequested();
                var dp = new DpSplitter(tokens, group, options);
                var pieces = new List<TokenSpan>();
                int start = group.Span.Start;
                foreach (int end in (choices.GetValueOrDefault(group.Id)?.Cuts ?? []).Append(group.Span.End))
                {
                    var span = new TokenSpan(start, end);
                    before.Add(MakeCue(before.Count + 1, span));
                    if (shortGroups.Contains(group.Id) && SplitGroup.Length(group.Text) <= options.SourceHardLimit)
                        pieces.Add(span);
                    else
                        pieces.AddRange(dp.Split(span));
                    start = end;
                }
                dp.MergeShort(pieces);
                foreach (var piece in pieces) cues.Add(MakeCue(cues.Count + 1, piece));

                Cue MakeCue(int id, TokenSpan s) => new()
                {
                    Id = id,
                    TokenStart = s.Start,
                    TokenEnd = s.End,
                    StartMs = tokens[s.Start].StartMs,
                    EndMs = tokens[s.Start].StartMs + dp.Duration(s),
                    Source = group.Slice(s.Start, s.End),
                    Speaker = tokens[s.Start].Speaker
                };
            }
            TimingPolisher.Polish(cues, tokens, vad, project.Media, options);
            var windows = groups.Select(g => new GroupWindow(g.Span.Start,
                tokens[g.Span.Start].StartMs + project.Media.AudioOffsetMs,
                (tokens[g.Span.End - 1].EndMs ?? tokens[g.Span.End - 1].StartMs) + project.Media.AudioOffsetMs)).ToArray();
            var forced = windows.Select(w => w.TokenStart).ToHashSet();
            var added = cues.Where(c => !forced.Contains(c.TokenStart))
                .Select(c => tokens[c.TokenStart].StartMs + project.Media.AudioOffsetMs).ToArray();
            var result = new SplitResult(cues.ToArray(), before.ToArray(), batches, windows, added);
            if (!evaluation)
            {
                await store.WriteCuesAsync(project, result.Cues, latest =>
                {
                    var previous = latest.GroupBy(c => (c.TokenStart, c.TokenEnd, c.Source))
                        .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.First());
                    foreach (var cue in result.Cues)
                    {
                        if (!previous.TryGetValue((cue.TokenStart, cue.TokenEnd, cue.Source), out var old)) continue;
                        cue.Translation = old.Translation;
                        cue.Annotation = old.Annotation;
                        cue.SourceFix = old.SourceFix;
                        cue.ReviewNote = old.ReviewNote;
                        cue.NoteWithoutKana = old.NoteWithoutKana;
                        cue.Flags |= old.Flags & (CueFlags.Edited | CueFlags.NeedsReview | CueFlags.IncompleteTranslation);
                        Translator.UpdateFlags(cue, options);
                    }
                    return result.Cues;
                }, ct);
                project.EditorChangedIds = [];
                await SetState(StageStatus.Done, ct);
            }
            return result;
        }
        catch (Exception ex)
        {
            if (!evaluation) await SetState(ex is OperationCanceledException ? StageStatus.Pending : StageStatus.Failed,
                CancellationToken.None, ex is OperationCanceledException ? null : ex.GetType().Name);
            throw;
        }
        Task SetState(StageStatus status, CancellationToken token, string? error = null)
        {
            project.Stages[StageName.Segment] = new(status, DateTimeOffset.UtcNow, hash, error);
            return store.SaveLockedAsync(project, token);
        }
    }
    internal static async Task<Cue[]> ReadMergeSourceAsync(ProjectPaths paths, CancellationToken ct)
    {
        if (!File.Exists(paths.Cues)) return [];
        try
        {
            var previous = await AtomicJson.ReadAsync(paths.Cues, V2sJsonContext.Default.CueArray, ct);
            if (previous.Any(c => c?.Source == null)) throw new InvalidDataException(Messages.CorruptCuesBeforeSegmentation);
            return previous;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(Messages.CorruptCuesBeforeSegmentation, ex);
        }
    }

    private static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    internal static SplitInputs Inputs(Token[] tokens, VadResult vad, SegmentationOptions options, string? prompt,
        LlmRoute route, SplitFormat format, SplitGroup[] groups, MediaInfo media)
    {
        return new SplitInputs(Hash(JsonSerializer.SerializeToUtf8Bytes(tokens, V2sJsonContext.Default.TokenArray)),
            Hash(JsonSerializer.SerializeToUtf8Bytes(vad, SttJsonContext.Default.VadResult)),
            new(options.SourceSoftLimit, options.SourceHardLimit, options.MinDurationMs, options.MaxDurationMs,
                options.PreSplitPauseMs, options.SentenceEndPauseMs, options.StartLeadMs, options.MinGapFrames, options.ChainingThresholdMs,
                prompt == null ? null : options.LlmSplitMinLength),
            prompt == null ? null : new SplitModelInputs(route, format, Hash(Encoding.UTF8.GetBytes(prompt))),
            BoundaryHash(groups), media, 5);
    }

    internal static string InputHash(SplitInputs inputs) => Hash(JsonSerializer.SerializeToUtf8Bytes(inputs, SplitJson.Default.SplitInputs));

    internal static SplitGroup[] Groups(Token[] tokens, SegmentationOptions options)
    {
        var breaker = new WordBreaker();
        return PreSplitter.Groups(tokens, options).Select((s, i) => new SplitGroup(i + 1, s, tokens, breaker)).ToArray();
    }

    internal static bool IsCurrent(StageState? state, ProjectPaths paths, string hash, SplitInputs inputs, Preset preset, SegmentationOptions options) =>
        state?.Status == StageStatus.Done && File.Exists(paths.Cues) &&
        (state.InputHash == hash || MatchesV4(state.InputHash, inputs, preset, options));

    private static bool MatchesV4(string? hash, SplitInputs inputs, Preset preset, SegmentationOptions options)
    {
        var old = new SplitInputsV4(inputs.Tokens, inputs.Vad, preset, options, inputs.Model, inputs.BoundaryHash, inputs.Media, 4);
        bool Matches(SplitInputsV4 value) => Hash(JsonSerializer.SerializeToUtf8Bytes(value, SplitJson.Default.SplitInputsV4)) == hash;
        return Matches(old) || Matches(old with { Options = options with { NormalizeChinesePunctuation = !options.NormalizeChinesePunctuation } });
    }

    // 每个 token 边界的质量决定候选及其编号；分隔符保留强制组界。
    internal static string BoundaryHash(SplitGroup[] groups) =>
        Hash(groups.SelectMany(g => g.Quality.Select(q => (byte)q).Append(byte.MaxValue)).ToArray());

    private static bool CacheMatches(BatchDecision batch, SplitGroup[] groups, SplitFormat format)
    {
        if (batch.Groups?.Length != groups.Length) return false;
        for (int i = 0; i < groups.Length; i++)
        {
            var group = groups[i];
            var row = batch.Groups[i];
            if (row?.Id != group.Id || row.Cuts is null) return false;
            int previous = group.Span.Start;
            foreach (int cut in row.Cuts)
            {
                if (cut <= previous || cut >= group.Span.End || format == SplitFormat.Ids &&
                    Array.BinarySearch(group.Candidates, cut - group.Span.Start) < 0) return false;
                previous = cut;
            }
        }
        return true;
    }
}
