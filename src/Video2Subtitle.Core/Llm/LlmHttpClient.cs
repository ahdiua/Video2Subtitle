using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Video2Subtitle.Core.Diagnostics;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

internal sealed class LlmEndpoint(Uri uri, string token)
{
    public Uri Uri { get; } = uri;
    public string Token { get; } = token;
    public HttpRedactor Redactor { get; } = new(token);
}
internal sealed record LlmCompletion(string Text, string? Version, string? Finish, LlmUsage? Usage, decimal? Cost = null,
    bool PromptBlocked = false, int? SearchQueries = null);
internal sealed record LlmPayload(JsonObject Body, StructuredOutputMode? Format = null, string[]? Adjustments = null,
    string? WebSearch = null);

internal abstract class LlmHttpClient(AppSettings settings, LlmCallLog log, HttpClient? http) : ILlmClient
{
    private const int AnalysisOutputTokens = 12_288;
    private const int TranslationAndJudgeOutputTokens = 4_096;
    private const int SplitAndPingOutputTokens = 1_024;
    private static readonly HttpClient Shared = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient client = http ?? Shared;
    protected AppSettings Settings { get; } = settings;
    internal LlmCostBudget? Budget { get; init; }
    internal LlmRegionPreferences RegionPreferences { get; init; } = LlmRegionPreferences.Shared;
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    protected abstract LlmPayload Payload(LlmRequest request, LlmSchema schema);
    protected virtual bool Adjust(LlmRoute route, LlmPayload sent, int status, string rejection) => false;
    protected abstract Task<LlmEndpoint> EndpointAsync(LlmRoute route, string location, CancellationToken ct);
    protected abstract LlmCompletion Parse(JsonObject body);
    protected virtual string JsonText(string text, LlmSchema schema) => text;
    internal virtual TimeSpan RequestTimeout(LlmRoute route) => TimeSpan.FromSeconds(300);
    protected virtual void SetHeaders(HttpRequestMessage message, LlmRoute route, LlmEndpoint endpoint)
    {
        if (endpoint.Token.Length > 0) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Token);
    }

    public async Task<LlmResult<T>> GenerateJsonAsync<T>(LlmRequest request, LlmSchema schema, JsonTypeInfo<T> type, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        request.Route.ValidateServiceTier();
        Settings.OpenAiCompatible.CheckRoute(request.Route, (request.Budget ?? Budget)?.IsLimited == true);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.MaxOutputTokens);
        if (!Enum.IsDefined(request.Purpose)) throw new ArgumentException(Messages.UnknownRequestPurpose);
        if (request.CorrelationId == null) request = request with { CorrelationId = Guid.NewGuid().ToString("N") };
        var total = Stopwatch.StartNew();
        int preferenceMinutes = request.Route.Provider == LlmProvider.Vertex ? Settings.Vertex.PreferredFallbackMinutes : 0;
        ArgumentOutOfRangeException.ThrowIfNegative(preferenceMinutes);
        var retry = new LlmRetryPlan(request.Route.Provider, Settings.Vertex,
            preferenceMinutes > 0 ? RegionPreferences.Get(request.Route, preferenceMinutes) : null, Settings.AiStudio);
        for (int attempt = 1; ; attempt++)
        {
            string location = retry.Location;
            var (value, delay) = await AttemptAsync(request, schema, type, attempt, retry, total, ct);
            if (value != null)
            {
                if (preferenceMinutes > 0 && retry.SwitchedAfterQuota) RegionPreferences.Remember(request.Route, location);
                return value;
            }
            if (location == retry.PreferredLocation && location != retry.Location)
                RegionPreferences.Forget(request.Route, location);
            await Delay(delay, ct);
        }
    }

    private async Task<(LlmResult<T>? Value, TimeSpan Delay)> AttemptAsync<T>(LlmRequest request, LlmSchema schema,
        JsonTypeInfo<T> type, int attempt, LlmRetryPlan retry, Stopwatch total, CancellationToken ct)
    {
        bool compatible = request.Route.Provider == LlmProvider.OpenAiCompatible;
        bool aiStudio = request.Route.Provider == LlmProvider.AiStudio;
        string location = retry.Location;
        string? loggedLocation = request.Route.Provider == LlmProvider.Vertex ? location : null;
        bool regional = loggedLocation is not (null or "global");
        var attemptTimeout = RequestTimeout(request.Route);
        using var lease = await LlmRouteLimiter.EnterAsync(request.Route, compatible ? request.Route.Endpoint! : location,
            compatible ? Settings.OpenAiCompatible.MaxConcurrency : Settings.LlmMaxConcurrency, ct);
        var sent = Payload(request, schema);
        string payload = sent.Body.ToJsonString(LogJson.Options);
        int? status = null;
        string? raw = null, error = null, shortReason = null;
        string? actualTier = null;
        string outcome = LlmCallLog.Failed;
        LlmCompletion? completion = null;
        int? searchQueries = null;
        decimal? cost = null;
        TimeSpan? wait = null;
        decimal reservation = 0;
        var budget = request.Budget ?? Budget;
        var price = compatible ? Settings.OpenAiCompatible.RatesFor(request.Route.Model)?.Price
            : Settings.LlmPricing.GetValueOrDefault(request.Route.Model);
        if (budget is { IsLimited: true })
        {
            if (price == null || !compatible && (price.Input <= 0 || price.Output <= 0 || !aiStudio && price.RegionalMultiplier <= 0))
                throw new LlmBudgetException(compatible ? OpenAiEndpointSettings.MissingPrice : Messages.NoModelPriceIsAvailableToEnforceThe);
            reservation = price.Estimate(ExpectedUsage(request, payload), regional, request.Route.ServiceTier);
            if (sent.WebSearch == LlmCallLog.WebSearchOn)
                reservation += LlmPricing.WebSearchBudgetReserve;
            await budget.ReserveAsync(reservation, ct);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(attemptTimeout);
        using var message = new HttpRequestMessage();
        LlmEndpoint endpoint;
        try
        {
            endpoint = await EndpointAsync(request.Route, location, timeout.Token);
            request.ReportEndpoint?.Invoke(endpoint.Uri);
            message.Method = HttpMethod.Post;
            message.RequestUri = endpoint.Uri;
            message.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            SetHeaders(message, request.Route, endpoint);
        }
        catch
        {
            budget?.Settle(reservation, 0);
            throw;
        }
        DateTimeOffset started = DateTimeOffset.UtcNow;
        var clock = Stopwatch.StartNew();
        try
        {
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            status = (int)response.StatusCode;
            if (aiStudio && response.Headers.TryGetValues("x-gemini-service-tier", out var values) && values.FirstOrDefault() is { } header)
                actualTier = endpoint.Redactor.Summary(header.Trim());
            raw = await response.Content.ReadAsStringAsync(timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                string detail = LlmCallLog.SafeBody(raw, endpoint.Redactor)?.ToString() ?? "";
                error = UiCulture.Format(Messages.ModelHttpError, status, endpoint.Redactor.Summary(detail));
                wait = status is 400 or 422 && Adjust(request.Route, sent, status.Value, raw) ? TimeSpan.Zero :
                    retry.Next(status, raw, response.Headers.RetryAfter);
                if (wait == null)
                    throw new HttpRequestException(error, null, response.StatusCode);
            }
            else
            {
                try { completion = Parse(JsonNode.Parse(raw)!.AsObject()); }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or NullReferenceException or FormatException)
                {
                    throw new LlmFormatException(endpoint.Redactor.Redact(raw));
                }

                searchQueries = sent.WebSearch == LlmCallLog.WebSearchOn ? completion.SearchQueries : null;
                cost = completion.Cost;
                if (cost == null && completion.Usage != null && price != null)
                {
                    cost = price.Estimate(completion.Usage, regional, LlmRoute.TryParseTier(actualTier, out var tier) ? tier : request.Route.ServiceTier);
                    if (request.Route.Provider is LlmProvider.Vertex or LlmProvider.AiStudio && searchQueries is int queries and > 0)
                        cost += queries * LlmPricing.GeminiWebSearchCostPerQuery;
                }

                ValidateFinish(completion, endpoint.Redactor);

                string json = JsonText(completion.Text, schema);
                var value = Decode(json, type, schema, sent.Format == StructuredOutputMode.JsonSchema, endpoint.Redactor);
                outcome = LlmCallLog.Completed;
                return (new(value, json, completion.Usage ?? new(0, 0, 0, 0), cost,
                    total.Elapsed, request.Route.Model, completion.Version, completion.Finish, attempt)
                    { Location = loggedLocation, RetryWait = retry.TotalWait, ActualServiceTier = actualTier,
                        StructuredOutput = sent.Format, AdjustedParameters = sent.Adjustments ?? [], SearchQueries = searchQueries }, TimeSpan.Zero);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcome = LlmCallLog.Canceled;
            error = Messages.RequestCanceled;
            throw new OperationCanceledException(ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException { StatusCode: null })
        {
            error = ex is OperationCanceledException ? Messages.ModelRequestTimedOut : Messages.ModelNetworkError;
            shortReason = error;
            wait = retry.Next(null);
            if (wait == null) throw new IOException(error);
        }
        catch (Exception ex)
        {
            error = endpoint.Redactor.Summary(ex.Message);
            if (request.CallObserver != null) shortReason = LlmCallLog.FailureReason(ex);
            string diagnostic = ex.ToString();
            if (endpoint.Redactor.Redact(diagnostic) != diagnostic)
            {
                if (ex is HttpRequestException httpError) throw new HttpRequestException(error, null, httpError.StatusCode);
                throw new InvalidOperationException(error);
            }
            throw;
        }
        finally
        {
            budget?.Settle(reservation, cost ?? (status is >= 400 ? 0m : null));
            if (request.CallObserver != null && status is int httpStatus && httpStatus is < 200 or >= 300)
                shortReason = LlmCallLog.HttpStatusReason(httpStatus);
            await log.AppendAsync(new(started, request.Purpose.ToString().ToLowerInvariant(),
                request.Route.Provider.ToString().ToLowerInvariant(), request.Route.Model, completion?.Version,
                sent.Adjustments?.Contains("reasoning_effort") == true ? null : request.Route.ThinkingLevel?.ToUpperInvariant(),
                request.CorrelationId, attempt, status,
                clock.ElapsedMilliseconds, completion?.Usage ?? new(0, 0, 0, 0), cost, completion?.Finish,
                wait.HasValue ? LlmCallLog.Retry : outcome, error, null, loggedLocation, (long)(wait?.TotalMilliseconds ?? 0),
                location == retry.Location ? null : retry.Location, retry.PreferredLocation,
                RequestedServiceTier: aiStudio ? request.Route.ServiceTier.ToString().ToLowerInvariant() : null,
                ActualServiceTier: actualTier, StructuredOutput: sent.Format?.ToString(), AdjustedParameters: sent.Adjustments,
                Endpoint: compatible ? request.Route.Endpoint : null,
                Warning: sent.Adjustments?.Contains("reasoning_effort") == true ? Messages.TheEndpointRejectedReasoningEffortReasoningEffortWas : null,
                WebSearch: sent.WebSearch,
                SearchQueries: searchQueries),
                payload, raw, endpoint.Redactor, request.CallObserver, shortReason, bestEffort: true);
        }
        return (null, wait!.Value);
    }

    internal static void ValidateFinish(LlmCompletion completion, HttpRedactor redactor)
    {
        if (completion.Finish is "MAX_TOKENS" or "length") throw new LlmTruncatedException();
        if (completion.PromptBlocked || completion.Finish is "SAFETY" or "RECITATION" or "PROHIBITED_CONTENT"
            or "BLOCKLIST" or "SPII" or "MODEL_ARMOR" or "IMAGE_SAFETY" or "IMAGE_PROHIBITED_CONTENT"
            or "IMAGE_RECITATION" or "content_filter")
            throw new LlmBlockedException(redactor.Summary(completion.Finish ?? Messages.GenerationBlocked));
        if (completion.Finish is not (null or "STOP" or "stop"))
            throw new InvalidOperationException(UiCulture.Format(Messages.ModelFinishError, redactor.Summary(completion.Finish)));
    }

    // 预留包括思考和正文；发送给模型的硬上限独立于软预算。
    internal static LlmUsage ExpectedUsage(LlmRequest request, string payload) =>
        new((Encoding.UTF8.GetByteCount(payload) + 2L) / 3 + 1024, ExpectedOutputTokens(request), 0, 0);

    internal static int ExpectedOutputTokens(LlmRequest request)
    {
        int expected = request.Purpose switch
        {
            LlmPurpose.Analyze or LlmPurpose.Annotate => AnalysisOutputTokens,
            LlmPurpose.Translate or LlmPurpose.Proofread or LlmPurpose.Judge => TranslationAndJudgeOutputTokens,
            LlmPurpose.Split or LlmPurpose.Ping => SplitAndPingOutputTokens,
            _ => throw new ArgumentOutOfRangeException(nameof(request))
        };
        if (request.Route.Provider is LlmProvider.Vertex or LlmProvider.AiStudio && request.Route.ThinkingLevel?.ToUpperInvariant() is "HIGH" or "XHIGH")
            expected *= 2;
        return Math.Min(request.MaxOutputTokens, expected);
    }

    internal static T Decode<T>(string text, JsonTypeInfo<T> type, LlmSchema schema, bool strict, HttpRedactor redactor)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (!schema.Matches(doc.RootElement, strict)) throw new JsonException();
            return doc.RootElement.Deserialize(type)!;
        }
        catch (JsonException) { throw new LlmFormatException(redactor.Redact(text)); }
    }
}
