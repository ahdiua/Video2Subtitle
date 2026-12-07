using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Video2Subtitle.Core.Diagnostics;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed partial class LlmClientTests
{
    [Theory]
    [InlineData(LlmProvider.Vertex)]
    [InlineData(LlmProvider.AiStudio)]
    [InlineData(LlmProvider.OpenRouter)]
    [InlineData(LlmProvider.OpenAiCompatible)]
    public async Task HttpBackendReportsSameRetryAndCompletionItWrites(LlmProvider provider)
    {
        var attempts = new List<LlmAttempt>();
        var displayed = new List<string>();
        string keyVariable = "V2S_LOG_TEST_" + Guid.NewGuid().ToString("N");
        var keyReference = new SecretRef("env:" + keyVariable);
        var settings = StudioSettings() with { OpenAiCompatible = CompatibleEndpoint.WithKey(keyReference), OpenRouterKeyRef = keyReference };
        var sent = 0;
        var body = ChatResponse(usage: JsonNode.Parse("""{"prompt_tokens":125,"completion_tokens":25}"""));
        using var http = new HttpClient(new Handler((_, _) =>
        {
            if (++sent > 1) return Task.FromResult(Reply(provider is LlmProvider.Vertex or LlmProvider.AiStudio ? Success : body));
            var response = Reply("response-body " + key, 429);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return Task.FromResult(response);
        }));
        var log = new LlmCallLog(false, Paths);
        var request = provider switch
        {
            LlmProvider.Vertex => Request,
            LlmProvider.AiStudio => StudioRequest(ServiceTier.Flex),
            LlmProvider.OpenRouter => Request with { Route = LlmRoute.Parse("openrouter:vendor/test#high") },
            _ => CompatibleRequest
        };
        ILlmClient client = provider switch
        {
            LlmProvider.Vertex => new VertexGeminiClient(settings, log, http,
                (_, _, _) => Task.FromResult(new LlmEndpoint(new("https://example.invalid"), key))),
            LlmProvider.AiStudio => new AiStudioGeminiClient(settings, log, http),
            LlmProvider.OpenRouter => new OpenRouterChatClient(settings, log, http),
            _ => new OpenAiCompatibleClient(settings, log, http)
        };
        Environment.SetEnvironmentVariable(keyVariable, key);
        try
        {
            await Generate(client, request with { CallObserver = (row, failed, shortReason) =>
            {
                Assert.False(failed);
                attempts.Add(row);
                displayed.Add(LlmProgress.FormatAttempt(row, shortReason));
            } });
        }
        finally { Environment.SetEnvironmentVariable(keyVariable, null); }

        Assert.Equal([LlmCallLog.Retry, LlmCallLog.Completed], attempts.Select(x => x.Result));
        Assert.Contains("response-body", attempts[0].Error);
        Assert.Equal(new LlmUsage(0, 0, 0, 0), attempts[0].Usage);
        Assert.Equal(125, attempts[1].Usage!.Input);
        var lines = await File.ReadAllLinesAsync(Paths.Llm, Ct);
        Assert.Equal(attempts, lines.Select(line => JsonSerializer.Deserialize(line, LlmLogJson.Default.LlmAttempt)!));
        Assert.All(lines, line => Assert.DoesNotContain(key, line));
        Assert.Contains("HTTP 429，立即重试（第 2 次）", displayed[0]);
        Assert.DoesNotContain("response-body", displayed[0]);
        Assert.DoesNotContain("用量未知", displayed[0]);
        Assert.DoesNotContain("费用未知", displayed[0]);
        Assert.DoesNotContain("输入", displayed[0]);
    }

    [Fact]
    public async Task Http400KeepsServerExplanationInExceptionAndLedgerButNotProgress()
    {
        const string explanation = "This model rejects the selected output format.";
        var response = new JsonObject { ["error"] = $"Bearer {key} {explanation}" }.ToJsonString();
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(Reply(response, 400))));
        using var output = new StringWriter();
        await using (var progress = LlmProgress.Start(new(), new PipelineCommands.ConsoleStages(output), Paths.Llm, LlmPurpose.Translate, "run"))
        {
            var request = Request with { Purpose = LlmPurpose.Translate, CorrelationId = "run/translate/1" };
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Generate(progress!.Observe(Vertex(http)), request));
            Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
            Assert.Contains(explanation, ex.Message);
            Assert.DoesNotContain(key, ex.Message);
            var row = JsonSerializer.Deserialize(Assert.Single(File.ReadLines(Paths.Llm)), LlmLogJson.Default.LlmAttempt)!;
            Assert.Contains(explanation, row.Error);
            Assert.DoesNotContain(key, row.Error);
            Assert.Equal(new LlmUsage(0, 0, 0, 0), row.Usage);
            string line = Assert.Single(output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
            Assert.Contains("失败（HTTP 400）", line);
            Assert.DoesNotContain(explanation, line);
            Assert.DoesNotContain("费用未知", line);
        }
        Assert.Contains("本阶段 1 次请求（含 1 次失败）", output.ToString());
        Assert.DoesNotContain("费用未知", output.ToString());
    }

    [Theory]
    [InlineData(200, false)]
    [InlineData(429, false)]
    [InlineData(0, false)]
    [InlineData(200, true)]
    [InlineData(429, true)]
    [InlineData(0, true)]
    public async Task WriteFailurePreservesHttpOutcomeAndBudget(int status, bool bodyFile)
    {
        if (bodyFile) await File.WriteAllTextAsync(Path.Combine(Paths.DirectoryPath, "llm"), "blocked", Ct);
        else Directory.CreateDirectory(Paths.Llm);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var http = new HttpClient(new Handler((_, token) =>
        {
            if (status != 0) return Task.FromResult(Reply(status: status));
            stop.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(token);
        }));
        var budget = LlmCostBudget.FromLimits(null, 0);
        var settings = new AppSettings { Vertex = new() { RateLimitMaxAttempts = 1, FallbackLocations = [] } };
        var client = new VertexGeminiClient(settings, new(bodyFile, Paths), http,
            (_, _, _) => Task.FromResult(new LlmEndpoint(new("https://example.invalid"), key))) { Budget = budget };
        var rows = new List<(LlmAttempt Row, bool Warning)>();
        var request = Request with { CallObserver = (row, failed, _) => rows.Add((row, failed)) };
        Task<LlmResult<JsonElement>> Run() => client.GenerateJsonAsync(request, LlmSchema.TranslationItems,
            LlmTestJson.Default.JsonElement, stop.Token);
        switch (status)
        {
            case 200:
                Assert.Equal(.000981m, (await Run()).Cost);
                Assert.Equal(.000981m, budget.KnownCost);
                break;
            case 429:
                Assert.Equal(HttpStatusCode.TooManyRequests, (await Assert.ThrowsAsync<HttpRequestException>(Run)).StatusCode);
                Assert.Equal(0, budget.UnknownRows);
                break;
            default:
                Assert.Equal(stop.Token, (await Assert.ThrowsAnyAsync<OperationCanceledException>(Run)).CancellationToken);
                Assert.Equal(1, budget.UnknownRows);
                break;
        }
        var row = Assert.Single(rows);
        Assert.True(row.Warning);
        Assert.Equal(status switch { 200 => LlmCallLog.Completed, 429 => LlmCallLog.Failed, _ => LlmCallLog.Canceled }, row.Row.Result);
        if (bodyFile) Assert.Single(File.ReadLines(Paths.Llm));
    }

    [Fact]
    public async Task ThrowingObserverDoesNotAffectCompletionOrLedger()
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(Reply())));
        var result = await Generate(Vertex(http), Request with { CallObserver = (_, _, _) => throw new InvalidOperationException() });
        Assert.Equal(.000981m, result.Cost);
        Assert.Single(File.ReadLines(Paths.Llm));
    }

    [Fact]
    public async Task BatchLedgerKeepsWriteFailureVisibleToCollector()
    {
        Directory.CreateDirectory(Paths.Llm);
        var log = new LlmCallLog(false, Paths);
        var attempt = new LlmAttempt(DateTimeOffset.UtcNow, "translate", "vertex", "test", null, null,
            "batch/run/entry", 1, 200, 0, new(100, 10, 1, 0), .001m, "STOP", LlmCallLog.Completed,
            null, null, "global", 0, null, Mode: "batch");
        var error = await Record.ExceptionAsync(() => log.AppendAsync(attempt, "", null, HttpRedactor.Empty));
        Assert.True(error is IOException or UnauthorizedAccessException);
    }
}

