using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace Video2Subtitle.Core.Diagnostics;

internal static partial class HttpDiagnostics
{
    internal static string Redact(string text, string key)
    {
        if (!string.IsNullOrEmpty(key)) text = text.Replace(key, "[已隐藏]", StringComparison.Ordinal);
        return SecretFields().Replace(Credentials().Replace(text, "[已隐藏]"), "$1[已隐藏]");
    }

    internal static string Summary(string text, string key)
    {
        string safe = LongEncodedValue().Replace(Redact(text, key), "[已隐藏]");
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
}
