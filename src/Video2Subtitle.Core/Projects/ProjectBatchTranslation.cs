using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;
using Video2Subtitle.Core.Workspace;

namespace Video2Subtitle.Core.Projects;

public sealed record BatchTranslationResult(VertexBatchStatus? Job, Cue[]? Cues, int DiscardedSourceFixes, bool Skipped);

public sealed partial class ProjectTranslation
{
    internal BatchCloudHttp? BatchHttp { get; init; }
    internal Func<TimeSpan, CancellationToken, Task> BatchDelay { get; init; } = Task.Delay;
    private BatchCloudHttp Cloud() => BatchHttp ?? new(BatchCloudHttp.Shared, new VertexCredentials(settings.Vertex).AccessAsync);

    public Task<BatchTranslationResult> RunBatchAsync(string video, bool noWait = false, bool force = false,
        LlmRoute? routeOverride = null, LlmCostBudget? budget = null, string? correlationPrefix = null,
        Action<string>? progress = null, CancellationToken ct = default, IProgress<PipelineProgress>? logProgress = null)
        => RunBatchCoreAsync(video, noWait, force, false, routeOverride, budget, correlationPrefix, progress, progress, ct, logProgress);

    public Task<BatchTranslationResult> ResumeMissingBatchAsync(string video, bool noWait = false, LlmRoute? routeOverride = null,
        LlmCostBudget? budget = null, string? correlationPrefix = null, Action<string>? progress = null, CancellationToken ct = default,
        IProgress<PipelineProgress>? logProgress = null)
        => RunBatchCoreAsync(video, noWait, false, true, routeOverride, budget, correlationPrefix, progress, progress, ct, logProgress);

