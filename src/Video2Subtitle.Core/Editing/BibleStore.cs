using System.Security.Cryptography;
using System.Text.Json;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Translation;

namespace Video2Subtitle.Core.Editing;

public sealed record BibleImpact(bool Dirty, bool WholeFilm, int[] Ids, int Edited)
{
    public string Text => !Dirty ? Messages.TranslationsUseTheCurrentReference :
        UiCulture.Format(WholeFilm ? Messages.WholeFilmImpact : Messages.AffectedCuesManuallyEdited, Ids.Length, Edited);
}

public sealed record BibleDocument(Project Project, FilmBible? Bible, BibleReference? Used, Cue[] Cues,
    string FileHash, string CuesHash, bool BaselineMatches, decimal? Estimate)
{
    public AnalysisStamp? LastLoggedAnalysis { get; init; }
    public BibleImpact Impact(FilmBible draft) => BibleStore.Compare(Used?.Bible, draft, Cues);
}

public sealed class BibleStore(ProjectStore store, AppSettings settings)
{
    internal static string Digest(FilmBible bible) => TranslationText.Hash(bible, V2sJsonContext.Default.FilmBible);
    public static bool IsManual(Project p, FilmBible bible) => Digest(bible) != p.GeneratedBibleHash;

    public static BibleImpact Compare(FilmBible? used, FilmBible draft, Cue[] cues)
    {
        bool dirty = used == null || Digest(used) != Digest(draft);
        bool whole = used == null || used.Synopsis != draft.Synopsis || used.Tone != draft.Tone;
        HashSet<string> sources = [], targets = [];
        if (!whole && dirty)
        {
            Changes(used!.Characters, draft.Characters, c => c.Source, c => c.Target);
            Changes(used.Terms, draft.Terms, t => t.Source, t => t.Target);
        }
        var affected = cues.Where(c => whole || sources.Any(s => c.Source.Contains(s, StringComparison.Ordinal)) ||
            targets.Any(t => c.Translation?.Contains(t, StringComparison.Ordinal) == true)).ToArray();
        return new(dirty, whole, affected.Select(c => c.Id).ToArray(), affected.Count(c => c.Flags.HasFlag(CueFlags.Edited)));

        void Changes<T>(T[] before, T[] after, Func<T, string> source, Func<T, string> target)
        {
            foreach (var (key, old, _) in Differences(before, after, source))
            {
                if (!string.IsNullOrWhiteSpace(key)) sources.Add(key);
                foreach (var row in old)
                    if (!string.IsNullOrWhiteSpace(target(row))) targets.Add(target(row));
            }
        }
    }

    private static IEnumerable<(string Key, T[] Before, T[] After)> Differences<T>(T[] before, T[] after, Func<T, string> source)
    {
        var old = before.ToLookup(source, StringComparer.Ordinal);
        var next = after.ToLookup(source, StringComparer.Ordinal);
        foreach (string key in old.Select(g => g.Key).Union(next.Select(g => g.Key)))
            if (!old[key].SequenceEqual(next[key])) yield return (key, old[key].ToArray(), next[key].ToArray());
    }

    internal static string RevisionFeedback(FilmBible? used, FilmBible draft, string? userFeedback)
    {
        List<string> notes = [];
        if (used != null)
        {
            if (used.Synopsis != draft.Synopsis) notes.Add("剧情概要已更新，请按当前概要理解剧情。");
            if (used.Tone != draft.Tone) notes.Add("基调已更新，请采用当前基调。");
            Describe("角色", Differences(used.Characters, draft.Characters, c => c.Source), c => c.Target,
                c => string.Join("，", new[] { c.Gender, c.Notes }.Where(s => !string.IsNullOrWhiteSpace(s))));
            Describe("术语", Differences(used.Terms, draft.Terms, t => t.Source), t => t.Target, t => t.Note ?? "");
        }
        else notes.Add("没有可核实的旧参考，请按当前角色表和术语表统一译名。");
        if (notes.Count > 0) notes.Add("请一律使用当前参考中的新译名；若概要、上下文或现有译文残留旧译名，以新译名为准。");
        if (userFeedback != null) notes.Add(userFeedback);
        return string.Join("\n", notes);

        void Describe<T>(string kind, IEnumerable<(string Key, T[] Before, T[] After)> changes, Func<T, string> target, Func<T, string> detail)
        {
            string Entries(T[] rows) => string.Join("、", rows.Select(x => $"「{target(x)}」" + (detail(x) is { Length: > 0 } d ? $"（{d}）" : "")));
            foreach (var (key, before, after) in changes)
                notes.Add(before.Length == 0 ? $"新增{kind}：{key} 使用 {Entries(after)}。" :
                    after.Length == 0 ? $"删除{kind}：{key} 原为 {Entries(before)}，取消该项约定。" :
                    $"{kind}{(before.Select(target).SequenceEqual(after.Select(target)) ? "资料" : "译名")}有改动：{key} 由 {Entries(before)} 改为 {Entries(after)}。");
        }
    }

