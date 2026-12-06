using System.Text.Json;
using System.Text.Json.Nodes;
using Video2Subtitle.Core.Llm;

namespace Video2Subtitle.Core.Translation;

internal static class BatchReceiptCompatibility
{
    // 旧账目使用分片序号。按当时的本地原始副本还原输出指纹，不按本次列举的位置猜测。
    internal static async Task<HashSet<string>> LoggedEntriesAsync(string log, string dir, TranslationBatchRun run,
        TranslationBatchRound round, Func<JsonObject, string?> match, CancellationToken ct)
    {
        HashSet<string> entries = [];
        if (!File.Exists(log)) return entries;
        Dictionary<int, HashSet<int>> legacy = [];
        string prefix = $"{run.RunId}/{round.Number}/";
        await foreach (string line in File.ReadLinesAsync(log, ct))
        {
            using var doc = JsonDocument.Parse(line);
            var row = doc.RootElement;
            if (!row.TryGetProperty("jobName", out var job) || job.GetString() != round.Job!.Name ||
                !row.TryGetProperty("batchEntry", out var field) || field.GetString() is not string id) continue;
            if (run.FormatVersion != 0 || !id.StartsWith(prefix, StringComparison.Ordinal)) { entries.Add(id); continue; }
            var parts = id[prefix.Length..].Split('/');
            if (parts.Length != 2 || !int.TryParse(parts[0], out int shard) || !int.TryParse(parts[1], out int number) || shard < 0 || number < 1)
                throw new InvalidDataException("1e.3 费用记录无法与原始归档核对。");
            if (!legacy.TryGetValue(shard, out var numbers)) legacy.Add(shard, numbers = []);
            numbers.Add(number);
        }
        foreach (var (shard, numbers) in legacy)
        {
            string path = Path.Combine(dir, $"output-{shard:D5}.jsonl");
            if (!File.Exists(path)) throw new InvalidDataException("缺少 1e.3 已入账的分片副本，已暂停以免重复记账。");
            int number = 0;
            await foreach (string line in File.ReadLinesAsync(path, ct))
            {
                if (string.IsNullOrWhiteSpace(line) || !numbers.Remove(++number)) continue;
                if (JsonNode.Parse(line) is not JsonObject row || match(row) is not { } key)
                    throw new InvalidDataException("1e.3 已入账输出无法匹配请求，已暂停记账。");
                entries.Add($"{round.Job!.Name}/{key}/{BatchOutputCollector.OutputHash(row)}");
            }
            if (numbers.Count > 0) throw new InvalidDataException("1e.3 已入账分片副本不完整，已暂停记账。");
        }
        return entries;
    }

    internal static string? ReadCloudHash(string journal, TranslationBatchRun run, CancellationToken ct)
    {
        if (run.Rounds.FirstOrDefault() is not { } first) return null;
        string file = Path.Combine(BatchTranslationData.RoundDir(journal, first), "input.jsonl");
        if (!File.Exists(file)) return null;
        try
        {
            return BatchTranslationData.CloudIdentity(run.Route, File.ReadLines(file).Select(line =>
            {
                ct.ThrowIfCancellationRequested();
                return JsonNode.Parse(line)?["request"] as JsonObject ?? throw new JsonException("输入归档缺少 request");
            }), ct);
        }
        catch (JsonException ex) { throw new InvalidDataException("1e.3 输入归档损坏，无法核对云端身份，已阻止提交。", ex); }
    }

    // 老清单中的 cost 一旦出现未知行便是 null；从逐行日志找回已知费用。
    internal static async Task RestoreCostsAsync(TranslationBatchRun run, string log, CancellationToken ct)
    {
        foreach (var round in run.Rounds.Where(r => r.Collected && r.KnownCost == null))
        {
            var entries = new HashSet<string>(StringComparer.Ordinal);
            decimal known = 0;
            int unknown = 0;
            if (File.Exists(log))
                await foreach (string line in File.ReadLinesAsync(log, ct))
                {
                    using var doc = JsonDocument.Parse(line);
                    var row = doc.RootElement;
                    if (!row.TryGetProperty("jobName", out var job) || job.GetString() != round.Job?.Name ||
                        !row.TryGetProperty("batchEntry", out var entry) || entry.GetString() is not string id || !entries.Add(id)) continue;
                    var attempt = row.Deserialize(LlmLogJson.Default.LlmAttempt)!;
                    if (attempt.Usage != null && run.Price != null)
                        known += run.Price.EstimateBatch(attempt.Usage, run.Location != "global");
                    else if (attempt.Cost is decimal cost) known += cost;
                    else if (attempt.Result != "失败行") unknown++;
                }
            int reported = checked((int)((round.Job?.Succeeded ?? 0) + (round.Job?.Failed ?? 0)));
            if (entries.Count == 0 && round.Cost == null && reported == 0 && round.Estimate > 0) reported = 1;
            round.RequestCount = Math.Max(entries.Count, reported);
            round.KnownCost = Math.Max(known, round.Cost ?? 0);
            round.UnknownCostRows = unknown + (round.Cost == null ? Math.Max(0, reported - entries.Count) : 0);
        }
    }
}
