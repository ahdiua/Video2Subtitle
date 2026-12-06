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

namespace Video2Subtitle.Core.Segmentation;

internal sealed record SplitModelInputs(LlmRoute Route, SplitFormat Format, string PromptHash);
internal sealed record SplitInputs(string Tokens, string Vad, Preset Preset, SegmentationOptions Options,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SplitModelInputs? Model,
    string BoundaryHash, MediaInfo Media, int Version);

public sealed record GroupWindow(int TokenStart, long StartMs, long EndMs);
public sealed record SplitResult(Cue[] Cues, Cue[] BeforeDp, BatchDecision[] Batches, GroupWindow[] Windows,
    long[] AddedBoundaryStarts, bool Skipped = false);

public sealed class ProjectSegmentation(ProjectStore store, AppSettings settings, ILlmClient? client = null)
{
    internal Func<SplitFormat, string> LoadPrompt { get; init; } = LlmSplitter.LoadPrompt;

    public async Task<SplitResult> RunAsync(string video, Preset? preset, bool noLlm, SplitFormat format,
        bool force, CancellationToken ct, bool evaluation = false, LlmRoute? routeOverride = null,
        LlmCostBudget? budget = null, string? correlationPrefix = null)
    {
        var file = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(file.FullName, file.Length);
        using var lease = ProjectStore.Lock(paths);
        var project = await store.OpenAsync(file, paths, ct);
        if (project.Stages.GetValueOrDefault(StageName.Transcribe)?.Status != StageStatus.Done)
            throw new InvalidOperationException("请先完成转写。");
        var selected = preset ?? project.Options.Preset;
        var options = selected == Preset.Anime ? settings.Anime : settings.Lecture;
        if (options.SourceSoftLimit < 1 || options.SourceHardLimit < options.SourceSoftLimit ||
            options.MinDurationMs < 1 || options.MaxDurationMs < options.MinDurationMs || options.MinGapFrames < 0 ||
            options.StartLeadMs < 0) throw new ArgumentException("断句参数无效。");
        var route = routeOverride ?? project.Options.Split;
        var tokens = await store.ReadTokensAsync(project, ct);
        var vad = await AtomicJson.ReadAsync(paths.Vad, SttJsonContext.Default.VadResult, ct);
        if (!vad.IsComplete()) throw new InvalidDataException("VAD 缓存不完整。");
        var breaker = new WordBreaker();
        var groups = PreSplitter.Groups(tokens, options).Select((s, i) => new SplitGroup(i + 1, s, tokens, breaker)).ToArray();
        string? prompt = noLlm ? null : LoadPrompt(format);
        var inputs = new SplitInputs(Hash(JsonSerializer.SerializeToUtf8Bytes(tokens, V2sJsonContext.Default.TokenArray)),
            Hash(JsonSerializer.SerializeToUtf8Bytes(vad, SttJsonContext.Default.VadResult)), selected, options,
            prompt == null ? null : new SplitModelInputs(route, format, Hash(Encoding.UTF8.GetBytes(prompt))),
            BoundaryHash(groups), project.Media, 3);
        string hash = Hash(JsonSerializer.SerializeToUtf8Bytes(inputs, SplitJson.Default.SplitInputs));
        var state = project.Stages.GetValueOrDefault(StageName.Segment);
        if (!evaluation && !force && state?.Status == StageStatus.Done && state.InputHash == hash && File.Exists(paths.Cues))
            return new(await store.ReadCuesAsync(project, ct), [], [], [], [], true);

        if (!evaluation)
        {
            project.Options = project.Options with { Preset = selected };
            foreach (var later in Enum.GetValues<StageName>().Where(s => s > StageName.Segment))
                project.Stages[later] = new(StageStatus.Pending, DateTimeOffset.UtcNow);
            await SetState(StageStatus.Running, ct);
        }
        try
        {
            BatchDecision[] batches = [];
            if (!noLlm)
            {
                var splitter = new LlmSplitter(client ?? new LlmRouter(settings, paths), route, format, options, prompt, budget);
                var jobs = LlmSplitter.Batches(groups).ToArray();
                batches = new BatchDecision[jobs.Length];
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
                            if (CacheMatches(saved, jobs[index], format))
                            {
                                batches[index] = saved;
                                return;
                            }
                        }
                        catch (JsonException) { /* 重算损坏的批次。 */ }
                    }
                    batches[index] = await splitter.RunAsync(jobs[index], token, correlationPrefix);
                    if (!evaluation) await AtomicJson.WriteAsync(path, batches[index], SplitJson.Default.BatchDecision, CancellationToken.None);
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
                await store.WriteCuesAsync(project, result.Cues, ct);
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
    private static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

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
