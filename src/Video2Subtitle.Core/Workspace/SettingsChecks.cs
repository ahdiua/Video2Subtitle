using System.Net.Http.Headers;
using System.Text.Json;
using Video2Subtitle.Core.Diagnostics;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Workspace;

public sealed record AccountStatus(bool Valid, string Message, string? ProjectId = null, string? Email = null);
public sealed record ConnectionStatus(string OpenRouter, string AiStudio, string Vertex);
public sealed record ModelListStatus(bool Success, string Message, string[] Models);

public static class SettingsChecks
{
    public static SecretRef KeyReference(string input)
    {
        var reference = new SecretRef(input);
        return ValidReference(reference) ? reference : SecretRef.Unconfigured;
    }

    internal static bool ValidReference(SecretRef reference) => reference.Reference is { } value &&
        (value.StartsWith("env:", StringComparison.Ordinal) ? ValidEnvName(value[4..]) : HasKey(reference));

    internal static bool HasKey(SecretRef secret) => !string.IsNullOrWhiteSpace(ReadKey(secret));

    internal static string? ReadKey(SecretRef secret)
    {
        if (secret.Reference is not { } reference || reference.StartsWith("env:") && !ValidEnvName(reference[4..])) return null;
        try { return secret.ResolveStored(); }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException) { return null; }
    }

    public static string Key(SecretRef secret)
    {
        if (secret.Reference is not { } reference) return "请填写环境变量引用或使用密码框保存密钥。";
        if (reference.StartsWith("env:"))
        {
            string name = reference[4..];
            if (!ValidEnvName(name)) return "请填写有效的环境变量名，例如 env:OR_API。";
            return string.IsNullOrWhiteSpace(secret.ResolveStored()) ? $"环境变量 {name} 未设置，请设置该变量后重新启动应用。" :
                $"已从环境变量 {name} 读取。";
        }
        try { if (!string.IsNullOrWhiteSpace(secret.ResolveStored())) return "当前 Windows 用户可以解密已保存的密钥。"; }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException) { }
        return "当前 Windows 用户无法解密密钥，请重新保存。";
    }

    public static bool ValidEnvName(string name) => name.Length > 0 && (char.IsAsciiLetter(name[0]) || name[0] == '_') &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    public static string Redact(string message, AppSettings settings, bool summarize = true)
    {
        foreach (var secret in new[] { settings.OpenRouterKeyRef, settings.AiStudio.ApiKey, settings.OpenAiCompatible.CurrentKey })
        {
            try { message = HttpDiagnostics.Redact(message, secret.ResolveStored() ?? ""); }
            catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException or ArgumentException) { }
        }
        return summarize ? HttpDiagnostics.Summary(message, "") : HttpDiagnostics.Redact(message, "");
    }

    public static string OpenAiKey(OpenAiEndpointSettings endpoint)
    {
        if (endpoint.Identity == null) return "请先填写有效端点地址。";
        if (endpoint.CurrentKey.Reference != null) return Key(endpoint.CurrentKey);
        return new Uri(endpoint.Identity).IsLoopback ? "本机服务使用无密钥访问。" : "这个端点还没有设置密钥；本机服务可以不填。";
    }

    public static string OpenAiEndpoint(OpenAiEndpointSettings endpoint)
    {
        if (endpoint.BaseUrlError != null) return endpoint.BaseUrlError;
        if (endpoint.BaseUrl.Length == 0) return "尚未填写 OpenAI 兼容端点的 BaseUrl。";
        var uri = new Uri(endpoint.BaseUrl);
        bool key = HasKey(endpoint.CurrentKey);
        string message = $"端点 {endpoint.Identity}，" + (key ? "已配置密钥。" : "使用无密钥访问。");
        if (uri.Scheme == "http" && !uri.IsLoopback && key)
            message += "警告：此非本机地址使用明文 HTTP，密钥可能泄露。";
        return message;
    }

    public static async Task<AccountStatus> AccountAsync(VertexSettings settings, CancellationToken ct)
    {
        string? path = settings.ResolveCredentialsPath();
        if (!File.Exists(path)) return new(false, "未找到服务账号文件，请选择 JSON 或设置 GOOGLE_APPLICATION_CREDENTIALS。");
        try
        {
            await using var stream = File.OpenRead(path);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = json.RootElement;
            string? Field(string name) => root.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
            if (root.ValueKind != JsonValueKind.Object || Field("type") != "service_account") return new(false, "请选择 type 为 service_account 的服务账号文件。");
            string? project = Field("project_id"), email = Field("client_email");
            if (string.IsNullOrWhiteSpace(project) || string.IsNullOrWhiteSpace(email) ||
                !root.TryGetProperty("private_key", out var key) || key.ValueKind != JsonValueKind.String || key.ValueEquals(""))
                return new(false, "服务账号缺少项目 ID、邮箱或私钥，请重新选择凭据。");
            if (!GeminiClient.Identifier().IsMatch(project) || !System.Net.Mail.MailAddress.TryCreate(email, out var address) ||
                address.Address != email) return new(false, "服务账号中的项目 ID 或邮箱无效。");
            if (!string.IsNullOrWhiteSpace(settings.ProjectId) && !GeminiClient.Identifier().IsMatch(settings.ProjectId))
                return new(false, "配置的 Vertex 项目 ID 格式无效。");
            return new(true, $"已读取项目 {project} 的服务账号 {email}。", project, email);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { return new(false, "服务账号文件无法读取，请检查 JSON 格式和文件权限。"); }
    }

    public static Task<EnvironmentReport> ToolsAsync(AppSettings settings, CancellationToken ct) =>
        EnvironmentProbe.CheckAsync(new ToolLocator(settings), new ProcessRunner(), false, ct);

    public static string Tool(ToolStatus tool)
    {
        var name = tool.Name == "mpv" && tool.Path != null && ToolLocator.IsMpvNet(tool.Path) ? "mpv.net" : tool.Name;
        return tool.Error == null ? $"已找到 {name} {tool.Version}，路径为 {tool.Path}。" :
            $"{name} 检查失败（{tool.Error}），请检查{(tool.Path == null ? " PATH" : $"路径 {tool.Path}")}。";
    }

    public static string ProjectsDirectory(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            using var probe = new FileStream(Path.Combine(path, $".write-{Guid.NewGuid():N}"), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            probe.WriteByte(0);
            return "项目根目录可以写入。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return "项目根目录无法写入，请选择有写入权限的文件夹。"; }
    }
}

public sealed class ConnectionTester(HttpClient http)
{
    public async Task<ModelListStatus> OpenAiModelsAsync(OpenAiEndpointSettings endpoint, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint.Resource("models"));
            string key = endpoint.Token();
            if (key.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(endpoint.TimeoutSeconds));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if ((int)response.StatusCode is 404 or 405 or 501)
                return new(true, "这个端点不提供模型列表，请手动填写模型名。", []);
            if ((int)response.StatusCode is 401 or 403) return new(false, "请检查 OpenAI 兼容端点的密钥及访问权限。", []);
            if (!response.IsSuccessStatusCode) return new(false, $"获取模型列表失败（HTTP {(int)response.StatusCode}）。", []);
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token), cancellationToken: timeout.Token);
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array) return new(false, "模型列表缺少 data 数组。", []);
            var redactor = new HttpRedactor(key);
            var models = data.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object &&
                x.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                .Select(x => x.GetProperty("id").GetString()!).Where(id => !string.IsNullOrWhiteSpace(id) && redactor.Redact(id) == id)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return new(true, $"已连接，获取到 {models.Length} 个模型。", models);
        }
        catch (ArgumentException ex) { return new(false, HttpDiagnostics.Summary(ex.Message, SettingsChecks.ReadKey(endpoint.CurrentKey) ?? ""), []); }
        catch (Exception) when (!ct.IsCancellationRequested) { return new(false, "获取模型列表失败，请检查地址、网络和密钥设置。", []); }
    }

    internal Func<VertexSettings, CancellationToken, Task<VertexAccess>> GetAccess { get; init; } =
        (settings, ct) => new VertexCredentials(settings).AccessAsync(ct);

    public async Task<ConnectionStatus> TestAsync(AppSettings settings, CancellationToken ct)
    {
        var checks = await Task.WhenAll(CheckKeyAsync("OpenRouter", settings.OpenRouterKeyRef, false, ct),
            CheckKeyAsync("AI Studio", settings.AiStudio.ApiKey, true, ct), CheckVertexAsync(settings.Vertex, ct));
        return new(checks[0], checks[1], checks[2]);
    }

    private async Task<string> CheckKeyAsync(string name, SecretRef reference, bool google, CancellationToken ct)
    {
        try
        {
            string? key = SettingsChecks.ReadKey(reference);
            if (string.IsNullOrWhiteSpace(key)) return SettingsChecks.Key(reference);
            if (key.Any(c => c <= ' ' || c > '~')) return $"{name} 密钥格式无效，请重新设置。";
            using var request = new HttpRequestMessage(HttpMethod.Get, google ?
                "https://generativelanguage.googleapis.com/v1beta/models" : "https://openrouter.ai/api/v1/key");
            if (google) request.Headers.Add("x-goog-api-key", key);
            else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            return response.IsSuccessStatusCode ? $"{name} 密钥验证成功。" :
                $"{name} 验证失败（HTTP {(int)response.StatusCode}），请检查密钥及访问权限。";
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return $"{name} 验证失败，请检查网络和密钥设置。"; }
    }

    private async Task<string> CheckVertexAsync(VertexSettings settings, CancellationToken ct)
    {
        var account = await SettingsChecks.AccountAsync(settings, ct);
        if (!account.Valid) return account.Message;
        try
        {
            var access = await GetAccess(settings, ct);
            string expected = string.IsNullOrWhiteSpace(settings.ProjectId) ? account.ProjectId! : settings.ProjectId;
            if (access.Project != expected || string.IsNullOrEmpty(access.Token)) return "Vertex 项目 ID 或令牌无效，请检查服务账号设置。";
            return expected == account.ProjectId ? $"已取得 Vertex 访问令牌，项目 ID 已与服务账号核对（{expected}）。" :
                $"已取得访问令牌，指定项目 {expected} 与账号所属项目 {account.ProjectId} 不同，请确认跨项目授权。";
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return "Vertex 验证失败，请检查网络、服务账号和系统时间。"; }
    }
}
