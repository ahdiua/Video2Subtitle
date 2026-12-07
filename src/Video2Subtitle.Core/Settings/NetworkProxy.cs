using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Video2Subtitle.Core.Settings;

public sealed partial class NetworkProxy : IWebProxy, ICredentials
{
    // SocketsHttpHandler 会吞掉代理查询异常。返回不支持的协议会在建立连接前失败。
    private static readonly Uri Blocked = new("invalid-proxy://configuration-error");
    public static Uri AiStudioAddress { get; } = new("https://generativelanguage.googleapis.com/");
    private readonly IWebProxy system;
    private sealed record Route(ProxyMode Mode, Uri? Endpoint, string? Error);
    private volatile Route current;

    public NetworkProxy(ProxySettings settings, IWebProxy system)
    {
        this.system = system;
        current = Parse(settings);
    }

    public static NetworkProxy Install(ProxySettings settings)
    {
        if (HttpClient.DefaultProxy is NetworkProxy installed)
        {
            installed.Update(settings);
            return installed;
        }
        var proxy = new NetworkProxy(settings, HttpClient.DefaultProxy);
        HttpClient.DefaultProxy = proxy;
        return proxy;
    }

    public void Update(ProxySettings settings) => current = Parse(settings);

    internal static (ProxyMode Mode, Uri? Endpoint) ProcessRoute(ProxySettings fallback)
    {
        var route = HttpClient.DefaultProxy is NetworkProxy installed ? installed.current : Parse(fallback);
        if (route.Error != null) throw new ArgumentException(route.Error);
        return (route.Mode, route.Endpoint);
    }

    private static Route Parse(ProxySettings settings)
    {
        try
        {
            var normalized = settings.Normalize();
            var endpoint = normalized.Mode is ProxyMode.Http or ProxyMode.Socks5
                ? new Uri($"{normalized.Scheme}://{normalized.Address}") : null;
            return new(normalized.Mode, endpoint, null);
        }
        catch (ArgumentException ex) { return new(settings.Mode, Blocked, ex.Message); }
        catch (UriFormatException) { return new(settings.Mode, Blocked, Messages.ProxyInvalidHost); }
    }

    public bool IsBypassed(Uri host)
    {
        var route = current;
        try
        {
            return route.Error == null && route.Mode switch
            {
                ProxyMode.System => system.IsBypassed(host),
                ProxyMode.None => true,
                _ => IsLocal(host)
            };
        }
        catch (Exception) { return false; }
    }

    public Uri? GetProxy(Uri destination) => Resolve(current, destination);

    private Uri? Resolve(Route route, Uri destination)
    {
        try
        {
            if (route.Error != null) return Blocked;
            if (route.Mode == ProxyMode.System)
            {
                var endpoint = system.IsBypassed(destination) ? null : system.GetProxy(destination);
                return endpoint is { IsAbsoluteUri: false } ? Blocked : endpoint;
            }
            return route.Mode == ProxyMode.None || IsLocal(destination) ? null : route.Endpoint;
        }
        catch (Exception) { return Blocked; }
    }

    private static bool IsLocal(Uri destination)
    {
        var host = destination.IdnHost;
        // Uri 会把名为 loopback 的主机也规范化为 localhost。只对原地址里的 localhost 放行。
        if (host is "localhost" or "localhost.") return LocalhostAuthority().IsMatch(destination.OriginalString);
        return IPAddress.TryParse(host, out var ip) && (ip.AddressFamily == AddressFamily.InterNetwork
            ? IPAddress.IsLoopback(ip) : ip.Equals(IPAddress.IPv6Loopback));
    }

    [GeneratedRegex(@"^[a-z][a-z0-9+.\-]*://(?:[^/?#\\]*@)?localhost\.?(?::[0-9]*)?(?:[/\\?#]|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LocalhostAuthority();

    // handler 在首次发送时缓存凭据对象。手动代理永远不应继承系统代理的凭据。
    public ICredentials? Credentials { get => this; set => system.Credentials = value; }
    NetworkCredential? ICredentials.GetCredential(Uri uri, string authType) =>
        current.Mode == ProxyMode.System ? system.Credentials?.GetCredential(uri, authType) : null;

    public string Describe(Uri destination)
    {
        var route = current;
        if (route.Error != null) return route.Error;
        var endpoint = Resolve(route, destination);
        if (endpoint == Blocked) return Messages.ProxyResolutionFailed;
        if (route.Mode == ProxyMode.System)
        {
            string address = endpoint == null ? Messages.ProxyDirect :
                endpoint.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
            return UiCulture.Format(Messages.ProxySystemStatus, address);
        }
        if (endpoint == null) return Messages.ProxyDirect;
        return $"{endpoint.Scheme.ToUpperInvariant()} {endpoint.Host}:{endpoint.Port}";
    }
}
