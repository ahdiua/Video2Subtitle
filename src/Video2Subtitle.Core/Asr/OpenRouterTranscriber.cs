using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Video2Subtitle.Core.Serialization;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Asr;

public sealed partial class OpenRouterTranscriber : ITranscriber
{
    private static readonly HttpClient SharedClient = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient client;
    private readonly SecretRef keyRef;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;

    public OpenRouterTranscriber(AppSettings settings, HttpClient? client = null)
        : this(settings.ApiKeyRef, client ?? SharedClient, Task.Delay) { }

    internal OpenRouterTranscriber(SecretRef keyRef, HttpClient client, Func<TimeSpan, CancellationToken, Task> delay) =>
        (this.keyRef, this.client, this.delay) = (keyRef, client, delay);

    public async Task<TranscriptionResponse> TranscribeAsync(string chunkAudioPath, SttOptions options, CancellationToken ct)
    {
        var key = keyRef.ResolveEnvironment();
        if (string.IsNullOrWhiteSpace(key) || key.Any(c => c <= ' ' || c > '~'))
            throw new InvalidOperationException("OpenRouter 密钥未设置或格式无效");
        var audio = await File.ReadAllBytesAsync(chunkAudioPath, ct);
        var request = new SttRequest(options.Model, new(audio), options.Language == "auto" ? null : options.Language,
            options.Keyterms.Length == 0 ? null : options.Keyterms,
            options.Style == "clean" ? new(new(new(new(new("clean"))))) : null);
        var json = JsonSerializer.SerializeToUtf8Bytes(request, SttJsonContext.Default.SttRequest);
        int retries = 0, timeouts = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using var message = new HttpRequestMessage(HttpMethod.Post, "https://openrouter.ai/api/v1/audio/transcriptions");
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            message.Content = new ByteArrayContent(json);
            message.Content.Headers.ContentType = new("application/json");

            var clock = Stopwatch.StartNew();
            var started = DateTimeOffset.UtcNow;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(180));
            int? status = null;
            string? generation = null;
            SttUsage? usage = null;
            string outcome = "失败";
            TimeSpan? wait = null;
            bool timedOut = false;
            try
            {
                using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                status = (int)response.StatusCode;
                if (response.Headers.TryGetValues("X-Generation-Id", out var ids))
                    generation = Redact(ids.First(), key);
                if (response.IsSuccessStatusCode)
                {
                    var raw = await response.Content.ReadAsStringAsync(timeout.Token);
                    SttResponse parsed;
                    try { parsed = SttResponse.Parse(raw); }
                    catch (JsonException) { throw new InvalidDataException("STT 响应不是有效的带时间戳的 JSON"); }
                    usage = parsed.Usage;
                    outcome = "完成";
                    return new(raw, parsed, generation);
                }
                if (response.StatusCode == HttpStatusCode.RequestEntityTooLarge)
                    throw new ChunkSplitException("STT 返回 413，音频块过大");
                if (response.StatusCode == HttpStatusCode.RequestTimeout)
                    timedOut = true;
                else if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var after = response.Headers.RetryAfter;
                    wait = after?.Delta ?? (after?.Date - DateTimeOffset.UtcNow);
                }
                else if (status < 500)
                {
                    string body = Redact(await response.Content.ReadAsStringAsync(timeout.Token), key);
                    throw new InvalidOperationException($"STT 返回 HTTP {status}：{body}");
                }
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested)
                {
                    outcome = "取消";
                    ct.ThrowIfCancellationRequested();
                }
                timedOut = true;
            }
            catch (HttpRequestException)
            {
                ct.ThrowIfCancellationRequested();
                outcome = "网络错误";
            }
            finally
            {
                if (options.OnAttempt is { } log)
                    await log(new(started, Redact(options.Model, key), clock.ElapsedMilliseconds, status,
                        usage?.Cost ?? 0, usage?.Seconds ?? 0, generation, timedOut ? "超时" : outcome));
            }

            ct.ThrowIfCancellationRequested();
            timeouts = timedOut ? timeouts + 1 : 0;
            if (timeouts >= 2) throw new ChunkSplitException("STT 连续两次超时");
            if (!timedOut && retries >= 2)
                throw new IOException($"STT 重试后仍失败（{status?.ToString() ?? "网络错误"}）");
            wait ??= TimeSpan.FromMilliseconds(500 * (1 << retries) + Random.Shared.Next(250));
            if (!timedOut) retries++;
            await delay(wait < TimeSpan.Zero ? TimeSpan.Zero : wait.Value, ct);
        }
    }

    private static string Redact(string text, string key)
    {
        string safe = Credentials().Replace(text.Replace(key, "[已隐藏]", StringComparison.Ordinal), "[已隐藏]");
        return safe.Length <= 512 ? safe : safe[..512] + "…";
    }

    [GeneratedRegex(@"(?i)bearer\s+[^\s""',}]+|sk-or-[a-z0-9_-]+|[a-zA-Z0-9+/=]{100,}")]
    private static partial Regex Credentials();
}
