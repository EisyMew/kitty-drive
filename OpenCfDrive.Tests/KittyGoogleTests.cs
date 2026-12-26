using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Web;
using KittyDrive.Sync;
using KittyDrive.Sync.Google;
using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Services;

namespace OpenCfDrive.Tests;

public sealed class KittyGoogleTests : IDisposable
{
    private const string ClientId = "test.apps.googleusercontent.com";
    private const string ClientSecret = "synthetic-secret";
    private const string TestClient = """{"installed":{"client_id":"test.apps.googleusercontent.com","client_secret":"synthetic-secret","token_uri":"https://wrong.invalid"}}""";
    private const string Revision = "rev-ABC";
    private const string Root = "KittyRoot";
    private const string Token = "synthetic-token";
    private const string TestGrant = "synthetic-grant";
    private readonly string temp = Path.Combine(Environment.GetEnvironmentVariable("KITTY_TEST_HOME") ?? Path.GetTempPath(),
        "KittyDriveTests", Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, object> entries = new();
    private int writes;
    private Func<HttpRequestMessage, Task<HttpResponseMessage>>? handler;
    private readonly HttpClient client;

    public KittyGoogleTests()
    {
        Directory.CreateDirectory(temp);
        client = new(new Interceptor(ReplyAsync));
    }

    public void Dispose()
    {
        client.Dispose();
        if (Path.GetFileName(Path.GetDirectoryName(temp)) == "KittyDriveTests" && Guid.TryParseExact(Path.GetFileName(temp), "N", out _))
            Directory.Delete(temp, true);
    }

    private GoogleDrive Drive(bool write = true, string[]? exclude = null) =>
        new(new(client, (_, _) => Task.FromResult(Token)), new("account", "test@example.invalid", "Example", write), Root, new(exclude), write);

    private sealed class Interceptor(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }

    private static object FileRow(string id, string name, long length = 5, string parent = Root, bool folder = false,
        string version = "2", string? mime = null) => new
    {
        id, name, parents = new[] { parent }, size = length.ToString(), modifiedTime = "2026-02-03T14:35:45.003Z",
        version, sha256Checksum = new string('a', 64), headRevisionId = Revision, trashed = false,
        mimeType = mime ?? (folder ? "application/vnd.google-apps.folder" : "application/octet-stream"),
        capabilities = new { canListChildren = true, canDownload = true, canAddChildren = true, canEdit = true, canRename = true, canTrash = true }
    };
    private static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };

    private async Task<HttpResponseMessage> ReplyAsync(HttpRequestMessage req)
    {
        Assert.Equal("https", req.RequestUri!.Scheme);
        if (req.RequestUri.Host == "oauth2.googleapis.com") return await handler!(req);
        Assert.Equal("www.googleapis.com", req.RequestUri.Host);
        Assert.Equal(Token, req.Headers.Authorization?.Parameter);
        string path = req.RequestUri.AbsolutePath;
        if (req.Method != HttpMethod.Get) writes++;
        else if (path == "/drive/v3/files/" + Root) return Json(FileRow(Root, "Cat", parent: "parent", folder: true));
        else if (path == "/drive/v3/files" && HttpUtility.ParseQueryString(req.RequestUri.Query)["q"] is { } q)
        {
            Assert.Contains($"'{Root}' in parents", q);
            Assert.Contains("trashed = false", q);
            if (q.Contains("name = '"))
                return Json(new { files = entries.Where(kv => q.EndsWith("'" + kv.Key.Replace("'", "\\'") + "'")).Select(kv => kv.Value) });
        }
        return handler != null ? await handler(req) : throw new InvalidOperationException("Unexpected request: " + path);
    }

    [Theory]
    [InlineData("https://drive.google.com/drive/folders/Foo_123-45?usp=sharing")]
    [InlineData("https://drive.google.com/drive/u/3/folders/Foo_123-45/")]
    [InlineData("https://drive.google.com/open?id=Foo_123-45")]
    [InlineData("Foo_123-45")]
    public void ExtractId(string input) => Assert.Equal("Foo_123-45", GoogleDrive.ParseId(input));

    [Theory]
    [InlineData("../escape")]
    [InlineData("https://drive.google.com.evil.invalid/drive/folders/Ab")]
    [InlineData("https://drive.google.com@evil.invalid/drive/folders/Ab")]
    [InlineData("abc' or trashed = true")]
    [InlineData("C:\\Windows")]
    public void InvalidFolder(string input) => Assert.Throws<DriveException>(() => GoogleDrive.ParseId(input));

