using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace KittyDrive.Sync.Google;

internal sealed class DriveTransport(HttpClient http, Func<string?, CancellationToken, Task<string>> authorize)
{
    internal const string Base = "https://www.googleapis.com/drive/v3/";
    internal const string Upload = "https://www.googleapis.com/upload/drive/v3/files";
    internal static HttpClient Client { get; } = new(new ProxySettings().CreateHandler())
        { Timeout = TimeSpan.FromMinutes(3) };

    internal static bool IsUpload(Uri? uri) => uri is { IsAbsoluteUri: true, IsDefaultPort: true, Scheme: "https",
        Host: "www.googleapis.com", UserInfo: "", Fragment: "" } &&
        (uri.AbsolutePath == "/upload/drive/v3/files" || uri.AbsolutePath.StartsWith("/upload/drive/v3/files/", StringComparison.Ordinal));

    internal async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> factory, CancellationToken ct,
        bool resume = false, bool allowMissing = false)
    {
        string? invalid = null;
        for (int attempt = 0; ; attempt++)
        {
            using var request = factory();
            if (request.RequestUri is not { } uri ||
                (!uri.AbsoluteUri.StartsWith(Base, StringComparison.Ordinal) && !IsUpload(uri))) throw new DriveException("Endpoint");
            string token = await authorize(invalid, ct).ConfigureAwait(false);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.UserAgent.ParseAdd("KittyDrive/0.2");
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode || resume && status == 308 || allowMissing && status == 404)
                return response;
            using (response)
            {
                if (status == 401 && invalid == null)
                {
                    invalid = token;
                    continue;
                }
                if (attempt < 3 && request.Method == HttpMethod.Get && status is 429 or 500 or 502 or 503 or 504)
                {
                    var delay = response.Headers.RetryAfter?.Delta?.TotalSeconds ?? Math.Pow(2, attempt) + Random.Shared.NextDouble();
                    await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(delay, 0.2, 30)), ct).ConfigureAwait(false);
                    continue;
                }
                // Never include OAuth data, upload-session URLs, file IDs or Google error bodies in exceptions.
                if (status >= 500) throw new HttpRequestException("Drive unavailable", null, response.StatusCode);
                throw new DriveException(status switch
                {
                    401 => "SignIn", 403 => "Permission", 404 => "RemoteMissing", 409 or 412 => "Changed",
                    410 => "Expired", 416 => "Range", 429 => "RateLimit", _ => "DriveRequest"
                });
            }
        }
    }

    // ResponseHeadersRead ends HttpClient's timeout before the body arrives.
    // A proxy may keep the socket open indefinitely after forwarding headers.
    internal static async Task<JsonElement> ParseAsync(HttpResponseMessage response, CancellationToken ct,
        TimeSpan? bodyTimeout = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(bodyTimeout ?? TimeSpan.FromSeconds(90));
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: deadline.Token).ConfigureAwait(false);
            return json.RootElement.Clone();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new HttpRequestException("Drive response timed out");
        }
    }

    internal async Task<JsonElement> GetAsync(string path, CancellationToken ct)
    {
        using var response = await SendAsync(() => new(HttpMethod.Get, Base + path), ct).ConfigureAwait(false);
        return await ParseAsync(response, ct).ConfigureAwait(false);
    }

    internal async Task<JsonElement> WriteAsync(HttpMethod method, string path, object metadata, CancellationToken ct)
    {
        using var response = await SendAsync(() => new(method, Base + path) { Content = JsonContent.Create(metadata) }, ct).ConfigureAwait(false);
        return await ParseAsync(response, ct).ConfigureAwait(false);
    }

    internal static async Task<(GoogleIdentity Identity, CloudCapacity Capacity)> AboutAsync(DriveTransport api, bool writable, CancellationToken ct)
    {
        var about = await api.GetAsync("about?fields=user(permissionId,displayName,emailAddress),storageQuota(usage,limit)", ct).ConfigureAwait(false);
        var user = about.GetProperty("user");
        var storage = about.GetProperty("storageQuota");
        return (new(user.Required("permissionId"), user.Optional("emailAddress") ?? "", user.Optional("displayName") ?? "", writable),
            new(storage.Number("usage") ?? throw new DriveException("DriveRequest"), storage.Number("limit")));
    }
}

internal static class GoogleFields
{
    internal static string? Optional(this JsonElement e, string key) => e.ValueKind == JsonValueKind.Object &&
        e.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    internal static string Required(this JsonElement e, string key) => e.Optional(key) is { Length: > 0 } value
        ? value : throw new DriveException("DriveRequest");
    internal static bool Flag(this JsonElement e, string key) => e.ValueKind == JsonValueKind.Object &&
        e.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
    internal static long? Number(this JsonElement e, string key) =>
        e.TryGetProperty(key, out var value) && long.TryParse(value.ToString(), out var parsed) && parsed >= 0 ? parsed : null;
}
