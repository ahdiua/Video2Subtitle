using System.Text;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Translation;

internal sealed record IndependentBatch(SourceLine[] Previous, SourceLine[] Items, SourceLine[] Following, TranslatedLine[] Edited);
internal sealed record BatchRequest(LlmRequest Request, JsonObject Body);
internal sealed record BatchWriteInputs(string CloudHash, string RunId, TranslationCueInput[] Cues, int Limit, double Cps, bool Chinese);

internal sealed class TranslationBatchRun
{
    public int FormatVersion { get; init; }
    public string? CloudHash { get; set; }
    public string? WriteHash { get; set; }
    public string? ContinuedFrom { get; init; }
    public int? ReplacementRound { get; init; }
    public TranslatedLine[]? InitialEdits { get; init; }
    public string? AppliedCloudHash { get; set; }
    public string[] ConfirmedLegacyFiles { get; set; } = [];
    public decimal PriorKnownCost { get; init; }
    public decimal PriorUnknownReserve { get; init; }
    public int PriorUnknownRows { get; init; }
    public required string Hash { get; init; }
    public required string RunId { get; init; }
    public required string Bucket { get; init; }
    public required string Location { get; init; }
    public required LlmRoute Route { get; init; }
    public LlmPricing? Price { get; init; }
    public DateTimeOffset Started { get; init; }
    public bool Normalize { get; init; }
    public bool Chinese { get; init; }
    public decimal? Limit { get; set; }
    public decimal AnalysisCost { get; set; }
    public Dictionary<string, decimal>? UpstreamSpendByRun { get; set; }
    public bool Committed { get; set; }
    public bool StoppedLocally { get; set; }
    public List<TranslationBatchRound> Rounds { get; init; } = [];
    public Dictionary<int, SavedLine> Accepted { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<int, SavedLine>? KanaCandidates { get; set; }
    public int Discarded { get; set; }

    internal GcsPath RoundRoot(int number)
    {
        if (!Guid.TryParseExact(RunId, "N", out _) || number is < 1 or > 2) throw new InvalidDataException("本地 batch 状态无效。");
        return GcsPath.Parse(Bucket).Child($"v2s/{RunId}/r{number}");
    }
}

internal sealed class TranslationBatchRound
{
    public int Number { get; init; }
    public required string Display { get; init; }
    public required string InputUri { get; init; }
    public required string OutputUri { get; init; }
    public DateTimeOffset Submitted { get; set; }
    public VertexBatchStatus? Job { get; set; }
    public bool Creating { get; set; }
    public bool Uploaded { get; set; }
    public bool Collected { get; set; }
    public bool Cleaned { get; set; }
    public decimal? Estimate { get; set; }
    public decimal? Cost { get; set; }
    public decimal? KnownCost { get; set; }
    public int UnknownCostRows { get; set; }
    public int RequestCount { get; set; }
    public string? InputGeneration { get; set; }
    public long? InputBytes { get; set; }
    public GcsObject[]? Products { get; set; }
    // 仅用于核实 1e.3 留存的本地副本数，绝不作为云端删除清单。
    [JsonPropertyName("objects"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? LegacyObjects { get; init; }
    public bool Abandoned { get; set; }

    internal decimal KnownSpend => KnownCost ?? Cost ?? 0;
    internal decimal UnknownReserve => KnownCost == null ? (Cost == null ? Estimate ?? 0 : 0) :
        (Estimate ?? 0) * UnknownCostRows / Math.Max(1, RequestCount);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(TranslationBatchRun))]
[JsonSerializable(typeof(IndependentBatch))]
[JsonSerializable(typeof(BatchWriteInputs))]
internal partial class VertexBatchJson : JsonSerializerContext;

internal static class BatchTranslationData
{
    internal static readonly VertexBatchJson Json = new(new JsonSerializerOptions(VertexBatchJson.Default.Options)
        { Encoder = LogJson.Options.Encoder });
    internal static string RoundDir(string stateFile, TranslationBatchRound round) =>
        Path.Combine(Path.ChangeExtension(stateFile, null)!, $"round-{round.Number}");

    internal static LlmRequest Request(LlmRoute route, string system, string user, string? key = null) =>
        new(route, system, user, 32768, LlmPurpose.Translate, key);

    internal static IndependentBatch ReadUserBatch(string line) => JsonSerializer.Deserialize(
        (string)JsonNode.Parse(line)!["request"]!["contents"]![0]!["parts"]![0]!["text"]!, Json.IndependentBatch)!;

