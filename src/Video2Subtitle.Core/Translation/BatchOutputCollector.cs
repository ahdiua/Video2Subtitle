using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Video2Subtitle.Core.Diagnostics;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Serialization;

namespace Video2Subtitle.Core.Translation;

internal sealed class BatchOutputGapException(string message) : IOException(message);

internal sealed partial class BatchOutputCollector(GcsClient gcs, ProjectPaths paths)
{
    private sealed record Input(string Key, SourceLine[] Items);
    private sealed record Observation(Input Input, TranslationItem[] Rows, LlmAttempt Attempt);

    [GeneratedRegex(@"\A(?:(?:predictions?|errors?)(?:[-_.][0-9]+(?:-of-[0-9]+)?)?\.jsonl(?:-[0-9]+-of-[0-9]+)?|prediction\.(?:results|errors)-[0-9]+-of-[0-9]+(?:\.jsonl)?)\z", RegexOptions.CultureInvariant)]
    private static partial Regex ProductName();

    internal async Task CollectAndReportAsync(string stateFile, TranslationBatchRun run, TranslationBatchRound round,
        string correlation, Settings.AppSettings settings, IProgress<Pipeline.PipelineProgress>? progress, CancellationToken ct)
    {
        bool alreadyCleaned = round.Cleaned;
        await CollectAsync(stateFile, run, round, correlation, ct);
        if (!alreadyCleaned) await LlmProgress.ReportBatchAsync(settings, progress, paths.Llm, round.Job!.Name, round.Number);
    }

    internal async Task CollectAsync(string stateFile, TranslationBatchRun run, TranslationBatchRound round, string correlation, CancellationToken ct)
    {
        var job = round.Job!;
        var prefix = GcsPath.Parse(round.OutputUri);
        GcsPath? directory = job.OutputDirectory == null ? null : GcsPath.Parse(job.OutputDirectory.TrimEnd('/'));
        if (directory != null && (directory.Bucket != prefix.Bucket ||
            directory.Name != prefix.Name && !directory.Name.StartsWith(prefix.Child("").Name, StringComparison.Ordinal)))
            throw new InvalidDataException(Messages.TheOutputDirectoryReturnedByVertexIsOutside);
        string dir = BatchTranslationData.RoundDir(stateFile, round);
        Task Save() => AtomicJson.WriteAsync(stateFile, run, BatchTranslationData.Json.TranslationBatchRun, CancellationToken.None);
        if (!round.Collected)
        {
            if (!job.HasCompletionStats || job.StatsRegressed)
                throw new BatchOutputGapException(Messages.CompletionCountsAreMissingOrDecreasedObjectsWere);
            if (directory == null && (job.Successful || job.Succeeded + job.Failed > 0))
                throw new BatchOutputGapException(Messages.MissingOutputInfoGcsOutputDirectoryCannotCheckForMissingShards);
            var products = directory == null ? [] : (await gcs.ListAsync(directory.Child(""), ct))
                .Where(o => IsProduct(directory, o)).ToArray();
            List<string> shards = [];
            foreach (var obj in products)
            {
                // 缺失分片延迟出现或同名对象换代时，仍保留之前下载的原始副本。
                string local = Path.Combine(dir, $"output-{TranslationText.Hash(obj.Name + "\n" + obj.Generation)}.jsonl");
                await gcs.DownloadAsync(new(prefix.Bucket, obj.Name), obj.Generation, local, ct);
                shards.Add(local);
            }
            var verified = await ReadShardsAsync(dir, shards, run, round, correlation, ct);
            round.Products = products.Where((_, i) => verified.Contains(shards[i])).ToArray();
            round.Collected = true;
            await Save();
        }
        if (round.Cleaned) return;
        foreach (var obj in round.Products ?? [])
        {
            if (directory == null || !IsProduct(directory, obj)) throw new InvalidDataException(Messages.AnArchiveObjectIsOutsideTheOutputDirectory);
            await gcs.DeleteAsync(new(prefix.Bucket, obj.Name), obj.Generation, ct);
        }
        if (round.InputGeneration != null) await gcs.DeleteAsync(GcsPath.Parse(round.InputUri), round.InputGeneration, ct);
        round.Cleaned = true;
        await Save();
    }

