using System.Net;

namespace KittyDrive.Sync.Google;

public enum ProxyMode { SystemDefault, Direct, Manual }

public sealed record ProxySettings(ProxyMode Mode = ProxyMode.SystemDefault, string Address = "")
{
    internal ProxySettings Validate()
    {
        if (!Enum.IsDefined(Mode)) throw new DriveException("InvalidProxy");
        var input = Address?.Trim() ?? "";
        if (Mode != ProxyMode.Manual && input.Length == 0) return this with { Address = "" };
        if (!input.Contains("://")) input = "http://" + input;
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https" or "socks5") ||
            uri.Host.Length == 0 || uri.Port is < 1 or > 65535 ||
            input.IndexOfAny(['@', '?', '#', '\\']) >= 0 || input.Any(char.IsWhiteSpace) ||
            input[(input.IndexOf("://", StringComparison.Ordinal)+3)..].TrimEnd('/').Contains('/') ||
            uri.AbsolutePath is not ("" or "/"))
            throw new DriveException("InvalidProxy");
        return this with { Address = $"{uri.Scheme}://{uri.Host}:{uri.Port}" };
    }

    internal SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(20),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10), MaxConnectionsPerServer = 16,
        UseProxy = Mode != ProxyMode.Direct,
        Proxy = Mode == ProxyMode.Manual ? new WebProxy(new Uri(Validate().Address)) : null
    };
}

// One router per workspace. A saved change takes effect on the next request,
// including for transports already held by a live Google sync session.
internal sealed class ProxyRoute(ProxySettings settings) : HttpMessageHandler
{
    private sealed class Pool(ProxySettings settings)
    {
        internal readonly HttpMessageInvoker Http = new(settings.CreateHandler());
        internal int Users;
        internal bool Retired;
    }
    private readonly object gate = new();
    private Pool? active = new(settings);
    internal void Replace(ProxySettings settings) => Switch(new Pool(settings));

    private void Switch(Pool? next)
    {
        lock (gate)
        {
            var previous = active;
            active = next;
            if (previous == null) return;
            previous.Retired = true;
            if (previous.Users == 0) previous.Http.Dispose();
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Pool pool;
        lock (gate)
        {
            pool = active ?? throw new ObjectDisposedException(nameof(ProxyRoute));
            pool.Users++;
        }
        try { return await pool.Http.SendAsync(request, ct).ConfigureAwait(false); }
        finally
        {
            lock (gate)
                if (--pool.Users == 0 && pool.Retired) pool.Http.Dispose();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Switch(null);
        base.Dispose(disposing);
    }
}