    public async Task<BibleDocument> LoadAsync(Project opened, CancellationToken ct)
    {
        var paths = store.GetPaths(opened);
        var p = await store.ReadManifestAsync(paths, opened.VideoPath, false, ct);
        var cues = File.Exists(paths.Cues) ? await store.ReadCuesAsync(p, ct) : [];
        FilmBible? bible = null;
        string hash = "";
        if (File.Exists(paths.Bible))
        {
            var bytes = await File.ReadAllBytesAsync(paths.Bible, ct);
            hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            bible = JsonSerializer.Deserialize(bytes, V2sJsonContext.Default.FilmBible) ?? throw new InvalidDataException(Messages.TheVideoReferenceIsEmpty);
        }
        var timing = p.Options.Preset == Preset.Anime ? settings.Anime : settings.Lecture;
        var used = p.UsedBible;
        if (used == null && bible != null)
        {
            try
            {
                if (await ProjectTranslation.MatchesInputsAsync(p, paths, cues, bible, p.Options.Translate, timing, true, ct))
                    used = new(bible, ProjectTranslation.CompletionHash(p, cues, bible, p.Options.Translate, timing));
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or InvalidOperationException)
            { /* 缺少可核实的旧收据时，保留编辑能力并按全片计算影响。 */ }
        }
        bool matches = used != null && used.TranslationHash == ProjectTranslation.CompletionHash(p, cues, used.Bible, p.Options.Translate, timing);
        var ledger = p.LastFullTranslation;
        if (ledger == null && p.Stages.GetValueOrDefault(StageName.Translate)?.InputHash is { } writeHash &&
            writeHash.StartsWith("batch-write-", StringComparison.Ordinal))
        {
            ledger = new(null, []);
            try
            {
                var runs = await ProjectTranslation.ReadRunsAsync(Path.Combine(paths.DirectoryPath, "batch"), ct);
                if (runs.FirstOrDefault(s => s.Run.Committed && s.Run.WriteHash == writeHash).Run is { } verified)
                    ledger = ProjectTranslation.BatchLedger(verified, runs.Select(s => s.Run));
            }
            catch (InvalidDataException) { /* 旧批量任务不能核实时，估算结果为空。 */ }
        }
        var history = await ReadLedgerAsync(paths.Llm, ledger, ct);
        return new(p, bible, used, cues, hash, ProjectExport.CuesHash(cues), matches, history.Cost)
            { LastLoggedAnalysis = history.Analysis };
    }