    internal static IEnumerable<BatchRequest> Requests(Cue[] cues, string system, LlmRoute route, int round,
        Dictionary<int, SavedLine>? accepted = null, string? runId = null, Dictionary<int, SavedLine>? kanaCandidates = null)
    {
        var edited = cues.Where(Translator.HasEditedTranslation).Select(c => new TranslatedLine(c.Id, c.Source, c.Translation)).ToArray();
        int segments = Math.Min(Translator.SegmentCount, cues.Length);
        for (int i = 0; i < segments; i++)
        {
            int start = (int)((long)i * cues.Length / segments), end = (int)((long)(i + 1) * cues.Length / segments);
            for (int offset = start; offset < end; offset += Translator.BatchSize)
            {
                int next = Math.Min(offset + Translator.BatchSize, end);
                var items = cues[offset..next].Where(c => !Translator.HasEditedTranslation(c) && accepted?.ContainsKey(c.Id) != true)
                    .Select(Translator.Source).ToArray();
                if (items.Length == 0) continue;
                var payload = new IndependentBatch(cues[Math.Max(start, offset - 6)..offset].Select(Translator.Source).ToArray(),
                    items, cues[next..Math.Min(end, next + 4)].Select(Translator.Source).ToArray(), edited);
                string key = runId == null ? $"r{round}-{offset:D6}" : $"r{round}-{runId}-{offset:D6}";
                string instruction = round == 2 && kanaCandidates != null && items.Any(s => kanaCandidates.ContainsKey(s.Id))
                    ? system + "\n" + ChineseTextReview.KanaRetry : system;
                var request = Request(route, instruction, JsonSerializer.Serialize(payload, Json.IndependentBatch), key);
                var body = GeminiClient.RenderRequest(request, LlmSchema.TranslationItems);
                body["labels"] = new JsonObject { ["v2s_key"] = key };
                yield return new(request, body);
            }
        }
    }

    internal static string ContentHash(JsonObject request)
    {
        var canonical = (JsonObject)request.DeepClone();
        canonical.Remove("labels");
        return CanonicalHash(canonical);
    }

    // 回显只保证有用户载荷。忽略整个请求的包装、额外的 null 字段和标签。
    internal static string? UserPayloadHash(JsonObject echo)
    {
        if (echo["contents"] is not JsonArray contents) return null;
        var texts = new JsonArray();
        foreach (var content in contents.OfType<JsonObject>())
        {
            if (content["role"]?.ToString() is not (null or "user") || content["parts"] is not JsonArray parts) continue;
            var message = new StringBuilder();
            foreach (var part in parts.OfType<JsonObject>())
                if (part["text"] is JsonValue v && v.TryGetValue<string>(out var text))
                    message.Append(text);
            if (message.Length == 0) continue;
            string user = message.ToString();
            try { texts.Add(JsonNode.Parse(user)); }
            catch (JsonException) { texts.Add(user); }
        }
        return texts.Count == 0 ? null : CanonicalHash(texts);
    }

    internal static string CloudIdentity(LlmRoute route, IEnumerable<JsonObject> requests, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"vertex-batch-v2\n{route.Provider}\n{route.Model}\n"));
        foreach (var request in requests)
        {
            ct.ThrowIfCancellationRequested();
            hash.AppendData(Convert.FromHexString(ContentHash(request)));
        }
        return "batch-" + Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static string CanonicalHash(JsonNode node)
    {
        static JsonNode? Sort(JsonNode? node) => node switch
        {
            JsonObject obj => new JsonObject(obj.OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => KeyValuePair.Create(p.Key, Sort(p.Value)))),
            JsonArray array => new JsonArray(array.Select(Sort).ToArray()),
            JsonValue v when v.GetValueKind() == JsonValueKind.Number && decimal.TryParse(v.ToJsonString(),
                NumberStyles.Float, CultureInfo.InvariantCulture, out var number) =>
                JsonNode.Parse(number.ToString("G29", CultureInfo.InvariantCulture)),
            JsonValue v when v.GetValueKind() == JsonValueKind.String => JsonValue.Create(v.GetValue<string>()),
            _ => node?.DeepClone()
        };
        return TranslationText.Hash(Sort(node)!.ToJsonString(LogJson.Options));
    }

    internal static async Task<(int Count, decimal? Estimate)> WriteInputAsync(string file, IEnumerable<BatchRequest> requests,
        LlmPricing? price, bool regional, CancellationToken ct)
    {
        int count = 0;
        decimal? estimate = price == null ? null : 0m;
        await AtomicJson.WriteFileAsync(file, async stream =>
        {
            foreach (var row in requests)
            {
                ct.ThrowIfCancellationRequested();
                string payload = row.Body.ToJsonString(LogJson.Options);
                byte[] line = Encoding.UTF8.GetBytes("{\"request\":" + payload + "}\n");
                ValidateSize(++count, stream.Position + line.Length);
                await stream.WriteAsync(line, ct);
                if (price != null)
                    estimate += price.EstimateBatch(LlmHttpClient.ExpectedUsage(row.Request, payload), regional);
            }
        }, ct);
        return (count, estimate);
    }

    internal static void ValidateSize(int requests, long bytes)
    {
        if (requests > 200_000 || bytes > 1_000_000_000)
            throw new InvalidOperationException("Vertex batch 输入超过 20 万行或 1 GB 上限。");
    }
}
