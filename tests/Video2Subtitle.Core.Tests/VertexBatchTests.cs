using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Translation;
using Xunit;

namespace Video2Subtitle.Core.Tests;

// 仅处理内存中的对象和任务。任何未实现的 URL 都直接使测试失败。
internal sealed class BatchHandler : HttpMessageHandler
{
    internal sealed class Job(JsonObject body, string name, JsonObject[] input)
    {
        internal JsonObject Body = body;
        internal string Name = name;
        internal JsonObject[] Input = input;
        internal string State = "JOB_STATE_RUNNING";
        internal int Polls;
        internal long? Reported;
        internal string Directory => (string)Body["outputConfig"]!["gcsDestination"]!["outputUriPrefix"]! + "/prediction";
        internal JsonObject Status() => new()
        {
            ["name"] = Name, ["displayName"] = (string?)Body["displayName"], ["state"] = State,
            ["outputInfo"] = new JsonObject { ["gcsOutputDirectory"] = Directory },
            ["completionStats"] = new JsonObject { ["successfulCount"] = (Reported ?? (State == "JOB_STATE_SUCCEEDED" ? Input.Length : 0)).ToString(),
                ["failedCount"] = 0 }
        };
    }

    internal readonly Dictionary<string, string> Objects = [];
    internal readonly List<Job> Jobs = [];
    internal readonly List<(string Method, string Url)> Sent = [];
    internal Func<int, int, JsonObject, JsonObject> Output = Success;
    internal string FinalState = "JOB_STATE_SUCCEEDED";
    internal bool Deny, LoseCreateResponse, FailOneDelete, DenyOneCreate;
    internal int PollsBeforeFinish = 2;
    internal int PageSize = 1;
    internal Action<Job>? AfterExport;
    internal Action<Job, JsonObject>? ChangeStatus;
    internal Func<CancellationToken, Task>? Downloading;
    internal bool LoseUploadResponse;
    internal long? MetadataSize;
    internal Func<string, CancellationToken, Task>? Uploaded;
    internal int AnalysisCalls;
    internal bool DenyList, InterruptBeforeCreate;
    internal readonly Dictionary<string, long> Generations = [];
    internal Action<string>? BeforeDelete;
    private long generation;
    internal void Put(string name, string contents)
    {
        Objects[name] = contents;
        Generations[name] = ++generation;
    }

    internal static IndependentBatch Payload(JsonObject request) => System.Text.Json.JsonSerializer.Deserialize(
        (string)request["contents"]![0]!["parts"]![0]!["text"]!, BatchTranslationData.Json.IndependentBatch)!;

    internal static JsonObject Success(int round, int index, JsonObject request)
    {
        var items = new JsonArray(Payload(request).Items.Select(i => (JsonNode)new JsonObject
            { ["id"] = i.Id, ["zh"] = $"翻译{i.Id}。", ["src_fix"] = null }).ToArray());
        return Prediction(request, items);
    }

