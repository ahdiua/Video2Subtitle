using System.Globalization;

namespace Video2Subtitle.Core.Settings;

public enum ProxyMode { System, None, Http, Socks5 }

public sealed record ProxySettings(ProxyMode Mode = ProxyMode.System, string Address = "")
{
    // 显式损坏的配置需要用户修正；只有缺少配置才跟随系统。
    public static ProxySettings Invalid { get; } = new((ProxyMode)(-1));

    public ProxySettings Normalize()
    {
        if (Mode is ProxyMode.None or ProxyMode.System)
        {
            if (string.IsNullOrEmpty(Address)) return this with { Address = "" };
            // 未启用的地址只保留可复用的 host:port，防止把手填的认证信息再次写盘。
            try { return this with { Address = NormalizeAddress(ProxyMode.Http, Address) }; }
            catch (ArgumentException) { return this with { Address = "" }; }
        }
        if (Mode is not (ProxyMode.Http or ProxyMode.Socks5)) throw new ArgumentException(Messages.ProxyInvalidMode);
        return this with { Address = NormalizeAddress(Mode, Address) };
    }

    private static string NormalizeAddress(ProxyMode mode, string? input)
    {
        string address = input?.Trim() ?? "";
        int schemeEnd = address.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd >= 0)
        {
            string scheme = address[..schemeEnd].ToLowerInvariant();
            if (mode == ProxyMode.Http ? scheme != "http" : scheme is not ("socks5" or "socks5h"))
                throw new ArgumentException(Messages.ProxySchemeMismatch);
            address = address[(schemeEnd + 3)..];
        }
        if (address.Contains('@')) throw new ArgumentException(Messages.ProxyAuthenticationUnsupported);
        if (address.IndexOfAny(['/', '\\', '?', '#']) >= 0) throw new ArgumentException(Messages.ProxyUnexpectedPath);
        int colon = address.LastIndexOf(':');
        if (address.Length == 0 || colon == 0) throw new ArgumentException(Messages.ProxyInvalidHost);
        if (colon < 0 || !ushort.TryParse(address.AsSpan(colon + 1), NumberStyles.None,
                CultureInfo.InvariantCulture, out ushort port) || port == 0)
            throw new ArgumentException(Messages.ProxyInvalidPort);
        string host = address[..colon];
        var hostType = Uri.CheckHostName(host);
        bool ipv6 = hostType == UriHostNameType.IPv6;
        if (ipv6 && !(host.StartsWith('[') && host.EndsWith(']')))
            throw new ArgumentException(Messages.ProxyIpv6Brackets);
        if (hostType == UriHostNameType.Unknown || host.Any(char.IsWhiteSpace) ||
            !Uri.TryCreate($"http://{address}", UriKind.Absolute, out var uri))
            throw new ArgumentException(Messages.ProxyInvalidHost);
        try
        {
            string normalizedHost = ipv6 ? $"[{uri.IdnHost}]" : uri.IdnHost;
            return normalizedHost + ":" + port.ToString(CultureInfo.InvariantCulture);
        }
        catch (UriFormatException) { throw new ArgumentException(Messages.ProxyInvalidHost); }
    }

    internal string Scheme => Mode == ProxyMode.Http ? "http" : "socks5";
}
