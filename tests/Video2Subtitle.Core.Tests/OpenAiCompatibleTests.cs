using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Nodes;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Settings;
using Video2Subtitle.Core.Workspace;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed partial class LlmClientTests
{
    private OpenAiEndpointSettings CompatibleEndpoint => new() { BaseUrl = $"http://localhost:11434/{directory.Name}/v1" };
    private LlmRequest CompatibleRequest => Request with { Route = CompatibleEndpoint.Bind(LlmRoute.Parse("openai:qwen3:14b#low")) };
    private static string ChatResponse(string content = "{\"items\":[]}", string finish = "stop", JsonNode? usage = null) =>
        new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["finish_reason"] = finish,
            ["message"] = new JsonObject { ["content"] = content, ["reasoning_content"] = "{思考}" } }), ["usage"] = usage }.ToJsonString();

    [Fact]
    public async Task CompatibleNegotiatesEachRejectionOnceAndSharesLearningBetweenRouters()
    {
        var endpoint = CompatibleEndpoint;
        var config = new AppSettings { OpenAiCompatible = endpoint };
        int calls = 0;
        using var http = new HttpClient(new Handler(async (msg, ct) =>
        {
            Assert.Null(msg.Headers.Authorization);
            Assert.Equal(HttpMethod.Post, msg.Method);
            Assert.Equal(endpoint.BaseUrl + "/chat/completions", msg.RequestUri!.AbsoluteUri);
            var body = JsonNode.Parse(await msg.Content!.ReadAsStringAsync(ct))!;
            int n = ++calls;
            Assert.Equal("qwen3:14b", (string?)body["model"]);
            Assert.Null(body["provider"]);
            Assert.Equal(["system", "user"], body["messages"]!.AsArray().Select(x => (string?)x!["role"]));
            Assert.Equal("用户", (string?)body["messages"]![1]!["content"]);
            string system = (string)body["messages"]![0]!["content"]!;
            Assert.Equal(n > 1, system.Contains("JSON Schema") && system.Contains("items"));
            Assert.Equal(n == 1 ? "json_schema" : n == 2 ? "json_object" : null, (string?)body["response_format"]?["type"]);
            if (n == 1) Assert.True((bool)body["response_format"]!["json_schema"]!["strict"]!);
            Assert.Equal(n <= 3 ? .3 : (double?)null, (double?)body["temperature"]);
            Assert.Equal(n <= 4 ? "low" : null, (string?)body["reasoning_effort"]);
            Assert.Equal(n >= 6, body["max_tokens"] == null);
            Assert.Equal(Request.MaxOutputTokens, (int)(body[n >= 6 ? "max_completion_tokens" : "max_tokens"]!));
            string? error = n switch { 1 => "json_schema is not supported", 2 => "unsupported parameter: response_format",
                3 => "temperature only supports the default value", 4 => "unknown parameter: reasoning_effort",
                5 => "use max_completion_tokens instead of max_tokens", _ => null };
            return error == null ? Reply(ChatResponse()) : Reply(new JsonObject { ["error"] = new JsonObject { ["message"] = error } }.ToJsonString(), 400);
        }));
        var result = await Generate(new LlmRouter(config, Paths, http), CompatibleRequest);
        Assert.Equal((6, StructuredOutputMode.PromptOnly), (result.Attempts, result.StructuredOutput));
        Assert.Equal(["temperature", "reasoning_effort", "max_tokens → max_completion_tokens"], result.AdjustedParameters);
        var second = await Generate(new LlmRouter(config, Paths, http), CompatibleRequest);
        Assert.Equal(1, second.Attempts);
        var row = JsonNode.Parse((await File.ReadAllLinesAsync(Paths.Llm, Ct))[^1])!;
        Assert.Equal("PromptOnly", (string?)row["structuredOutput"]);
        Assert.Contains("reasoning_effort", row["adjustedParameters"]!.ToJsonString());
    }

    [Theory]
    [InlineData(StructuredOutputMode.JsonSchema, "json_schema")]
    [InlineData(StructuredOutputMode.JsonObject, "json_object")]
    [InlineData(StructuredOutputMode.PromptOnly, null)]
    public async Task FixedChatFormatOmitsUnsetEffortAndNeverDowngrades(StructuredOutputMode format, string? expected)
    {
        var endpoint = CompatibleEndpoint with { StructuredOutput = format };
        var handler = new Handler(async (msg, ct) =>
        {
            var body = JsonNode.Parse(await msg.Content!.ReadAsStringAsync(ct))!;
            Assert.Equal(expected, (string?)body["response_format"]?["type"]);
            Assert.Null(body["reasoning_effort"]);
            return Reply("response_format not supported", 400);
        });
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<HttpRequestException>(() => Generate(new LlmRouter(new() { OpenAiCompatible = endpoint }, Paths, http),
            CompatibleRequest with { Route = endpoint.Bind(LlmRoute.Parse("openai:deepseek-chat")) }));
        Assert.Equal(1, handler.Count);
    }

    [Theory]
    [InlineData(400, "invalid API version", 1)]
    [InlineData(400, "invalid schema for response_format: missing properties", 1)]
    [InlineData(400, "invalid schema for response_format: tuple items are not supported", 1)]
    [InlineData(400, "use max_tokens instead of max_completion_tokens", 1)]
    [InlineData(403, "unsupported response_format", 1)]
    [InlineData(429, "unsupported response_format", 3)]
    [InlineData(503, "unsupported response_format", 3)]
    [InlineData(0, "", 3)]
    public async Task OtherErrorsDoNotChangeCapabilities(int status, string message, int attempts)
    {
        var handler = new Handler(async (msg, ct) =>
        {
            var body = JsonNode.Parse(await msg.Content!.ReadAsStringAsync(ct))!;
            Assert.Equal("json_schema", (string?)body["response_format"]!["type"]);
            if (status == 0) throw new IOException();
            return Reply(message, status);
        });
        using var http = new HttpClient(handler);
        var client = new OpenAiCompatibleClient(new() { OpenAiCompatible = CompatibleEndpoint }, new(false, Paths), http)
            { Delay = (_, _) => Task.CompletedTask };
        if (status == 0) await Assert.ThrowsAsync<IOException>(() => Generate(client, CompatibleRequest));
        else await Assert.ThrowsAsync<HttpRequestException>(() => Generate(client, CompatibleRequest));
        Assert.Equal(attempts, handler.Count);
    }

    [Fact]
    public async Task RepeatedParameterRejectionStopsAndOtherModelsAndEndpointsRemainIndependent()
    {
        var config = new AppSettings { OpenAiCompatible = CompatibleEndpoint };
        List<bool> hasTemperature = [];
        using var http = new HttpClient(new Handler(async (msg, ct) =>
        {
            var body = JsonNode.Parse(await msg.Content!.ReadAsStringAsync(ct))!;
            hasTemperature.Add(body["temperature"] != null);
            return Reply("""{"error":{"code":"unsupported_parameter","param":"temperature"}}""", 422);
        }));
        var client = new LlmRouter(config, Paths, http);
        await Assert.ThrowsAsync<HttpRequestException>(() => Generate(client, CompatibleRequest));
        await Assert.ThrowsAsync<HttpRequestException>(() => Generate(client, CompatibleRequest with { Route = CompatibleEndpoint.Bind(LlmRoute.Parse("openai:other")) }));
        var other = config with { OpenAiCompatible = CompatibleEndpoint with { BaseUrl = CompatibleEndpoint.BaseUrl + "/other" } };
        await Assert.ThrowsAsync<HttpRequestException>(() => Generate(new LlmRouter(other, Paths, http),
            CompatibleRequest with { Route = other.OpenAiCompatible.Bind(CompatibleRequest.Route) }));
        Assert.Equal([true, false, true, false, true, false], hasTemperature);
    }

    [Theory]
    [InlineData("stop", "{\"items\":123}", typeof(LlmFormatException))]
    [InlineData("length", "", typeof(LlmTruncatedException))]
    [InlineData("content_filter", "", typeof(LlmBlockedException))]
    public async Task ChatFinishAndSchemaErrorsRemainTyped(string finish, string content, Type exception)
    {
        var handler = new Handler((_, _) => Task.FromResult(Reply(ChatResponse(content, finish))));
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync(exception, () => Generate(new LlmRouter(new() { OpenAiCompatible = CompatibleEndpoint }, Paths, http), CompatibleRequest));
        Assert.Equal(1, handler.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WrappedChatJsonUsesProviderSpecificPricesAndCountsReasoningOnce(bool deepSeek)
    {
        const string model = "gemini-4-argon";
        var usage = JsonNode.Parse("""{"prompt_tokens":100,"completion_tokens":50,"completion_tokens_details":{"reasoning_tokens":30},"cost":999}""")!;
        if (deepSeek) usage["prompt_cache_hit_tokens"] = 20;
        else usage["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = 20 };
        const string content = "<think>推测 {虚构}</think>\n答复\n```json\n{\"items\":[]}\n```\n结束";
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(Reply(ChatResponse(content, usage: usage)))));
        var endpoint = CompatibleEndpoint with { PricesByEndpoint = new() { [CompatibleEndpoint.Identity!] = new() { [model] = new(2, 4, .5m) } } };
        var client = new LlmRouter(new() { OpenAiCompatible = endpoint }, Paths, http);
        var result = await Generate(client, CompatibleRequest with { Route = endpoint.Bind(LlmRoute.Parse("openai:" + model)), Budget = new(1) });
        Assert.Equal(new(100, 20, 30, 20), result.Usage);
        Assert.Equal(.000370m, result.Cost);
        Assert.Empty(result.Value.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task UnknownCompatiblePriceBlocksLimitedCallsAndFreePriceIsValid()
    {
        var request = CompatibleRequest with { Route = CompatibleEndpoint.Bind(LlmRoute.Parse("openai:gemini-4-argon")) };
        var endpoint = CompatibleEndpoint;
        var handler = new Handler((_, _) => Task.FromResult(Reply(ChatResponse(usage: JsonNode.Parse("""{"prompt_tokens":10,"completion_tokens":2}""")))));
        using var http = new HttpClient(handler);
        var client = new LlmRouter(new() { OpenAiCompatible = endpoint }, Paths, http);
        var error = await Assert.ThrowsAsync<LlmBudgetException>(() => Generate(client, request with { Budget = new(1) }));
        Assert.Contains("上限设为 0", error.Message);
        Assert.Equal(0, handler.Count);
        Assert.Null((await Generate(client, request)).Cost);
        var free = endpoint with { PricesByEndpoint = new() { [endpoint.Identity!] = new() { [request.Route.Model] = new(0, 0) } } };
        Assert.Equal(0m, (await Generate(new LlmRouter(new() { OpenAiCompatible = free }, Paths, http), request with { Budget = new(1) })).Cost);
        using var noUsage = new HttpClient(new Handler((_, _) => Task.FromResult(Reply(ChatResponse()))));
        Assert.Null((await Generate(new LlmRouter(new() { OpenAiCompatible = free }, Paths, noUsage), request)).Cost);
    }

    [Theory]
    [InlineData(200, true, "2 个模型")]
    [InlineData(404, true, "手动填写模型名")]
    [InlineData(401, false, "密钥")]
    [InlineData(403, false, "密钥")]
    public async Task ModelListIsFreeAndReportsAuthenticationAndMissingEndpoint(int status, bool success, string note)
    {
        var endpoint = new OpenAiEndpointSettings { BaseUrl = "https://example.invalid/v1/chat/completions/" }
            .WithKey(OperatingSystem.IsWindows() ? SecretRef.Protect(key) : StudioSettings().AiStudio.ApiKey);
        using var http = new HttpClient(new Handler((msg, _) =>
        {
            Assert.Equal(HttpMethod.Get, msg.Method);
            Assert.Equal("https://example.invalid/v1/models", msg.RequestUri!.AbsoluteUri);
            Assert.Equal(key, msg.Headers.Authorization?.Parameter);
            return Task.FromResult(Reply("""{"data":[{"id":"b"},{"id":"a"},{"id":"b"}]}""", status));
        }));
        var tester = new ConnectionTester(http);
        var result = await tester.OpenAiModelsAsync(endpoint, Ct);
        Assert.Equal(success, result.Success);
        Assert.Contains(note, result.Message);
        Assert.Equal(status == 200 ? ["a", "b"] : Array.Empty<string>(), result.Models);
        var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
        await store.SaveAsync(new() { OpenAiCompatible = endpoint }, Ct);
        Assert.DoesNotContain(key, await File.ReadAllTextAsync(store.FilePath, Ct));
        var command = new RootCommand { LlmCommand.Create(store, tester: tester) };
        using var output = new StringWriter();
        Assert.Equal(success ? 0 : 1, await command.Parse("llm models").InvokeAsync(new() { Output = output, Error = output }, Ct));
        if (status == 200) Assert.Equal(["a", "b"], output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        else Assert.Contains(note, output.ToString());
    }

    [Fact]
    public async Task CompatiblePingPrintsActualFormatAndAdjustment()
    {
        var settings = new AppSettings { OpenAiCompatible = CompatibleEndpoint };
        var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
        await store.SaveAsync(settings, Ct);
        using var http = new HttpClient(new Handler(async (msg, ct) =>
        {
            var body = JsonNode.Parse(await msg.Content!.ReadAsStringAsync(ct))!;
            Assert.Equal("qwen3:14b", (string?)body["model"]);
            if (body["reasoning_effort"] != null) return Reply("reasoning_effort not supported", 400);
            return Reply(ChatResponse("""{"items":[{"id":1,"zh":"早","src_fix":null},{"id":2,"zh":"等","src_fix":null},{"id":3,"zh":"好","src_fix":null}]}"""));
        }));
        var cli = new RootCommand { LlmCommand.Create(store, new LlmRouter(settings, Paths, http)) };
        using var output = new StringWriter();
        var args = cli.Parse("llm ping --route openai:qwen3:14b#low");
        Assert.Equal(0, await args.InvokeAsync(new() { Output = output, Error = output }, Ct));
        Assert.Contains("结构化输出 JsonSchema，自动调整参数：reasoning_effort", output.ToString());
        Assert.Contains("路由 openai:qwen3:14b#low", output.ToString());
        Assert.Contains("费用 未知", output.ToString());
    }

    [Fact]
    public async Task QueuedRequestsShareTheEndpointLimitAndUseLearnedParameters()
    {
        var endpoint = CompatibleEndpoint with { MaxConcurrency = 1, TimeoutSeconds = 321 };
        var config = new AppSettings { OpenAiCompatible = endpoint, LlmMaxConcurrency = 8 };
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int schemaRequests = 0;
        var handler = new Handler(async (msg, ct) =>
        {
            var body = JsonNode.Parse(await msg.Content!.ReadAsStringAsync(ct))!;
            if ((string?)body["response_format"]!["type"] != "json_schema") return Reply(ChatResponse());
            Interlocked.Increment(ref schemaRequests);
            first.TrySetResult();
            await release.Task.WaitAsync(ct);
            return Reply("json_schema not supported", 400);
        });
        using var http = new HttpClient(handler);
        var client = new OpenAiCompatibleClient(config, new(false, Paths), http);
        Assert.Equal(TimeSpan.FromSeconds(321), client.RequestTimeout(CompatibleRequest.Route));
        var a = Generate(client, CompatibleRequest);
        await first.Task.WaitAsync(Ct);
        var b = Generate(new LlmRouter(config, Paths, http), CompatibleRequest);
        try { Assert.Equal(1, handler.Count); }
        finally { release.TrySetResult(); }
        await Task.WhenAll(a, b);
        Assert.Equal(3, handler.Count);
        Assert.Equal(1, schemaRequests);
    }

    [Fact]
    public async Task ExplicitZeroOverridesPositiveLimitBeforeHttpWhileSettingsZeroAllowsRequests()
    {
        var endpoint = CompatibleEndpoint;
        var route = CompatibleRequest.Route;
        var handler = new Handler((_, _) => Task.FromResult(Reply(ChatResponse())));
        using var http = new HttpClient(handler);
        var zero = LlmCostBudget.FromLimits(0, 3);
        var request = CompatibleRequest with { Budget = zero };
        var config = new AppSettings { OpenAiCompatible = endpoint };
        var missing = await Assert.ThrowsAsync<LlmBudgetException>(() => Generate(new LlmRouter(config, Paths, http), request));
        Assert.Contains("单价", missing.Message);
        foreach (decimal rate in new[] { 1m, 0m })
        {
            config = config with { OpenAiCompatible = endpoint with
                { PricesByEndpoint = new() { [endpoint.Identity!] = new() { [route.Model] = new(rate, rate) } } } };
            await Assert.ThrowsAsync<LlmBudgetException>(() => Generate(new LlmRouter(config, Paths, http), request));
        }
        Assert.Equal(0, handler.Count);
        await Generate(new LlmRouter(config, Paths, http), request with { Budget = LlmCostBudget.FromLimits(null, 0) });
        Assert.Equal(1, handler.Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => LlmCostBudget.FromLimits(-1, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => LlmCostBudget.FromLimits(null, -1));
    }

    [Fact]
    public async Task UnknownOrDifferentRequestEndpointRejectsBeforeHttp()
    {
        var current = CompatibleEndpoint with { BaseUrl = "https://current.invalid/v1" };
        var handler = new Handler((_, _) => Task.FromResult(Reply(ChatResponse())));
        using var http = new HttpClient(handler);
        var router = new LlmRouter(new() { OpenAiCompatible = current }, Paths, http);
        foreach (var id in new string?[] { null, "https://old.invalid/v1" })
        {
            var request = CompatibleRequest with { Route = CompatibleRequest.Route with { Endpoint = id } };
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Generate(router, request));
            Assert.Contains(id ?? "身份未知", ex.Message);
            Assert.Contains(current.Identity!, ex.Message);
            Assert.Contains("在设置里重新选择这条路由的模型", ex.Message);
        }
        Assert.Equal(0, handler.Count);
    }

    [Fact]
    public async Task SwitchingEndpointRequiresItsOwnPriceAndRestoresTheLocalRate()
    {
        var local = CompatibleEndpoint;
        string model = CompatibleRequest.Route.Model;
        local = local with { PricesByEndpoint = new() { [local.Identity!] = new() { [model] = new(0, 0) } } };
        var remote = local with { BaseUrl = "https://EXAMPLE.invalid:443/Cloud/V1/chat/completions/" };
        Assert.Equal("https://example.invalid/Cloud/V1", remote.Identity);
        Assert.Null(remote.RatesFor(model));
        var handler = new Handler((_, _) => Task.FromResult(Reply(ChatResponse(usage: new JsonObject { ["prompt_tokens"] = 1 }))));
        using var http = new HttpClient(handler);
        var request = CompatibleRequest with { Budget = new(1), Route = remote.Bind(CompatibleRequest.Route) };
        await Assert.ThrowsAsync<LlmBudgetException>(() => Generate(new LlmRouter(new() { OpenAiCompatible = remote }, Paths, http), request));
        Assert.Equal(0, handler.Count);
        var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
        await store.SaveAsync(new() { OpenAiCompatible = remote }, Ct);
        var restored = (await store.LoadAsync(Ct)).OpenAiCompatible with { BaseUrl = local.BaseUrl };
        Assert.Equal(new ModelTokenRates(0, 0), restored.RatesFor(model));
        var result = await Generate(new LlmRouter(new() { OpenAiCompatible = restored }, Paths, http),
            request with { Route = restored.Bind(request.Route) });
        Assert.Equal(0m, result.Cost);
        Assert.Equal(1, handler.Count);
    }

    [Theory]
    [InlineData("https://other.invalid/v1")]
    [InlineData("https://host.invalid:8443/A/v1")]
    [InlineData("https://host.invalid/B/v1")]
    [InlineData("https://host.invalid/a/v1")]
    public async Task BothRequestsSelectOnlyTheCurrentEndpointsKeyAcrossSwitchAndReload(string nextAddress)
    {
        var first = new OpenAiEndpointSettings { BaseUrl = "https://HOST.invalid:443/A/v1/chat/completions/" }
            .WithKey(StudioSettings().AiStudio.ApiKey);
        var second = first with { BaseUrl = nextAddress };
        Assert.Null(second.CurrentKey.Reference);
        var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
        List<(string? Key, Uri Uri)> sent = [];
        using var http = new HttpClient(new Handler((msg, _) =>
        {
            sent.Add((msg.Headers.Authorization?.ToString(), msg.RequestUri!));
            return Task.FromResult(Reply(msg.Method == HttpMethod.Get ? """{"data":[]}""" : ChatResponse()));
        }));
        async Task CheckBoth(OpenAiEndpointSettings endpoint, string? expected)
        {
            sent.Clear();
            Assert.True((await new ConnectionTester(http).OpenAiModelsAsync(endpoint, Ct)).Success);
            var request = CompatibleRequest with { Route = endpoint.Bind(CompatibleRequest.Route) };
            await Generate(new LlmRouter(new() { OpenAiCompatible = endpoint }, Paths, http), request);
            Assert.Equal(new[] { (expected, endpoint.Resource("models")), (expected, endpoint.Resource("chat/completions")) }, sent);
        }
        await CheckBoth(first, "Bearer " + key);
        await CheckBoth(second, null);
        await store.SaveAsync(new() { OpenAiCompatible = second }, Ct);
        var loaded = (await store.LoadAsync(Ct)).OpenAiCompatible;
        Assert.Equal(first.Identity, Assert.Single(loaded.KeysByEndpoint).Key);
        await CheckBoth(loaded, null);
        await CheckBoth(loaded with { BaseUrl = first.BaseUrl }, "Bearer " + key);
    }

    [Fact]
    public async Task RejectedLegacyQueryBlocksModelListAndGenerationBeforeHttp()
    {
        var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
        await File.WriteAllTextAsync(store.FilePath, """{"openAiCompatible":{"baseUrl":"https://example.invalid/v1?tenant=test"}}""", Ct);
        var settings = await store.LoadAsync(Ct);
        var handler = new Handler((_, _) => throw new InvalidOperationException("不应发送 HTTP 请求。"));
        using var http = new HttpClient(handler);
        var endpoint = settings.OpenAiCompatible;
        var models = await new ConnectionTester(http).OpenAiModelsAsync(endpoint, Ct);
        Assert.False(models.Success);
        Assert.Equal(endpoint.BaseUrlError, models.Message);
        var request = CompatibleRequest with { Route = endpoint.Bind(CompatibleRequest.Route) };
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Generate(new LlmRouter(settings, Paths, http), request));
        Assert.Equal(models.Message, error.Message);
        Assert.Equal(0, handler.Count);
    }

    [Theory]
    [InlineData("https://proxy.invalid/diagnostic?sig=query-only")]
    [InlineData("/proxy/diagnostic?sig=query-only")]
    public async Task UpstreamUrlQueriesAndBearerAreRedactedInErrorsAndLogs(string echo)
    {
        var endpoint = CompatibleEndpoint.WithKey(StudioSettings().AiStudio.ApiKey);
        using var http = new HttpClient(new Handler((msg, _) =>
        {
            Assert.Equal(key, msg.Headers.Authorization?.Parameter);
            return Task.FromResult(Reply(new JsonObject { ["error"] = key + " " + echo + " 请求无效" }.ToJsonString(), 400));
        }));
        var config = new AppSettings { OpenAiCompatible = endpoint };
        var router = new LlmRouter(config, Paths, http);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Generate(router, CompatibleRequest));
        Check(ex.Message);
        foreach (var file in directory.GetFiles("*", SearchOption.AllDirectories)) Check(await File.ReadAllTextAsync(file.FullName, Ct));
        var store = new SettingsStore(Path.Combine(directory.FullName, "settings.json"));
        await store.SaveAsync(config, Ct);
        using var output = new StringWriter();
        var cli = new RootCommand { LlmCommand.Create(store, router) };
        Assert.Equal(1, await cli.Parse("llm ping --route openai:test#low").InvokeAsync(new() { Output = output, Error = output }, Ct));
        Check(output.ToString());
        using var rejected = new HttpClient(new Handler((_, _) => throw new ArgumentException(key + " " + echo)));
        Check((await new ConnectionTester(rejected).OpenAiModelsAsync(endpoint, Ct)).Message);

        void Check(string text)
        {
            Assert.DoesNotContain(key, text);
            Assert.DoesNotContain("query-only", text);
        }
    }
}