    internal static JsonObject Prediction(JsonObject request, JsonArray items, string finish = "STOP") => new()
    {
        ["request"] = request.DeepClone(), ["status"] = "", ["processed_time"] = "2026-12-06T00:00:00Z",
        ["response"] = new JsonObject
        {
            ["candidates"] = new JsonArray(new JsonObject { ["finishReason"] = finish,
                ["content"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject
                    { ["text"] = new JsonObject { ["items"] = items }.ToJsonString() }) } }),
            ["usageMetadata"] = new JsonObject { ["promptTokenCount"] = 100, ["cachedContentTokenCount"] = 20,
                ["candidatesTokenCount"] = 8, ["thoughtsTokenCount"] = 2 }
        }
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
    {
        Assert.Equal("Bearer", message.Headers.Authorization?.Scheme);
        Assert.Equal("offline-access", message.Headers.Authorization?.Parameter);
        var uri = message.RequestUri!;
        Sent.Add((message.Method.Method, uri.AbsoluteUri));
        if (uri.AbsolutePath == "/offline-analysis")
        {
            AnalysisCalls++;
            return Reply("""{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"{\"synopsis\":\"概要\",\"tone\":\"平静\",\"characters\":[],\"terms\":[]}"}]}}]}""");
        }
        if (Deny) return Reply("permission denied", HttpStatusCode.Forbidden);
        var query = HttpUtility.ParseQueryString(uri.Query);
        if (uri.Host == "storage.googleapis.com")
        {
            if (message.Method == HttpMethod.Post)
            {
                Assert.Equal("/upload/storage/v1/b/test-bucket/o", uri.AbsolutePath);
                Assert.Equal("media", query["uploadType"]);
                string objectName = query["name"]!;
                if (query["ifGenerationMatch"] == "0" && Objects.ContainsKey(objectName)) return Reply("exists", HttpStatusCode.PreconditionFailed);
                Put(objectName, await message.Content!.ReadAsStringAsync(ct));
                if (Uploaded != null) await Uploaded(objectName, ct);
                if (LoseUploadResponse) { LoseUploadResponse = false; throw new HttpRequestException("模拟上传确认丢失"); }
                return Reply(new JsonObject { ["name"] = objectName, ["generation"] = Generations[objectName].ToString() }.ToJsonString());
            }
            const string collection = "/storage/v1/b/test-bucket/o";
            if (uri.AbsolutePath == collection)
            {
                var keys = Objects.Keys.Where(k => k.StartsWith(query["prefix"]!, StringComparison.Ordinal)).Order().ToArray();
                int skip = int.Parse(query["pageToken"] ?? "0");
                return Reply(new JsonObject { ["items"] = new JsonArray(keys.Skip(skip).Take(PageSize)
                    .Select(k => (JsonNode)new JsonObject { ["name"] = k, ["generation"] = Generations.GetValueOrDefault(k, 1).ToString() }).ToArray()),
                    ["nextPageToken"] = keys.Length > skip + PageSize ? (skip + PageSize).ToString() : null }.ToJsonString());
            }
            Assert.StartsWith(collection + "/", uri.AbsolutePath);
            string name = Uri.UnescapeDataString(uri.AbsolutePath[(collection.Length + 1)..]);
            if (message.Method == HttpMethod.Delete)
            {
                if (FailOneDelete) { FailOneDelete = false; return Reply("busy", HttpStatusCode.ServiceUnavailable); }
                BeforeDelete?.Invoke(name);
                if (Objects.ContainsKey(name) && query["ifGenerationMatch"] is { } condition && condition != Generations.GetValueOrDefault(name, 1).ToString())
                    return Reply("generation changed", HttpStatusCode.PreconditionFailed);
                return Reply("", Objects.Remove(name) ? HttpStatusCode.NoContent : HttpStatusCode.NotFound);
            }
            if (query["alt"] == null)
                return Objects.TryGetValue(name, out var data) ? Reply(new JsonObject { ["name"] = name,
                    ["generation"] = Generations.GetValueOrDefault(name, 1).ToString(),
                    ["size"] = (MetadataSize ?? Encoding.UTF8.GetByteCount(data)).ToString() }.ToJsonString()) : Reply("", HttpStatusCode.NotFound);
            if (Downloading != null) await Downloading(ct);
            Assert.Equal("media", query["alt"]);
            return Reply(Objects[name]);
        }
        string location = uri.Segments[5].TrimEnd('/');
        string group = $"projects/test-project/locations/{location}/batchPredictionJobs";
        if (uri.AbsolutePath == "/v1/" + group)
        {
            if (message.Method == HttpMethod.Get)
            {
                if (DenyList) return Reply("permission denied", HttpStatusCode.Forbidden);
                Assert.StartsWith("displayName=\"", query["filter"]);
                var matches = Jobs.Where(j => query["filter"] == $"displayName=\"{(string?)j.Body["displayName"]}\"");
                return Reply(new JsonObject { ["batchPredictionJobs"] = new JsonArray(matches.Select(j => (JsonNode)j.Status()).ToArray()) }.ToJsonString());
            }
            var body = JsonNode.Parse(await message.Content!.ReadAsStringAsync(ct))!.AsObject();
            if (InterruptBeforeCreate) { InterruptBeforeCreate = false; throw new HttpRequestException("模拟服务端收到创建请求前中断"); }
            if (DenyOneCreate) { DenyOneCreate = false; return Reply("permission denied", HttpStatusCode.Forbidden); }
            string input = (string)body["inputConfig"]!["gcsSource"]!["uris"]![0]!;
            var rows = Objects[GcsPath.Parse(input).Name].Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonNode.Parse(line)!["request"]!.AsObject()).ToArray();
            var job = new Job(body, group + "/" + (Jobs.Count + 1), rows);
            Jobs.Add(job);
            if (LoseCreateResponse) { LoseCreateResponse = false; throw new HttpRequestException("模拟创建响应丢失"); }
            return Status(job);
        }
        var current = Jobs.Single(j => uri.AbsolutePath == "/v1/" + j.Name || uri.AbsolutePath == "/v1/" + j.Name + ":cancel");
        if (message.Method == HttpMethod.Post)
        {
            Assert.EndsWith(":cancel", uri.AbsolutePath);
            current.State = "JOB_STATE_CANCELLED";
            return Reply("{}");
        }
        if (current.State == "JOB_STATE_RUNNING" && ++current.Polls >= PollsBeforeFinish)
        {
            current.State = FinalState;
            if (FinalState == "JOB_STATE_SUCCEEDED")
            {
                string prefix = GcsPath.Parse((string)current.Body["outputConfig"]!["gcsDestination"]!["outputUriPrefix"]!).Name;
                var lines = current.Input.Select((r, i) => Output(Jobs.IndexOf(current) + 1, i, r).ToJsonString()).Reverse().ToArray();
                foreach (var g in lines.Select((line, i) => (line, i)).GroupBy(pair => pair.i % 2))
                    Put($"{prefix}/prediction/predictions-{g.Key}.jsonl", string.Join('\n', g.Select(pair => pair.line)) + "\n");
                AfterExport?.Invoke(current);
            }
        }
        return Status(current);
    }

    private HttpResponseMessage Status(Job job)
    {
        var json = job.Status();
        ChangeStatus?.Invoke(job, json);
        return Reply(json.ToJsonString());
    }

    private static HttpResponseMessage Reply(string body, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8) };
}