public sealed class LlmProgressTests
{
    private static LlmAttempt Attempt => new(DateTimeOffset.UtcNow, "translate", "aistudio", "gemini-4-argon", null,
        "MEDIUM", "run/translate/1", 1, 200, 8212, new(12345, 1234, 567, 8000), .0012m,
        "STOP", LlmCallLog.Completed, null, null, null, 0, null, RequestedServiceTier: "flex");

    [Theory]
    [InlineData("zh-CN", "输入 12,345（缓存 8,000），输出 1,801（含思考 567）","订阅额度", "费用未知", "用量未知",
        "12 秒后重试（第 2 次），切换到 eu", "立即重试（第 2 次）", "失败（HTTP 429）", "8.2 秒", "第 2 次",
        "（含 1 次重试、1 次失败）")]
    [InlineData("en-US", "in 12,345 (cached 8,000), out 1,801 (including 567 reasoning)","subscription quota", "cost unknown", "usage unknown",
        "retry in 12 s (attempt 2) in eu", "retry immediately (attempt 2)", "failed (HTTP 429)", "8.2 s", "attempt 2",
        " (retries: 1, failures: 1)")]
    public void FormatsEachAttemptInInterfaceLanguage(string culture, string usage, string subscription, string unknownCost,
        string unknownUsage, string retry, string immediate, string failure, string duration, string attemptNumber, string summaryCounts)
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            string completed = LlmProgress.FormatAttempt(Attempt);
            Assert.StartsWith("gemini-4-argon MEDIUM Flex", completed);
            Assert.Contains(usage, completed);
            Assert.Contains("$0.0012", completed);
            Assert.Contains(duration, completed);
            string covered = LlmProgress.FormatAttempt(Attempt with { Billing = LlmCallLog.Subscription, Cost = 0, Attempt = 2 });
            Assert.Contains(subscription, covered);
            Assert.Contains(attemptNumber, covered);
            Assert.DoesNotContain("$0", covered);
            var rejected = Attempt with { Usage = null, Cost = null, HttpStatus = 429, Error = "response-body", Result = LlmCallLog.Failed };
            string failed = LlmProgress.FormatAttempt(rejected, "HTTP 429");
            Assert.Contains(failure, failed);
            Assert.DoesNotContain(unknownCost, failed);
            Assert.DoesNotContain(unknownUsage, failed);
            Assert.DoesNotContain("response-body", failed);
            string withAccounting = LlmProgress.FormatAttempt(rejected with { HttpStatus = 200 }, "HTTP 429");
            Assert.Contains(unknownCost, withAccounting);
            Assert.Contains(unknownUsage, withAccounting);
            Assert.Contains(retry, LlmProgress.FormatAttempt(rejected with { Result = LlmCallLog.Retry,
                RetryDelayMs = 12000, NextLocation = "eu" }, "HTTP 429"));
            Assert.Contains(immediate, LlmProgress.FormatAttempt(rejected with { Result = LlmCallLog.Retry }, "HTTP 429"));
            string canceled = LlmProgress.FormatAttempt(rejected with { HttpStatus = null, Result = LlmCallLog.Canceled });
            Assert.Contains(duration, canceled);
            Assert.DoesNotContain(unknownCost, canceled);
            Assert.DoesNotContain(unknownUsage, canceled);
            Assert.Contains(summaryCounts, LlmProgress.FormatSummary(new(2, 0, 0, 0, 0, 0, 0, 0)
                { RetryRequests = 1, FailedRequests = 1 }));
        }
        finally { CultureInfo.CurrentUICulture = original; }
    }

    [Theory]
    [InlineData(200, 0, 0)]
    [InlineData(400, 7, 0)]
    [InlineData(400, 0, 0.0012)]
    public void ShowsUsageAndCostWhenFailedAttemptHasAccounting(int status, long input, double cost)
    {
        string line = LlmProgress.FormatAttempt(Attempt with
        {
            Result = LlmCallLog.Failed, HttpStatus = status, Usage = new(input, 0, 0, 0), Cost = (decimal)cost
        }, "test failure");
        Assert.Contains("失败（test failure）", line);
        Assert.Contains($"输入 {input}", line);
        Assert.Contains(cost == 0 ? "$0.00" : "$0.0012", line);
    }

    [Fact]
    public async Task SummarizesOnlyCurrentPurposeAndCorrelationAndSuppressesCacheHits()
    {
        var directory = Directory.CreateTempSubdirectory("v2s-llm-progress-");
        try
        {
            string path = Path.Combine(directory.FullName, "llm.jsonl");
            var ct = TestContext.Current.CancellationToken;
            var time = DateTimeOffset.UtcNow;
            await File.WriteAllLinesAsync(path, [
                JsonSerializer.Serialize(Attempt with { Time = time }, LlmLogJson.Default.LlmAttempt),
                JsonSerializer.Serialize(Attempt with { Purpose = "analyze", Time = time }, LlmLogJson.Default.LlmAttempt),
                JsonSerializer.Serialize(Attempt with { CorrelationId = "run2/translate/1", Time = time }, LlmLogJson.Default.LlmAttempt),
                JsonSerializer.Serialize(Attempt with { Usage = null, Cost = null, Time = time }, LlmLogJson.Default.LlmAttempt),
                JsonSerializer.Serialize(Attempt with { Usage = new(0, 0, 0, 0), Cost = null, Time = time,
                    HttpStatus = 429, Result = LlmCallLog.Retry }, LlmLogJson.Default.LlmAttempt),
                JsonSerializer.Serialize(Attempt with { Usage = new(0, 0, 0, 0), Cost = null, Time = time,
                    HttpStatus = 400, Result = LlmCallLog.Failed }, LlmLogJson.Default.LlmAttempt),
                JsonSerializer.Serialize(Attempt with { Usage = null, Cost = null, Time = time.AddSeconds(-10) }, LlmLogJson.Default.LlmAttempt)
            ], ct);
            var totals = await LlmCostBudget.ReadUsageAsync(path, LlmPurpose.Translate, "run", time.AddSeconds(-1), null, ct);
            Assert.Equal(new TranslationUsageSummary(4, 12345, 8000, 1234, 567, 1, .0012m, 1)
                { RetryRequests = 1, FailedRequests = 1 }, totals);
            string summary = LlmProgress.FormatSummary(totals);
            Assert.Contains("本阶段 4 次请求（含 1 次重试、1 次失败）", summary);
            Assert.Contains("1,801", summary);
            Assert.Contains("64.8", summary);
            Assert.Contains("1 条用量未知", summary);
            Assert.Contains("1 条费用未知", summary);
            Assert.Contains("订阅额度", LlmProgress.FormatSummary(totals with { SubscriptionRequests = 4, UnknownCostRows = 0 }));
            using var output = new StringWriter();
            var console = new PipelineCommands.ConsoleStages(output);
            await using (LlmProgress.Start(new(), console, path, LlmPurpose.Translate, "run")) { }
            Assert.Empty(output.ToString());
            console.Report(new(Video2Subtitle.Core.Models.StageName.Translate, PipelineEvent.Log, 0, 0, 0, summary));
            Assert.Equal(summary + Environment.NewLine, output.ToString());
        }
        finally { directory.Delete(recursive: true); }
    }
}
