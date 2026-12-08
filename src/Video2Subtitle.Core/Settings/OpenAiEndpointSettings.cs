using Video2Subtitle.Core.Pipeline;
using System.Text.Json.Serialization;

namespace Video2Subtitle.Core.Settings;

public enum StructuredOutputMode { Auto, JsonSchema, JsonObject, PromptOnly }

public sealed record EndpointPreset(string Name, string BaseUrl);

public sealed record ModelTokenRates(decimal? Input = null, decimal? Output = null, decimal? CachedInput = null)
{
    internal LlmPricing? Price => Input is >= 0 && Output is >= 0 && CachedInput is not < 0
        ? new(Input.Value, Output.Value, CachedInput) : null;
}

public sealed record OpenAiEndpointSettings
{
    private static string QueryError => Messages.TheEndpointURLCannotContainQueryParametersEnter;
    private readonly string address = "";

    public OpenAiEndpointSettings() { }

    [JsonConstructor]
    internal OpenAiEndpointSettings(string? baseUrl)
    {
        int query = baseUrl?.IndexOf('?') ?? -1;
        if (query < 0) BaseUrl = baseUrl ?? "";
        else
        {
            // 旧设置仅保留待修正的地址和问号，避免截去查询后静默请求另一个部署。
            try { address = Normalize(baseUrl![..query]) + "?"; }
            catch (ArgumentException) { address = "?"; }
        }
    }

    public string BaseUrl
    {
        get => address;
        init => address = string.IsNullOrWhiteSpace(value) ? "" : Normalize(value);
    }
    public Dictionary<string, SecretRef> KeysByEndpoint { get; init; } = [];
    public StructuredOutputMode StructuredOutput { get; init; }
    public int TimeoutSeconds { get; init; } = 600;
    public int MaxConcurrency { get; init; } = 1;
    public Dictionary<string, Dictionary<string, ModelTokenRates>> PricesByEndpoint { get; init; } = [];

    [JsonIgnore]
    public string? BaseUrlError => BaseUrl.Contains('?') ? QueryError : null;
    [JsonIgnore]
    public string? Identity => BaseUrl.Length == 0 || BaseUrlError != null ? null : BaseUrl;
    [JsonIgnore]
    public SecretRef CurrentKey => Identity is { } id && KeysByEndpoint.TryGetValue(id, out var key) ? key : SecretRef.Unconfigured;
    public override string ToString() => Identity ?? Messages.NotConfigured;

    public ModelTokenRates? RatesFor(string model) =>
        Identity is { } id ? PricesByEndpoint.GetValueOrDefault(id)?.GetValueOrDefault(model) : null;

    public OpenAiEndpointSettings WithKey(SecretRef reference)
    {
        string id = Identity ?? throw new ArgumentException(BaseUrlError ?? Messages.EnterAValidEndpointURLFirst);
        if (CurrentKey.Reference == reference.Reference) return this;
        var keys = new Dictionary<string, SecretRef>(KeysByEndpoint);
        if (reference.Reference == null) keys.Remove(id);
        else keys[id] = reference;
        return this with { KeysByEndpoint = keys };
    }

    public LlmRoute Bind(LlmRoute route)
    {
        string? id = route.Provider == LlmProvider.OpenAiCompatible ? Identity : null;
        return route.Endpoint == id ? route : route with { Endpoint = id };
    }

    public static IReadOnlyList<EndpointPreset> Presets => [
        new("OpenAI", "https://api.openai.com/v1"), new("DeepSeek", "https://api.deepseek.com"),
        new(Messages.SiliconFlow, "https://api.siliconflow.cn/v1"), new(Messages.AlibabaCloudModelStudioBeijing, "https://dashscope.aliyuncs.com/compatible-mode/v1"),
        new("Moonshot", "https://api.moonshot.cn/v1"), new("Ollama", "http://localhost:11434/v1"),
        new("LM Studio", "http://localhost:1234/v1") ];

    public static string Normalize(string value)
    {
        if (value.Contains('?')) throw new ArgumentException(QueryError).WithFailure(PipelineFailure.CompatibleKey);
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException(Messages.TheOpenAICompatibleEndpointRequiresAnHTTPOr);
        string path = uri.AbsolutePath.TrimEnd('/');
        const string suffix = "/chat/completions";
        if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) path = path[..^suffix.Length].TrimEnd('/');
        return uri.GetLeftPart(UriPartial.Authority) + path;
    }

    public void Validate(bool required)
    {
        if (required && BaseUrlError != null) throw new ArgumentException(BaseUrlError);
        if (required && BaseUrl.Length == 0) throw new ArgumentException(Messages.EnterTheBaseUrlForTheOpenAICompatibleEndpoint);
        if (!Enum.IsDefined(StructuredOutput)) throw new ArgumentException(Messages.SelectAValidStructuredOutputFormat);
        if (TimeoutSeconds is < 1 or > 86400 || MaxConcurrency is < 1 or > 64)
            throw new ArgumentException(Messages.RequestTimeoutMustBeSecondsConcurrencyMustBe);
        if (PricesByEndpoint.Keys.Concat(KeysByEndpoint.Keys).Any(id => Normalize(id) != id))
            throw new ArgumentException(Messages.PriceAndAPIKeyGroupsMustUseNormalized).WithFailure(PipelineFailure.CompatibleKey);
        if (PricesByEndpoint.Values.SelectMany(models => models.Values).Any(p => p.Input is < 0 || p.Output is < 0 || p.CachedInput is < 0))
            throw new ArgumentException(Messages.OpenAICompatibleModelPricesMustBeNonnegative);
    }

    internal Uri Resource(string resource)
    {
        Validate(true);
        return new(BaseUrl + "/" + resource);
    }

    internal string Token()
    {
        string token = CurrentKey.ResolveStored(PipelineFailure.CompatibleKey) ?? "";
        if (token.Any(c => c <= ' ' || c > '~')) throw new ArgumentException(Messages.InvalidOpenAICompatibleAPIKeyFormat).WithFailure(PipelineFailure.CompatibleKey);
        return token;
    }

    internal static string MissingPrice => Messages.EnterInputAndOutputPricesForThisModel;

    internal void CheckIdentity(LlmRoute route)
    {
        if (route.Provider != LlmProvider.OpenAiCompatible) return;
        if (Identity is not { } identity) throw new ArgumentException(BaseUrlError ?? Messages.EnterTheBaseUrlForTheOpenAICompatibleEndpoint);
        if (route.Endpoint != identity)
            throw new InvalidOperationException(UiCulture.Format(Messages.RequestRouteEndpointMismatch, route, route.Endpoint ?? Messages.UnknownIdentity, identity));
    }

    public void CheckRoute(LlmRoute? route, bool limited)
    {
        if (route?.Provider != LlmProvider.OpenAiCompatible) return;
        CheckIdentity(route);
        Validate(true);
        if (limited && RatesFor(route.Model)?.Price == null)
            throw new Llm.LlmBudgetException($"{route}：{MissingPrice}");
    }
}
