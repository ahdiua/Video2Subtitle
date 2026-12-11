using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Video2Subtitle.Core.Asr;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class OpenRouterTranscriberTests : IDisposable
{
    private readonly string audio = Path.GetTempFileName();
    private readonly string env = "V2S_TEST_" + Guid.NewGuid().ToString("N");
    private readonly string key = Guid.NewGuid().ToString("N");
    private readonly List<TimeSpan> delays = [];
    private readonly List<SttAttempt> attempts = [];
    private readonly HttpClient client;
    private readonly OpenRouterTranscriber api;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send = (_, _) => Task.FromResult(Ok());
    private const string Raw = """{"words":[],"segments":[],"usage":{"cost":0.001,"seconds":30}}""";

    public OpenRouterTranscriberTests()
    {
        File.WriteAllBytes(audio, [0, 255]);
        Environment.SetEnvironmentVariable(env, key);
        client = new(new Handler((m, ct) => send(m, ct)));
        api = new(new SecretRef("env:" + env), client, (t, _) => { delays.Add(t); return Task.CompletedTask; });
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    private static HttpResponseMessage Ok()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Raw) };
        response.Headers.Add("X-Generation-Id", "gen-test");
        return response;
    }

    private Task<TranscriptionResponse> Call(string language = "auto", string style = "verbatim", params string[] terms) =>
        api.TranscribeAsync(audio, new("test/model", language, style, terms)
        { OnAttempt = a => { attempts.Add(a); return Task.CompletedTask; } }, Ct);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendsVerifiedJsonContract(bool clean)
    {
        send = async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://openrouter.ai/api/v1/audio/transcriptions", request.RequestUri!.AbsoluteUri);
            Assert.True(request.Headers.Authorization is { Scheme: "Bearer" } auth && auth.Parameter == key);
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            var json = doc.RootElement;
            Assert.Equal("test/model", json.GetProperty("model").GetString());
            Assert.Equal("verbose_json", json.GetProperty("response_format").GetString());
            Assert.Equal(["word", "segment"], json.GetProperty("timestamp_granularities").EnumerateArray().Select(v => v.GetString()));
            Assert.Equal(0, json.GetProperty("temperature").GetInt32());
            Assert.Equal("flac", json.GetProperty("input_audio").GetProperty("format").GetString());
            Assert.Equal(new byte[] { 0, 255 }, json.GetProperty("input_audio").GetProperty("data").GetBytesFromBase64());
            Assert.Equal(clean, json.TryGetProperty("language", out var lang));
            Assert.Equal(clean, json.TryGetProperty("keyterms", out var terms));
            Assert.Equal(clean, json.TryGetProperty("provider", out var provider));
            if (clean)
            {
                Assert.Equal("ja", lang.GetString());
                Assert.Equal(["A", "B"], terms.EnumerateArray().Select(x => x.GetString()));
                var azure = provider.GetProperty("options").GetProperty("azure");
                Assert.False(azure.TryGetProperty("transcribeStyle", out _));
                Assert.Equal("clean", azure.GetProperty("enhancedMode").GetProperty("modelOptions").GetProperty("transcribeStyle").GetString());
            }
            return Ok();
        };
        var response = clean ? await Call("ja", "clean", "A", "B") : await Call();
        Assert.Equal(Raw, response.Raw);
        Assert.Equal(.001m, response.Parsed.Usage!.Cost);
        Assert.Equal(30, response.Parsed.Usage.Seconds);
        Assert.Equal("gen-test", response.GenerationId);
        Assert.Single(attempts);
    }

    [Fact]
    public async Task RetriesRateLimitUsingRetryAfter()
    {
        send = (_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(12));
            return Task.FromResult(attempts.Count == 0 ? response : Ok());
        };
        await Call();
        Assert.Equal(TimeSpan.FromSeconds(12), Assert.Single(delays));
        Assert.Equal([429, 200], attempts.Select(a => a.StatusCode));
    }

    [Fact]
    public async Task RetriesServerAndNetworkFailuresWithBackoff()
    {
        send = (_, _) => attempts.Count switch
        {
            0 => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)),
            1 => throw new HttpRequestException(key),
            _ => Task.FromResult(Ok())
        };
        await Call();
        Assert.Equal([502, null, 200], attempts.Select(a => a.StatusCode));
        Assert.Equal([0m, 0m, .001m], attempts.Select(a => a.Cost));
        Assert.Collection(delays, d => Assert.InRange(d.TotalMilliseconds, 500, 749),
            d => Assert.InRange(d.TotalMilliseconds, 1000, 1249));
        Assert.DoesNotContain(key, string.Join(" ", attempts));
    }

    [Theory]
    [InlineData(413, 1)]
    [InlineData(408, 2)]
    [InlineData(0, 2)]
    public async Task RequestsSplitOnOversizeOrConsecutiveTimeouts(int status, int count)
    {
        send = (_, _) => status == 0 ? throw new TaskCanceledException(key)
            : Task.FromResult(new HttpResponseMessage((HttpStatusCode)status));
        var error = await Assert.ThrowsAsync<ChunkSplitException>(() => Call());
        Assert.DoesNotContain(key, error.ToString());
        Assert.Equal(count, attempts.Count);
        Assert.All(attempts, a => Assert.Equal(0m, a.Cost));
        Assert.Equal(count - 1, delays.Count);
    }

    [Fact]
    public async Task RedactsAndTruncatesErrorBeforeReporting()
    {
        send = (_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.BadRequest)
                { Content = new StringContent("bad term: " + key + " " + new string('错', 1024)) };
            response.Headers.Add("X-Generation-Id", key);
            return Task.FromResult(response);
        };
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Call());
        Assert.Contains("400", ex.Message);
        Assert.Contains("bad term", ex.Message);
        Assert.True(ex.Message.Length < 550);
        Assert.DoesNotContain(key, ex.ToString());
        Assert.DoesNotContain(key, Assert.Single(attempts).ToString());
        Assert.Empty(delays);
    }

    [Fact]
    public async Task StopsAfterTwoRetriesAndHidesNetworkException()
    {
        send = (_, _) => throw new HttpRequestException(key);
        var ex = await Assert.ThrowsAsync<IOException>(() => Call());
        Assert.DoesNotContain(key, ex.ToString());
        Assert.Equal(3, attempts.Count);
    }

    public void Dispose()
    {
        client.Dispose();
        Environment.SetEnvironmentVariable(env, null);
        File.Delete(audio);
    }
}
