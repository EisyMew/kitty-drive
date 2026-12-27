using System.Net;
using System.Net.Sockets;
using KittyDrive.Sync;
using KittyDrive.Sync.Google;
using KittyDrive.Sync.Host;

namespace OpenCfDrive.Tests;

public class KittyProxyTests
{
    [Fact]
    public async Task SettingsRoundTripAndRejectUnsafeInputs()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            await using (var workspace = new Workspace(temp.FullName))
            {
                Assert.Null(workspace.Settings.Proxy);
                workspace.SetProxy(new(ProxyMode.Manual, "127.0.0.1:7890"));
                foreach (var invalid in new[] { "", "http://", "ftp://host:21", "http://u:p@host:80",
                    "http://host:0", "host:65536", "host:port", "https://host/path", "host:80?q=123" })
                    Assert.Throws<DriveException>(() => workspace.SetProxy(new(ProxyMode.Manual, invalid)));
                workspace.SetPreferences("en", "light", false, false);
            }
            await using var second = new Workspace(temp.FullName);
            Assert.Equal(new ProxySettings(ProxyMode.Manual, "http://127.0.0.1:7890"), second.Settings.Proxy);
            using var system = new ProxySettings().CreateHandler();
            Assert.True(system.UseProxy);
            Assert.Null(system.Proxy);
            using var socks = new ProxySettings(ProxyMode.Manual, "socks5://localhost:1080").CreateHandler();
            Assert.Equal("socks5", socks.Proxy!.GetProxy(new Uri("https://example.invalid/"))!.Scheme);
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task ExistingClientSwitchesBetweenManualAndDirectOnLoopback()
    {
        using var local = new TcpListener(IPAddress.Loopback, 0);
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        local.Start();
        proxy.Start();
        var url = $"http://{local.LocalEndpoint}/sample";
        var route = new ProxyRoute(new(ProxyMode.Manual, $"http://{proxy.LocalEndpoint}"));
        using var client = new HttpClient(route);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        async Task Check(TcpListener target, string expected)
        {
            var reply = client.GetStringAsync(url, timeout.Token);
            using var accepted = await target.AcceptTcpClientAsync(timeout.Token);
            using var stream = accepted.GetStream();
            using var reader = new StreamReader(stream);
            Assert.Equal($"GET {expected} HTTP/1.1", await reader.ReadLineAsync(timeout.Token));
            while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 }) { }
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray(), timeout.Token);
            Assert.Equal("ok", await reply);
        }
        await Check(proxy, url);
        route.Replace(new(ProxyMode.Direct));
        await Check(local, "/sample");
    }
}
