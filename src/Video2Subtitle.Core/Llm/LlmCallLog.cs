using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Video2Subtitle.Core.Diagnostics;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

internal sealed record LlmAttempt(DateTimeOffset Time, string Purpose, string Provider, string Model, string? ModelVersion,
    string? ThinkingLevel, string? CorrelationId, int Attempt, int? HttpStatus, long LatencyMs, LlmUsage? Usage,
    decimal? Cost, string? FinishReason, string Result, string? Error, string? BodyFile,
    string? Location, long RetryDelayMs, string? NextLocation, string? PreferredLocation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? JobName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BatchEntry = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RequestedServiceTier = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ActualServiceTier = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(LlmAttempt))]
internal partial class LlmLogJson : JsonSerializerContext;

internal sealed class LlmCallLog(bool saveBodies, ProjectPaths? project)
{
    private readonly string index = project?.Llm ?? Path.Combine(SettingsStore.AppDirectory, "logs", ProjectPaths.LlmFile);

    internal async Task AppendAsync(LlmAttempt attempt, string request, string? response, string secret)
    {
        string directory = Path.GetDirectoryName(index)!;
        Directory.CreateDirectory(directory);
        if (saveBodies)
        {
            string id = Guid.NewGuid().ToString("N")[..12];
            string relative = $"llm/{attempt.Purpose}/{attempt.Time:yyyyMMdd-HHmmss-fff}-{id}.json";
            var body = new JsonObject { ["request"] = SafeBody(request, secret), ["response"] = SafeBody(response, secret) };
            string bodyRoot = project?.DirectoryPath ?? SettingsStore.AppDirectory;
            await AtomicJson.WriteRawAsync(Path.Combine(bodyRoot, relative), Encoding.UTF8.GetBytes(body.ToJsonString(LogJson.Options)), CancellationToken.None);
            attempt = attempt with { BodyFile = relative };
        }

        var entry = JsonSerializer.SerializeToNode(attempt, LlmLogJson.Default.LlmAttempt)!;
        Sanitize(entry, secret);
        byte[] line = Encoding.UTF8.GetBytes(entry.ToJsonString(LogJson.Options) + "\n");
        // 独占写句柄，多个 CLI 进程共享同一日志时也能保留完整的一行。
        await using var stream = await OpenAppendAsync();
        await stream.WriteAsync(line);
    }

    private async Task<FileStream> OpenAppendAsync()
    {
        for (int i = 0; ; i++)
        {
            try { return new(index, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, useAsync: true); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 && i < 200)
            {
                await Task.Delay(Random.Shared.Next(5, 25));
            }
        }
    }

    private static JsonNode? SafeBody(string? raw, string key)
    {
        if (raw == null) return null;
        try
        {
            var node = JsonNode.Parse(raw);
            return Sanitize(node, key);
        }
        catch (JsonException) { return JsonValue.Create(HttpDiagnostics.Redact(raw, key)); }
    }

    private static JsonNode? Sanitize(JsonNode? node, string key)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text))
            return JsonValue.Create(HttpDiagnostics.Redact(text, key));
        if (node is JsonObject obj)
        {
            foreach (var name in obj.Select(p => p.Key).ToArray())
            {
                if (name.ToLowerInvariant() is "authorization" or "access_token" or "refresh_token" or "private_key" or "api_key" or "x-goog-api-key")
                {
                    obj.Remove(name);
                    continue;
                }
                var old = obj[name];
                var clean = Sanitize(old, key);
                string safeName = HttpDiagnostics.Redact(name, key);
                if (name != safeName) obj.Remove(name);
                if (name != safeName || !ReferenceEquals(old, clean)) obj[safeName] = clean;
            }
        }
        if (node is JsonArray array)
            for (int i = 0; i < array.Count; i++)
            {
                var clean = Sanitize(array[i], key);
                if (!ReferenceEquals(array[i], clean)) array[i] = clean;
            }
        return node;
    }
}