    private static bool IsProduct(GcsPath directory, GcsObject obj)
    {
        string prefix = directory.Child("").Name;
        return obj.Name.StartsWith(prefix, StringComparison.Ordinal) && ProductName().IsMatch(obj.Name[prefix.Length..]);
    }

    private async Task<HashSet<string>> ReadShardsAsync(string dir, List<string> shards, TranslationBatchRun run, TranslationBatchRound round,
        string correlation, CancellationToken ct)
    {
        Dictionary<string, Input> byKey = [], byPayload = [];
        await foreach (string line in File.ReadLinesAsync(Path.Combine(dir, "input.jsonl"), ct))
        {
            var request = JsonNode.Parse(line)!["request"]!.AsObject();
            string key = (string)request["labels"]!["v2s_key"]!;
            var payload = JsonSerializer.Deserialize((string)request["contents"]![0]!["parts"]![0]!["text"]!,
                BatchTranslationData.Json.IndependentBatch)!;
            var input = new Input(key, payload.Items);
            byKey.Add(key, input);
            byPayload.Add(BatchTranslationData.UserPayloadHash(request)!, input);
        }
        Dictionary<string, Dictionary<string, Observation>> outputs = [];
        HashSet<string> verified = [];
        int unmatched = 0;
        Input? Match(JsonObject? row)
        {
            if (row?["request"] is not JsonObject echo) return null;
            string? label = (echo["labels"] as JsonObject)?["v2s_key"]?.ToString();
            string? hash = BatchTranslationData.UserPayloadHash(echo);
            var named = label == null ? null : byKey.GetValueOrDefault(label);
            var payload = hash == null ? null : byPayload.GetValueOrDefault(hash);
            if (label != null && hash != null && (named == null || payload == null || named != payload))
                throw new BatchOutputGapException(Messages.TheEchoedLabelAndUserPayloadDisagreeObjects);
            if (hash != null) return payload;
            // 老 v2 标签没有运行标识，单凭标签不能证明分片归属。
            return label?.StartsWith($"r{round.Number}-{run.RunId}-", StringComparison.Ordinal) == true ? named : null;
        }
        foreach (string shard in shards)
        {
            await foreach (string line in File.ReadLinesAsync(shard, ct))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonObject? row;
                try { row = JsonNode.Parse(line) as JsonObject; }
                catch (JsonException) { unmatched++; continue; }
                var match = Match(row);
                if (match == null) { unmatched++; continue; }
                verified.Add(shard);
                string fingerprint = OutputHash(row!);
                if (!outputs.TryGetValue(match.Key, out var variants)) outputs.Add(match.Key, variants = []);
                if (variants.ContainsKey(fingerprint)) continue;
                variants.Add(fingerprint, Observe(row!, match, fingerprint, shard, run, round, correlation));
            }
        }
        var job = round.Job!;
        long reported = checked(job.Succeeded + job.Failed);
        if (outputs.Count != reported || unmatched != 0)
            throw new BatchOutputGapException(UiCulture.Format(Messages.MissingOutputShardsCloudRequestsUniqueLocalMatches, reported, outputs.Count, unmatched));

