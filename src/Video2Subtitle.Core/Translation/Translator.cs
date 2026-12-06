using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Translation;

public sealed record TranslationBatchResult(int FirstId, int Count, bool Cached, bool FirstPassValid, long LatencyMs);

internal sealed class Translator(ILlmClient client, LlmRoute route, string system, SegmentationOptions options,
    bool normalize, LlmCostBudget? budget)
{
    internal const int SegmentCount = 4, BatchSize = 25;

    internal async Task<TranslationBatchResult[]> TranslateSegmentAsync(Cue[] cues, int start, int end, string? cacheDirectory,
        bool force, string correlationPrefix, CancellationToken ct)
    {
        List<TranslationBatchResult> batches = [];
        for (int offset = start; offset < end; offset += BatchSize)
        {
            ct.ThrowIfCancellationRequested();
            int next = Math.Min(offset + BatchSize, end);
            var batch = cues[offset..next];
            var pending = batch.Where(c => !HasEditedTranslation(c)).ToArray();
            var input = new BatchInput(cues[Math.Max(start, offset - 6)..offset].Select(Context).ToArray(),
                pending.Select(Source).ToArray(), cues[next..Math.Min(end, next + 4)].Select(Source).ToArray(),
                batch.Where(HasEditedTranslation).Select(Context).ToArray());
            var timer = Stopwatch.StartNew();
            string? path = cacheDirectory == null ? null : Path.Combine(cacheDirectory, $"{offset:D6}.json");
            // 上一批可能由缓存恢复或重新生成；只有实际提供的上下文一致才复用。
            string inputHash = TranslationText.Hash(input, TranslationText.Json.BatchInput);
            SavedLine[]? lines = null;
            bool firstPass = true;
            if (!force && path != null && File.Exists(path))
            {
                try
                {
                    var saved = await AtomicJson.ReadAsync(path, TranslationText.Json.CachedTranslation, ct);
                    if (saved.InputHash == inputHash && saved.Lines != null &&
                        saved.Lines.All(l => l != null && !string.IsNullOrWhiteSpace(l.Translation)) &&
                        saved.Lines.Select(l => l.Id).SequenceEqual(pending.Select(c => c.Id)))
                    {
                        lines = saved.Lines;
                        firstPass = saved.FirstPassValid;
                    }
                }
                catch (JsonException) { /* 损坏的缓存按缺批处理。 */ }
            }
            bool cached = lines != null;
            if (lines == null)
            {
                (lines, firstPass) = await TranslateBatchAsync(input, cues, start, end, offset, $"{correlationPrefix}/translate/{offset}", ct);
                if (path != null)
                    await AtomicJson.WriteAsync(path, new(inputHash, lines, firstPass), TranslationText.Json.CachedTranslation, CancellationToken.None);
            }
            for (int i = 0; i < pending.Length; i++)
            {
                var cue = pending[i];
                cue.Translation = lines[i].Translation;
                cue.SourceFix = lines[i].SourceFix;
                cue.Flags &= ~CueFlags.NeedsReview;
                if (lines[i].NeedsReview) cue.Flags |= CueFlags.NeedsReview;
                UpdateFlags(cue, options);
            }
            batches.Add(new(batch[0].Id, pending.Length, cached, firstPass, timer.ElapsedMilliseconds));
        }
        return batches.ToArray();
    }

    private static SourceLine Source(Cue cue) => new(cue.Id, cue.Source, (cue.EndMs - cue.StartMs) / 1000m);
    internal static bool HasEditedTranslation(Cue cue) => cue.Flags.HasFlag(CueFlags.Edited);
    private static TranslatedLine Context(Cue cue) => new(cue.Id, cue.Source, cue.Translation);

    private async Task<(SavedLine[] Lines, bool FirstPass)> TranslateBatchAsync(BatchInput input, Cue[] cues, int start,
        int end, int offset, string correlation, CancellationToken ct)
    {
        Dictionary<int, SavedLine> accepted = [];
        string? feedback = null;
        bool firstPass = true;
        SourceLine[] Pending() => input.Items.Where(i => !accepted.ContainsKey(i.Id)).ToArray();
        try
        {
            for (int attempt = 0; attempt <= 2 && accepted.Count < input.Items.Length; attempt++)
            {
                var translated = input.Items.Where(i => accepted.ContainsKey(i.Id))
                    .Select(i => new TranslatedLine(i.Id, i.Src, accepted[i.Id].Translation));
                bool valid = await Request(input with { Items = Pending(), Feedback = feedback, Edited = [.. input.Edited, .. translated] });
                if (attempt == 0) firstPass = valid;
            }
            for (int i = offset; i < Math.Min(end, offset + BatchSize); i++)
            {
                var cue = cues[i];
                if (HasEditedTranslation(cue) || accepted.ContainsKey(cue.Id)) continue;
                // 本批还没有提交到 cues，优先从本轮已接受的答案取前文。
                var previous = new List<TranslatedLine>();
                for (int j = Math.Max(start, i - 6); j < i; j++)
                {
                    var before = cues[j];
                    string? zh = j < offset || HasEditedTranslation(before) ? before.Translation : accepted.GetValueOrDefault(before.Id)?.Translation;
                    if (!string.IsNullOrWhiteSpace(zh)) previous.Add(new(before.Id, before.Source, zh));
                }
                var following = cues[(i + 1)..Math.Min(end, i + 5)].Select(Source).ToArray();
                await Request(new(previous.ToArray(), [Source(cue)], following, [], $"请单独补译 id {cue.Id}，返回一条有效译文。"));
            }
        }
        catch (LlmBlockedException)
        {
            firstPass = false;
            // 前几次成功的译文继续使用，本批剩余条目进入人工复核。
        }
        return (input.Items.Select(i => accepted.GetValueOrDefault(i.Id) ?? new(i.Id, i.Src, null, true)).ToArray(), firstPass);

        async Task<bool> Request(BatchInput payload)
        {
            ct.ThrowIfCancellationRequested();
            TranslationText.CheckBudget(budget);
            var request = new LlmRequest(route, system, JsonSerializer.Serialize(payload, TranslationText.Json.BatchInput),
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
            var byId = rows.ToLookup(r => r?.Id);
            List<int> invalid = [];
            foreach (var item in payload.Items)
            {
                var matches = byId[item.Id].ToArray();
                if (matches.Length == 1 && matches[0].Zh is string zh && Format(zh, normalize) is { Length: > 0 } text)
                {
                    string? fix = matches[0].SourceFix?.Trim();
                    accepted.Add(item.Id, new(item.Id, text, string.IsNullOrEmpty(fix) ? null : fix, !string.IsNullOrEmpty(fix)));
                }
                else invalid.Add(item.Id);
            }
            bool exact = validFormat && invalid.Count == 0 && rows.Length == payload.Items.Length;
            feedback = exact ? null : $"上次响应存在未知、缺失、重复、空译文或格式错误。待补 id：{string.Join("、", invalid)}。只返回本次 items，每个 id 恰好一次。";
            return exact;
        }
    }

    // 客户端的整体验证可能因一行缺字段失败，仍保留其他可独立解析的行。
    private static TranslationItem[] RecoverItems(string raw)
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
                    else zh = null;
                }
                rows.Add(new(number, zh, fix));
            }
            return rows.ToArray();
        }
        catch (JsonException) { return []; }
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
