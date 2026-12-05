using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Video2Subtitle.Core.Diagnostics;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

internal sealed class LlmEndpoint(Uri uri, string token)
{
    public Uri Uri { get; } = uri;
    public string Token { get; } = token;
}
internal sealed record LlmCompletion(string Text, string? Version, string? Finish, LlmUsage? Usage, decimal? Cost = null,
    bool PromptBlocked = false);

internal abstract class LlmHttpClient(AppSettings settings, LlmCallLog log, HttpClient? http) : ILlmClient
{
    private static readonly HttpClient Shared = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient client = http ?? Shared;
    protected AppSettings Settings { get; } = settings;
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    protected abstract JsonObject Payload(LlmRequest request, LlmSchema schema);
    protected abstract Task<LlmEndpoint> EndpointAsync(LlmRoute route, CancellationToken ct);
    protected abstract LlmCompletion Parse(JsonObject body);

    public async Task<LlmResult<T>> GenerateJsonAsync<T>(LlmRequest request, LlmSchema schema, JsonTypeInfo<T> type, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.MaxOutputTokens);
        if (!Enum.IsDefined(request.Purpose)) throw new ArgumentException("未知调用用途");
        string payload = Payload(request, schema).ToJsonString();
        var total = Stopwatch.StartNew();
        bool router = request.Route.Provider == LlmProvider.OpenRouter;
        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(300));
            var endpoint = await EndpointAsync(request.Route, timeout.Token);
            using var message = new HttpRequestMessage(HttpMethod.Post, endpoint.Uri)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Token);
            DateTimeOffset started = DateTimeOffset.UtcNow;
            var clock = Stopwatch.StartNew();
            int? status = null;
            string? raw = null, error = null;
            string outcome = "失败";
            LlmCompletion? completion = null;
            decimal? cost = null;
            TimeSpan? wait = null;
            try
            {
                using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                status = (int)response.StatusCode;
                raw = await response.Content.ReadAsStringAsync(timeout.Token);
                if (!response.IsSuccessStatusCode)
                {
                    error = $"LLM 返回 HTTP {status}：" + HttpDiagnostics.Summary(raw, endpoint.Token);
                    if (attempt == 3 || !(status is 429 or 500 or 503 || router && (status == 408 || status >= 500)))
                        throw new HttpRequestException(error, null, response.StatusCode);
                    wait = HttpDiagnostics.RetryDelay(attempt - 1, status == 429 ? response.Headers.RetryAfter : null);
                }
                else
                {
                    try { completion = Parse(JsonNode.Parse(raw)!.AsObject()); }
                    catch (Exception ex) when (ex is JsonException or InvalidOperationException or NullReferenceException or FormatException)
                    {
                        throw new LlmFormatException(HttpDiagnostics.Redact(raw, endpoint.Token));
                    }

                    cost = completion.Cost;
                    if (cost == null && completion.Usage != null && Settings.LlmPricing.TryGetValue(request.Route.Model, out var price))
                        cost = price.Estimate(completion.Usage, !router && Settings.Vertex.Location != "global");

                    if (completion.Finish is "MAX_TOKENS" or "length") throw new LlmTruncatedException();
                    if (completion.PromptBlocked || completion.Finish is "SAFETY" or "RECITATION" or "PROHIBITED_CONTENT"
                        or "BLOCKLIST" or "SPII" or "MODEL_ARMOR" or "IMAGE_SAFETY" or "IMAGE_PROHIBITED_CONTENT"
                        or "IMAGE_RECITATION" or "content_filter")
                        throw new LlmBlockedException(HttpDiagnostics.Summary(completion.Finish ?? "拒绝生成", endpoint.Token));
                    if (completion.Finish is not (null or "STOP" or "stop"))
                        throw new InvalidOperationException("模型未正常完成：" + HttpDiagnostics.Summary(completion.Finish, endpoint.Token));

                    var value = Decode(completion.Text, type, schema, router, endpoint.Token);
                    outcome = "完成";
                    return new(value, completion.Text, completion.Usage ?? new(0, 0, 0, 0), cost,
                        total.Elapsed, request.Route.Model, completion.Version, completion.Finish, attempt);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                outcome = "取消";
                error = "调用已取消";
                throw new OperationCanceledException(ct);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException { StatusCode: null })
            {
                error = ex is OperationCanceledException ? "LLM 请求超时" : "LLM 网络错误";
                if (attempt == 3) throw new IOException(error);
                wait = HttpDiagnostics.RetryDelay(attempt - 1);
            }
            catch (Exception ex)
            {
                error = HttpDiagnostics.Summary(ex.Message, endpoint.Token);
                throw;
            }
            finally
            {
                await log.AppendAsync(new(started, request.Purpose.ToString().ToLowerInvariant(),
                    request.Route.Provider.ToString().ToLowerInvariant(), request.Route.Model, completion?.Version,
                    router ? null : request.Route.ThinkingLevel?.ToUpperInvariant(), request.CorrelationId, attempt, status,
                    clock.ElapsedMilliseconds, completion?.Usage ?? new(0, 0, 0, 0), cost, completion?.Finish,
                    wait.HasValue ? "重试" : outcome, error, null), payload, raw, endpoint.Token);
            }
            await Delay(wait!.Value, ct);
        }
    }

    private static T Decode<T>(string text, JsonTypeInfo<T> type, LlmSchema schema, bool strict, string token)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (!schema.Matches(doc.RootElement, strict)) throw new JsonException();
            return doc.RootElement.Deserialize(type)!;
        }
        catch (JsonException) { throw new LlmFormatException(HttpDiagnostics.Redact(text, token)); }
    }
}
