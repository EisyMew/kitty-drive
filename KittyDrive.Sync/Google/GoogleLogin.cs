using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCfDrive.Core.Configuration;

namespace KittyDrive.Sync.Google;

public sealed record GoogleIdentity(string Id, string Address, string Display, bool Writable);
internal sealed record GoogleGrant(GoogleIdentity Account, string Refresh);
internal sealed record DesktopClient(string Id, string Secret);
internal sealed record Access(string Value, DateTimeOffset Expiry, string? Refresh, string[] Scopes);

/// <summary>Desktop OAuth, loopback-only PKCE. Only the desktop client and refresh grant go to disk, protected by DPAPI.</summary>
public sealed class GoogleLogin
{
    internal const string ReadScope = "https://www.googleapis.com/auth/drive.readonly";
    internal const string WriteScope = "https://www.googleapis.com/auth/drive";
    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    private readonly string credentials;
    private readonly string grant;
    private readonly HttpClient http;
    private readonly SemaphoreSlim renew = new(1);
    private Access? access;
    private GoogleGrant? login;
    public GoogleIdentity? Account => login?.Account;
    public bool Configured => File.Exists(credentials);
    public GoogleLogin(string directory) : this(directory, DriveTransport.Client) { }
    internal GoogleLogin(string directory, HttpClient client)
    {
        credentials = Path.Combine(directory, "desktop.dat");
        grant = Path.Combine(directory, "account.dat");
        http = client;
        if (File.Exists(grant)) login = Load<GoogleGrant>(grant);
    }

    private static T Load<T>(string file)
    {
        if (File.Exists(file) && UserSecret.Unprotect(File.ReadAllText(file)) is { } clear)
        {
            try { return JsonSerializer.Deserialize<T>(clear) ?? throw new DriveException("Credentials"); }
            catch (JsonException) { }
        }
        throw new DriveException("Credentials");
    }