        HashSet<string> logged = [];
        if (File.Exists(paths.Llm))
            await foreach (string line in File.ReadLinesAsync(paths.Llm, ct))
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("jobName", out var name) && name.GetString() == job.Name &&
                    doc.RootElement.TryGetProperty("batchEntry", out var id) && id.GetString() is string value) logged.Add(value);
            }
        var log = new LlmCallLog(false, paths);
        decimal known = 0;
        int unknown = 0, discarded = 0;
        foreach (var variants in outputs.Values)
        foreach (var o in variants.Values)
        {
            bool conflict = variants.Count > 1;
            var attempt = conflict ? o.Attempt with { Result = Messages.ConflictingOutputForTheSameRequest } : o.Attempt;
            if (attempt.Cost is decimal cost) known += cost; else unknown++;
            if (logged.Add(attempt.BatchEntry!))
                await log.AppendAsync(attempt, "", null, HttpRedactor.Empty);
            if (conflict) continue;
            Dictionary<int, SavedLine> accepted = [];
            Translator.AcceptRows(o.Input.Items, o.Rows, run.Normalize, accepted);
            foreach (var item in o.Input.Items)
            {
                if (!accepted.TryGetValue(item.Id, out var saved)) continue;
                var line = Translator.ValidateLine(new Models.Cue { Id = item.Id, Source = item.Src }, saved, run.Chinese, ref discarded);
                if (round.Number == 1 && line.KanaReview)
                    (run.KanaCandidates ??= [])[item.Id] = line;
                else
                {
                    run.Accepted.Add(item.Id, line);
                    run.KanaCandidates?.Remove(item.Id);
                }
            }
        }
        run.Discarded += discarded;
        round.KnownCost = known;
        round.UnknownCostRows = unknown;
        round.RequestCount = byKey.Count;
        round.Cost = unknown == 0 ? known : null;
        return verified;
    }

    internal static string OutputHash(JsonObject row) => BatchTranslationData.CanonicalHash(new JsonObject
        { ["response"] = row["response"] is JsonObject { Count: 0 } ? null : row["response"]?.DeepClone(),
            ["status"] = HasError(row["status"]) ? row["status"]?.DeepClone() : null });

    private Observation Observe(JsonObject row, Input input, string fingerprint, string file, TranslationBatchRun run,
        TranslationBatchRound round, string correlation)
    {
        LlmCompletion? completion = null;
        TranslationItem[] rows = [];
        string outcome;
        bool failed = HasError(row["status"]);
        bool hasUsage = (row["response"] as JsonObject)?["usageMetadata"] is JsonObject { Count: > 0 };
        try
        {
            if (row["response"] is JsonObject response)
            {
                completion = GeminiClient.ParseResponse(response);
                if (!hasUsage) completion = completion with { Usage = null };
            }
            if (failed || completion == null) outcome = "失败行";
            else
            {
                LlmHttpClient.ValidateFinish(completion, HttpRedactor.Empty);
                try
                {
                    rows = LlmHttpClient.Decode(completion.Text, TranslationJson.Default.TranslationAnswer,
                        LlmSchema.TranslationItems, strict: false, HttpRedactor.Empty).Items ?? [];
                    outcome = "完成";
                }
                catch (LlmFormatException ex) { rows = Translator.RecoverItems(ex.RawText); outcome = "输出格式错误，逐条校验"; }
                var ids = input.Items.Select(i => i.Id).ToHashSet();
                if (rows.Any(r => r?.Id is int id && !ids.Contains(id))) { rows = []; outcome = "输出 id 不属于本请求"; }
            }
        }
        catch (LlmBlockedException) { outcome = "模型拒答"; }
        catch (LlmTruncatedException) { outcome = "输出截断"; }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or InvalidCastException)
        { outcome = "输出格式错误"; }

        decimal? cost = completion?.Usage is { } usage ? run.Price?.EstimateBatch(usage, run.Location != "global") :
            failed && !hasUsage ? 0m : null;
        var processed = DateTimeOffset.TryParse(row["processed_time"]?.ToString(), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var time) ? time : DateTimeOffset.UtcNow;
        string entry = $"{round.Job!.Name}/{input.Key}/{fingerprint}";
        var attempt = new LlmAttempt(processed, "translate", "vertex", run.Route.Model, completion?.Version,
            run.Route.ThinkingLevel, $"{correlation}/{entry}", 1, 200, 0, completion?.Usage, cost, completion?.Finish,
            outcome, null, Path.GetRelativePath(paths.DirectoryPath, file), run.Location, 0, null,
            Mode: "batch", JobName: round.Job.Name, BatchEntry: entry);
        return new(input, rows, attempt);
    }

    private static bool HasError(JsonNode? status) => status switch
    {
        null => false,
        JsonObject obj => obj.Count != 0 && obj["code"]?.ToString() != "0",
        _ => !string.IsNullOrWhiteSpace(status.ToString())
    };
}
