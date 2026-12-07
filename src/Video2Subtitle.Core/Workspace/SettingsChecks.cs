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

public static partial class SettingsChecks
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
        if (secret.Reference is not { } reference) return Messages.EnterAnEnvironmentVariableReferenceOrSaveAn;
        if (reference.StartsWith("env:"))
        {
            string name = reference[4..];
            if (!ValidEnvName(name)) return Messages.EnterAValidEnvironmentVariableNameEG;
            return string.IsNullOrWhiteSpace(secret.ResolveStored()) ? UiCulture.Format(Messages.TheEnvironmentVariableIsNotSetSetIt, name) :
                UiCulture.Format(Messages.ReadFromTheEnvironmentVariable, name);
        }
        try { if (!string.IsNullOrWhiteSpace(secret.ResolveStored())) return Messages.TheCurrentWindowsAccountCanDecryptTheSaved; }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException) { }
        return Messages.TheCurrentWindowsAccountCannotDecryptTheAPI;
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
        if (endpoint.Identity == null) return Messages.EnterAValidEndpointURLFirst;
        if (endpoint.CurrentKey.Reference != null) return Key(endpoint.CurrentKey);
        return new Uri(endpoint.Identity).IsLoopback ? Messages.TheLocalServiceUsesAccessWithoutAnAPI : Messages.NoAPIKeyConfiguredForThisEndpointLocal;
    }

    public static string OpenAiEndpoint(OpenAiEndpointSettings endpoint)
    {
        if (endpoint.BaseUrlError != null) return endpoint.BaseUrlError;
        if (endpoint.BaseUrl.Length == 0) return Messages.TheOpenAICompatibleEndpointBaseUrlIsEmpty;
        var uri = new Uri(endpoint.BaseUrl);
        bool key = HasKey(endpoint.CurrentKey);
        string message = UiCulture.Format(key ? Messages.EndpointWithKey : Messages.EndpointWithoutKey, endpoint.Identity);
        if (uri.Scheme == "http" && !uri.IsLoopback && key)
            message = UiCulture.Format(Messages.UnencryptedEndpointWarning, message);
        return message;
    }

    public static async Task<AccountStatus> AccountAsync(VertexSettings settings, CancellationToken ct)
    {
        string? path = settings.ResolveCredentialsPath();
        if (!File.Exists(path)) return new(false, Messages.ServiceAccountFileNotFoundChooseAJSON);
        try
        {
            await using var stream = File.OpenRead(path);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = json.RootElement;
            string? Field(string name) => root.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
            if (root.ValueKind != JsonValueKind.Object || Field("type") != "service_account") return new(false, Messages.ChooseAServiceAccountFileWithTypeService);
            string? project = Field("project_id"), email = Field("client_email");
            if (string.IsNullOrWhiteSpace(project) || string.IsNullOrWhiteSpace(email) ||
                !root.TryGetProperty("private_key", out var key) || key.ValueKind != JsonValueKind.String || key.ValueEquals(""))
                return new(false, Messages.TheServiceAccountLacksAProjectIDEmail);
            if (!GeminiClient.Identifier().IsMatch(project) || !System.Net.Mail.MailAddress.TryCreate(email, out var address) ||
                address.Address != email) return new(false, Messages.InvalidServiceAccountProjectIDOrEmail);
            if (!string.IsNullOrWhiteSpace(settings.ProjectId) && !GeminiClient.Identifier().IsMatch(settings.ProjectId))
                return new(false, Messages.InvalidConfiguredVertexProjectID);
            return new(true, UiCulture.Format(Messages.LoadedServiceAccountForProject, project, email), project, email);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { return new(false, Messages.CouldnTReadTheServiceAccountFileCheck); }
    }

    public static Task<EnvironmentReport> ToolsAsync(AppSettings settings, CancellationToken ct) =>
        EnvironmentProbe.CheckAsync(new ToolLocator(settings), new ProcessRunner(), false, ct);

    public static string Tool(ToolStatus tool)
    {
        var name = tool.Name == "mpv" && tool.Path != null && ToolLocator.IsMpvNet(tool.Path) ? "mpv.net" : tool.Name;
        return tool.Error == null ? UiCulture.Format(Messages.FoundAt, name, tool.Version, tool.Path) :
            UiCulture.Format(Messages.CheckFailedCheck, name, tool.Error, (tool.Path == null ? " PATH" : UiCulture.Format(Messages.Path, tool.Path)));
    }

    public static string ProjectsDirectory(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            using var probe = new FileStream(Path.Combine(path, $".write-{Guid.NewGuid():N}"), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            probe.WriteByte(0);
            return Messages.TheProjectRootFolderIsWritable;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return Messages.TheProjectRootFolderIsNotWritableChoose; }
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
                return new(true, Messages.ThisEndpointHasNoModelListEnterThe, []);
            if ((int)response.StatusCode is 401 or 403) return new(false, Messages.CheckTheOpenAICompatibleEndpointSAPIKey, []);
            if (!response.IsSuccessStatusCode) return new(false, UiCulture.Format(Messages.CouldnTFetchTheModelListHTTP, (int)response.StatusCode), []);
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token), cancellationToken: timeout.Token);
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array) return new(false, Messages.TheModelListIsMissingTheDataArray, []);
            var redactor = new HttpRedactor(key);
            var models = data.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object &&
                x.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                .Select(x => x.GetProperty("id").GetString()!).Where(id => !string.IsNullOrWhiteSpace(id) && redactor.Redact(id) == id)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return new(true, UiCulture.Format(Messages.ConnectedModelsAvailable, models.Length), models);
        }
        catch (ArgumentException ex) { return new(false, HttpDiagnostics.Summary(ex.Message, SettingsChecks.ReadKey(endpoint.CurrentKey) ?? ""), []); }
        catch (Exception) when (!ct.IsCancellationRequested) { return new(false, Messages.CouldnTFetchTheModelListCheckThe, []); }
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
            if (key.Any(c => c <= ' ' || c > '~')) return UiCulture.Format(Messages.InvalidAPIKeyFormatSetItAgain, name);
            using var request = new HttpRequestMessage(HttpMethod.Get, google ?
                "https://generativelanguage.googleapis.com/v1beta/models" : "https://openrouter.ai/api/v1/key");
            if (google) request.Headers.Add("x-goog-api-key", key);
            else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            return response.IsSuccessStatusCode ? UiCulture.Format(Messages.APIKeyVerified, name) :
                UiCulture.Format(Messages.VerificationFailedHTTPCheckTheAPIKeyAnd, name, (int)response.StatusCode);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return UiCulture.Format(Messages.VerificationFailedCheckTheNetworkAndAPIKey, name); }
    }

    private async Task<string> CheckVertexAsync(VertexSettings settings, CancellationToken ct)
    {
        var account = await SettingsChecks.AccountAsync(settings, ct);
        if (!account.Valid) return account.Message;
        try
        {
            var access = await GetAccess(settings, ct);
            string expected = string.IsNullOrWhiteSpace(settings.ProjectId) ? account.ProjectId! : settings.ProjectId;
            if (access.Project != expected || string.IsNullOrEmpty(access.Token)) return Messages.InvalidVertexProjectIDOrTokenCheckThe;
            return expected == account.ProjectId ? UiCulture.Format(Messages.ObtainedAVertexAccessTokenAndVerifiedThe, expected) :
                UiCulture.Format(Messages.ObtainedAnAccessTokenTheConfiguredProjectDiffers, expected, account.ProjectId);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return Messages.VertexVerificationFailedCheckTheNetworkServiceAccount; }
    }
}