    internal async Task<BatchTranslationResult> RunBatchCoreAsync(string video, bool noWait, bool force, bool resumeMissing,
        LlmRoute? routeOverride, LlmCostBudget? budget, string? correlationPrefix, Action<string>? progress, Action<string>? cloudProcessing,
        CancellationToken ct, IProgress<PipelineProgress>? logProgress = null)
    {
        budget ??= LlmCostBudget.FromLimits(null, settings.MaxCostPerRun);
        string correlation = correlationPrefix ?? Guid.NewGuid().ToString("N");
        var file = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(file.FullName, file.Length);
        string? waitingHash = null;
        bool recheck = false;
        while (true)
        {
            BatchTranslationResult result;
            using (await ProjectStore.LockAsync(paths, ct))
                result = await StepAsync();
            if (recheck) { recheck = false; continue; }
            if (result.Cues != null || noWait || result.Job?.State == "JOB_STATE_PAUSED") return result;
            cloudProcessing?.Invoke(Messages.ProcessingInTheCloud);
            await BatchDelay(TimeSpan.FromSeconds(settings.Vertex.BatchPollSeconds), ct);
        }

        async Task<BatchTranslationResult> StepAsync()
        {
            var project = await store.ReadSegmentedAsync(file, paths, ct);
            var recorded = project.Options.Translate;
            var request = ProjectRoutes.Request(settings, StageName.Translate, routeOverride);
            var timing = project.Options.Preset == Preset.Anime ? settings.Anime : settings.Lecture;
            string folder = Path.Combine(paths.DirectoryPath, "batch");
            var states = await ReadRunsAsync(folder, ct);
            var legacy = BatchReceiptCompatibility.Files(folder);
            if (resumeMissing && states.Length == 0)
                throw new InvalidOperationException(legacy.Length > 0 ? BatchReceiptCompatibility.Hint : Messages.NoVBatchHistoryIsAvailableToResume);
            var outstanding = states.Where(s => IsOutstanding(s.Run)).ToArray();
            var batch = ProjectOverview.BatchCollection(project, outstanding);
            bool collecting = waitingHash != null || batch.Waiting;
            var route = collecting ? batch.ReceiptRoute ?? recorded : request;
            if (!force && !resumeMissing && !collecting && outstanding.Length == 0 && File.Exists(paths.Bible) &&
                project.Stages.GetValueOrDefault(StageName.Translate)?.Status == StageStatus.Done)
            {
                var savedCues = await store.ReadCuesAsync(project, ct);
                var savedBible = await store.ReadBibleAsync(project, ct);
                var (_, _, analysisHash) = ProjectAnalysis.Inputs(project.Options.TargetLanguage, savedCues, project.Options.Analyze);
                if (project.PendingBibleHash == null && ProjectAnalysis.InspectExisting(project, savedBible, ref analysisHash, out _) &&
                    await MatchesInputsAsync(project, paths, savedCues, savedBible, recorded, timing, true, ct))
                {
                    if (savedCues.Any(IsMissing))
                    {
                        await using var callLog = LlmProgress.Start(settings, logProgress, paths.Llm, LlmPurpose.Translate, correlation);
                        var fill = await FillMissingAsync(project, savedCues, savedBible, route, budget, correlation, progress, callLog, ct);
                        return new(null, fill.Cues, fill.Batches.Sum(b => b.DiscardedSourceFixes), false);
                    }
                    var completed = states.FirstOrDefault(s => s.Run.Committed && s.Run.WriteHash == project.Stages[StageName.Translate].InputHash).Run;
                    return new(completed?.Rounds.LastOrDefault()?.Job, savedCues, completed?.Discarded ?? 0, true);
                }
            }
            settings.ResolveTranslationMode(true, false, route);
            var bucket = GcsPath.Parse(settings.Vertex.BatchBucket);
            string location = settings.Vertex.BatchLocation;
            VertexBatchClient.ValidateLocation(location);
            if (settings.Vertex.BatchPollSeconds < 1) throw new ArgumentException(Messages.VertexBatchPollSecondsMustBePositive);
            var cloud = Cloud();
            var jobs = new VertexBatchClient(cloud);
            var gcs = new GcsClient(cloud);
            var cues = await store.ReadCuesAsync(project, ct);
            if (cues.Select(c => c.Id).Distinct().Count() != cues.Length) throw new InvalidDataException(Messages.TheSubtitlesContainDuplicateIDs);
            var options = timing;
            if (options.TranslationLimit <= 0 || !double.IsFinite(options.CpsWarningThreshold) || options.CpsWarningThreshold <= 0)
                throw new ArgumentException(Messages.TranslationLengthAndReadingSpeedLimitsMustBe);
            bool fixedBible = resumeMissing || waitingHash != null || outstanding.Length != 0 || legacy.Length > 0 && !force;
            if (fixedBible && !File.Exists(paths.Bible))
                throw new InvalidOperationException(legacy.Length > 0 ? BatchReceiptCompatibility.Hint : Messages.TheReferenceRequiredToVerifyJobIdentityIs);
            var bible = fixedBible ? await store.ReadBibleAsync(project, ct) :
                (await new ProjectAnalysis(store, settings, client) { WebSearch = AnalyzeWebSearch }.RunLockedAsync(project, paths, cues, false, false,
                    null, budget, correlation, progress, null, ct, logProgress)).Bible;
            bool chinese = ChineseTextReview.IsChinese(project.Options.TargetLanguage);
            bool normalize = chinese && options.NormalizeChinesePunctuation;
            string template = TranslationText.Prompt(project.Options.Preset == Preset.Anime ? "anime" : "lecture");
            string system = RenderBatchPrompt(template, project.Options.TargetLanguage, bible, options.TranslationLimit, normalize);
            string Identity(Cue[] input) => CloudIdentity(input, system, route, ct);
            string currentHash = Identity(cues);
            string hash = currentHash;
            if (outstanding.Length == 1 && outstanding[0].Run.CloudHash != hash &&
                (outstanding[0].Run.AppliedCloudHash == hash || MatchesBeforeEdits(outstanding[0].Run, outstanding[0].Path, cues, Identity)))
                hash = outstanding[0].Run.Hash;
            foreach (var old in outstanding)
                if (old.Run.CloudHash != hash || outstanding.Length > 1)
                    throw new InvalidOperationException(UiCulture.Format(Messages.ThisProjectHasAnUnfinishedJobInspectCollect, old.Run.Rounds.LastOrDefault()?.Display));
            if (waitingHash != null && waitingHash != hash)
                throw new InvalidOperationException(Messages.TranslationInputsChangedWhileWaitingThePreviousResults);
            if (waitingHash == null)
            {
                if (chinese && ChineseTextReview.BibleFields(bible) is { Length: > 0 } fields)
                    progress?.Invoke(UiCulture.Format(Messages.CheckTheVideoReferenceForUnexpectedCharacters, string.Join(Messages.ListSeparator, fields)));
                foreach (var old in states.Where(s => s.Run.CloudHash != hash && !s.Run.Committed &&
                    s.Run.Rounds.LastOrDefault() is not { Cleaned: true, Job.Successful: false }))
                {
                    var previous = old.Run.Rounds.LastOrDefault();
                    string name = previous?.Job?.Name ?? previous?.Display ?? old.Run.RunId;
                    progress?.Invoke(UiCulture.Format(Messages.ThePreviousJobSInputsChangedItsResults, name));
                }
            }
            waitingHash = hash;
            var latest = outstanding.Length > 0 ? outstanding[0] : states.FirstOrDefault(s => s.Run.CloudHash == hash || s.Run.AppliedCloudHash == hash);
            var active = latest.Run;
            var legacyNames = legacy.Select(p => Path.GetFileName(p)!).ToArray();
            var legacyResult = force ? null : await VerifiedLegacyAsync(legacy, active, currentHash, ct);
            if (active == null && legacyResult != null)
            {
                if (resumeMissing) throw new InvalidOperationException(BatchReceiptCompatibility.Hint);
                progress?.Invoke(Messages.VerifiedTheCompletedEResultsAgainstTheLocal);
                string fingerprint = WriteFingerprint(hash, legacyResult.RunId, cues, options, chinese);
                if (project.Stages.GetValueOrDefault(StageName.Translate) is not { Status: StageStatus.Done } done ||
                    done.InputHash != fingerprint || cues.Any(IsMissing))
                {
                    cues = await WriteResultsAsync(project, cues, legacyResult, options, chinese, ct);
                    project.Options = ProjectRoutes.Record(project.Options, StageName.Translate, route);
                    project.InvalidateAfter(StageName.Translate);
                    project.Stages[StageName.Translate] = new(StageStatus.Done, DateTimeOffset.UtcNow, fingerprint)
                    { TranslationInputHash = CompletionHash(project, cues, bible, route, timing) };
                    project.UsedBible = new(bible, project.Stages[StageName.Translate].TranslationInputHash!);
                    project.PendingBibleTranslation = null;
                    project.LastFullTranslation = BatchLedger(legacyResult, states.Select(s => s.Run));
                    await store.SaveLockedAsync(project, CancellationToken.None);
                }
                return new(legacyResult.Rounds[^1].Job, cues, legacyResult.Discarded, true);
            }
            if (resumeMissing && active?.Rounds.LastOrDefault() is { Cleaned: false, Job.Terminal: false } polling)
                await BatchRoundRunner.RefreshAsync(jobs, latest.Path, active, polling, ct);
            if ((force || resumeMissing) && active?.Rounds.LastOrDefault() is { Cleaned: false, Job: { Terminal: true, Successful: false } } ended)
            {
                if (!ended.Collected)
                    await BatchRoundRunner.RefreshAsync(jobs, latest.Path, active, ended, ct);
                await new BatchOutputCollector(gcs, paths).CollectAndReportAsync(latest.Path, active, ended, correlation, settings, logProgress, ct);
            }
            var last = active?.Rounds.LastOrDefault();
            bool stopped = active?.StoppedLocally == true || last is { Cleaned: true, Job.Successful: false };
            if (active?.StoppedLocally == true && !force && !resumeMissing)
                throw new InvalidOperationException(Messages.LocalBatchProcessingCanceledUseBatchResumeMissing);
            bool hasPlaceholders = active?.Committed == true && cues.Any(c => !Translator.HasEditedTranslation(c) && !active.Accepted.ContainsKey(c.Id));
            bool inherit = !force && (last?.Abandoned == true || resumeMissing && (stopped || hasPlaceholders));
            if (resumeMissing && active == null) throw new InvalidOperationException(Messages.ThereIsNoResumableBatchJobForThe);
            string stateFile = latest.Path ?? "";
            if (active == null || inherit || force && (active.Committed || stopped))
            {
                settings.LlmPricing.TryGetValue(route.Model, out var price);
                if (price is not { Input: > 0, Output: > 0, BatchMultiplier: > 0, RegionalMultiplier: > 0 })
                {
                    if (budget.IsLimited) throw new LlmBudgetException(Messages.NoValidBatchPriceIsAvailableToVerify);
                    price = null;
                }
                var prior = inherit ? active : null;
                active = new() { FormatVersion = 2, CloudHash = hash, Hash = hash, RunId = Guid.NewGuid().ToString("N"), Bucket = bucket.ToString(),
                    Location = location, Route = route, Price = price, Started = DateTimeOffset.UtcNow,
                    Normalize = normalize, Chinese = chinese,
                    AnalysisCost = prior?.AnalysisCost ?? 0m,
                    UpstreamSpendByRun = prior?.UpstreamSpendByRun is { } totals ? new(totals) : [],
                    ContinuedFrom = prior?.RunId, Accepted = prior == null ? [] : new(prior.Accepted), Discarded = prior?.Discarded ?? 0,
                    KanaCandidates = prior?.KanaCandidates == null ? null : new(prior.KanaCandidates),
                    ReplacementRound = last?.Abandoned == true && inherit ? last.Number : null,
                    ConfirmedLegacyFiles = legacyNames,
                    InitialEdits = cues.Where(Translator.HasEditedTranslation).Select(c => new TranslatedLine(c.Id, c.Source, c.Translation)).ToArray(),
                    PriorKnownCost = prior == null ? 0 : prior.PriorKnownCost + prior.Rounds.Sum(r => r.KnownSpend),
                    PriorUnknownReserve = prior == null ? 0 : prior.PriorUnknownReserve + prior.Rounds.Sum(r => r.UnknownReserve),
                    PriorUnknownRows = prior == null ? 0 : prior.PriorUnknownRows + prior.Rounds.Sum(r => r.UnknownCostRows) };
                stateFile = Path.Combine(folder, "v2", $"translate-{hash}-{active.RunId}.json");
            }
            else if (force) active.ConfirmedLegacyFiles = legacyNames;
            if (hasPlaceholders && !inherit && !force) progress?.Invoke(Messages.SomeCuesFailedValidationAndRetainSourcePlaceholders);
            force = false; // 等待期间绝不因 --force 重建同一轮。
            resumeMissing = false;
            string writeHash = WriteFingerprint(hash, active.RunId, cues, options, chinese);
            active.WriteHash = writeHash;
            Task Save() => AtomicJson.WriteAsync(stateFile, active, BatchTranslationData.Json.TranslationBatchRun, CancellationToken.None);
            if (!active.Committed)
            {
                string runKey = correlationPrefix ?? budget.RunId;
                decimal upstream = budget.UpstreamSpent;
                var totals = active.UpstreamSpendByRun ??= [];
                decimal accounted = totals.GetValueOrDefault(runKey);
                if (upstream > accounted)
                {
                    // 已入账的批次由各轮收据计费。轮询、恢复和人工续译只补记上游账本的增量。
                    active.AnalysisCost += upstream - accounted;
                    totals[runKey] = upstream;
                    await Save();
                }
            }
            var stage = project.Stages.GetValueOrDefault(StageName.Translate);
            if (active.Committed && stage is { Status: StageStatus.Done } && stage.InputHash == writeHash &&
                !cues.Any(IsMissing))
                return new(active.Rounds.LastOrDefault()?.Job, cues, active.Discarded, true);
            async Task SetStage(StageStatus status, string? error = null)
            {
                project.Stages[StageName.Translate] = new(status, DateTimeOffset.UtcNow, writeHash, error);
                await store.SaveLockedAsync(project, CancellationToken.None);
            }
            if (stage?.Status != StageStatus.Running || stage.InputHash != writeHash)
            {
                if (!collecting) project.Options = ProjectRoutes.Record(project.Options, StageName.Translate, route);
                project.InvalidateAfter(StageName.Translate);
                await SetStage(StageStatus.Running);
            }
            try
            {
                var runner = new BatchRoundRunner(stateFile, active, jobs, gcs, paths, budget);
                var advance = active.Committed ? BatchAdvance.Ready : await runner.AdvanceAsync(cues,
                    token => store.ReadCuesAsync(project, token), system, correlation, noWait, progress, settings, logProgress, ct);
                var job = active.Rounds.LastOrDefault()?.Job;
                recheck = advance == BatchAdvance.Recheck;
                if (recheck)
                {
                    var latestCues = await store.ReadCuesAsync(project, ct);
                    // 只接纳收集期间的人工接管；其他原文、时长或次序的变动仍由下一步拒绝。
                    if (latestCues.Length == cues.Length && latestCues.Zip(cues).All(p => p.First.Id == p.Second.Id &&
                        (Translator.HasEditedTranslation(p.First) || !Translator.HasEditedTranslation(p.Second) &&
                            (p.First.Source, p.First.StartMs, p.First.EndMs) == (p.Second.Source, p.Second.StartMs, p.Second.EndMs))))
                    {
                        active.AppliedCloudHash = Identity(latestCues);
                        await Save();
                    }
                }
                if (advance != BatchAdvance.Ready) return new(job, null, active.Discarded, false);
                var committed = await WriteResultsAsync(project, cues, active, options, chinese, ct);
                if (project.Options.Translate != route)
                {
                    // 先修正旧清单，保证收据标为已收回后仍能恢复写回。
                    project.Options = ProjectRoutes.Record(project.Options, StageName.Translate, route);
                    await store.SaveLockedAsync(project, CancellationToken.None);
                }
                active.Committed = true;
                active.AppliedCloudHash = Identity(committed);
                await Save();
                project.Stages[StageName.Translate] = new(StageStatus.Done, DateTimeOffset.UtcNow, writeHash)
                { TranslationInputHash = CompletionHash(project, committed, bible, route, timing) };
                project.UsedBible = new(bible, project.Stages[StageName.Translate].TranslationInputHash!);
                project.PendingBibleTranslation = null;
                project.LastFullTranslation = BatchLedger(active, states.Select(s => s.Run));
                await store.SaveLockedAsync(project, CancellationToken.None);
                return new(job, committed, active.Discarded, false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await SetStage(StageStatus.Failed, ex is LlmBudgetException or BatchJobException or BatchOutputGapException ? ex.Message : ex.GetType().Name);
                throw;
            }
        }
    }


    internal static bool IsOutstanding(TranslationBatchRun run) => !run.Committed && !run.StoppedLocally &&
        run.Rounds.LastOrDefault() is not { Cleaned: true, Job.Successful: false };

    internal static string CloudIdentity(Cue[] cues, string system, LlmRoute route, CancellationToken ct) =>
        BatchTranslationData.CloudIdentity(route, BatchTranslationData.Requests(cues, system, route, 1).Select(r => r.Body), ct);

    internal static async Task<TranslationBatchRun?> VerifiedLegacyAsync(string[] files, TranslationBatchRun? active,
        string identity, CancellationToken ct)
    {
        TranslationBatchRun? latest = null;
        foreach (var path in files)
        {
            if (active?.ConfirmedLegacyFiles?.Contains(Path.GetFileName(path), StringComparer.Ordinal) == true) continue;
            var verified = await BatchReceiptCompatibility.CompletedAsync(path, identity, ct);
            if (latest == null || verified.Started > latest.Started) latest = verified;
        }
        return latest;
    }

    internal static string RenderBatchPrompt(string template, string language, FilmBible bible, int limit, bool normalize) =>
        RenderPrompt(template, language, bible, limit, normalize)
        + "\n这是独立的批量请求。previous 和 following 仅含原文，edited 为全片人工接管条目，仅供参考。";

    internal static TranslationLedger BatchLedger(TranslationBatchRun run, IEnumerable<TranslationBatchRun> history)
    {
        HashSet<string> visited = [], jobs = [];
        while (visited.Add(run.RunId))
        {
            jobs.UnionWith(run.Rounds.Select(r => r.Job?.Name).OfType<string>());
            if (run.ContinuedFrom == null) return new(null, jobs.ToArray());
            if (history.FirstOrDefault(r => r.RunId == run.ContinuedFrom) is not { } parent) break;
            run = parent;
        }
        return new(null, []);
    }

    internal static string WriteFingerprint(string hash, string runId, Cue[] cues, SegmentationOptions options, bool chinese)
    {
        var inputs = new BatchWriteInputs(hash, runId, cues.Select(c => new TranslationCueInput(c.Id, c.Source, c.StartMs, c.EndMs,
            Translator.HasEditedTranslation(c), Translator.HasEditedTranslation(c) ? c.Translation : null,
            Translator.HasEditedTranslation(c) ? c.SourceFix : null)).ToArray(), options.TranslationLimit, options.CpsWarningThreshold, chinese);
        return "batch-write-" + TranslationText.Hash(inputs, BatchTranslationData.Json.BatchWriteInputs);
    }

    private Task<Cue[]> WriteResultsAsync(Project project, Cue[] cues, TranslationBatchRun run, SegmentationOptions options,
        bool chinese, CancellationToken ct)
    {
        var originals = cues.ToDictionary(c => c.Id);
        return store.WriteCuesAsync(project, cues, disk =>
        {
            foreach (var cue in disk)
            {
                if (Translator.HasEditedTranslation(cue))
                {
                    if (chinese && ChineseTextReview.Suspicious(cue.Translation, cue.Source)) cue.Flags |= CueFlags.NeedsReview;
                    Translator.UpdateFlags(cue, options);
                    continue;
                }
                if (!originals.TryGetValue(cue.Id, out var src) || Translator.HasEditedTranslation(src) ||
                    (cue.Source, cue.StartMs, cue.EndMs) != (src.Source, src.StartMs, src.EndMs))
                    throw new InvalidOperationException(Messages.SubtitleInputsChangedRunBatchTranslationAgain);
                var line = run.Accepted.GetValueOrDefault(cue.Id) ?? run.KanaCandidates?.GetValueOrDefault(cue.Id) ??
                    new(cue.Id, cue.Source, null, true, IsPlaceholder: true);
                int discarded = 0;
                Translator.Apply(cue, Translator.ValidateLine(cue, line, chinese, ref discarded), options);
            }
            return disk;
        }, ct);
    }

    private static bool MatchesBeforeEdits(TranslationBatchRun run, string path, Cue[] cues, Func<Cue[], string> identity)
    {
        var edits = run.InitialEdits;
        if (edits == null && run.Rounds.FirstOrDefault() is { } first)
        {
            string input = Path.Combine(BatchTranslationData.RoundDir(path, first), "input.jsonl");
            if (File.Exists(input) && File.ReadLines(input).FirstOrDefault() is { } line)
                edits = BatchTranslationData.ReadUserBatch(line).Edited;
        }
        if (edits == null) return false;
        var byId = edits.ToDictionary(e => e.Id);
        if (byId.Keys.Except(cues.Where(Translator.HasEditedTranslation).Select(c => c.Id)).Any()) return false;
        return identity(cues.Select(c => byId.TryGetValue(c.Id, out var e) ? c with { Translation = e.Zh } :
            c with { Flags = c.Flags & ~CueFlags.Edited }).ToArray()) == run.CloudHash;
    }

    internal static async Task<(string Path, TranslationBatchRun Run)[]> ReadRunsAsync(string folder, CancellationToken ct)
    {
        if (!Directory.Exists(folder)) return [];
        List<(string Path, TranslationBatchRun Run)> states = [];
        var current = Path.Combine(folder, "v2");
        if (!Directory.Exists(current)) return [];
        foreach (string path in Directory.EnumerateFiles(current, "translate-*.json"))
        {
            TranslationBatchRun run;
            try { run = await AtomicJson.ReadAsync(path, BatchTranslationData.Json.TranslationBatchRun, ct); }
            catch (System.Text.Json.JsonException ex)
            {
                throw new InvalidDataException(UiCulture.Format(Messages.CouldnTReadVStateSubmissionBlocked, Path.GetFileName(path)), ex);
            }
            if (run.FormatVersion != 2) throw new InvalidDataException(UiCulture.Format(Messages.CouldnTReadBatchStateVersionSubmissionBlocked, run.FormatVersion));
            if (Path.GetFileName(path) != $"translate-{run.Hash}-{run.RunId}.json")
                throw new InvalidDataException(Messages.BatchStateFilenameAndContentDoNotMatch);
            foreach (var round in run.Rounds)
            {
                var root = run.RoundRoot(round.Number);
                if (round.InputUri != root.Child("input.jsonl").ToString() || round.OutputUri != root.Child("output").ToString())
                    throw new InvalidDataException(Messages.TheGCSPathInTheBatchStateDoes);
            }
            if (run.CloudHash != run.Hash) throw new InvalidDataException(Messages.CloudIdentitiesInTheBatchStateDoNot);
            states.Add((path, run));
        }
        return states.OrderByDescending(s => s.Run.Started).ToArray();
    }

    public async Task<VertexBatchStatus[]> ManageBatchAsync(string video, bool cancel = false, string? jobName = null,
        Action<string>? progress = null, CancellationToken ct = default, IProgress<PipelineProgress>? logProgress = null)
    {
        var file = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(file.FullName, file.Length);
        if (!Directory.Exists(Path.Combine(paths.DirectoryPath, "batch"))) return [];
        using var lease = await ProjectStore.LockAsync(paths, ct);
        var states = await ReadRunsAsync(Path.Combine(paths.DirectoryPath, "batch"), ct);
        var cloud = Cloud();
        var jobs = new VertexBatchClient(cloud);
        List<VertexBatchStatus> found = [];
        bool targetIsV2 = jobName != null && states.Any(s => s.Run.Rounds.Any(r => r.Display == jobName || r.Job?.Name == jobName));
        foreach (string old in targetIsV2 ? [] : BatchReceiptCompatibility.Files(Path.Combine(paths.DirectoryPath, "batch")))
        {
            if (jobName == null) { progress?.Invoke(BatchReceiptCompatibility.Hint); continue; }
            var legacy = await BatchReceiptCompatibility.ReadAsync(old, ct);
            var target = legacy.Rounds.FirstOrDefault(r => r.Display == jobName || r.Job?.Name == jobName);
            if (target == null) continue;
            progress?.Invoke(BatchReceiptCompatibility.Hint);
            if (target.Job == null) throw new InvalidOperationException(Messages.TheOldManifestLacksAConfirmedJobName);
            var status = await jobs.GetAsync(target.Job, legacy.Location, ct);
            if (cancel && !status.Terminal && status.State != "JOB_STATE_CANCELLING")
            {
                await jobs.CancelAsync(status.Name, legacy.Location, ct);
                status = await jobs.GetAsync(status, legacy.Location, ct);
            }
            found.Add(status);
            progress?.Invoke(UiCulture.Format(Messages.SucceededFailed, status.Name, status.State, status.Succeeded, status.Failed));
        }
        foreach (var (path, run) in states.Where(s => !s.Run.Committed))
        {
            var round = run.Rounds.LastOrDefault();
            if (round == null || jobName != null && round.Job?.Name != jobName && round.Display != jobName) continue;
            if (jobName == null && round is { Cleaned: true, Job.Successful: false }) continue;
            if (round.Job == null && round.Creating) round.Job = await jobs.FindAsync(round.Display, run.Location, ct);
            if (round.Job == null)
            {
                if (cancel && !round.Creating)
                {
                    if (round.InputGeneration != null) await new GcsClient(cloud).DeleteAsync(GcsPath.Parse(round.InputUri), round.InputGeneration, ct);
                    round.Submitted = run.Started;
                    round.Job = new(round.Display, "JOB_STATE_CANCELLED", 0, 0);
                    round.Cleaned = round.Collected = true;
                }
                else
                {
                    progress?.Invoke(round.Creating ? VertexBatchClient.AbandonHint(round.Display) : UiCulture.Format(Messages.JobHasNotBeenSubmitted, round.Display));
                    continue;
                }
            }
            if (!round.Job.Terminal || !round.Collected && (cancel || !round.Job.HasCompletionStats))
            {
                await BatchRoundRunner.RefreshAsync(jobs, path, run, round, ct);
                if (cancel && !round.Job.Terminal && round.Job.State != "JOB_STATE_CANCELLING")
                {
                    await jobs.CancelAsync(round.Job.Name, run.Location, ct);
                    await BatchRoundRunner.RefreshAsync(jobs, path, run, round, ct);
                }
            }
            await AtomicJson.WriteAsync(path, run, BatchTranslationData.Json.TranslationBatchRun, ct);
            found.Add(round.Job);
            progress?.Invoke(BatchRoundRunner.Describe(round));
            if (cancel && round.Job.Terminal && !round.Cleaned)
                await new BatchOutputCollector(new(cloud), paths).CollectAndReportAsync(path, run, round, run.RunId, settings, logProgress, ct);
            if (cancel && round.Job.Successful && round.Cleaned)
            {
                run.StoppedLocally = true;
                await AtomicJson.WriteAsync(path, run, BatchTranslationData.Json.TranslationBatchRun, CancellationToken.None);
            }
            if ((run.StoppedLocally || !round.Job.Successful) && round.Job.Terminal && File.Exists(paths.Manifest) &&
                ReferenceEquals(states.First(s => (s.Run.CloudHash ?? s.Run.Hash) == (run.CloudHash ?? run.Hash)).Run, run))
            {
                var project = await AtomicJson.ReadAsync(paths.Manifest, V2sJsonContext.Default.Project, ct);
                if (project.Stages.GetValueOrDefault(StageName.Translate)?.InputHash == (run.WriteHash ?? run.Hash))
                {
                    project.Stages[StageName.Translate] = new(StageStatus.Failed, DateTimeOffset.UtcNow, run.WriteHash ?? run.Hash,
                        run.StoppedLocally ? Messages.LocalBatchResumptionCanceled : new BatchJobException(round.Job).Message);
                    await store.SaveLockedAsync(project, ct);
                }
            }
        }
        return found.ToArray();
    }

    public async Task AbandonBatchAsync(string video, string display, bool confirmedAbsent, Action<string>? progress = null,
        CancellationToken ct = default)
    {
        if (!confirmedAbsent || string.IsNullOrWhiteSpace(display))
            throw new ArgumentException(Messages.VerifyInTheVertexConsoleThatNoJob);
        var file = ProjectStore.SourceFile(video);
        var paths = store.GetPaths(file.FullName, file.Length);
        using var lease = await ProjectStore.LockAsync(paths, ct);
        var states = await ReadRunsAsync(Path.Combine(paths.DirectoryPath, "batch"), ct);
        var (path, run) = states.SingleOrDefault(s => s.Run.Rounds.LastOrDefault()?.Display == display);
        if (run == null && BatchReceiptCompatibility.Files(Path.Combine(paths.DirectoryPath, "batch")).Length > 0)
            throw new InvalidOperationException(BatchReceiptCompatibility.Hint);
        var round = run?.Rounds.LastOrDefault();
        if (round?.Abandoned == true) { progress?.Invoke(UiCulture.Format(Messages.RoundWasAbandoned, display)); return; }
        if (round == null || run == null || run.Committed || !round.Creating || round.Job != null)
            throw new InvalidOperationException(Messages.OnlyARoundWithTheSpecifiedDisplayName);
        if (round.InputGeneration != null)
            await new GcsClient(Cloud()).DeleteAsync(GcsPath.Parse(round.InputUri), round.InputGeneration, ct);
        else if (round.Uploaded) progress?.Invoke(Messages.TheOldInputLacksAnUploadGenerationThe);
        round.Job = new(round.Display, "LOCAL_ABANDONED", 0, 0);
        round.Collected = round.Cleaned = round.Abandoned = true;
        round.KnownCost = round.Cost = 0;
        await AtomicJson.WriteAsync(path, run, BatchTranslationData.Json.TranslationBatchRun, CancellationToken.None);
        if (File.Exists(paths.Manifest) && ReferenceEquals(states.First(s => (s.Run.CloudHash ?? s.Run.Hash) == (run.CloudHash ?? run.Hash)).Run, run))
        {
            var project = await AtomicJson.ReadAsync(paths.Manifest, V2sJsonContext.Default.Project, ct);
            var state = project.Stages.GetValueOrDefault(StageName.Translate);
            if (state?.InputHash == (run.WriteHash ?? run.Hash))
            {
                project.Stages[StageName.Translate] = new(StageStatus.Pending, DateTimeOffset.UtcNow, state.InputHash);
                await store.SaveLockedAsync(project, CancellationToken.None);
            }
        }
        progress?.Invoke(UiCulture.Format(Messages.AbandonedRunTranslateBatchAgainToResume, display));
    }
}
