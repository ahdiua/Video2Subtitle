using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Google.Apis.Auth.OAuth2;
using Video2Subtitle.Core.Settings;
using Xunit;

namespace Video2Subtitle.Core.Tests;

public sealed class ProxyTests
{
    private const string Host = "v2s-proxy-test.invalid";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(ProxyMode.Http, " HTTP://Proxy.Example:0080 ", "proxy.example:80")]
    [InlineData(ProxyMode.Http, "127.0.0.1:1", "127.0.0.1:1")]
    [InlineData(ProxyMode.Socks5, "socks5h://[::1]:1080", "[::1]:1080")]
    [InlineData(ProxyMode.Socks5, "[::1]:1080", "[::1]:1080")]
    [InlineData(ProxyMode.Socks5, "SoCkS5://proxy:65535", "proxy:65535")]
    public void NormalizesProxyAuthority(ProxyMode mode, string input, string expected) =>
        Assert.Equal(new(mode, expected), new ProxySettings(mode, input).Normalize());

    [Theory]
    [InlineData(ProxyMode.Http, "socks5://proxy:80")]
    [InlineData(ProxyMode.Http, "https://proxy:80")]
    [InlineData(ProxyMode.Socks5, "http://proxy:1080")]
    [InlineData(ProxyMode.Socks5, "socks4://proxy:1080")]
    [InlineData(ProxyMode.Http, "proxy:80/")]
    [InlineData(ProxyMode.Http, "proxy:80/path")]
    [InlineData(ProxyMode.Http, "proxy:80?")]
    [InlineData(ProxyMode.Http, "proxy:80#f")]
    [InlineData(ProxyMode.Http, "http://proxy:80\\path")]
    [InlineData(ProxyMode.Http, "http://user:private-value@proxy:80")]
    [InlineData(ProxyMode.Socks5, "user@proxy:1080")]
    [InlineData(ProxyMode.Socks5, "socks5h://:1080")]
    [InlineData(ProxyMode.Socks5, "::1:1080")]
    [InlineData(ProxyMode.Socks5, "[invalid]:1080")]
    [InlineData(ProxyMode.Http, "bad host:1080")]
    [InlineData(ProxyMode.Socks5, "\uFFFD:80")]
    [InlineData(ProxyMode.Http, "")]
    [InlineData(ProxyMode.Http, "proxy")]
    [InlineData(ProxyMode.Http, "proxy:")]
    [InlineData(ProxyMode.Http, "proxy:0")]
    [InlineData(ProxyMode.Http, "proxy:65536")]
    [InlineData(ProxyMode.Http, "proxy:-1")]
    [InlineData(ProxyMode.Http, "proxy:80x")]
    public void RejectsInvalidAddressWithoutEchoingInput(ProxyMode mode, string input)
    {
        var ex = Assert.Throws<ArgumentException>(() => new ProxySettings(mode, input).Normalize());
        Assert.DoesNotContain("private-value", ex.Message);
    }

    [Fact]
    public async Task OldSettingsDefaultToSystemAndNewSettingsSaveNormalized()
    {
        var dir = Directory.CreateTempSubdirectory("v2s-proxy-settings-");
        try
        {
            var store = new SettingsStore(Path.Combine(dir.FullName, "settings.json"));
            Assert.Equal(new ProxySettings(), (await store.LoadAsync(Ct)).Proxy);
            await File.WriteAllTextAsync(store.FilePath, "{}", Ct);
            var original = await store.LoadAsync(Ct);
            Assert.Equal(new ProxySettings(), original.Proxy);
            await store.SaveAsync(original with { Proxy = new(ProxyMode.Socks5, "socks5h://[::1]:1080") }, Ct);
            var json = JsonNode.Parse(await File.ReadAllTextAsync(store.FilePath, Ct))!["proxy"]!;
            Assert.Equal("Socks5", (string?)json["mode"]);
            Assert.Equal("[::1]:1080", (string?)json["address"]);
            Assert.Equal(new(ProxyMode.Socks5, "[::1]:1080"), (await store.LoadAsync(Ct)).Proxy);
            await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(original with { Proxy = new(ProxyMode.Http, "bad") }, Ct));
            Assert.Equal(ProxyMode.Socks5, (await store.LoadAsync(Ct)).Proxy.Mode);

            foreach (string broken in new[] { "null", "17", """{"mode":"unknown"}""", """{"mode":"Http","address":42}""",
                         """{"mode":"Socks5","address":"bad"}""", """{"address":"127.0.0.1:7890"}""", """{"mdoe":"None"}""", "{}" })
            {
                await File.WriteAllTextAsync(store.FilePath, $$"""{"themeIndex":2,"proxy":{{broken}}}""", Ct);
                var settings = await store.LoadAsync(Ct);
                Assert.Equal(2, settings.ThemeIndex);
                Assert.Throws<ArgumentException>(() => settings.Proxy.Normalize());
            }
        }
        finally { dir.Delete(true); }
    }

    [Theory(Timeout = 10000)]
    [InlineData(false, 80)]
    [InlineData(true, 443)]
    public async Task Socks5SendsDestinationNameToProxy(bool tls, int port)
    {
        using var listener = Listen();
        using var client = Client(new(ProxyMode.Socks5, listener.LocalEndpoint.ToString()!));
        var server = ServeAsync(listener, async stream =>
        {
            var greeting = await ReadAsync(stream, 2);
            Assert.Equal(5, greeting[0]);
            Assert.Contains((byte)0, await ReadAsync(stream, greeting[1]));
            await stream.WriteAsync(new byte[] { 5, 0 }, Ct);
            var connect = await ReadAsync(stream, 5);
            Assert.Equal(new byte[] { 5, 1, 0, 3 }, connect[..4]);
            Assert.Equal(Host, Encoding.ASCII.GetString(await ReadAsync(stream, connect[4])));
            Assert.Equal(port, BinaryPrimitives.ReadUInt16BigEndian(await ReadAsync(stream, 2)));
            await stream.WriteAsync(new byte[] { 5, tls ? (byte)2 : (byte)0, 0, 1, 127, 0, 0, 1, 0, 80 }, Ct);
            if (!tls) await ReplyAsync(stream, "GET /ping HTTP/1.1");
        });
        var request = client.GetStringAsync(tls ? $"https://{Host}/" : $"http://{Host}/ping", TestContext.Current.CancellationToken);
        if (tls) await Assert.ThrowsAsync<HttpRequestException>(() => request);
        else Assert.Equal("pong", await request);
        await server;
    }

    [Fact(Timeout = 10000)]
    public async Task HttpProxyReceivesConnectWithDestinationName()
    {
        using var listener = Listen();
        using var client = Client(new(ProxyMode.Http, listener.LocalEndpoint.ToString()!));
        var server = ServeAsync(listener, async stream =>
        {
            await ReadHeadersAsync(stream, $"CONNECT {Host}:443 HTTP/1.1");
            await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), Ct);
        });
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync($"https://{Host}/", TestContext.Current.CancellationToken));
        await server;
    }

    [Fact(Timeout = 10000)]
    public async Task ExistingClientSwitchesBetweenSystemNoneHttpAndInvalidConfiguration()
    {
        using var systemListener = Listen();
        using var destination = Listen();
        var target = new Uri($"http://{destination.LocalEndpoint}/ping");
        var system = new WebProxy($"http://{systemListener.LocalEndpoint}", false);
        var proxy = new NetworkProxy(new(), system);
        using var client = new HttpClient(new SocketsHttpHandler { Proxy = proxy });
        Assert.False(proxy.IsBypassed(target));
        Assert.Equal(system.Address, proxy.GetProxy(target));
        var viaSystem = ServeAsync(systemListener, stream => ReplyAsync(stream, $"GET {target} HTTP/1.1"));
        Assert.Equal("pong", await client.GetStringAsync(target, TestContext.Current.CancellationToken));
        await viaSystem;
        var closedAddress = systemListener.LocalEndpoint.ToString()!;
        systemListener.Stop();

        foreach (var mode in new[] { ProxyMode.None, ProxyMode.Http, ProxyMode.Socks5 })
        {
            proxy.Update(new(mode, closedAddress));
            Assert.True(proxy.IsBypassed(target));
            var direct = ServeAsync(destination, stream => ReplyAsync(stream, "GET /ping HTTP/1.1"));
            Assert.Equal("pong", await client.GetStringAsync(target, Ct));
            await direct;
        }
        proxy.Update(new(ProxyMode.Http, "http://:100000"));
        Assert.False(proxy.IsBypassed(target));
        Assert.NotNull(proxy.GetProxy(target));
        Assert.Equal(Assert.Throws<ArgumentException>(() => new ProxySettings(ProxyMode.Http, "http://:100000").Normalize()).Message,
            proxy.Describe(target));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetAsync(target, Ct));
        Assert.False(destination.Pending());
    }

    [Fact]
    public void SystemHonorsBypassAndHidesProxyCredentialsInDiagnostics()
    {
        var system = new WebProxy("http://user:private-value@proxy.example:8080", false, [@"\.invalid"]);
        system.Credentials = new NetworkCredential("system-user", "");
        var proxy = new NetworkProxy(new(), system);
        Assert.True(proxy.IsBypassed(new($"https://{Host}/")));
        Assert.Null(proxy.GetProxy(new($"https://{Host}/")));
        var status = proxy.Describe(NetworkProxy.AiStudioAddress);
        Assert.Contains("http://proxy.example:8080", status);
        Assert.DoesNotContain("private-value", status);
        var credentials = proxy.Credentials!;
        Assert.Equal("system-user", credentials.GetCredential(system.Address!, "Basic")!.UserName);
        proxy.Update(new(ProxyMode.Http, "manual.example:8080"));
        Assert.Null(credentials.GetCredential(new("http://manual.example:8080"), "Basic"));
    }

    [Fact(Timeout = 10000)]
    public async Task NewRequestUsesNewProxyWithSameClientAndAnOpenKeepAliveConnection()
    {
        using var first = Listen();
        using var second = Listen();
        var proxy = new NetworkProxy(new(ProxyMode.Http, first.LocalEndpoint.ToString()!), new WebProxy());
        using var client = new HttpClient(new SocketsHttpHandler { Proxy = proxy });
        var uri = new Uri($"http://{Host}/ping");
        var ct = TestContext.Current.CancellationToken;
        var initial = client.GetStringAsync(uri, ct);
        using var pooled = await first.AcceptTcpClientAsync(ct);
        await ReadHeadersAsync(pooled.GetStream(), $"GET {uri} HTTP/1.1");
        await pooled.GetStream().WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\nold"u8.ToArray(), ct);
        Assert.Equal("old", await initial);
        proxy.Update(new(ProxyMode.Http, second.LocalEndpoint.ToString()!));
        var next = ServeAsync(second, stream => ReplyAsync(stream, $"GET {uri} HTTP/1.1"));
        Assert.Equal("pong", await client.GetStringAsync(uri, ct));
        await next;
    }

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("127.254.1.2", true)]
    [InlineData("[::1]", true)]
    [InlineData("loopback", false)]
    [InlineData("localhost.example", false)]
    [InlineData("intranet", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("[fd00::1]", false)]
    public void ExplicitProxyBypassesOnlyLoopback(string host, bool bypass)
    {
        var proxy = new NetworkProxy(new(ProxyMode.Http, "proxy.example:80"), new WebProxy());
        var uri = new Uri($"http://{host}/");
        Assert.Equal(bypass, proxy.IsBypassed(uri));
        Assert.Equal(bypass, proxy.GetProxy(uri) == null);
    }

    [Fact]
    public void GoogleTokenFactoryLeavesProxySelectionToDefaultProxy()
    {
        using var key = RSA.Create(2048);
        var account = new ServiceAccountCredential(new ServiceAccountCredential.Initializer("offline@example.invalid") { Key = key });
        using var originalClient = account.HttpClient;
        var scoped = account.ToGoogleCredential().CreateScoped("https://www.googleapis.com/auth/cloud-platform");
        using var client = Assert.IsType<ServiceAccountCredential>(scoped.UnderlyingCredential).HttpClient;
        HttpMessageHandler handler = client.MessageHandler;
        while (handler is DelegatingHandler wrapper) handler = wrapper.InnerHandler!;
        var transport = Assert.IsType<HttpClientHandler>(handler);
        Assert.True(transport.UseProxy);
        Assert.Null(transport.Proxy);
    }

    private static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static HttpClient Client(ProxySettings settings) =>
        new(new SocketsHttpHandler { Proxy = new NetworkProxy(settings, new WebProxy()) });

    private static async Task ServeAsync(TcpListener listener, Func<NetworkStream, Task> serve)
    {
        using var socket = await listener.AcceptTcpClientAsync(Ct);
        await serve(socket.GetStream());
    }

    private static async Task<byte[]> ReadAsync(NetworkStream stream, int count)
    {
        var bytes = new byte[count];
        await stream.ReadExactlyAsync(bytes, Ct);
        return bytes;
    }

    private static async Task ReadHeadersAsync(NetworkStream stream, string requestLine)
    {
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Assert.Equal(requestLine, await reader.ReadLineAsync(Ct));
        while (await reader.ReadLineAsync(Ct) is { Length: > 0 }) { }
    }

    private static async Task ReplyAsync(NetworkStream stream, string requestLine)
    {
        await ReadHeadersAsync(stream, requestLine);
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 4\r\nConnection: close\r\n\r\npong"u8.ToArray(), Ct);
    }
}
