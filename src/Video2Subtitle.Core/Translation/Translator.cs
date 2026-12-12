using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Translation;

public sealed record TranslationBatchResult(int FirstId, int Count, bool Cached, bool FirstPassValid, long LatencyMs)
{
    public int DiscardedSourceFixes { get; init; }
}
internal sealed record TranslationSegmentResult(TranslationBatchResult[] Batches, int Unfinished = 0, Exception? Failure = null);

internal sealed class Translator(ILlmClient client, LlmRoute route, string system, SegmentationOptions options,
    bool normalize, LlmCostBudget? budget, bool chineseTarget = true)
{
    internal const int SegmentCount = 4, BatchSize = 25;
    internal Action? BatchCompleted { get; init; }
    internal FullContextPrompt? FullContext { get; init; }

    private static string RenderUser(BatchInput input, string? prefix) =>
        prefix + JsonSerializer.Serialize(input, TranslationText.Json.BatchInput);

    private string BatchHash(string user) => BindEndpoint(TranslationText.Hash(system + "\0" + user));

    private string BindEndpoint(string hash) => route.Provider == LlmProvider.OpenAiCompatible
        ? TranslationText.Hash($"{route.Endpoint}\n{hash}") : hash;

    internal async Task<TranslationSegmentResult> TranslateSegmentAsync(Cue[] cues, int start, int end, TranslationBatchCache? cache,
        bool force, string correlationPrefix, CancellationToken ct)
    {
        List<TranslationBatchResult> batches = [];
        int batchSize = FullContext == null ? BatchSize : FullContextPrompt.BatchSizeFor(cues.Length);
        for (int offset = start; offset < end; offset += batchSize)
        {
            ct.ThrowIfCancellationRequested();
            int next = Math.Min(offset + batchSize, end);
            var batch = cues[offset..next];
            var pending = batch.Where(c => !HasEditedTranslation(c)).ToArray();
            string? prefix = FullContext?.Snapshot();
            var input = new BatchInput(prefix == null ? cues[Math.Max(start, offset - 6)..offset].Select(Context).ToArray() : [],
                pending.Select(Source).ToArray(), prefix == null ? cues[next..Math.Min(end, next + 4)].Select(Source).ToArray() : [],
                batch.Where(HasEditedTranslation).Select(Context).ToArray());
            var timer = Stopwatch.StartNew();
            // 上一批可能由缓存恢复或重新生成；只有实际提供的上下文一致才复用。
            string user = RenderUser(input, prefix);
            string inputHash = BatchHash(user);
            (CachedTranslation? saved, string? cachedPath) = !force && cache != null
                ? await cache.ReadAsync(offset, inputHash, prefix == null ? BindEndpoint(TranslationText.Hash(user)) : null, pending, ct)
                : (null, null);
            var lines = saved?.Lines;
            bool firstPass = saved?.FirstPassValid ?? true;
            int discarded = saved?.DiscardedSourceFixes ?? 0;
            string correlation = prefix == null ? $"{correlationPrefix}/translate/{offset}" : $"{correlationPrefix}/translate/full-context/{offset}";
            try
            {
                if (lines == null)
                    (lines, firstPass) = await TranslateBatchAsync(input, cues, start, end, offset, correlation, prefix, null, ct);
                else if (chineseTarget)
                {
                    var unreviewed = lines.Where(l => !l.KanaReview && !l.IsPlaceholder && ChineseTextReview.HasKana(l.Translation)).ToDictionary(l => l.Id);
                    if (unreviewed.Count > 0)
                    {
                        var retained = input.Items.Zip(lines).Where(pair => !unreviewed.ContainsKey(pair.First.Id))
                            .Select(pair => new TranslatedLine(pair.First.Id, pair.First.Src, pair.Second.Translation));
                        var repair = input with { Items = input.Items.Where(s => unreviewed.ContainsKey(s.Id)).ToArray(), Edited = [.. input.Edited, .. retained] };
                        var patched = await TranslateBatchAsync(repair, cues, start, end, offset, correlation, prefix, unreviewed, ct);
                        var fixes = patched.Lines.ToDictionary(l => l.Id);
                        lines = lines.Select(l => fixes.GetValueOrDefault(l.Id, l)).ToArray();
                        saved = null;
                        firstPass = false;
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsTransient(ex))
            {
                // 后续批依赖本批译文，留给下次续跑；其他段没有此依赖。
                return new(batches.ToArray(), (end - offset - 1) / batchSize + 1, ex);
            }
            bool changed = saved?.InputHash != inputHash;
            for (int i = 0; i < pending.Length; i++)
            {
                var cue = pending[i];
                var line = ValidateLine(cue, lines[i], chineseTarget, ref discarded);
                changed |= line != lines[i];
                lines[i] = line;
                Apply(cue, line, options);
            }
            if (cache != null)
            {
                string path = cache.PathFor(offset);
                var cleaned = new CachedTranslation(inputHash, lines, firstPass, discarded);
                if (changed && cachedPath != null && cachedPath != path)
                    await AtomicJson.WriteAsync(cachedPath, cleaned, TranslationText.Json.CachedTranslation, CancellationToken.None);
                if (changed || cachedPath != path)
                    await AtomicJson.WriteAsync(path, cleaned, TranslationText.Json.CachedTranslation, CancellationToken.None);
            }
            FullContext?.Append(batch, lines);
            batches.Add(new(batch[0].Id, pending.Length, saved != null, firstPass, timer.ElapsedMilliseconds)
                { DiscardedSourceFixes = discarded });
            BatchCompleted?.Invoke();
        }
        return new(batches.ToArray());
    }

    private static bool IsTransient(Exception ex) => ex is IOException or TimeoutException or OperationCanceledException ||
        ex is HttpRequestException http && (http.StatusCode is null || (int)http.StatusCode is 408 or 429 or >= 500);

    internal static SourceLine Source(Cue cue) => new(cue.Id, cue.Source, (cue.EndMs - cue.StartMs) / 1000m);
    internal static bool HasEditedTranslation(Cue cue) => cue.Flags.HasFlag(CueFlags.Edited);
    private static TranslatedLine Context(Cue cue) => new(cue.Id, cue.Source, cue.Translation);

    internal async Task<(TranslationBatchResult Batch, int[] FailedIds)> TranslateSelectionAsync(Cue[] cues, int offset, int end, string? hint,
        string correlation, TranslationBatchCache? staging, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        var items = cues[offset..end];
        var input = new BatchInput(cues[Math.Max(0, offset - 6)..offset].Select(Context).ToArray(),
            items.Select(c => Source(c) with { Current = c.Translation }).ToArray(),
            cues[end..Math.Min(end + 4, cues.Length)].Select(Source).ToArray(), [],
            hint);
        string user = RenderUser(input, null);
        string hash = BatchHash(user);
        var saved = staging == null ? null : (await staging.ReadAsync(offset, hash, BindEndpoint(TranslationText.Hash(user)), items, ct)).Batch;
        if (saved?.Lines.Any(line => line.IsPlaceholder) == true) saved = null;
        var (lines, firstPass) = saved != null ? (saved.Lines, saved.FirstPassValid) :
            await TranslateBatchAsync(input, cues, 0, cues.Length, offset, correlation, null, null, ct);
        var failed = lines.Where(line => line.IsPlaceholder).Select(line => line.Id).ToArray();
        if (staging != null && failed.Length != 0) throw new InvalidOperationException(Messages.SomeEntriesHaveNoValidTranslationGlossaryChanges);
        int discarded = saved?.DiscardedSourceFixes ?? 0;
        for (int i = 0; i < items.Length; i++)
        {
            // 重译失败时保留原行，后续批次也继续使用原有上下文。
            if (lines[i].IsPlaceholder) continue;
            lines[i] = ValidateLine(items[i], lines[i], chineseTarget, ref discarded);
            Apply(items[i], lines[i], options);
        }
        if (saved == null && staging != null)
            await AtomicJson.WriteAsync(staging.PathFor(offset), new(hash, lines, firstPass, discarded), TranslationText.Json.CachedTranslation, CancellationToken.None);
        return (new(items[0].Id, items.Length - failed.Length, saved != null, firstPass, timer.ElapsedMilliseconds)
            { DiscardedSourceFixes = discarded }, failed);
    }

    private async Task<(SavedLine[] Lines, bool FirstPass)> TranslateBatchAsync(BatchInput input, Cue[] cues, int start,
        int end, int offset, string correlation, string? prefix, Dictionary<int, SavedLine>? previousKana, CancellationToken ct)
    {
        Dictionary<int, SavedLine> accepted = [];
        var kana = previousKana ?? new Dictionary<int, SavedLine>();
        string? feedback = null;
        bool firstPass = true;
        SourceLine[] Pending() => input.Items.Where(i => !accepted.ContainsKey(i.Id)).ToArray();
        try
        {
            for (int attempt = 0; attempt <= 2 && accepted.Count < input.Items.Length; attempt++)
            {
                var translated = input.Items.Where(i => accepted.ContainsKey(i.Id))
                    .Select(i => new TranslatedLine(i.Id, i.Src, accepted[i.Id].Translation));
                bool valid = await Request(input with { Items = Pending(), Feedback = Feedback(feedback), Edited = [.. input.Edited, .. translated] });
                if (attempt == 0) firstPass = valid;
            }
            if (prefix != null)
            {
                foreach (var item in Pending())
                    await Request(input with { Items = [item], Feedback = SingleFeedback(item.Id) });
            }
            else
            {
                var wanted = input.Items.Select(row => row.Id).ToHashSet();
                for (int i = offset; i < Math.Min(end, offset + BatchSize); i++)
                {
                    var cue = cues[i];
                    if (!wanted.Contains(cue.Id) || accepted.ContainsKey(cue.Id)) continue;
                    // 本批还没有提交到 cues，优先从本轮已接受的答案取前文。
                    var previous = new List<TranslatedLine>();
                    for (int j = Math.Max(start, i - 6); j < i; j++)
                    {
                        var before = cues[j];
                        string? zh = j < offset || !wanted.Contains(before.Id) ? before.Translation : accepted.GetValueOrDefault(before.Id)?.Translation;
                        if (!string.IsNullOrWhiteSpace(zh)) previous.Add(new(before.Id, before.Source, zh));
                    }
                    var following = cues[(i + 1)..Math.Min(end, i + 5)].Select(Source).ToArray();
                    await Request(new(previous.ToArray(), [input.Items.Single(item => item.Id == cue.Id)], following, [], SingleFeedback(cue.Id)));
                }
            }
        }
        catch (LlmBlockedException)
        {
            firstPass = false;
            // 前几次成功的译文继续使用，本批剩余条目进入人工复核。
        }
        return (input.Items.Select(i => accepted.GetValueOrDefault(i.Id) ?? kana.GetValueOrDefault(i.Id) ??
            new(i.Id, i.Src, null, true, IsPlaceholder: true)).ToArray(), firstPass);

        string? SingleFeedback(int id) => Feedback($"请单独补译 id {id}，返回一条有效译文。");
        string? Feedback(string? retry) => input.Feedback == null ? retry :
            retry == null ? input.Feedback : input.Feedback + "\n" + retry;

        async Task<bool> Request(BatchInput payload)
        {
            ct.ThrowIfCancellationRequested();
            if (payload.Items.Any(s => kana.ContainsKey(s.Id)))
                payload = payload with { Feedback = string.IsNullOrEmpty(payload.Feedback) ? ChineseTextReview.KanaRetry :
                    payload.Feedback + "\n" + ChineseTextReview.KanaRetry };
            TranslationText.CheckBudget(budget, route);
            var request = new LlmRequest(route, system, RenderUser(payload, prefix),
                32768, LlmPurpose.Translate, correlation) { Budget = budget };
            TranslationItem[] rows;
            bool validFormat = true;
            try
            {
                var response = await client.GenerateJsonAsync(request, LlmSchema.TranslationItems, TranslationJson.Default.TranslationAnswer, ct);
                rows = response.Value.Items ?? [];
            }
            catch (LlmTruncatedException)
            {
                feedback = "上次输出被截断，请精简译文并返回完整 JSON。";
                return false;
            }
            catch (LlmFormatException ex)
            {
                rows = RecoverItems(ex.RawText);
                validFormat = false;
            }
            var invalid = AcceptRows(payload.Items, rows, normalize, accepted);
            bool formatExact = validFormat && invalid.Count == 0 && rows.Length == payload.Items.Length;
            bool retryKana = false;
            if (chineseTarget)
                foreach (var item in payload.Items)
                {
                    if (!accepted.TryGetValue(item.Id, out var line)) continue;
                    if (ChineseTextReview.HasKana(line.Translation) && kana.TryAdd(item.Id, line))
                    {
                        accepted.Remove(item.Id);
                        retryKana = true;
                    }
                    else kana.Remove(item.Id);
                }
            feedback = formatExact ? null : $"上次响应存在未知、缺失、重复、空译文或格式错误。待补 id：{string.Join("、", invalid)}。只返回本次 items，每个 id 恰好一次。";
            return formatExact && !retryKana;
        }
    }

    // 客户端的整体验证可能因一行缺字段失败，仍保留其他可独立解析的行。
    internal static TranslationItem[] RecoverItems(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("items", out var array) ||
                array.ValueKind != JsonValueKind.Array) return [];
            List<TranslationItem> rows = [];
            foreach (var row in array.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out var id) ||
                    id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out int number)) continue;
                string? zh = row.TryGetProperty("zh", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
                string? fix = null;
                if (row.TryGetProperty("src_fix", out var correction) && correction.ValueKind != JsonValueKind.Null)
                {
                    if (correction.ValueKind == JsonValueKind.String) fix = correction.GetString();
                    else fix = ""; // 修正字段类型不合法，保留合法译文并计入丢弃数。
                }
                rows.Add(new(number, zh, fix));
            }
            return rows.ToArray();
        }
        catch (JsonException) { return []; }
    }

    internal static List<int> AcceptRows(SourceLine[] items, TranslationItem[] rows, bool normalize, Dictionary<int, SavedLine> accepted)
    {
        var byId = rows.ToLookup(r => r?.Id);
        List<int> invalid = [];
        foreach (var item in items)
        {
            var matches = byId[item.Id].ToArray();
            if (matches.Length == 1 && matches[0].Zh is string zh && Format(zh, normalize) is { Length: > 0 } text)
            {
                string? fix = matches[0].SourceFix?.Trim();
                accepted.Add(item.Id, new(item.Id, text, fix, fix != null));
            }
            else invalid.Add(item.Id);
        }
        return invalid;
    }

    internal static SavedLine ValidateLine(Cue cue, SavedLine line, bool chinese, ref int discarded)
    {
        if (line.SourceFix is { } fix && !SourceFixValidator.IsPlausible(cue.Source, fix))
        {
            line = line with { SourceFix = null, NeedsReview = false };
            discarded++;
        }
        if (chinese && ChineseTextReview.HasKana(line.Translation)) return line with { NeedsReview = true, KanaReview = true };
        return chinese && ChineseTextReview.Suspicious(line.Translation, cue.Source) ? line with { NeedsReview = true } : line;
    }

    internal static void Apply(Cue cue, SavedLine line, SegmentationOptions options)
    {
        if (line.IsPlaceholder && cue.Flags.HasFlag(CueFlags.IncompleteTranslation)) return;
        cue.ReleaseForRetranslation();
        cue.Translation = line.Translation;
        cue.SourceFix = line.SourceFix;
        ChineseTextReview.SetKanaReview(cue, line.KanaReview);
        if (line.NeedsReview) cue.Flags |= CueFlags.NeedsReview;
        UpdateFlags(cue, options);
    }

    internal static string Format(string text, bool normalize)
    {
        if (!normalize || text.AsSpan().IndexOfAny('，', '。') < 0) return text.Trim();
        var result = new StringBuilder(text.Length);
        var quotes = new Stack<char>();
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quotes.TryPeek(out char closing) && c == closing) quotes.Pop();
            else if (c is '「' or '『' or '"' or '“')
                quotes.Push(c switch { '「' => '」', '『' => '』', '“' => '”', _ => '"' });
            else if (quotes.Count == 0 && c is '，' or '。')
            {
                while (result.Length > 0 && result[^1] is ' ' or '\t') result.Length--;
                result.Append(' ');
                while (i + 1 < text.Length && text[i + 1] is ' ' or '\t' or '，' or '。') i++;
                continue;
            }
            result.Append(c);
        }
        return result.ToString().Trim();
    }

    internal static void UpdateFlags(Cue cue, SegmentationOptions options)
    {
        cue.Flags &= ~(CueFlags.TooLong | CueFlags.TooFast);
        int length = cue.Translation?.EnumerateRunes().Count() ?? 0;
        if (length > options.TranslationLimit) cue.Flags |= CueFlags.TooLong;
        if (length * 1000d > options.CpsWarningThreshold * Math.Max(0, cue.EndMs - cue.StartMs)) cue.Flags |= CueFlags.TooFast;
        if (!string.IsNullOrWhiteSpace(cue.SourceFix)) cue.Flags |= CueFlags.NeedsReview;
    }
}
