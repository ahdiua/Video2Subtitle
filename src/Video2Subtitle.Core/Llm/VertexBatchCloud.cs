using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Video2Subtitle.Core.Diagnostics;
using Video2Subtitle.Core.Serialization;

namespace Video2Subtitle.Core.Llm;

internal sealed class BatchCloudHttp(HttpClient http, Func<CancellationToken, Task<VertexAccess>> credentials)
{
    internal static readonly HttpClient Shared = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(30) };

    internal async Task<HttpResponseMessage> SendAsync(HttpMethod method, Func<string, string> url, HttpContent? content,
        string permission, CancellationToken ct, bool allowNotFound = false)
    {
        using var message = new HttpRequestMessage { Method = method, Content = content };
        var access = await credentials(ct);
        message.RequestUri = new Uri(url(access.Project));
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.Token);
        var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode || allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return response;
        using (response)
        {
            string detail = HttpDiagnostics.Summary(await response.Content.ReadAsStringAsync(ct), access.Token);
            string hint = response.StatusCode == HttpStatusCode.Forbidden ? UiCulture.Format(Messages.Check, permission) : "";
            throw new HttpRequestException(UiCulture.Format(Messages.CloudServiceReturnedHTTP, (int)response.StatusCode, hint, detail), null, response.StatusCode);
        }
    }
}

internal sealed record GcsPath(string Bucket, string Name)
{
    public override string ToString() => $"gs://{Bucket}/{Name}";
    internal GcsPath Child(string child) => new(Bucket, Name.Length == 0 ? child : Name.TrimEnd('/') + "/" + child);

    internal static GcsPath Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !value.StartsWith("gs://", StringComparison.Ordinal))
            throw new ArgumentException(Messages.EnterGsBucketPrefixInVertexBatchBucket);
        string[] parts = value[5..].Split('/', 2);
        if (!Regex.IsMatch(parts[0], @"\A[a-z0-9][a-z0-9._-]*\z") || value.Any(char.IsControl))
            throw new ArgumentException(Messages.InvalidGCSBucketOrObjectName);
        return new(parts[0], parts.ElementAtOrDefault(1) ?? "");
    }
}

internal sealed record GcsObject(string Name, string Generation);

internal sealed class GcsClient(BatchCloudHttp cloud)
{
    private static string Objects(GcsPath path) => $"https://storage.googleapis.com/storage/v1/b/{path.Bucket}/o";
    private static string Object(GcsPath path) => Objects(path) + "/" + Uri.EscapeDataString(path.Name);

    internal async Task<string> UploadAsync(GcsPath path, string file, CancellationToken ct)
    {
        using var content = new StreamContent(File.OpenRead(file));
        content.Headers.ContentType = new("application/jsonl");
        using var response = await cloud.SendAsync(HttpMethod.Post, _ =>
            $"https://storage.googleapis.com/upload/storage/v1/b/{path.Bucket}/o?uploadType=media&ifGenerationMatch=0&name={Uri.EscapeDataString(path.Name)}",
            content, Messages.TheServiceAccountSStorageObjectsCreatePermission, ct);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        return Generation(json);
    }

    private static string Generation(JsonNode? json) =>
        json?["generation"]?.ToString() is { Length: > 0 } generation && generation.All(char.IsAsciiDigit)
            ? generation : throw new InvalidDataException(Messages.TheGCSObjectHasNoValidGenerationProcessing);