    public async Task<string> SaveAsync(BibleDocument loaded, string expected, FilmBible draft, CancellationToken ct)
    {
        var paths = store.GetPaths(loaded.Project);
        using var lease = ProjectStore.Lock(paths);
        using var subtitles = await ProjectStore.LockCueFileAsync(paths, ct);
        if (!File.Exists(paths.Bible) || await EditorStore.FileHashAsync(paths.Bible, ct) != expected) throw Conflict();
        var p = await store.ReadManifestAsync(paths, loaded.Project.VideoPath, false, ct);
        if (p.Id != loaded.Project.Id) throw Conflict();
        var cues = File.Exists(paths.Cues) ? await store.ReadCuesAsync(p, ct) : [];
        var old = await store.ReadBibleAsync(p, ct);
        bool capturedBaseline = false;
        // 老项目在第一次人工编辑前保存已核实的旧参考。
        if (p.UsedBible == null && loaded.Used != null)
        {
            var timing = p.Options.Preset == Preset.Anime ? settings.Anime : settings.Lecture;
            if (await ProjectTranslation.MatchesInputsAsync(p, paths, cues, old, p.Options.Translate, timing, true, ct))
            {
                p.UsedBible = new(old, ProjectTranslation.CompletionHash(p, cues, old, p.Options.Translate, timing));
                capturedBaseline = true;
            }
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(draft, V2sJsonContext.Readable.FilmBible);
        string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string analysis = ProjectAnalysis.Inputs(p.Options.TargetLanguage, cues, p.Options.Analyze).Hash;
        string previous = analysis;
        bool oldCurrent = ProjectAnalysis.InspectExisting(p, old, ref previous, out _);
        ProjectAnalysis.InspectExisting(p, draft, ref analysis, out bool manual);
        if (manual || oldCurrent)
        {
            var time = p.Stages.GetValueOrDefault(StageName.Analyze)?.UpdatedUtc ?? DateTimeOffset.UtcNow;
            p.PendingBibleEdit = new(hash, new(StageStatus.Done, time, analysis));
        }
        if (p.PendingBibleEdit != null || capturedBaseline) await store.SaveLockedAsync(p, ct);
        await WriteReviewedAsync(paths.Bible, bytes, expected, ct);
        if (p.PendingBibleEdit is { } edit)
        {
            p.Stages[StageName.Analyze] = edit.Analysis;
            p.PendingBibleEdit = null;
            // 换入后提交已持久化；清单暂时不可写时，下次按摘要恢复。
            try { await store.SaveLockedAsync(p, CancellationToken.None); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return hash;
    }

    internal static async Task RecoverAsync(Project p, ProjectPaths paths, CancellationToken ct)
    {
        if (p.PendingBibleEdit is not { } edit) return;
        if (File.Exists(paths.Bible) && await EditorStore.FileHashAsync(paths.Bible, ct) == edit.FileHash)
            p.Stages[StageName.Analyze] = edit.Analysis;
        p.PendingBibleEdit = null;
    }

    internal static Task WriteReviewedAsync(string path, byte[] bytes, string expected, CancellationToken ct) =>
        AtomicJson.WriteFileAsync(path, stream => stream.WriteAsync(bytes, ct).AsTask(), temp =>
        {
            static string HashFile(string name)
            {
                using var input = File.OpenRead(name);
                return Convert.ToHexStringLower(SHA256.HashData(input));
            }
            if (expected.Length == 0)
            {
                try { File.Move(temp, path, false); }
                catch (IOException) when (File.Exists(path)) { throw Conflict(); }
                return;
            }
            if (!File.Exists(path) || HashFile(path) != expected) throw Conflict();
            string backup = path + ".conflict-" + Guid.NewGuid().ToString("N");
            try { File.Replace(temp, path, backup, ignoreMetadataErrors: true); }
            catch (FileNotFoundException) { throw Conflict(); }
            if (HashFile(backup) == expected) { File.Delete(backup); return; }
            // 复核与替换之间仍可能被非协作编辑器换掉。保留实际换下的文件。
            string installed = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (File.Exists(path) && HashFile(path) == installed)
            {
                string displaced = backup + "-later";
                File.Replace(backup, path, displaced, ignoreMetadataErrors: true);
                if (HashFile(displaced) == installed) File.Delete(displaced);
                else throw new EditorConflictException(UiCulture.Format(Messages.TheReferenceFileChangedRepeatedlyAnotherVersionWas, displaced));
                throw Conflict();
            }
            throw new EditorConflictException(UiCulture.Format(Messages.TheReferenceFileChangedRepeatedlyTheDisplacedExternal, backup));
        }, ct);

    internal static EditorConflictException Conflict() => new(Messages.TheReferenceWasEditedElsewhereReloadToContinue);

    internal static async Task<decimal?> EstimateAsync(string log, TranslationLedger? ledger, CancellationToken ct) =>
        (await ReadLedgerAsync(log, ledger, ct)).Cost;

    private static async Task<(decimal? Cost, AnalysisStamp? Analysis)> ReadLedgerAsync(string log, TranslationLedger? ledger, CancellationToken ct)
    {
        if (!File.Exists(log)) return (null, null);
        AnalysisStamp? analysis = null;
        Dictionary<string, decimal?> totals = [];
        HashSet<string> seenJobs = [];
        string? last = null;
        using var input = new StreamReader(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        while (await input.ReadLineAsync(ct) is string line)
        {
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); } catch (JsonException) { continue; }
            using (doc)
            {
                var row = doc.RootElement;
                if (!row.TryGetProperty("purpose", out var purpose) || !row.TryGetProperty("correlationId", out var id)) continue;
                string key = id.GetString() ?? "";
                if (purpose.GetString() == "analyze" && key.Contains("/analyze/", StringComparison.Ordinal) &&
                    row.TryGetProperty("result", out var result) && (result.GetString() == LlmCallLog.Completed ||
                        result.GetString() == "ok" && row.TryGetProperty("provider", out var provider) && provider.GetString() == "antigravity") &&
                    row.TryGetProperty("model", out var model) && model.GetString() is { Length: > 0 } name &&
                    row.TryGetProperty("time", out var time) && time.ValueKind == JsonValueKind.String && time.TryGetDateTimeOffset(out var started) &&
                    (analysis == null || started > analysis.Time))
                    analysis = new(started, name);
                if (purpose.GetString() != "translate") continue;
                string? job = row.TryGetProperty("jobName", out var j) ? j.GetString() : null;
                if (ledger != null)
                {
                    if (!(ledger.Prefix != null && key.StartsWith(ledger.Prefix, StringComparison.Ordinal)) &&
                        !(job != null && ledger.Jobs.Contains(job))) continue;
                    if (job != null) seenJobs.Add(job);
                    key = ledger.Prefix ?? ""; // 已核对的任务一起计入本次全片翻译。
                }
                else if (job != null) key = job;
                else
                {
                    int pos = key.LastIndexOf("/translate/", StringComparison.Ordinal);
                    if (pos < 0) continue;
                    key = key[..pos];
                }
                last = key;
                if (!totals.ContainsKey(key)) totals[key] = 0m;
                if (row.TryGetProperty("cost", out var cost) && cost.ValueKind == JsonValueKind.Number) totals[key] += cost.GetDecimal();
                else if (!row.TryGetProperty("httpStatus", out var status) || status.ValueKind != JsonValueKind.Number || status.GetInt32() < 400)
                    totals[key] = null;
            }
        }
        return (last == null || ledger != null && !seenJobs.IsSupersetOf(ledger.Jobs) ? null : totals[last], analysis);
    }
}