    private static void Save<T>(string file, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".new";
        try
        {
            File.WriteAllText(temp, UserSecret.Protect(JsonSerializer.Serialize(value)));
            File.Move(temp, file, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public void ImportDesktop(string json)
    {
        if (login != null) throw new DriveException("DisconnectFirst");
        try
        {
            using var data = JsonDocument.Parse(json);
            var app = data.RootElement.GetProperty("installed");
            var id = app.GetProperty("client_id").GetString();
            var secret = app.GetProperty("client_secret").GetString();
            ImportDesktop(id ?? "", secret ?? "");
            return;
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException or KeyNotFoundException) { }
        throw new DriveException("Credentials");
    }

    public void ImportDesktop(string clientId, string clientSecret)
    {
        if (login != null) throw new DriveException("DisconnectFirst");
        var id = clientId.Trim();
        var secret = clientSecret.Trim();
        const string suffix = ".apps.googleusercontent.com";
        if (id.Length <= suffix.Length || id.Length >= 512 || !id.EndsWith(suffix, StringComparison.Ordinal) ||
            id[..^suffix.Length].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) ||
            secret.Length is 0 or >= 2048 || secret.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new DriveException("Credentials");
        Save(credentials, new DesktopClient(id, secret));
    }

    public async Task SignOutAsync()
    {
        // A rotating refresh token must never recreate account.dat after logout.
        await renew.WaitAsync().ConfigureAwait(false);
        try
        {
            File.Delete(credentials);
            File.Delete(grant);
            access = null;
            login = null;
        }
        finally { renew.Release(); }
    }

    internal static string Form(params (string Key, string Value)[] data) =>
        string.Join('&', data.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));
    private static string Url64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public async Task<GoogleIdentity> ConnectAsync(bool writable, bool chinese, CancellationToken ct,
        string? expectedAccount = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        ct = timeout.Token;
        var app = Load<DesktopClient>(credentials);
        string verifier = Url64(RandomNumberGenerator.GetBytes(48));
        string state = Url64(RandomNumberGenerator.GetBytes(32));
        string challenge = Url64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        string scope = writable ? WriteScope : ReadScope;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.ExclusiveAddressUse = true;
        listener.Start(4);
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string redirect = $"http://127.0.0.1:{port}/";
        string url = "https://accounts.google.com/o/oauth2/v2/auth?" + Form(
            ("client_id", app.Id), ("redirect_uri", redirect), ("response_type", "code"),
            ("scope", scope), ("state", state), ("access_type", "offline"), ("prompt", "consent select_account"),
            ("code_challenge_method", "S256"), ("code_challenge", challenge));
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        string code = await ReceiveAsync(listener, redirect, state, chinese, ct).ConfigureAwait(false);
        listener.Stop();
        var result = await ExchangeAsync(app, new() { ["grant_type"] = "authorization_code", ["code"] = code,
            ["code_verifier"] = verifier, ["redirect_uri"] = redirect }, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(result.Refresh) || !result.Scopes.Contains(scope)) throw new DriveException("Consent");
        var identity = await DriveTransport.AboutAsync(new DriveTransport(http, (_, _) => Task.FromResult(result.Value)), writable, ct)
            .ConfigureAwait(false);
        if (expectedAccount != null && expectedAccount != identity.Identity.Id) throw new DriveException("WrongAccount");
        var next = new GoogleGrant(identity.Identity, result.Refresh);
        Save(grant, next);
        login = next;
        access = result;
        return next.Account;
    }

    public async Task<CloudCapacity> ReadCapacityAsync(CancellationToken ct)
    {
        var current = Account ?? throw new DriveException("SignIn");
        var info = await DriveTransport.AboutAsync(Transport(), current.Writable, ct).ConfigureAwait(false);
        if (Account != current || current.Id != info.Identity.Id) throw new DriveException("WrongAccount");
        return info.Capacity;
    }

    internal DriveTransport Transport() => new(http, TokenAsync);

    internal async Task<string> TokenAsync(string? invalid, CancellationToken ct)
    {
        await renew.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var saved = login ?? throw new DriveException("SignIn");
            if (access is { } current && current.Expiry > DateTimeOffset.UtcNow.AddMinutes(2) && current.Value != invalid)
                return current.Value;
            var result = await ExchangeAsync(Load<DesktopClient>(credentials), new()
            {
                ["grant_type"] = "refresh_token", ["refresh_token"] = saved.Refresh
            }, ct).ConfigureAwait(false);
            if (login != saved) throw new DriveException("SignIn");
            if (result.Refresh is { Length: > 0 } refresh && refresh != saved.Refresh)
            {
                Save(grant, saved with { Refresh = refresh });
                login = saved with { Refresh = refresh };
            }
            access = result;
            return result.Value;
        }
        finally { renew.Release(); }
    }

    private async Task<Access> ExchangeAsync(DesktopClient app, Dictionary<string,string> fields, CancellationToken ct)
    {
        fields["client_id"] = app.Id;
        fields["client_secret"] = app.Secret;
        using var form = new FormUrlEncodedContent(fields);
        using var reply = await http.PostAsync(TokenEndpoint, form, ct).ConfigureAwait(false);
        if (!reply.IsSuccessStatusCode) throw new DriveException((int)reply.StatusCode >= 500 ? "Offline" : "SignIn");
        using var doc = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
        var row = doc.RootElement;
        if (!row.TryGetProperty("access_token", out var token) || string.IsNullOrWhiteSpace(token.GetString()))
            throw new DriveException("Consent");
        return new(token.GetString()!, DateTimeOffset.UtcNow.AddSeconds(row.GetProperty("expires_in").GetInt32()),
            row.TryGetProperty("refresh_token", out var refresh) ? refresh.GetString() : null,
            row.TryGetProperty("scope", out var scope) ? scope.GetString()?.Split(' ') ?? [] : []);
    }

    internal static async Task<string> ReceiveAsync(TcpListener listener, string redirect, string state, bool chinese, CancellationToken ct)
    {
        while (true)
        {
            using var connection = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            using var ttl = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ttl.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                await using var stream = connection.GetStream();
                byte[] input = new byte[16384];
                int total = 0;
                string message = "";
                while (total < input.Length)
                {
                    int count = await stream.ReadAsync(input.AsMemory(total), ttl.Token).ConfigureAwait(false);
                    if (count == 0) break;
                    total += count;
                    message = Encoding.ASCII.GetString(input, 0, total);
                    if (message.Contains("\r\n\r\n", StringComparison.Ordinal)) break;
                }
                string[] lines = message.Split("\r\n");
                string[] request = lines[0].Split(' ');
                if (request.Length != 3 || request[0] != "GET" || !request[1].StartsWith("/?", StringComparison.Ordinal) ||
                    !lines.Any(l => l.Equals("Host: " + new Uri(redirect).Authority, StringComparison.OrdinalIgnoreCase))) continue;
                var query = System.Web.HttpUtility.ParseQueryString(request[1][2..]);
                if (!string.Equals(query["state"], state, StringComparison.Ordinal)) continue;
                bool valid = !string.IsNullOrEmpty(query["code"]) && query["error"] == null;
                string text = chinese
                    ? valid ? "已收到 Google 授权回执。请返回 Kitty Drive 查看结果。" : "已取消授权。可以关闭此页面。"
                    : valid ? "Return to Kitty Drive to finish connecting." : "Access declined. You can close this page.";
                var body = Encoding.UTF8.GetBytes(text);
                var headers = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\n" +
                    $"Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(headers, ttl.Token).ConfigureAwait(false);
                await stream.WriteAsync(body, ttl.Token).ConfigureAwait(false);
                if (!valid) throw new DriveException("Consent");
                return query["code"]!;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (IOException ex) when (ex is not DriveException) { }
        }
    }
}