    internal async Task VerifyInputAsync(GcsPath path, string? generation, long bytes, CancellationToken ct)
    {
        using var response = await cloud.SendAsync(HttpMethod.Get, _ => Object(path) + "?fields=generation,size", null,
            Messages.TheServiceAccountSStorageObjectsGetPermission, ct, allowNotFound: true);
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
            if (generation != null && Generation(json) == generation && long.TryParse(json?["size"]?.ToString(), out long size) && size == bytes) return;
        }
        throw new InvalidDataException(Messages.CloudInputIsMissingOrItsGenerationOr);
    }

    internal async Task<GcsObject[]> ListAsync(GcsPath prefix, CancellationToken ct)
    {
        List<GcsObject> names = [];
        string? page = null;
        do
        {
            string url = Objects(prefix) + "?prefix=" + Uri.EscapeDataString(prefix.Name) +
                (page == null ? "" : "&pageToken=" + Uri.EscapeDataString(page));
            using var response = await cloud.SendAsync(HttpMethod.Get, _ => url, null, Messages.TheServiceAccountSStorageObjectsListPermission, ct);
            var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!.AsObject();
            foreach (var item in json["items"]?.AsArray() ?? [])
            {
                if ((string?)item?["name"] is not { } name || !name.StartsWith(prefix.Name, StringComparison.Ordinal))
                    throw new InvalidDataException(Messages.GCSReturnedAnObjectOutsideTheOutputPrefix);
                names.Add(new(name, Generation(item)));
            }
            page = (string?)json["nextPageToken"];
        } while (!string.IsNullOrEmpty(page));
        return names.Distinct().OrderBy(o => o.Name, StringComparer.Ordinal).ToArray();
    }

    internal async Task DownloadAsync(GcsPath path, string generation, string destination, CancellationToken ct)
    {
        using var response = await cloud.SendAsync(HttpMethod.Get, _ => Object(path) + "?alt=media&generation=" + Uri.EscapeDataString(generation), null,
            Messages.TheServiceAccountSStorageObjectsGetPermission2, ct);
        await AtomicJson.WriteFileAsync(destination, stream => response.Content.CopyToAsync(stream, ct), ct);
    }

    internal async Task DeleteAsync(GcsPath path, string generation, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(generation) || !generation.All(char.IsAsciiDigit)) throw new InvalidDataException(Messages.CannotDeleteAGCSObjectWithAnUnknown);
        try
        {
            using var response = await cloud.SendAsync(HttpMethod.Delete, _ => Object(path) + "?ifGenerationMatch=" + generation, null,
                Messages.TheServiceAccountSStorageObjectsDeletePermission, ct, allowNotFound: true);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed)
        { /* 归档的代次已被替换，保留新对象。 */ }
    }
}

public sealed record VertexBatchStatus(string Name, string State, long Succeeded, long Failed, string? Error = null)
{
    public string? OutputDirectory { get; init; }
    public bool HasCompletionStats { get; init; }
    public bool StatsRegressed { get; init; }
    internal bool MissingSucceeded { get; init; }
    internal bool MissingFailed { get; init; }

    internal VertexBatchStatus After(VertexBatchStatus prior)
    {
        if (Name != prior.Name) throw new InvalidDataException(Messages.TheQueryReturnedADifferentVertexJobName);
        bool lower = !MissingSucceeded && Succeeded < prior.Succeeded || !MissingFailed && Failed < prior.Failed;
        return this with
        {
            Succeeded = Math.Max(Succeeded, prior.Succeeded), Failed = Math.Max(Failed, prior.Failed),
            HasCompletionStats = HasCompletionStats || prior.HasCompletionStats &&
                (!Terminal || prior.Terminal || prior.Succeeded > 0 || prior.Failed > 0),
            StatsRegressed = lower || prior.StatsRegressed &&
                (!HasCompletionStats || MissingSucceeded && prior.Succeeded > 0 || MissingFailed && prior.Failed > 0),
            OutputDirectory = string.IsNullOrWhiteSpace(OutputDirectory) ? prior.OutputDirectory : OutputDirectory
        };
    }
    internal bool Terminal => State is "JOB_STATE_SUCCEEDED" or "JOB_STATE_FAILED" or "JOB_STATE_CANCELLED" or
        "JOB_STATE_EXPIRED" or "JOB_STATE_PARTIALLY_SUCCEEDED" or "LOCAL_ABANDONED";
    internal bool Successful => State is "JOB_STATE_SUCCEEDED" or "JOB_STATE_PARTIALLY_SUCCEEDED";
}

internal sealed class VertexBatchClient(BatchCloudHttp cloud)
{
    private static string AgentPermissions => Messages.TheVertexServiceAgentSPermissionsToRead;

    internal static void ValidateLocation(string location)
    {
        if (string.IsNullOrEmpty(location) || !Regex.IsMatch(location, @"\A[a-z][a-z0-9-]*\z"))
            throw new ArgumentException(Messages.InvalidVertexBatchLocation);
    }

    private static string Host(string location)
    {
        ValidateLocation(location);
        return $"https://{VertexCredentials.Host(location)}/v1/";
    }

    private static string Collection(string project, string location) =>
        Host(location) + $"projects/{Uri.EscapeDataString(project)}/locations/{location}/batchPredictionJobs";