    [Fact]
    public async Task NeverReplaysTokensToAnotherOrigin()
    {
        var api = new DriveTransport(client, (_, _) => Task.FromResult(Token));
        foreach (var url in new[] { "https://wrong.invalid/", "https://www.googleapis.com@wrong.invalid/upload/drive/v3/files",
                     "https://www.googleapis.com:8899/upload/drive/v3/files", "http://www.googleapis.com/upload/drive/v3/files" })
            await Assert.ThrowsAsync<DriveException>(() => api.SendAsync(() => new(HttpMethod.Put, url), default));
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task DeniesWritesForReadOnlyGrants()
    {
        using var drive = Drive(false);
        await Assert.ThrowsAsync<DriveException>(() => drive.TryDeleteFileAsync("", "file"));
        Assert.Throws<DriveException>(() => { _ = drive.MakeDirectoryAsync("", "no"); });
        await Assert.ThrowsAsync<DriveException>(() => drive.UploadFileAsync("", "", "file"));
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task DesktopGrantIsProtectedAndConcurrentRefreshIsShared()
    {
        var storage = new GoogleLogin(temp, client);
        Assert.Throws<DriveException>(() => storage.ImportDesktop("""{"web":{}}"""));
        storage.ImportDesktop(TestClient);
        Assert.DoesNotContain(ClientSecret, File.ReadAllText(Path.Combine(temp, "desktop.dat")));
        File.WriteAllText(Path.Combine(temp, "account.dat"), UserSecret.Protect(JsonSerializer.Serialize(
            new GoogleGrant(new("account", "", "", false), TestGrant))));
        storage = new(temp, client);
        int n = 0;
        handler = async req =>
        {
            Assert.Equal("https://oauth2.googleapis.com/token", req.RequestUri!.AbsoluteUri);
            var form = HttpUtility.ParseQueryString(await req.Content!.ReadAsStringAsync());
            Assert.Equal(TestGrant, form["refresh_token"]);
            Assert.Equal(ClientId, form["client_id"]);
            Assert.Equal(ClientSecret, form["client_secret"]);
            return Json(new { access_token = "new" + Interlocked.Increment(ref n), expires_in = 3600 });
        };
        var tokens = await Task.WhenAll(Enumerable.Range(0, 15).Select(_ => storage.TokenAsync(null, default)));
        Assert.All(tokens, t => Assert.Equal("new1", t));
        Assert.Equal("new2", await storage.TokenAsync("new1", default));
        storage.SignOut();
        Assert.False(File.Exists(Path.Combine(temp, "account.dat")));
        await Assert.ThrowsAsync<DriveException>(() => storage.TokenAsync(null, default));
    }

    [Fact]
    public async Task LoopbackDiscardsWrongStateAndAcceptsOnlyExpectedRedirect()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var received = GoogleLogin.ReceiveAsync(listener, $"http://127.0.0.1:{port}/", "expected", true, timeout.Token);
        foreach (var state in new[] { "wrong", "expected" })
        {
            using var socket = new TcpClient();
            await socket.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            await socket.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                $"GET /?state={state}&code={state}%2Fcode HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n\r\n"), timeout.Token);
            using var input = new StreamReader(socket.GetStream());
            var text = await input.ReadToEndAsync(timeout.Token);
            Assert.DoesNotContain("code", text);
            if (state == "wrong") Assert.False(received.IsCompleted);
        }
        Assert.Equal("expected/code", await received);
    }

    [Fact]
    public async Task PagesAndQuotaIncludeNoExcludedContent()
    {
        using var drive = Drive(exclude: ["Hidden"]);
        handler = req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/about"))
                return Task.FromResult(Json(new { user = new { permissionId = "account" },
                    storageQuota = new { limit = "5497558138880", usage = "1099511627776" } }));
            return Task.FromResult(HttpUtility.ParseQueryString(req.RequestUri.Query)["pageToken"] == "n+1"
                ? Json(new { files = new[] { FileRow("f", "Sub", folder: true), FileRow("h", "Hidden") } })
                : Json(new { files = new[] { FileRow("a", "a's.txt") }, nextPageToken = "n+1" }));
        };
        var items = await drive.ListDirectoryAsync("", "", new());
        Assert.Equal(["a's.txt", "Sub"], items.Select(i => i.Name));
        Assert.True(items[1].IsDirectory);
        Assert.StartsWith("sha256:", items[0].Hash);
        Assert.Equal(4398046511104L, (await drive.CapacityAsync(default))?.Remaining);
    }

    [Theory]
    [InlineData("DuplicateName", "same", "SAME")]
    [InlineData("BadPath", "normal", "aux.txt")]
    [InlineData("Protected", "normal", "vault.cryptomator")]
    [InlineData("Incomplete", "file", "other")]
    [InlineData("NativeDocument", "file", "other")]
    public async Task RiskyListsFailClosed(string reason, string a, string b)
    {
        using var drive = Drive();
        handler = _ => Task.FromResult(Json(new { files = new[]
            { FileRow("a", a), FileRow("b", b, mime: reason == "NativeDocument" ? "application/vnd.google-apps.document" : null) },
            incompleteSearch = reason == "Incomplete" }));
        var error = await Assert.ThrowsAsync<DriveException>(() => drive.ListDirectoryAsync("", "", new()));
        Assert.Equal(reason, error.Code);
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task ChangeCursorFiltersOutsideSubtreeAndContinuesAcrossEmptyPages()
    {
        using var drive = Drive();
        await drive.DescribeAsync();
        handler = req => Task.FromResult(HttpUtility.ParseQueryString(req.RequestUri!.Query)["pageToken"] switch
        {
            null => Json(new { startPageToken = "100" }),
            "100" => Json(new { changes = new[] { new { fileId = "xyz", file = new { parents = new[] { "other" } } } }, newStartPageToken = "200" }),
            "200" => Json(new { changes = Array.Empty<object>(), nextPageToken = "201" }),
            "201" => Json(new { changes = new[] { new { fileId = "abc", file = new { parents = new[] { Root } } } }, newStartPageToken = "300" }),
            _ => throw new Exception()
        });
        Assert.False(await drive.ChangedAsync(default));
        Assert.False(await drive.ChangedAsync(default));
        Assert.True(await drive.ChangedAsync(default));
    }

    [Fact]
    public async Task ReadOnlyRevisionRangeRejectsUnalignedReply()
    {
        using var drive = Drive(false);
        entries["a's.txt"] = FileRow("abc", "a's.txt", 1000000);
        byte[] data = [11, 22, 33];
        bool broken = false;
        handler = req =>
        {
            Assert.Equal("/drive/v3/files/abc/revisions/" + Revision, req.RequestUri!.AbsolutePath);
            Assert.Equal("bytes=40-42", req.Headers.Range!.ToString());
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(data) };
            response.Content.Headers.ContentRange = new(broken ? 0 : 40, 42, 1000000);
            return Task.FromResult(response);
        };
        await using var range = await drive.OpenRangeAsync("a's.txt", 40, 3, check: s =>
        {
            Assert.Equal(1000000, s.Size);
            Assert.StartsWith("sha256:", s.Hash);
        });
        using var dest = new MemoryStream();
        await range.CopyToAsync(dest);
        Assert.Equal(data, dest.ToArray());
        Assert.Equal(3, drive.BytesFetched);
        broken = true;
        await Assert.ThrowsAsync<DriveException>(() => drive.OpenRangeAsync("a's.txt", 40, 3));
    }

    [Fact]
    public async Task RenameKeepsIdAndTrashNeverDeletesPermanently()
    {
        using var drive = Drive();
        entries["old"] = FileRow("abc", "old");
        handler = async req =>
        {
            Assert.Equal(HttpMethod.Patch, req.Method);
            Assert.Equal("/drive/v3/files/abc", req.RequestUri!.AbsolutePath);
            var json = await req.Content!.ReadFromJsonAsync<JsonElement>();
            if (json.TryGetProperty("name", out var newName))
            {
                Assert.Equal("target", newName.GetString());
                entries.Remove("old");
                return Json(entries["target"] = FileRow("abc", "target"));
            }
            Assert.True(json.GetProperty("trashed").GetBoolean());
            return Json(new { id = "abc", trashed = true });
        };
        await drive.MoveFileAsync("", "old", "target");
        Assert.True(await drive.TryDeleteFileAsync("", "target"));
        Assert.Equal(2, writes);
    }

    [Fact]
    public async Task RefusesToTrashChangedIdOrVersion()
    {
        using var drive = Drive();
        entries["file"] = FileRow("a", "file");
        await drive.StatAsync("", "file", new());
        entries["file"] = FileRow("a", "file", version: "3");
        await Assert.ThrowsAsync<DriveException>(() => drive.TryDeleteFileAsync("", "file"));
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task ResumableUploadRecoversLostAcknowledgment()
    {
        using var drive = Drive();
        var bytes = new byte[GoogleDrive.ChunkSize + 51];
        new Random(55).NextBytes(bytes);
        var file = Path.Combine(temp, "sample.bin");
        await File.WriteAllBytesAsync(file, bytes);
        int requests = 0;
        handler = async request =>
        {
            ++requests;
            if (request.Method == HttpMethod.Post)
            {
                Assert.Contains("uploadType=resumable", request.RequestUri!.Query);
                Assert.Equal(bytes.Length.ToString(), request.Headers.GetValues("X-Upload-Content-Length").Single());
                return new(HttpStatusCode.OK) { Headers = { Location = new Uri(DriveTransport.Upload + "?upload_id=fixture") } };
            }
            Assert.Equal(HttpMethod.Put, request.Method);
            var body = await request.Content!.ReadAsByteArrayAsync();
            var range = request.Content.Headers.ContentRange!;
            if (requests == 2)
            {
                Assert.Equal(0, range.From);
                Assert.True(body.AsSpan().SequenceEqual(bytes.AsSpan(0, GoogleDrive.ChunkSize)));
                throw new HttpRequestException("lost acknowledgement");
            }
            if (requests == 3)
            {
                Assert.Empty(body);
                Assert.Null(range.From);
                var resume = new HttpResponseMessage((HttpStatusCode)308);
                resume.Headers.TryAddWithoutValidation("Range", $"bytes=0-{GoogleDrive.ChunkSize - 1}");
                return resume;
            }
            Assert.Equal(GoogleDrive.ChunkSize, range.From);
            Assert.True(body.AsSpan().SequenceEqual(bytes.AsSpan(GoogleDrive.ChunkSize)));
            return Json(FileRow("new", "sample.bin", bytes.Length));
        };
        await drive.UploadFileAsync("", "", file);
        Assert.Equal(4, requests);
    }
}
