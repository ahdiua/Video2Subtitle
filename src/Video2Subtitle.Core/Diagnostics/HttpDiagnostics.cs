using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace Video2Subtitle.Core.Diagnostics;

internal static partial class HttpDiagnostics
{
    internal static string Redact(string text, string key)
    {
        if (!string.IsNullOrEmpty(key)) text = text.Replace(key, Messages.Redacted, StringComparison.Ordinal);
        text = UrlQuery().Replace(text, Messages.RedactedQuery);
        return SecretFields().Replace(Credentials().Replace(text, Messages.Redacted), Messages.RedactedField);
    }

    internal static string Summary(string text, string key)
    {
        string safe = LongEncodedValue().Replace(Redact(text, key), Messages.Redacted);
        return safe.Length <= 512 ? safe : safe[..512] + "…";
    }

    internal static TimeSpan RetryDelay(int retry, RetryConditionHeaderValue? after = null)
    {
        var wait = after?.Delta ?? (after?.Date - DateTimeOffset.UtcNow)
            ?? TimeSpan.FromMilliseconds(500 * (1 << retry) + Random.Shared.Next(250));
        return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
    }

    [GeneratedRegex(@"(?i)(?:authorization\s*:\s*)?bearer\s+[^\s""',}]+|sk-or-[a-z0-9_-]+|ya29\.[a-z0-9._-]+|-----BEGIN [^-]*PRIVATE KEY-----[\s\S]*?(?:-----END [^-]*PRIVATE KEY-----|$)")]
    private static partial Regex Credentials();

    [GeneratedRegex(@"(?i)(""(?:(?:access|refresh|id)_token|private_key|api_key|authorization|x-goog-api-key)""\s*:\s*""|\bx-goog-api-key\s*:\s*)[^""\r\n]*")]
    private static partial Regex SecretFields();

    [GeneratedRegex(@"[a-zA-Z0-9+/=]{100,}")]
    private static partial Regex LongEncodedValue();

    [GeneratedRegex(@"(?i)((?:https?://|/)[^\s?""'<>]*)\?[^\s""'<>]+")]
    private static partial Regex UrlQuery();
}

internal sealed class HttpRedactor(string token)
{
    internal static HttpRedactor Empty { get; } = new("");
    internal string Redact(string text) => HttpDiagnostics.Redact(text, token);
    internal string Summary(string text) => HttpDiagnostics.Summary(text, token);
}