public sealed class VertexBatchTests
{
    internal static BatchCloudHttp Cloud(HttpClient http) =>
        new(http, _ => Task.FromResult(new VertexAccess("test-project", "offline-access")));

    [Fact]
    public async Task GcsEncodesNamesPagesAndSafelyDeletesOwnObjects()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new BatchHandler();
        using var http = new HttpClient(handler);
        var gcs = new GcsClient(Cloud(http));
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var prefix = GcsPath.Parse("gs://test-bucket/目录/");
            var obj = prefix.Child("a +#%?.jsonl");
            string file = Path.Combine(root.FullName, "data");
            await File.WriteAllTextAsync(file, "一行\n", ct);
            string generation = await gcs.UploadAsync(obj, file, ct);
            handler.Objects[prefix.Child("b").Name] = "";
            Assert.Equal(2, (await gcs.ListAsync(prefix, ct)).Length);
            await gcs.DownloadAsync(obj, generation, file, ct);
            Assert.Equal("一行\n", await File.ReadAllTextAsync(file, ct));
            await gcs.DeleteAsync(obj, generation, ct);
            await gcs.DeleteAsync(obj, generation, ct);
            Assert.Single(handler.Objects);
            Assert.Contains(handler.Sent, s => s.Url.Contains("%2Fa%20%2B%23%25%3F.jsonl"));
            Assert.Contains(handler.Sent, s => s.Url.Contains("pageToken=1"));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void EchoHashIgnoresLabelsObjectOrderAndEquivalentNumberSpelling()
    {
        var input = JsonNode.Parse("""{"labels":{"v2s_key":"a"},"generationConfig":{"maxOutputTokens":32768},"contents":["甲","乙"]}""")!.AsObject();
        var echoed = JsonNode.Parse("""{"contents":["\u7532","乙"],"generationConfig":{"maxOutputTokens":32768.0}}""")!.AsObject();
        Assert.Equal(BatchTranslationData.ContentHash(input), BatchTranslationData.ContentHash(echoed));
        echoed["contents"] = new JsonArray("乙", "甲");
        Assert.NotEqual(BatchTranslationData.ContentHash(input), BatchTranslationData.ContentHash(echoed));
    }

    [Fact]
    public void JsonlLimitsIncludeTheLastNewline()
    {
        BatchTranslationData.ValidateSize(200_000, 1_000_000_000);
        Assert.Throws<InvalidOperationException>(() => BatchTranslationData.ValidateSize(200_001, 1));
        Assert.Throws<InvalidOperationException>(() => BatchTranslationData.ValidateSize(1, 1_000_000_001));
    }

    [Fact]
    public async Task ForbiddenNamesThePermissionForStorageAndVertex()
    {
        var handler = new BatchHandler { Deny = true };
        using var http = new HttpClient(handler);
        var cloud = Cloud(http);
        var ct = TestContext.Current.CancellationToken;
        var a = await Assert.ThrowsAsync<HttpRequestException>(() => new GcsClient(cloud).ListAsync(GcsPath.Parse("gs://test-bucket/out"), ct));
        Assert.Contains("列举", a.Message);
        var b = await Assert.ThrowsAsync<HttpRequestException>(() => new VertexBatchClient(cloud).CreateAsync("test", "model", "eu", "in", "out", ct));
        Assert.Contains("403", b.Message);
        Assert.Contains("Vertex 服务代理", b.Message);
        Assert.DoesNotContain("offline-access", b.Message);
    }
}
