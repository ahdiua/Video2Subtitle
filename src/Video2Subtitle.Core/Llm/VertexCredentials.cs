using System.Text.Json;
using System.Text.RegularExpressions;
using Google.Apis.Auth.OAuth2;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

internal sealed class VertexAccess(string project, string token)
{
    internal string Project { get; } = project;
    internal string Token { get; } = token;
}

internal sealed partial class VertexCredentials(VertexSettings settings)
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

        if (string.IsNullOrEmpty(project) || !Identifier().IsMatch(project)) throw new ArgumentException("Vertex 项目 ID 无效");
        return project;
    }

    private async Task<string> TokenAsync(CancellationToken ct)
    {
        try { return await ((ITokenAccess)credential!).GetAccessTokenForRequestAsync(cancellationToken: ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException("Vertex 服务账号换取访问令牌失败，请检查网络、账号状态和系统时间");
        }
    }

    internal static Uri ModelEndpoint(string location, string? project, string model)
    {
        if (string.IsNullOrWhiteSpace(location) || !Identifier().IsMatch(location)
            || string.IsNullOrWhiteSpace(project) || !Identifier().IsMatch(project)
            || string.IsNullOrWhiteSpace(model) || !Identifier().IsMatch(model))
            throw new ArgumentException("Vertex 项目、区域或模型 ID 缺失或含无效字符");
        return new($"https://{Host(location)}/v1/projects/{project}/locations/{location}/publishers/google/models/{model}:generateContent");
    }

    internal static string Host(string location) => location switch
        {
            "global" => "aiplatform.googleapis.com",
            "us" or "eu" => $"aiplatform.{location}.rep.googleapis.com",
            _ => $"{location}-aiplatform.googleapis.com"
        };

    [GeneratedRegex(@"\A[a-zA-Z0-9][a-zA-Z0-9.-]*\z")]
    private static partial Regex Identifier();

    internal static async Task<ServiceAccountCredential> LoadAccountAsync(VertexSettings settings, CancellationToken ct)
    {
        string? path = settings.ResolveCredentialsPath();
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("未设置 Vertex 服务账号凭据");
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
            throw new InvalidOperationException("Vertex 服务账号凭据无法读取或格式无效");
        }
        throw new InvalidOperationException("Vertex 只接受 type 为 service_account 的凭据");
    }
}
