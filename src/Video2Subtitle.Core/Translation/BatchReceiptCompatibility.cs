using System.Text.Json;
using System.Text.Json.Nodes;
using Video2Subtitle.Core.Serialization;

namespace Video2Subtitle.Core.Translation;

// 旧清单只读。唯一可用的数据是已写回字幕的完整结果，身份必须由原输入重新计算。
internal static class BatchReceiptCompatibility
{
    internal const string Hint = "1e.3 旧任务需要手动处理。可用 v2s batch status <video> --job <任务名> 查看，或用 v2s batch cancel <video> --job <任务名> 取消；确认后用 translate --batch --force 显式全量重译。";
    internal static string[] Files(string folder) => Directory.Exists(folder)
        ? Directory.GetFiles(folder, "translate-*.json").Order(StringComparer.Ordinal).ToArray() : [];

    internal static async Task<TranslationBatchRun> ReadAsync(string path, CancellationToken ct)
    {
        try
        {
            var run = await AtomicJson.ReadAsync(path, BatchTranslationData.Json.TranslationBatchRun, ct);
            if (run.FormatVersion != 0 || run.Rounds == null || run.Accepted == null ||
                run.Rounds.Any(r => r == null) || !Guid.TryParseExact(run.RunId, "N", out _) ||
                Path.GetFileName(path) != $"translate-{run.Hash}-{run.RunId}.json")
                throw new InvalidDataException(Hint);
            return run;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { throw new InvalidDataException(Hint, ex); }
    }

    internal static async Task<TranslationBatchRun> CompletedAsync(string path, string expected, CancellationToken ct)
    {
        var run = await ReadAsync(path, ct);
        if (!run.Committed || run.Rounds.Count is < 1 or > 2) throw new InvalidOperationException(Hint);
        try
        {
            for (int i = 0; i < run.Rounds.Count; i++)
            {
                var round = run.Rounds[i];
                string dir = BatchTranslationData.RoundDir(path, round);
                if (round.Number != i + 1 || !round.Collected || round.Job?.State != "JOB_STATE_SUCCEEDED" ||
                    !File.Exists(Path.Combine(dir, "input.jsonl")) ||
                    round.Job.Succeeded + round.Job.Failed > 0 && !Directory.EnumerateFiles(dir, "output-*.jsonl").Any())
                    throw new InvalidOperationException(Hint);
                int shards = round.LegacyObjects?.Count(name => name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFileName(name).StartsWith("prediction.results-", StringComparison.Ordinal) ||
                    Path.GetFileName(name).Contains(".jsonl-", StringComparison.OrdinalIgnoreCase)) ?? 0;
                if (Enumerable.Range(0, shards).Any(n => !File.Exists(Path.Combine(dir, $"output-{n:D5}.jsonl"))))
                    throw new InvalidOperationException(Hint);
            }
            string file = Path.Combine(BatchTranslationData.RoundDir(path, run.Rounds[0]), "input.jsonl");
            string identity = BatchTranslationData.CloudIdentity(run.Route, File.ReadLines(file).Select(line =>
                JsonNode.Parse(line) is JsonObject row && row["request"] is JsonObject body ? body : throw new JsonException()), ct);
            if (identity != expected) throw new InvalidOperationException(Hint);
            return run;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { throw new InvalidDataException(Hint, ex); }
    }
}
