using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

[JsonSerializable(typeof(JsonElement))]
internal partial class LlmTestJson : JsonSerializerContext;

public sealed partial class LlmClientTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("v2s-llm-");
    private readonly string key = Guid.NewGuid().ToString("N");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private ProjectPaths Paths => new(directory.FullName);
    private static LlmRequest Request => new(LlmRoute.AnalysisDefault, "系统", "用户", 16384, LlmPurpose.Ping, "run-1");
    private const string Success = """
        {"modelVersion":"resolved","candidates":[{"finishReason":"STOP","content":{"parts":[
          {"text":"private thought","thought":true},{"text":"{\"items\":"},{"text":"[]}"}]}}],
          "usageMetadata":{"promptTokenCount":125,"candidatesTokenCount":25,"cachedContentTokenCount":5}}
        """;

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        internal int Count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Count);
            return send(request, ct);
        }
    }

    private VertexGeminiClient Vertex(HttpClient http, List<TimeSpan>? waits = null, bool bodies = true) =>
        new(new(), new(bodies, Paths), http, (_, _, _) => Task.FromResult(new LlmEndpoint(new("https://example.invalid"), key)))
        {
            Delay = (wait, _) => { waits?.Add(wait); return Task.CompletedTask; }
        };

    private static Task<LlmResult<JsonElement>> Generate(ILlmClient client, LlmRequest? request = null) =>
        client.GenerateJsonAsync(request ?? Request, LlmSchema.TranslationItems, LlmTestJson.Default.JsonElement, Ct);

    private static HttpResponseMessage Reply(string body = Success, int status = 200) =>
        new((HttpStatusCode)status) { Content = new StringContent(body) };

    [Fact]
    public async Task VertexRetriesRespectRetryAfterAndLogEveryAttempt()
    {
        int sent = 0;
        var waits = new List<TimeSpan>();
        using var http = new HttpClient(new Handler(async (msg, ct) =>
        {
            Assert.Equal(key, msg.Headers.Authorization!.Parameter);
            var json = JsonNode.Parse(await msg.Content!.ReadAsStringAsync(ct))!;
            var config = json["generationConfig"]!.AsObject();
            Assert.Equal(["responseMimeType", "responseSchema", "maxOutputTokens", "thinkingConfig"], config.Select(x => x.Key));
            Assert.Equal(16384, (int)config["maxOutputTokens"]!);
            Assert.Equal("""{"thinkingLevel":"MEDIUM"}""", config["thinkingConfig"]!.ToJsonString());
            Assert.Equal("系统", (string?)json["systemInstruction"]!["parts"]![0]!["text"]);
            var response = ++sent switch { 1 => Reply("Bearer " + key, 429), 2 => Reply("busy", 503), _ => Reply() };
            if (sent == 1) response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(9));
            return response;
        }));
        var result = await Generate(Vertex(http, waits), Request with { Route = Request.Route with { Temperature = .88 } });
        Assert.Equal(3, result.Attempts);
        Assert.Equal("resolved", result.ModelVersion);
        Assert.Equal("STOP", result.FinishReason);
        Assert.Equal("""{"items":[]}""", result.RawText);
        Assert.Equal(new(125, 25, 0, 5), result.Usage);
        Assert.Equal(.000981m, result.Cost);
        Assert.Equal(2, waits.Count);
        Assert.Equal(TimeSpan.FromSeconds(9), waits[0]);
        var rows = (await File.ReadAllLinesAsync(Paths.Llm, Ct)).Select(s => JsonNode.Parse(s)!).ToArray();
        Assert.Equal(["重试", "重试", "完成"], rows.Select(x => (string?)x["result"]));
        Assert.Equal([429, 503, 200], rows.Select(x => (int)x["httpStatus"]!));
        Assert.Equal([1, 2, 3], rows.Select(x => (int)x["attempt"]!));
        Assert.Equal("run-1", (string?)rows[2]["correlationId"]);
        foreach (var row in rows) Assert.True(File.Exists(Path.Combine(directory.FullName, (string)row["bodyFile"]!)));
        await AssertSafeLogs();
    }

    [Fact]
    public async Task BudgetStopsBeforeSendingAndKeepsEarlierPaidResponseInJournal()
    {
        var handler = new Handler((_, _) => Task.FromResult(Reply()));
        using var http = new HttpClient(handler);
        var client = new VertexGeminiClient(new(), new(false, Paths), http,
            (_, _, _) => Task.FromResult(new LlmEndpoint(new("https://example.invalid"), key)))
        {
            Budget = new LlmCostBudget(.02m)
        };
        var request = Request with { CorrelationId = "combo/batch", MaxOutputTokens = 100 };
        var first = await Generate(client, request);
        await Assert.ThrowsAsync<LlmBudgetException>(() => Generate(client, request with { MaxOutputTokens = 4000 }));
        Assert.Equal(1, handler.Count);
        Assert.Equal(first.Cost, await LlmCostBudget.ReadCostAsync(Paths.Llm, "combo", Ct));
    }

    [Fact]
    public async Task RejectsUnsupportedThinkingBeforeAuthentication()
    {
        var settings = new AppSettings { Vertex = new() { CredentialsPath = "nonexistent" } };
        var client = new LlmRouter(settings, Paths);
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Generate(client, Request with
            { Route = Request.Route with { ThinkingLevel = "minimal" } }));
        Assert.Contains("MINIMAL", ex.Message);
        Assert.False(File.Exists(Paths.Llm));
    }

    [Theory]
    [InlineData("global", "aiplatform.googleapis.com")]
    [InlineData("us", "aiplatform.us.rep.googleapis.com")]
    [InlineData("eu", "aiplatform.eu.rep.googleapis.com")]
    [InlineData("us-central1", "us-central1-aiplatform.googleapis.com")]
    public void BuildsGlobalAndRegionalModelEndpoints(string location, string host)
    {
        Assert.Equal($"https://{host}/v1/projects/example/locations/{location}/publishers/google/models/gemini-4-argon:generateContent",
            VertexCredentials.ModelEndpoint(location, "example", "gemini-4-argon").AbsoluteUri);
    }

    [Fact]
    public async Task KnownPriceIncludesThoughtsAndCacheWhileUnknownPriceStaysNull()
    {
        var body = JsonNode.Parse(Success)!;
        body["usageMetadata"]!["thoughtsTokenCount"] = 50;
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(Reply(body.ToJsonString()))));
        var client = Vertex(http);
        var known = await Generate(client);
        Assert.Equal(new(125, 25, 50, 5), known.Usage);
        Assert.Equal(.001981m, known.Cost);
        var unknown = await Generate(client, Request with { Route = new(LlmProvider.Vertex, "future-model") });
        Assert.Null(unknown.Cost);
    }

    [Fact]
    public async Task ExhaustedRegionsUseCorrectHostLogAndRate()
    {
        var settings = new AppSettings { Vertex = new() { RateLimitMaxAttempts = 2,
            FallbackLocations = ["global", "US", "us", "eu"] } };
        var hosts = new List<string>();
        using var http = new HttpClient(new Handler((msg, _) =>
        {
            hosts.Add(msg.RequestUri!.Host);
            var response = hosts.Count switch
            {
                <= 2 => Reply("""{"error":{"status":"RESOURCE_EXHAUSTED"}}""", 503),
                <= 4 => Reply("配额不足", 429),
                _ => Reply()
            };
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(6));
            return Task.FromResult(response);
        }));
        var waits = new List<TimeSpan>();
        var client = new VertexGeminiClient(settings, new(true, Paths), http, (route, region, _) =>
            Task.FromResult(new LlmEndpoint(VertexCredentials.ModelEndpoint(region, "example", route.Model), key)))
        {
            RegionPreferences = new(TimeProvider.System),
            Delay = (delay, _) => { waits.Add(delay); return Task.CompletedTask; }
        };
        var result = await Generate(client);
        Assert.Equal(5, result.Attempts);
        Assert.Equal(["aiplatform.googleapis.com", "aiplatform.googleapis.com", "aiplatform.us.rep.googleapis.com",
            "aiplatform.us.rep.googleapis.com", "aiplatform.eu.rep.googleapis.com"], hosts);
        Assert.Equal("eu", result.Location);
        Assert.Equal(TimeSpan.FromSeconds(12), result.RetryWait);
        Assert.Equal([6d, 0, 6, 0], waits.Select(w => w.TotalSeconds));
        Assert.Equal(.000981m * 1.1m, result.Cost);
        var lines = await File.ReadAllLinesAsync(Paths.Llm, Ct);
        Assert.Contains("完成", lines[^1]);
        var rows = lines.Select(s => JsonNode.Parse(s)!).ToArray();
        Assert.Equal(["global", "global", "us", "us", "eu"], rows.Select(x => (string?)x["location"]));
        Assert.Equal([null, "us", null, "eu", null], rows.Select(x => (string?)x["nextLocation"]));
        string body = await File.ReadAllTextAsync(Path.Combine(directory.FullName, (string)rows[2]["bodyFile"]!), Ct);
        Assert.Contains("系统", body);
        Assert.Equal("配额不足", (string?)JsonNode.Parse(body)!["response"]);
    }


    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData("命中")]
    [InlineData("过期")]
    [InlineData("回退")]
    public async Task LearnedRegionIsSharedExpiresAndFallsBackInConfiguredOrder(string scenario)
    {
        var settings = new AppSettings { Vertex = new() { PreferredFallbackMinutes = 6, RateLimitMaxAttempts = 2, FallbackLocations = ["us", "eu"] } };
        var clock = new Clock();
        var preferences = new LlmRegionPreferences(clock);
        var locations = new List<string>();
        string phase = "学习";
        using var http = new HttpClient(new Handler((msg, _) =>
        {
            string loc = msg.RequestUri!.Segments[^1];
            locations.Add(loc);
            bool limited = phase == "学习" ? loc != "eu" : phase == "回退" && loc != "us";
            return Task.FromResult(limited ? Reply("配额不足", 429) : Reply());
        }));
        VertexGeminiClient Client() => new(settings, new(false, Paths), http,
            (_, region, _) => Task.FromResult(new LlmEndpoint(new($"https://example.invalid/{region}"), key)))
        {
            RegionPreferences = preferences, Delay = (_, _) => Task.CompletedTask
        };
        await Generate(Client());
        Assert.Equal(["global", "global", "us", "us", "eu"], locations);
        Assert.Null(preferences.Get(Request.Route with { Model = "other" }, 6));
        Assert.Null(preferences.Get(Request.Route with { Provider = LlmProvider.OpenRouter }, 6));
        locations.Clear();
        phase = scenario;
        clock.Now += scenario == "过期" ? TimeSpan.FromMinutes(6) : TimeSpan.FromMinutes(5);
        await Generate(Client(), Request with { CorrelationId = "再次调用" });
        string[] expected = scenario switch { "过期" => ["global"], "回退" => ["eu", "global", "global", "us"], _ => ["eu"] };
        Assert.Equal(expected, locations);
        var last = JsonNode.Parse((await File.ReadAllLinesAsync(Paths.Llm, Ct))[^1])!;
        Assert.Equal(scenario == "过期" ? null : "eu", (string?)last["preferredLocation"]);
        Assert.Equal(expected[^1], (string?)last["location"]);
    }

    [Fact]
    public async Task DisabledRegionPreferenceStartsEachRequestAtGlobal()
    {
        var seen = new List<string>();
        var settings = new AppSettings { Vertex = new() { RateLimitMaxAttempts = 1 } };
        var prefs = new LlmRegionPreferences(TimeProvider.System);
        prefs.Remember(Request.Route, "eu"); // 同一进程可能还有启用偏好的设置快照。
        using var http = new HttpClient(new Handler((msg, _) =>
        {
            var location = msg.RequestUri!.Segments[^1];
            seen.Add(location);
            return Task.FromResult(location == "global" ? Reply("限流", 429) : Reply());
        }));
        var client = new VertexGeminiClient(settings, new(false, Paths), http,
            (_, region, _) => Task.FromResult(new LlmEndpoint(new($"https://example.invalid/{region}"), key)))
            { RegionPreferences = prefs, Delay = (_, _) => Task.CompletedTask };
        await Generate(client);
        await Generate(client);
        Assert.Equal(["global", "eu", "global", "eu"], seen);
    }

    [Fact]
    public async Task NewRoutersShareOneLimitAndQueuedCancellationReleasesRegistration()
    {
        string env = "V2S_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(env, key);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var settings = new AppSettings { LlmMaxConcurrency = 2, OpenRouterKeyRef = new("env:" + env) };
            var handler = new Handler(async (_, ct) =>
            {
                await release.Task.WaitAsync(ct);
                return Reply("""{"choices":[{"finish_reason":"stop","message":{"content":"{\"items\":[]}"}}]}""");
            });
            using var http = new HttpClient(handler);
            var request = Request with { Route = new(LlmProvider.OpenRouter, env) };
            var pending = Enumerable.Range(0, 6).Select(_ => Generate(new LlmRouter(settings, Paths, http), request)).ToArray();
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var queued = new LlmRouter(settings, Paths, http).GenerateJsonAsync(request, LlmSchema.TranslationItems,
                LlmTestJson.Default.JsonElement, cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
            Assert.Equal(2, handler.Count);
            var other = Generate(new LlmRouter(settings, Paths, http), request with { Route = request.Route with { Model = env + "2" } });
            Assert.Equal(3, handler.Count);
            release.SetResult();
            await Task.WhenAll(pending.Append(other));
            Assert.Equal(7, handler.Count);
        }
        finally
        {
            release.TrySetResult();
            Environment.SetEnvironmentVariable(env, null);
        }
    }

    [Fact]
    public async Task BackoffReleasesTheRouteSlotAndCanBeCancelled()
    {
        var settings = new AppSettings { LlmMaxConcurrency = 1 };
        var sleeping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new Handler((msg, _) => Task.FromResult(
            msg.Headers.Authorization!.Parameter == "throttled" ? Reply("限流", 429) : Reply())));
        var first = new VertexGeminiClient(settings, new(false, Paths), http, (_, _, _) =>
            Task.FromResult(new LlmEndpoint(new("https://example.invalid"), "throttled")))
        {
            Delay = (_, ct) => { sleeping.SetResult(); return Task.Delay(Timeout.Infinite, ct); }
        };
        var second = new VertexGeminiClient(settings, new(false, Paths), http, (_, _, _) =>
            Task.FromResult(new LlmEndpoint(new("https://example.invalid"), key)));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var pending = first.GenerateJsonAsync(Request, LlmSchema.TranslationItems, LlmTestJson.Default.JsonElement, cancel.Token);
        try
        {
            await sleeping.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.Equal(1, (await Generate(second).WaitAsync(TimeSpan.FromSeconds(5), Ct)).Attempts);
        }
        finally { cancel.Cancel(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Theory]
    [InlineData("MAX_TOKENS")]
    [InlineData("SAFETY")]
    [InlineData("RECITATION")]
    [InlineData("PROHIBITED_CONTENT")]
    public async Task FinishReasonWinsOverMalformedText(string reason)
    {
        var handler = new Handler((_, _) => Task.FromResult(Reply(Success.Replace("STOP", reason))));
        using var http = new HttpClient(handler);
        if (reason == "MAX_TOKENS") await Assert.ThrowsAsync<LlmTruncatedException>(() => Generate(Vertex(http)));
        else Assert.Equal(reason, (await Assert.ThrowsAsync<LlmBlockedException>(() => Generate(Vertex(http)))).Reason);
        Assert.Equal(1, handler.Count);
        Assert.Contains(reason, await File.ReadAllTextAsync(Paths.Llm, Ct));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"wrong":1}""")]
    [InlineData("""{"items":[{"id":"1","zh":"结果"}]}""")]
    public async Task FormatErrorExposesModelTextForCallerRetry(string text)
    {
        var response = JsonNode.Parse(Success)!;
        response["candidates"]![0]!["content"]!["parts"] = new JsonArray(new JsonObject { ["text"] = text });
        var handler = new Handler((_, _) => Task.FromResult(Reply(response.ToJsonString())));
        using var http = new HttpClient(handler);
        Assert.Equal(text, (await Assert.ThrowsAsync<LlmFormatException>(() => Generate(Vertex(http)))).RawText);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task HttpErrorRedactsAndTruncatesWhileBodiesKeepFullSafeText()
    {
        var tail = new string('日', 800);
        string echo = new JsonObject { ["error"] = "Bearer " + key, ["access_token"] = key, ["detail"] = tail }.ToJsonString();
        var handler = new Handler((_, _) => Task.FromResult(Reply(echo, 403)));
        using var http = new HttpClient(handler);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            Generate(Vertex(http), Request with { User = "Authorization: Bearer " + key }));
        Assert.Equal(1, handler.Count);
        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
        Assert.DoesNotContain(key, ex.ToString());
        Assert.DoesNotContain("Bearer", ex.ToString());
        Assert.True(ex.Message.Length < 550);
        var body = JsonNode.Parse(await File.ReadAllTextAsync(Assert.Single(directory.GetFiles("*.json", SearchOption.AllDirectories)).FullName, Ct))!;
        Assert.Equal(tail, (string?)body["response"]!["detail"]);
        Assert.False(body["response"]!.AsObject().ContainsKey("access_token"));
        await AssertSafeLogs();
    }

    private async Task AssertSafeLogs()
    {
        foreach (var file in directory.GetFiles("*", SearchOption.AllDirectories))
        {
            var text = await File.ReadAllTextAsync(file.FullName, Ct);
            Assert.DoesNotContain(key, text);
            Assert.DoesNotContain("Bearer", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Authorization", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task NetworkFailuresStopAfterThreeAndOmitDisabledBodies()
    {
        var handler = new Handler((_, _) => throw new HttpRequestException("Bearer " + key));
        using var http = new HttpClient(handler);
        var ex = await Assert.ThrowsAsync<IOException>(() => Generate(Vertex(http, bodies: false)));
        Assert.DoesNotContain(key, ex.ToString());
        Assert.Equal(3, handler.Count);
        Assert.False(Directory.Exists(Path.Combine(directory.FullName, "llm")));
        var lines = await File.ReadAllLinesAsync(Paths.Llm, Ct);
        Assert.Equal("失败", (string?)JsonNode.Parse(lines[^1])!["result"]);
        await AssertSafeLogs();
    }

    [Fact]
    public async Task CancellationDuringHttpIsRecordedWithoutRetry()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var handler = new Handler((_, ct) => { cts.Cancel(); return Task.FromCanceled<HttpResponseMessage>(ct); });
        using var http = new HttpClient(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Vertex(http).GenerateJsonAsync(
            Request, LlmSchema.TranslationItems, LlmTestJson.Default.JsonElement, cts.Token));
        Assert.Equal(1, handler.Count);
        Assert.Equal("取消", (string?)JsonNode.Parse(await File.ReadAllTextAsync(Paths.Llm, Ct))!["result"]);
    }

    [Theory]
    [InlineData(null, .3)]
    [InlineData(0.0, .65)]
    [InlineData(.125, .3)]
    public async Task OpenRouterUsesReportedCostOrConfiguredRate(double? reported, double temperature)
    {
        const string model = "google/gemini-3.5-flash-lite";
        string env = "V2S_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(env, key);
        try
        {
            using var http = new HttpClient(new Handler(async (msg, ct) =>
            {
                Assert.Equal("https://openrouter.ai/api/v1/chat/completions", msg.RequestUri!.AbsoluteUri);
                var payload = JsonNode.Parse(await msg.Content!.ReadAsStringAsync(ct))!;
                Assert.Equal(temperature, (double)payload["temperature"]!);
                Assert.True((bool)payload["provider"]!["require_parameters"]!);
                Assert.Equal("minimal", (string?)payload["reasoning"]!["effort"]);
                Assert.Null(payload["reasoning_effort"]);
                Assert.Equal(["system", "user"], payload["messages"]!.AsArray().Select(x => (string?)x!["role"]));
                Assert.True(JsonNode.DeepEquals(LlmSchema.TranslationItems.ToOpenRouter("ping"), payload["response_format"]));
                var body = JsonNode.Parse("""
                    {"model":"resolved","choices":[{"finish_reason":"stop","message":{"content":"{\"items\":[]}"}}],
                     "usage":{"prompt_tokens":100,"completion_tokens":80,"completion_tokens_details":{"reasoning_tokens":30},
                     "prompt_tokens_details":{"cached_tokens":10}}}
                    """)!;
                if (reported.HasValue) body["usage"]!["cost"] = reported.Value;
                return Reply(body.ToJsonString());
            }));
            var client = new LlmRouter(new() { OpenRouterKeyRef = new("env:" + env) }, Paths, http);
            var result = await Generate(client, Request with { Route = new(LlmProvider.OpenRouter, model,
                ThinkingLevel: "MINIMAL", Temperature: temperature == .3 ? null : temperature) });
            Assert.Equal(new(100, 50, 30, 10), result.Usage);
            Assert.Equal((decimal?)reported ?? .0002273m, result.Cost);
        }
        finally { Environment.SetEnvironmentVariable(env, null); }
    }

    // 手改设置文件填进 FREE 之类的值时，发送前就拦下，不让 OpenRouter 收到非法 reasoning.effort
    [Fact]
    public async Task OpenRouterRejectsUnknownThinkingLevelBeforeHttp()
    {
        string env = "V2S_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(env, key);
        try
        {
            int calls = 0;
            using var http = new HttpClient(new Handler((_, _) => { calls++; return Task.FromResult(Reply()); }));
            var client = new LlmRouter(new() { OpenRouterKeyRef = new("env:" + env) }, Paths, http);
            var error = await Assert.ThrowsAsync<ArgumentException>(() => Generate(client, Request with
            {
                Route = new(LlmProvider.OpenRouter, "deepseek/deepseek-r1", ThinkingLevel: "FREE")
            }));
            Assert.Contains("OpenRouter 思考强度", error.Message);
            Assert.Equal(0, calls);
        }
        finally { Environment.SetEnvironmentVariable(env, null); }
    }

    [Fact]
    public async Task ConcurrentCallsAppendDistinctBodiesAndCompleteRows()
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(Reply())));
        var client = Vertex(http);
        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Generate(client)));
        var rows = await File.ReadAllLinesAsync(Paths.Llm, Ct);
        Assert.Equal(16, rows.Length);
        Assert.Equal(16, rows.Select(row => (string?)JsonNode.Parse(row)!["bodyFile"]).Distinct().Count());
        Assert.Equal(16, directory.GetFiles("*.json", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task CredentialFactoryAcceptsOnlyServiceAccount()
    {
        string path = Path.Combine(directory.FullName, "ephemeral.json");
        var settings = new VertexSettings { CredentialsPath = path };
        using var rsa = RSA.Create(2048);
        var json = new JsonObject { ["type"] = "service_account", ["private_key"] = rsa.ExportPkcs8PrivateKeyPem(),
            ["client_email"] = "test@example.invalid", ["project_id"] = "test-project" };
        await File.WriteAllTextAsync(path, json.ToJsonString(), Ct);
        Assert.Equal("test-project", (await VertexCredentials.LoadAccountAsync(settings, Ct)).ProjectId);
        json["type"] = "authorized_user";
        await File.WriteAllTextAsync(path, json.ToJsonString(), Ct);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => VertexCredentials.LoadAccountAsync(settings, Ct));
        Assert.Contains("service_account", ex.Message);
        Assert.DoesNotContain(path, ex.ToString());
        Assert.DoesNotContain("PRIVATE KEY", ex.ToString());
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(studioEnvironment, null);
        directory.Delete(true);
    }
}
