using System.Text.Json;
using Google.Apis.Auth.OAuth2;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

internal sealed class VertexAccess(string project, string token)
{
    internal string Project { get; } = project;
    internal string Token { get; } = token;
}

internal sealed class VertexCredentials(VertexSettings settings)
{
    private readonly SemaphoreSlim loading = new(1);
    private GoogleCredential? credential;
    private string? project;

    internal async Task<LlmEndpoint> EndpointAsync(LlmRoute route, string location, CancellationToken ct)
    {
        string id = await ProjectIdAsync(ct);
        var uri = ModelEndpoint(location, id, route.Model);
        return new(uri, await TokenAsync(ct));
    }

    internal async Task<VertexAccess> AccessAsync(CancellationToken ct)
    {
        string id = await ProjectIdAsync(ct);
        return new(id, await TokenAsync(ct));
    }

    private async Task<string> ProjectIdAsync(CancellationToken ct)
    {
        await loading.WaitAsync(ct);
        try
        {
            if (credential == null)
            {
                var account = await LoadAccountAsync(settings, ct);
                project = string.IsNullOrWhiteSpace(settings.ProjectId) ? account.ProjectId : settings.ProjectId;
                credential = account.ToGoogleCredential().CreateScoped("https://www.googleapis.com/auth/cloud-platform");
            }
        }
        finally { loading.Release(); }

        if (string.IsNullOrEmpty(project) || !GeminiClient.Identifier().IsMatch(project)) throw new ArgumentException(Messages.InvalidVertexProjectID);
        return project;
    }

    private async Task<string> TokenAsync(CancellationToken ct)
    {
        try { return await ((ITokenAccess)credential!).GetAccessTokenForRequestAsync(cancellationToken: ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(Messages.CouldnTObtainAVertexAccessTokenCheck);
        }
    }

    internal static Uri ModelEndpoint(string location, string? project, string model)
    {
        var identifier = GeminiClient.Identifier();
        if (string.IsNullOrWhiteSpace(location) || !identifier.IsMatch(location)
            || string.IsNullOrWhiteSpace(project) || !identifier.IsMatch(project)
            || string.IsNullOrWhiteSpace(model) || !identifier.IsMatch(model))
            throw new ArgumentException(Messages.TheVertexProjectRegionOrModelIDIs);
        return new($"https://{Host(location)}/v1/projects/{project}/locations/{location}/publishers/google/models/{model}:generateContent");
    }

    internal static string Host(string location) => location switch
        {
            "global" => "aiplatform.googleapis.com",
            "us" or "eu" => $"aiplatform.{location}.rep.googleapis.com",
            _ => $"{location}-aiplatform.googleapis.com"
        };

    internal static async Task<ServiceAccountCredential> LoadAccountAsync(VertexSettings settings, CancellationToken ct)
    {
        string? path = settings.ResolveCredentialsPath();
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException(Messages.VertexServiceAccountCredentialsAreMissing);
        try
        {
            string json = await File.ReadAllTextAsync(path, ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String && type.GetString() == "service_account")
                return CredentialFactory.FromJson<ServiceAccountCredential>(json);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(Messages.TheVertexServiceAccountCredentialsAreUnreadableOr);
        }
        throw new InvalidOperationException(Messages.VertexRequiresCredentialsWithTypeServiceAccount);
    }
}