    private static string Job(string name, string location)
    {
        string[] parts = name.Split('/');
        if (parts.Length != 6 || parts[0] != "projects" || parts[2] != "locations" || parts[3] != location ||
            parts[4] != "batchPredictionJobs" || !Regex.IsMatch(parts[1], @"\A[a-zA-Z0-9_-]+\z") ||
            !Regex.IsMatch(parts[5], @"\A[a-zA-Z0-9_-]+\z")) throw new InvalidDataException(Messages.InvalidVertexJobResourceName);
        return Host(location) + name;
    }

    internal async Task<VertexBatchStatus> CreateAsync(string display, string model, string location, string input, string output, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["displayName"] = display, ["model"] = "publishers/google/models/" + model,
            ["inputConfig"] = new JsonObject { ["instancesFormat"] = "jsonl", ["gcsSource"] = new JsonObject { ["uris"] = new JsonArray(input) } },
            ["outputConfig"] = new JsonObject { ["predictionsFormat"] = "jsonl", ["gcsDestination"] = new JsonObject { ["outputUriPrefix"] = output } }
        };
        using var response = await cloud.SendAsync(HttpMethod.Post, project => Collection(project, location),
            new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            UiCulture.Format(Messages.BatchCreatePermissions, AgentPermissions), ct);
        return Parse(JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!);
    }

    internal static string AbandonHint(string display) =>
        UiCulture.Format(Messages.SubmissionIsUnconfirmedInTheVertexConsoleVerify, display, display);

    // 创建响应丢失时只查找本次唯一 displayName。
    internal async Task<VertexBatchStatus?> FindAsync(string display, string location, CancellationToken ct)
    {
        string filter = Uri.EscapeDataString($"displayName=\"{display}\"");
        string? page = null;
        VertexBatchStatus? match = null;
        do
        {
            string query = "?filter=" + filter + (page == null ? "" : "&pageToken=" + Uri.EscapeDataString(page));
            using var response = await cloud.SendAsync(HttpMethod.Get, p => Collection(p, location) + query,
                null, UiCulture.Format(Messages.TheServiceAccountSAiplatformBatchPredictionJobsListPermission, AbandonHint(display)), ct);
            var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!.AsObject();
            foreach (var job in json["batchPredictionJobs"]?.AsArray() ?? [])
            {
                if ((string?)job?["displayName"] != display) continue;
                if (match != null) throw new InvalidDataException(UiCulture.Format(Messages.MultipleJobsNamedWereFoundRecoveryIsAmbiguous, display));
                match = Parse(job!);
            }
            page = (string?)json["nextPageToken"];
        } while (!string.IsNullOrEmpty(page));
        return match;
    }

    internal async Task<VertexBatchStatus> GetAsync(VertexBatchStatus previous, string location, CancellationToken ct)
    {
        using var response = await cloud.SendAsync(HttpMethod.Get, _ => Job(previous.Name, location), null, Messages.TheServiceAccountSAiplatformBatchPredictionJobsGetPermission, ct);
        return Parse(JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!).After(previous);
    }

    internal async Task CancelAsync(string name, string location, CancellationToken ct)
    {
        using var response = await cloud.SendAsync(HttpMethod.Post, _ => Job(name, location) + ":cancel",
            new StringContent("{}", Encoding.UTF8, "application/json"), Messages.TheServiceAccountSAiplatformBatchPredictionJobsCancelPermission, ct);
    }

    private static VertexBatchStatus Parse(JsonNode json)
    {
        long Count(string key) => json["completionStats"]?[key] is not { } value ? 0 :
            long.TryParse(value.ToString(), out long n) && n >= 0 ? n : throw new InvalidDataException(UiCulture.Format(Messages.InvalidVertexJobCount, key));
        string? error = (string?)json["error"]?["message"];
        if (json["error"]?["code"]?.ToString() is "7" or "403") error = UiCulture.Format(Messages.BatchPermissionDenied, AgentPermissions, error);
        return new((string?)json["name"] ?? throw new InvalidDataException(Messages.TheVertexResponseIsMissingTheJobName),
            (string?)json["state"] ?? "JOB_STATE_PENDING", Count("successfulCount"), Count("failedCount"),
            error == null ? null : HttpDiagnostics.Summary(error, ""))
            {
                OutputDirectory = (string?)json["outputInfo"]?["gcsOutputDirectory"],
                HasCompletionStats = json["completionStats"]?["successfulCount"] != null || json["completionStats"]?["failedCount"] != null,
                MissingSucceeded = json["completionStats"]?["successfulCount"] == null,
                MissingFailed = json["completionStats"]?["failedCount"] == null
            };
    }
}
