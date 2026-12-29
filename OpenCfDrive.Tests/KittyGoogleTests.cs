using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Web;
using KittyDrive.Sync;
using KittyDrive.Sync.Google;
using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Services;

namespace OpenCfDrive.Tests;

public sealed class KittyGoogleTests : IDisposable
{
    private const string ClientId = "test.apps.googleusercontent.com";
    private const string ClientSecret = "synthetic-secret";
    private const string TestClient = """{"installed":{"client_id":"test.apps.googleusercontent.com","client_secret":"synthetic-secret","token_uri":"https://wrong.invalid"}}""";
    [Fact]
    public async Task ConcurrentEditsCountTowardTheSameReviewAndCannotConsumeIt()
    {
        Assert.False(new DrivePolicy().TryReserveConcurrentEdit("file"));
        using var drive = Drive();
        var policy = new DrivePolicy { Server = drive };
        var paths = Enumerable.Range(0, 32).Select(i => Path.Combine(temp, $"doc{i}.txt")).ToArray();
        foreach (var path in paths) File.WriteAllText(path, "text");
        Assert.Equal(GoogleDrive.MultipartLimit, policy.ConcurrentEditLimit);
        Assert.True(policy.CanSendBatch([], [], paths.Take(30)));
        Assert.True(policy.TryReserveConcurrentEdit(paths[30]));
        Assert.True(policy.TryReserveConcurrentEdit(paths[30]));
        Assert.False(policy.TryReserveConcurrentEdit(paths[31]));
        Assert.Empty(policy.Waiting);
        Assert.False(policy.CanSendBatch([], [], paths.TakeLast(1)));
        var review = Assert.Single(policy.Waiting);
        Assert.False(policy.TryReserveConcurrentEdit(paths[30]));
        Assert.True(policy.Approve(await policy.ReviewAsync(review)));
        Assert.False(policy.TryReserveConcurrentEdit(paths[31]));
        Assert.Same(review, Assert.Single(policy.Waiting));
        Assert.True(policy.CanSendBatch([], [], paths.TakeLast(1)));
    }

    [Fact]
    public async Task NoticeRequiresExplicitAcceptanceAndSurvivesPreferenceChanges()
    {
        var path = Path.Combine(temp, "notice");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "settings.json"), """{"Language":"en","Motion":false}""");
        await using (var initial = new Workspace(path))
        {
            Assert.False(initial.NoticeAccepted);
            Assert.False(initial.Settings.Motion);
        }
        await using (var next = new Workspace(path))
        {
            Assert.False(next.NoticeAccepted);
            next.AcceptNotice();
            next.SetPreferences("zh-Hans", "dark", false, true);
        }
        await using var reopened = new Workspace(path);
        Assert.True(reopened.NoticeAccepted);
        Assert.False(reopened.Google.Configured);
    }

    [Fact]
    public void ManualDesktopClientDoesNotLeakOrReplaceOnInvalidInput()
    {
        var dir = Path.Combine(temp, "manual");
        var login = new GoogleLogin(dir);
        Assert.False(login.Configured);
        login.ImportDesktop(" " + ClientId, ClientSecret + "\n");
        var file = Path.Combine(dir, "desktop.dat");
        var saved = File.ReadAllText(file);
        Assert.DoesNotContain(ClientSecret, saved);
        Assert.DoesNotContain(ClientId, saved);
        var decoded = JsonSerializer.Deserialize<DesktopClient>(UserSecret.Unprotect(saved)!);
        Assert.Equal(new DesktopClient(ClientId, ClientSecret), decoded);
        Assert.Throws<DriveException>(() => login.ImportDesktop(ClientId, " "));
        Assert.Throws<DriveException>(() => login.ImportDesktop("https://wrong.apps.googleusercontent.com", ClientSecret));
        Assert.Throws<DriveException>(() => login.ImportDesktop(".apps.googleusercontent.com", ClientSecret));
        Assert.Throws<DriveException>(() => login.ImportDesktop("""{"web":{}}"""));
        Assert.Equal(saved, File.ReadAllText(file));
    }

    private const string Revision = "rev-ABC";
    private const string Root = "KittyRoot";
    private const string Token = "synthetic-token";
    private const string TestGrant = "synthetic-grant";
    private readonly string temp = Path.Combine(Environment.GetEnvironmentVariable("KITTY_TEST_HOME") ?? Path.GetTempPath(),
        "KittyDriveTests", Guid.NewGuid().ToString("N"));
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> entries = new();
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
        string version = "2", string? mime = null, string? digest = null, string? time = null) => new
    {
        id, name, parents = new[] { parent }, size = length.ToString(), modifiedTime = time ?? "2026-02-03T14:35:45.003Z",
        version, sha256Checksum = digest ?? new string('a', 64), headRevisionId = Revision, trashed = false,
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
            if (!q.StartsWith($"'{Root}' in parents")) return await handler!(req);
            Assert.Contains("trashed = false", q);
            if (q.Contains("name = '"))
                return Json(new { files = entries.Where(kv => q.EndsWith("'" + kv.Key.Replace("'", "\\'") + "'")).Select(kv => kv.Value) });
        }
        return handler != null ? await handler(req) : throw new InvalidOperationException("Unexpected request: " + path);
    }

    [Fact]
    public async Task ReadOnlyPlanShowsUploadCostWithoutAllowingAttachment()
    {
        var root = Directory.CreateDirectory(Path.Combine(temp, "Mount")).FullName;
        using var drive = Drive(write: false);
        await File.WriteAllBytesAsync(Path.Combine(root, "local.txt"), new byte[137]);
        handler = _ => Task.FromResult(Json(new { files = Array.Empty<object>() }));
        var plan = await Intake.InspectAsync(root, drive, new DrivePolicy());
        Assert.True(plan.ReadOnly);
        Assert.False(plan.CanAttach);
        Assert.Equal(1, plan.Count(IntakeKind.Upload));
        Assert.Equal(137, plan.UploadBytes);
        var error = await Assert.ThrowsAsync<DriveException>(() =>
            DriveSession.StartAsync(new(root, "Preview", Path.Combine(temp, "Data"), []), drive, plan));
        Assert.Equal("ReadOnly", error.Code);
        Assert.False(DrivePolicy.Registered(root));
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task FailedPollKeepsLastSuccessfulCheckAndRecoversOnManualRetry()
    {
        using var drive = Drive();
        int syncs = 0;
        var monitor = new ChangeMonitor(drive, (_, _) => { syncs++; return Task.CompletedTask; });
        handler = _ => Task.FromResult(Json(new { startPageToken = "100" }));
        await monitor.CheckAsync(false, default);
        var first = monitor.State.LastSuccess;
        Assert.NotNull(first);
        handler = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        await monitor.CheckAsync(true, default);
        Assert.Equal("SignIn", monitor.State.Error);
        Assert.Equal(first, monitor.State.LastSuccess);
        handler = _ => throw new HttpRequestException("unreachable");
        await monitor.CheckAsync(false, default);
        Assert.Equal("Offline", monitor.State.Error);
        Assert.Equal(first, monitor.State.LastSuccess);
        Assert.Equal(0, syncs);
        monitor.ReportSyncIssue();
        handler = _ => Task.FromResult(Json(new { changes = Array.Empty<object>(), newStartPageToken = "101" }));
        await monitor.CheckAsync(false, default);
        Assert.Null(monitor.State.Error);
        Assert.Equal(1, syncs);
        Assert.True(monitor.HasSyncErrors);
        await monitor.CheckAsync(true, default);
        Assert.False(monitor.HasSyncErrors);
        Assert.Equal(2, syncs);
    }

    [Fact]
    public async Task WindowsRetriesTheEditedVersionAfterAnInterruptedPut()
    {
        const string name = "work.bin";
        const string id = "file1234";
        var root = Directory.CreateDirectory(Path.Combine(temp, "Mount")).FullName;
        var path = Path.Combine(root, name);
        var options = new SessionOptions(root, "Kitty Drive live save", Path.Combine(temp, "Data"), [], 1);
        byte[] data = new byte[GoogleDrive.ChunkSize + 100];
        new Random(41).NextBytes(data);
        await File.WriteAllBytesAsync(path, data);
        int starts = 0, commits = 0;
        string? time = null;
        using var drive = Drive();
        handler = async req =>
        {
            if (req.Method == HttpMethod.Get)
            {
                return req.RequestUri!.AbsolutePath switch
                {
                    "/drive/v3/files" => Json(new { files = entries.Values }),
                    "/drive/v3/changes/startPageToken" => Json(new { startPageToken = "start" }),
                    "/drive/v3/changes" => Json(new { changes = Array.Empty<object>(), newStartPageToken = "next" }),
                    "/drive/v3/files/" + id => Json(entries[name]),
                    _ => throw new InvalidOperationException()
                };
            }
            if (req.Method == HttpMethod.Post)
            {
                var meta = await req.Content!.ReadFromJsonAsync<JsonElement>();
                time = meta.GetProperty("modifiedTime").GetString();
                return new(HttpStatusCode.OK) { Headers = { Location = new Uri(DriveTransport.Upload + "?upload_id=" + ++starts) } };
            }
            Assert.Equal(HttpMethod.Put, req.Method);
            var offset = req.Content!.Headers.ContentRange!.From;
            var body = await req.Content.ReadAsByteArrayAsync();
            Assert.NotNull(offset);
            Assert.True(data.AsSpan((int)offset.Value, body.Length).SequenceEqual(body));
            if (offset == 0)
            {
                if (starts == 1)
                {
                    var original = File.GetLastWriteTimeUtc(path);
                    data[10] ^= 1;
                    data[^1] ^= 2;
                    await File.WriteAllBytesAsync(path, data);
                    File.SetLastWriteTimeUtc(path, original);
                }
                var ack = new HttpResponseMessage((HttpStatusCode)308);
                ack.Headers.TryAddWithoutValidation("Range", $"bytes=0-{body.Length - 1}");
                return ack;
            }
            Assert.Equal(2, starts);
            Assert.Equal(GoogleDrive.ChunkSize, offset.Value);
            Interlocked.Increment(ref commits);
            var sum = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
            return Json(entries[name] = FileRow(id, name, data.Length, digest: sum, time: time));
        };
        try
        {
            using var plan = await Intake.InspectAsync(root, drive, new DrivePolicy());
            await using var session = await DriveSession.StartAsync(options, drive, plan);
            var cf = new OpenCfDrive.Core.CloudFiles.CloudPlaceholderService();
            await session.CheckNowAsync(default).WaitAsync(TimeSpan.FromSeconds(15));
            for (int i = 0; i < 100 && (commits == 0 || !cf.QueryState(path).InSync); ++i)
                await Task.Delay(250);
            Assert.True(commits == 1 && starts == 2 && cf.QueryState(path).InSync,
                $"sessions={starts} commits={commits} {session.Engine.Activity} {string.Join(" | ", session.RecentErrors)}");
            Assert.Equal(data, await File.ReadAllBytesAsync(path));
            Assert.Single(entries);
            Assert.Single(Directory.EnumerateFiles(root));
        }
        finally { DrivePolicy.Unregister(root); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task VerifiedReceiptFollowedBySameTimeSaveRechecksTheLatestBytes(bool replace, bool anotherDevice)
    {
        const string name = "draft.txt", id = "doc1";
        var root = Directory.CreateDirectory(Path.Combine(temp, "Mount")).FullName;
        var path = Path.Combine(root, name);
        var options = new SessionOptions(root, "Kitty receipt", Path.Combine(temp, "Data"), [], 1);
        var before = "draft"u8.ToArray();
        var after = "saved"u8.ToArray();
        var other = "cloud"u8.ToArray();
        var otherSum = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(other));
        string? conflictName = null;
        object? remote = null;
        await File.WriteAllBytesAsync(path, before);
        var stamp = File.GetLastWriteTimeUtc(path);
        var uploads = new System.Collections.Concurrent.ConcurrentQueue<byte[]>();
        using var drive = Drive();
        handler = async req =>
        {
            var uri = req.RequestUri!;
            if (req.Method == HttpMethod.Get)
            {
                if (uri.AbsolutePath == "/drive/v3/files") return Json(new { files = entries.Values });
                if (uri.AbsolutePath == "/drive/v3/changes/startPageToken") return Json(new { startPageToken = "1" });
                if (uri.AbsolutePath == "/drive/v3/changes") return Json(new { changes = Array.Empty<object>(), newStartPageToken = "2" });
                if (uri.AbsolutePath == "/drive/v3/files/conflict" && conflictName != null)
                    return Json(entries[conflictName]);
                Assert.Equal("/drive/v3/files/" + id, uri.AbsolutePath);
                return Json(entries[name]);
            }

            var parts = Assert.IsType<MultipartContent>(req.Content).ToArray();
            var metadata = await parts[0].ReadFromJsonAsync<JsonElement>();
            var bytes = await parts[1].ReadAsByteArrayAsync();
            var sum = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            var time = metadata.GetProperty("modifiedTime").GetString();
            uploads.Enqueue(bytes);
            if (uploads.Count == 1)
            {
                Assert.Equal(HttpMethod.Post, req.Method);
                Assert.Equal(name, metadata.GetProperty("name").GetString());
                // The server accepted 'draft'. Hold its reply until the editor
                // has changed the bytes and put the original timestamp back.
                var target = replace ? path + ".tmp" : path;
                await File.WriteAllBytesAsync(target, after);
                File.SetLastWriteTimeUtc(target, stamp);
                if (replace) File.Move(target, path, true);
                var receipt = FileRow(id, name, bytes.Length, digest: sum, time: time, version: "1");
                remote = anotherDevice
                    ? FileRow(id, name, other.Length, digest: otherSum, time: time, version: "2")
                    : receipt;
                entries[name] = remote;
                return Json(receipt);
            }
            if (anotherDevice)
            {
                // A fresh lookup must protect a subsequent remote version
                // even when size and modification time still match.
                Assert.Equal(HttpMethod.Post, req.Method);
                conflictName = metadata.GetProperty("name").GetString()!;
                Assert.NotEqual(name, conflictName);
                return Json(entries[conflictName] = FileRow("conflict", conflictName, bytes.Length, digest: sum, time: time));
            }
            Assert.Equal(HttpMethod.Patch, req.Method);
            Assert.Equal("/upload/drive/v3/files/" + id, uri.AbsolutePath);
            return Json(entries[name] = FileRow(id, name, bytes.Length, digest: sum, time: time, version: "2"));
        };
        try
        {
            var plan = await Intake.InspectAsync(root, drive, new DrivePolicy());
            await using var session = await DriveSession.StartAsync(options, drive, plan);
            var cf = new OpenCfDrive.Core.CloudFiles.CloudPlaceholderService();
            for (int i = 0; i < 24 && (uploads.Count < 2 || !cf.QueryState(path).InSync); i++)
            {
                await session.CheckNowAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
                await Task.Delay(150);
            }
            await session.CheckNowAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Collection(uploads, a => Assert.Equal(before, a), b => Assert.Equal(after, b));
            Assert.Equal(2, writes);
            Assert.True(cf.QueryState(path).InSync);
            Assert.Empty(session.Policy.Waiting);
            if (anotherDevice)
            {
                Assert.Equal(2, Directory.GetFiles(root).Length);
                Assert.Same(remote, entries[name]);
                Assert.NotNull(conflictName);
                Assert.Equal(after, await File.ReadAllBytesAsync(Path.Combine(root, conflictName)));
                Assert.Equal(1, session.Engine.Activity.Conflicts);
            }
            else
            {
                Assert.Equal(path, Assert.Single(Directory.GetFiles(root)));
                Assert.Equal(after, await File.ReadAllBytesAsync(path));
                Assert.Empty(session.RecentErrors);
                Assert.Equal(0, session.Engine.Activity.Conflicts);
            }
        }
        finally { DrivePolicy.Unregister(root); }
    }

    [Fact]
    public async Task GoogleProtocolRoundTripUsesWindowsJournalHydrationAndTrashReview()
    {
        // The real Google adapter talks only to the in-memory HttpMessageHandler.
        const string name = "draft.txt";
        const string id = "entry123";
        var root = Directory.CreateDirectory(Path.Combine(temp, "Mount")).FullName;
        var path = Path.Combine(root, name);
        var options = new SessionOptions(root, "Kitty Drive round trip", Path.Combine(temp, "Data"), [], 1);
        var content = Encoding.UTF8.GetBytes("local draft");
        await File.WriteAllBytesAsync(path, content);
        string? sentTime = null;
        int uploads = 0, downloads = 0, trashed = 0;
        string Digest(byte[] data) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant();
        using var drive = Drive();
        var reply = Encoding.UTF8.GetBytes("new version from the server");
        handler = async req =>
        {
            var uri = req.RequestUri!;
            if (req.Method == HttpMethod.Get)
            {
                if (uri.AbsolutePath == "/drive/v3/files") return Json(new { files = entries.Values });
                if (uri.AbsolutePath == "/drive/v3/changes/startPageToken") return Json(new { startPageToken = "first" });
                if (uri.AbsolutePath == "/drive/v3/changes") return Json(new { changes = Array.Empty<object>(), newStartPageToken = "next" });
                if (uri.AbsolutePath == "/drive/v3/files/" + id) return Json(entries[name]);
                Assert.Equal("/drive/v3/files/" + id + "/revisions/" + Revision, uri.AbsolutePath);
                Interlocked.Increment(ref downloads);
                Assert.Equal($"bytes=0-{reply.Length - 1}", req.Headers.Range?.ToString());
                var media = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(reply) };
                media.Content.Headers.ContentRange = new(0, reply.Length - 1, reply.Length);
                return media;
            }
            if (req.Method == HttpMethod.Post)
            {
                Assert.Equal("/upload/drive/v3/files", uri.AbsolutePath);
                Assert.Contains("uploadType=multipart", uri.Query);
                var parts = Assert.IsType<MultipartContent>(req.Content).ToArray();
                var meta = await parts[0].ReadFromJsonAsync<JsonElement>();
                Assert.Equal(name, meta.GetProperty("name").GetString());
                Assert.Equal(Root, meta.GetProperty("parents")[0].GetString());
                sentTime = meta.GetProperty("modifiedTime").GetString();
                Assert.Equal(content, await parts[1].ReadAsByteArrayAsync());
                Interlocked.Increment(ref uploads);
                return Json(entries[name] = FileRow(id, name, content.Length, digest: Digest(content), time: sentTime));
            }
            Assert.Equal(HttpMethod.Patch, req.Method);
            Assert.Equal("/drive/v3/files/" + id, uri.AbsolutePath);
            var metadata = await req.Content!.ReadFromJsonAsync<JsonElement>();
            Assert.True(metadata.GetProperty("trashed").GetBoolean());
            Interlocked.Increment(ref trashed);
            entries.TryRemove(name, out _);
            return Json(new { id, trashed = true });
        };
        try
        {
            var plan = await Intake.InspectAsync(root, drive, new DrivePolicy());
            Assert.Equal(IntakeKind.Upload, Assert.Single(plan.Items).Kind);
            await using var session = await DriveSession.StartAsync(options, drive, plan);
            var cf = new OpenCfDrive.Core.CloudFiles.CloudPlaceholderService();
            async Task Until(Func<bool> condition)
            {
                for (int n = 0; n < 20 && !condition(); ++n)
                {
                    await session.CheckNowAsync(default).WaitAsync(TimeSpan.FromSeconds(15));
                    await Task.Delay(250);
                }
                Assert.True(condition(), string.Join(" | ", session.RecentErrors));
            }
            await KittyIntegrationTests.InExplorerAsync(root, "Get-ChildItem -Force | Out-Null");
            await Until(() => entries.ContainsKey(name) && cf.QueryState(path).InSync);
            Assert.Equal(1, uploads);
            Assert.NotNull(sentTime);
            entries[name] = FileRow(id, name, reply.Length, version: "3", digest: Digest(reply),
                time: DateTime.UtcNow.AddMinutes(1).ToString("O"));
            await Until(() => new FileInfo(path).Length == reply.Length);
            await KittyIntegrationTests.InExplorerAsync(root, "[void][IO.File]::ReadAllBytes('draft.txt')");
            Assert.Equal(reply, await File.ReadAllBytesAsync(path));
            Assert.True(downloads > 0);
            await KittyIntegrationTests.InExplorerAsync(root, "Remove-Item -LiteralPath draft.txt");
            await Until(() => session.Policy.Waiting.Length != 0);
            var batch = Assert.Single(session.Policy.Waiting);
            Assert.True(batch.OnServer);
            Assert.Equal(0, trashed);
            Assert.True(session.Policy.Approve(await session.Policy.ReviewAsync(batch)));
            await Until(() => !entries.ContainsKey(name));
            Assert.Equal(1, uploads);
            Assert.Equal(1, trashed);
            Assert.Equal(2, writes); // one multipart upload, one trash request
        }
        finally { DrivePolicy.Unregister(root); }
    }

    [Fact]
    public async Task WindowsHydratesARevisionThroughTheGoogleAdapterWithoutUploading()
    {
        var root = Directory.CreateDirectory(Path.Combine(temp, "Mount")).FullName;
        var options = new SessionOptions(root, "Kitty Drive test", Path.Combine(temp, "Data"), []);
        using var drive = Drive();
        byte[] data = new byte[524291];
        new Random(8513).NextBytes(data);
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
        entries["kitten.bin"] = FileRow("mew", "kitten.bin", data.Length, digest: digest.ToLowerInvariant());
        int ranges = 0;
        handler = req =>
        {
            var uri = req.RequestUri!;
            if (uri.AbsolutePath == "/drive/v3/files") return Task.FromResult(Json(new { files = entries.Values }));
            if (uri.AbsolutePath == "/drive/v3/changes/startPageToken") return Task.FromResult(Json(new { startPageToken = "first" }));
            if (uri.AbsolutePath == "/drive/v3/changes") return Task.FromResult(Json(new { changes = Array.Empty<object>(), newStartPageToken = "next" }));
            if (uri.AbsolutePath == "/drive/v3/files/mew") return Task.FromResult(Json(entries["kitten.bin"]));
            Assert.Equal("/drive/v3/files/mew/revisions/" + Revision, uri.AbsolutePath);
            var span = req.Headers.Range!.Ranges.Single();
            int from = (int)span.From!.Value, to = (int)span.To!.Value;
            Interlocked.Increment(ref ranges);
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
                { Content = new ByteArrayContent(data, from, to - from + 1) };
            response.Content.Headers.ContentRange = new(from, to, data.Length);
            return Task.FromResult(response);
        };
        try
        {
            var plan = await Intake.InspectAsync(root, drive, new DrivePolicy());
            Assert.Equal(IntakeKind.Online, Assert.Single(plan.Items).Kind);
            await using var session = await DriveSession.StartAsync(options, drive, plan);
            await session.CheckNowAsync(default);
            await KittyIntegrationTests.InExplorerAsync(root, "Get-ChildItem -Force | Out-Null");
            Assert.Equal(0, ranges);
            await KittyIntegrationTests.InExplorerAsync(root,
                "$d = [IO.File]::ReadAllBytes((Join-Path $PWD 'kitten.bin')); " +
                "if ([BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($d)).Replace('-','') -ne '" +
                digest + "') { throw 'bytes' }");
            Assert.True(ranges >= 1);
            Assert.True(drive.BytesFetched >= data.Length);
            Assert.Null(session.CheckError);
            Assert.Equal(0, writes);
        }
        finally { DrivePolicy.Unregister(root); }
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SignOutPreservesFilesAndBindingButRequiresClientOnRestart(bool demo)
    {
        var home = Path.Combine(temp, "profile");
        var google = Path.Combine(home, "Google");
        new GoogleLogin(google, client).ImportDesktop(TestClient);
        File.WriteAllText(Path.Combine(google, "account.dat"), UserSecret.Protect(JsonSerializer.Serialize(
            new GoogleGrant(new("account", "example@example.invalid", "", !demo), TestGrant))));
        var key = Guid.NewGuid().ToString("N");
        var root = demo ? Path.Combine(home, "Playground", key, "Files") : Path.Combine(temp, "files");
        Directory.CreateDirectory(root);
        var local = Path.Combine(root, "keep.txt");
        File.WriteAllText(local, "local edits");
        var profile = new DriveProfile(key, root, "Test", [], "folder", "account", demo, PreviewQuota: demo);
        File.WriteAllText(Path.Combine(home, "settings.json"), JsonSerializer.Serialize(new Preferences(Drive: profile)));
        await using (var model = new Workspace(home))
        {
            Assert.NotNull(model.Google.Account);
            Assert.Equal(demo, model.UsePreviewQuota);
            await model.SignOutAsync();
            Assert.False(model.UsePreviewQuota);
            Assert.Null(model.Google.Account);
        }
        await using var opened = new Workspace(home);
        Assert.False(opened.Google.Configured);
        Assert.Null(opened.Google.Account);
        Assert.Equal(!demo, opened.Profile!.Paused);
        Assert.Equal(root, opened.Profile.Root);
        Assert.Equal("account", opened.Profile.AccountId);
        Assert.Equal("local edits", File.ReadAllText(local));
        opened.Google.ImportDesktop(ClientId, ClientSecret);
        Assert.True(opened.Google.Configured);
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
        await storage.SignOutAsync();
        Assert.False(new GoogleLogin(temp, client).Configured);
        Assert.Null(new GoogleLogin(temp, client).Account);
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

    [Theory]
    [InlineData("async")]
    [InlineData("sync")]
    [InlineData("second-cut")]
    [InlineData("misaligned")]
    public async Task RevisionDownloadResumesOnlyMissingBytesAfterSocketClose(string mode)
    {
        const int start = 321, count = 120000, cut = 19573;
        var bytes = new byte[150000];
        new Random(81).NextBytes(bytes);
        using var drive = Drive(false);
        entries["track.wav"] = FileRow("media", "track.wav", bytes.Length);
        using var server = new TestSupport.OneByteServer(() => Task.CompletedTask, body: bytes);
        using var local = new HttpClient(new ProxySettings(ProxyMode.Direct).CreateHandler());
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int requests = 0;
        handler = async req =>
        {
            Assert.Equal("/drive/v3/files/media/revisions/" + Revision, req.RequestUri!.AbsolutePath);
            Assert.True(++requests <= 2);
            int from = requests == 1 ? start : start + cut;
            Assert.Equal($"bytes={from}-{start + count - 1}", req.Headers.Range!.ToString());
            if (requests == 1 || mode == "second-cut") server.BreakAfter = cut;
            using var get = new HttpRequestMessage(HttpMethod.Get, server.Url);
            get.Headers.Range = new RangeHeaderValue(requests == 2 && mode == "misaligned" ? start : from, start + count - 1);
            return await local.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, cancel.Token).ConfigureAwait(false);
        };
        await using var stream = await drive.OpenRangeAsync("track.wav", start, count, cancel.Token);
        using var output = new MemoryStream();
        if (mode == "second-cut")
            await Assert.ThrowsAnyAsync<IOException>(() => stream.CopyToAsync(output, cancel.Token));
        else if (mode == "misaligned")
        {
            var error = await Assert.ThrowsAsync<DriveException>(() => stream.CopyToAsync(output, cancel.Token));
            Assert.Equal("Range", error.Code);
        }
        else if (mode == "sync") stream.CopyTo(output);
        else await stream.CopyToAsync(output, cancel.Token);
        int delivered = mode switch { "second-cut" => 2 * cut, "misaligned" => cut, _ => count };
        Assert.Equal(2, requests);
        Assert.Equal(delivered, drive.BytesFetched);
        Assert.Equal(bytes[start..(start + delivered)], output.ToArray());
    }

    [Fact]
    public async Task UnpinnedDownloadRejectsEarlyEofInsteadOfSplicingRevisions()
    {
        using var drive = Drive(false);
        var file = JsonSerializer.SerializeToNode(FileRow("media", "clip.wav", 10))!.AsObject();
        file.Remove("headRevisionId");
        entries["clip.wav"] = file;
        int downloads = 0;
        handler = req =>
        {
            Assert.Equal("/drive/v3/files/media", req.RequestUri!.AbsolutePath);
            if (req.Headers.Range == null) return Task.FromResult(Json(file));
            downloads++;
            var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
            reply.Content.Headers.ContentLength = null;
            return Task.FromResult(reply);
        };
        await using var stream = await drive.OpenRangeAsync("clip.wav", 0, -1);
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<EndOfStreamException>(() => stream.CopyToAsync(output));
        Assert.Equal(1, downloads);
        Assert.Equal(3, drive.BytesFetched);
    }

    [Fact]
    public async Task SilentBodyResumesPinnedRevisionWithinWindowsProgressWindow()
    {
        using var drive = Drive(false);
        entries["still.wav"] = FileRow("pinned", "still.wav", 3);
        var moving = JsonSerializer.SerializeToNode(FileRow("head", "moving.wav", 3))!.AsObject();
        moving.Remove("headRevisionId");
        entries["moving.wav"] = moving;
        int pinnedReads = 0, headReads = 0;
        handler = req =>
        {
            if (req.Headers.Range == null) return Task.FromResult(Json(moving));
            Assert.Equal("bytes=0-2", req.Headers.Range.ToString());
            if (req.RequestUri!.AbsolutePath == "/drive/v3/files/head")
                headReads++;
            else
            {
                Assert.Equal("/drive/v3/files/pinned/revisions/" + Revision, req.RequestUri.AbsolutePath);
                if (++pinnedReads == 2)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
            }
            var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StuckReceipt()) };
            reply.Content.Headers.ContentLength = 3;
            return Task.FromResult(reply);
        };
        await using var head = await drive.OpenRangeAsync("moving.wav", 0, 3);
        await using var pinned = await drive.OpenRangeAsync("still.wav", 0, 3);
        // Run the real silence deadlines in parallel. Windows reads synchronously.
        var failed = Assert.ThrowsAsync<IOException>(() => head.CopyToAsync(Stream.Null));
        var bytes = new byte[3];
        var hydrated = Task.Run(() => pinned.ReadExactly(bytes));
        await Task.WhenAll(failed, hydrated).WaitAsync(TimeSpan.FromSeconds(55));
        Assert.Equal(new byte[] { 1, 2, 3 }, bytes);
        Assert.Equal(2, pinnedReads);
        Assert.Equal(1, headReads);
        Assert.Equal(3, drive.BytesFetched);
    }

    [Fact]
    public async Task CancelledDownloadDoesNotResumeBlockedBody()
    {
        using var drive = Drive(false);
        entries["clip.wav"] = FileRow("media", "clip.wav", 10);
        int downloads = 0;
        handler = _ =>
        {
            downloads++;
            var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StuckReceipt()) };
            reply.Content.Headers.ContentLength = 10;
            return Task.FromResult(reply);
        };
        await using var stream = await drive.OpenRangeAsync("clip.wav", 0, -1);
        using var cancel = new CancellationTokenSource();
        var read = stream.ReadAsync(new byte[10], cancel.Token).AsTask();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, downloads);
        Assert.Equal(0, drive.BytesFetched);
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
                entries.TryRemove("old", out _);
                return Json(entries["target"] = FileRow("abc", "target"));
            }
            Assert.True(json.GetProperty("trashed").GetBoolean());
            return Json(new { id = "abc", trashed = true });
        };
        await drive.MoveFileAsync("", "old", "target");
        Assert.True(await drive.TryDeleteFileAsync("", "target"));
        Assert.Equal(2, writes);
    }

    [Theory]
    [InlineData(".tmp.driveupload", true)]
    [InlineData("vault.cryptomator", false)]
    public async Task UnopenedBranchesAreCheckedBeforeMovingOrTrashingParent(string marker, bool directory)
    {
        using var drive = Drive();
        entries["outer"] = FileRow("outer-id", "outer", folder: true);
        handler = req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            var q = HttpUtility.ParseQueryString(req.RequestUri!.Query)["q"];
            Assert.NotNull(q);
            if (q.StartsWith("'outer-id' in parents"))
                return Task.FromResult(Json(new { files = new[] { FileRow("nested-id", "inner", parent: "outer-id", folder: true) } }));
            Assert.StartsWith("'nested-id' in parents", q);
            return Task.FromResult(Json(new { files = new[] { FileRow("private-id", marker, parent: "nested-id", folder: directory) } }));
        };
        var deletion = await Assert.ThrowsAsync<DriveException>(() => drive.DeleteDirectoryAsync("", "outer"));
        var rename = await Assert.ThrowsAsync<DriveException>(() => drive.MoveDirectoryAsync("", "outer", "moved"));
        Assert.Equal("Protected", deletion.Code);
        Assert.Equal("Protected", rename.Code);
        Assert.Equal(0, writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FolderRemovalRequiresTheSameReviewedChildrenAndRevisions(bool changeChild)
    {
        entries["outer"] = FileRow("outer-id", "outer", folder: true);
        using var drive = Drive();
        var rules = new DrivePolicy { Server = drive };
        var child = FileRow("report-id", "notes", parent: "outer-id");
        handler = req =>
        {
            if (req.Method == HttpMethod.Get)
            {
                var q = HttpUtility.ParseQueryString(req.RequestUri!.Query)["q"];
                Assert.StartsWith("'outer-id' in parents", q);
                return Task.FromResult(Json(new { files = new[] { child } }));
            }
            Assert.Equal(HttpMethod.Patch, req.Method);
            Assert.Equal("/drive/v3/files/outer-id", req.RequestUri!.AbsolutePath);
            return Task.FromResult(Json(new { id = "outer-id", trashed = true }));
        };
        Assert.False(rules.CanApplyDeletes(true, ["outer/"]));
        var batch = Assert.Single(rules.Waiting);
        var review = await rules.ReviewAsync(batch);
        Assert.Equal(new[] { "outer/", "outer/notes" }, review.Paths);
        Assert.False(rules.Approve(batch.Key));
        Assert.True(rules.Approve(review));
        Assert.True(rules.CanApplyDeletes(true, ["outer/"]));
        if (changeChild)
        {
            child = FileRow("report-id", "notes", parent: "outer-id", version: "3");
            var error = await Assert.ThrowsAsync<DriveException>(() => drive.DeleteDirectoryAsync("", "outer"));
            Assert.Equal("Changed", error.Code);
            Assert.Equal(0, writes);
        }
        else
        {
            await drive.DeleteDirectoryAsync("", "outer");
            Assert.Equal(1, writes);
        }
        await Assert.ThrowsAsync<DriveException>(() => drive.DeleteDirectoryAsync("", "outer"));
        Assert.Equal(changeChild ? 0 : 1, writes);
    }

    [Theory]
    [InlineData("trashed")]
    [InlineData("moved")]
    [InlineData("replaced")]
    [InlineData("revoked")]
    [InlineData("childMoved")]
    public async Task DeletedParentRecoveryOnlyWritesAfterConfirmedTrash(string scenario)
    {
        using var drive = Drive();
        var db = Path.Combine(temp, "parents.db");
        var store = new OpenCfDrive.Core.Storage.SqliteMetadataStore(db);
        store.Initialize();
        drive.Bind(store);
        store.RememberObjects([("album", "oldAlbum"), ("album/edit.txt", "oldEdit")]);
        if (scenario == "replaced") entries["album"] = FileRow("replacement", "album", folder: true);
        var local = Path.Combine(temp, "edit.txt");
        await File.WriteAllTextAsync(local, "local bytes");
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(local)));
        handler = req =>
        {
            string url = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get)
            {
                if (url.EndsWith("/oldAlbum"))
                {
                    if (scenario == "revoked") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                    return Task.FromResult(Json(new { id = "oldAlbum", name = "album", parents = new[] { Root },
                        trashed = scenario is "trashed" or "childMoved", mimeType = "application/vnd.google-apps.folder" }));
                }
                if (url.EndsWith("/oldEdit")) return Task.FromResult(Json(new { id = "oldEdit", name = "edit.txt",
                    parents = new[] { scenario == "childMoved" ? "elsewhere" : "oldAlbum" },
                    trashed = scenario != "childMoved", mimeType = "text/plain" }));
                return Task.FromResult(Json(new { files = Array.Empty<object>() }));
            }
            Assert.Equal("trashed", scenario);
            Assert.Equal(HttpMethod.Post, req.Method);
            if (url == "/drive/v3/files")
            {
                var folder = FileRow("newAlbum", "album", folder: true);
                entries["album"] = folder;
                return Task.FromResult(Json(folder));
            }
            Assert.Equal("/upload/drive/v3/files", url);
            return Task.FromResult(Json(FileRow("newEdit", "edit.txt", 11, parent: "newAlbum", digest: digest)));
        };
        try
        {
            if (scenario == "trashed")
            {
                await drive.UploadFileAsync("", "album", local);
                Assert.Equal(2, writes);
                Assert.Equal("newAlbum", store.ObjectAt("album"));
                Assert.Equal("newEdit", store.ObjectAt("album/edit.txt"));
            }
            else
            {
                await Assert.ThrowsAsync<DriveException>(() => drive.UploadFileAsync("", "album", local));
                Assert.Equal(0, writes);
                Assert.Equal("oldAlbum", store.ObjectAt("album"));
                Assert.Equal("oldEdit", store.ObjectAt("album/edit.txt"));
            }
        }
        finally { OpenCfDrive.Core.Storage.SqliteMetadataStore.Delete(db); }
    }

    [Fact]
    public async Task TwoDevicesRenamingAfterLostResponseKeepOneObject()
    {
        using var first = Drive();
        using var second = Drive();
        var db = Path.Combine(temp, "device-b.db");
        var store = new OpenCfDrive.Core.Storage.SqliteMetadataStore(db);
        store.Initialize();
        second.Bind(store);
        try
        {
            for (int i = 0; i < 40; i++)
            {
                var original = $"歌曲 {i}.mp3";
                var winner = $"音乐 # {i}.mp3";
                var lost = $"copy {i}.mp3";
                var id = $"song{i}";
                entries.Clear();
                entries[original] = FileRow(id, original);
                handler = req =>
                {
                    if (req.Method == HttpMethod.Patch)
                    {
                        Assert.Equal("/drive/v3/files/" + id, req.RequestUri!.AbsolutePath);
                        Assert.True(entries.TryRemove(original, out _));
                        entries[winner] = FileRow(id, winner, version: "3");
                        throw new HttpRequestException("proxy changed after commit");
                    }
                    if (req.RequestUri!.AbsolutePath.EndsWith("/" + id))
                        return Task.FromResult(Json(entries[winner]));
                    return Task.FromResult(Json(new { files = entries.Values }));
                };
                await first.ListDirectoryAsync("", "", new());
                await second.ListDirectoryAsync("", "", new());
                await first.MoveFileAsync("", original, winner);
                var error = await Assert.ThrowsAsync<DriveException>(() => second.MoveFileAsync("", original, lost));
                Assert.Equal("MovedElsewhere", error.Code);
                Assert.Equal(winner, Assert.Single(entries).Key);
                Assert.Equal(i + 1, writes);
            }
        }
        finally { OpenCfDrive.Core.Storage.SqliteMetadataStore.Delete(db); }
    }

    [Fact]
    public async Task RenameRejectsReplacedSourceAfterListing()
    {
        using var drive = Drive();
        entries["report"] = FileRow("original", "report");
        handler = _ => Task.FromResult(Json(new { files = entries.Values }));
        Assert.Single(await drive.ListDirectoryAsync("", "", new()));
        entries["report"] = FileRow("replacement", "report");
        var e = await Assert.ThrowsAsync<DriveException>(() => drive.MoveFileAsync("", "report", "edited"));
        Assert.Equal("Changed", e.Code);
        Assert.Equal(0, writes);
    }

    [Theory]
    [InlineData("version", true)]
    [InlineData("changed", false)]
    [InlineData("older", false)]
    [InlineData("timestamp", false)]
    public async Task RenameRequiresSameRevisionAfterVersionBump(string change, bool allowed)
    {
        using var drive = Drive();
        entries["old"] = FileRow("abc", "old");
        await drive.StatAsync("", "old", new());
        entries["old"] = FileRow("abc", "old", version: change == "older" ? "1" : "3",
            digest: change == "changed" ? new string('b', 64) : null,
            time: change == "timestamp" ? "2026-05-03T14:35:45.003Z" : null);
        handler = req =>
        {
            Assert.Equal(HttpMethod.Patch, req.Method);
            entries.TryRemove("old", out _);
            return Task.FromResult(Json(entries["target"] = FileRow("abc", "target", version: "4")));
        };
        if (allowed) await drive.MoveFileAsync("", "old", "target");
        else Assert.Equal("Changed", (await Assert.ThrowsAsync<DriveException>(() =>
            drive.MoveFileAsync("", "old", "target"))).Code);
        Assert.Equal(allowed ? 1 : 0, writes);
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
    public void DirectoryBindingTracksOnlyTheMovedSubtree()
    {
        var db = Path.Combine(temp, "folders.db");
        try
        {
            var store = new OpenCfDrive.Core.Storage.SqliteMetadataStore(db);
            store.InitializeObjectIndex();
            store.RememberObjects([("音乐", "dir"), ("音乐/a/b", "child"), ("音乐0", "other")]);
            store.RememberObjects([("🪕", "dir")], "音乐", "🪕");
            Assert.Equal("child", store.ObjectAt("🪕/a/b"));
            Assert.Null(store.ObjectAt("音乐/a/b"));
            store.RememberObjects([], "🪕", "");
            Assert.False(store.KnowsObject("child"));
            Assert.Equal("other", store.ObjectAt("音乐0"));
        }
        finally { OpenCfDrive.Core.Storage.SqliteMetadataStore.ReleasePool(db); }
    }

    [Fact]
    public async Task RestartReplaysUnfinishedCursorAndRecognizesObjectMovedByOtherDevice()
    {
        string db = Path.Combine(temp, "reopen.db");
        try
        {
            var store = new OpenCfDrive.Core.Storage.SqliteMetadataStore(db);
            store.Initialize();
            using var first = Drive();
            first.Bind(store);
            entries["song.mp3"] = FileRow("same-id", "song.mp3");
            handler = req => Task.FromResult(req.RequestUri!.AbsolutePath switch
            {
                "/drive/v3/files" => Json(new { files = entries.Values }),
                "/drive/v3/changes/startPageToken" => Json(new { startPageToken = "before" }),
                _ => Json(new { changes = new[] { new { fileId = "same-id" } }, newStartPageToken = "after" })
            });
            await first.ListDirectoryAsync("", "", new("sha256"));
            var poll = new ChangeMonitor(first, (_, _) => throw new HttpRequestException("interrupted"), store);
            await poll.CheckAsync(false, default);
            await poll.CheckAsync(false, default);
            Assert.Equal("Offline", poll.State.Error);
            Assert.Equal("1after", store.GetConfig("KittyFeedV1"));
            using var second = Drive();
            var reopened = new OpenCfDrive.Core.Storage.SqliteMetadataStore(db);
            second.Bind(reopened);
            int runs = 0;
            var retry = new ChangeMonitor(second, (_, _) => { runs++; return Task.CompletedTask; }, reopened);
            entries.Clear();
            handler = req =>
            {
                if (req.RequestUri!.AbsolutePath == "/drive/v3/files/same-id")
                    return Task.FromResult(Json(FileRow("same-id", "moved.mp3", parent: "other-folder")));
                Assert.Equal("after", HttpUtility.ParseQueryString(req.RequestUri.Query)["pageToken"]);
                return Task.FromResult(Json(new { changes = Array.Empty<object>(), newStartPageToken = "after" }));
            };
            await retry.CheckAsync(false, default);
            await retry.CheckAsync(false, default);
            Assert.Equal(1, runs);
            Assert.Equal("0after", reopened.GetConfig("KittyFeedV1"));
            var song = Path.Combine(temp, "song.mp3");
            File.WriteAllText(song, "local");
            var moved = await Assert.ThrowsAsync<DriveException>(() => second.UploadFileAsync("", "", song));
            Assert.Equal("MovedElsewhere", moved.Code);
            entries["song.mp3"] = FileRow("replacement", "song.mp3");
            await second.StatAsync("", "song.mp3", new());
            await Assert.ThrowsAsync<DriveException>(() => second.TryDeleteFileAsync("", "song.mp3"));
            Assert.Equal(0, writes);
        }
        finally { OpenCfDrive.Core.Storage.SqliteMetadataStore.ReleasePool(db); }
    }

    [Theory]
    [InlineData("mp3")]
    [InlineData("flac")]
    public async Task TagOnlyEditChangesBytesButNotAudioSignature(string format)
    {
        var bytes = new byte[88000];
        new Random(29).NextBytes(bytes);
        byte[] Track(int tag) => format == "flac"
            ? [102, 76, 97, 67, 132, 0, 0, (byte)tag, ..new byte[tag], 255, 248, ..bytes]
            : [73, 68, 51, 3, 0, 0, 0, 0, 0, (byte)tag, ..new byte[tag], 255, 251, ..bytes];
        var before = Track(24);
        var after = Track(56);
        if (Environment.GetEnvironmentVariable("KITTY_AUDIO_FIXTURES") is { } dir)
        {
            before = File.ReadAllBytes(Path.Combine(dir, "before." + format));
            after = File.ReadAllBytes(Path.Combine(dir, "after." + format));
        }
        Task<string?> Sample(byte[] data) => AudioFingerprint.ReadAsync("track." + format, data.Length,
            (offset, n) => Task.FromResult(data.AsSpan((int)offset, n).ToArray()));
        Assert.False(before.SequenceEqual(after));
        var original = await Sample(before);
        Assert.NotNull(original);
        Assert.Equal(original, await Sample(after));
    }

    [Fact]
    public async Task MusicTagsAndArtworkDoNotAuthorizeAutomaticMerge()
    {
        var root = Directory.CreateDirectory(Path.Combine(temp, "Music")).FullName;
        var cloud = Directory.CreateDirectory(Path.Combine(temp, "Simulator", "Cloud")).FullName;
        using var backend = new LabBackend(Path.Combine(temp, "Simulator"), new DrivePolicy());
        var audio = new byte[12000];
        new Random(50).NextBytes(audio);
        audio[0] = 255;
        audio[1] = 251;
        static byte[] Tagged(byte[] frames, int size) => [73, 68, 51, 3, 0, 0, 0, 0, 0, (byte)size, ..new byte[size], ..frames];
        File.WriteAllBytes(Path.Combine(cloud, "old.mp3"), Tagged(audio, 35));
        File.WriteAllBytes(Path.Combine(root, "中文.mp3"), Tagged(audio, 90));
        using var plan = await Intake.InspectAsync(root, backend, new DrivePolicy());
        Assert.False(plan.CanAttach);
        var conflict = Assert.Single(plan.Items, x => x.SimilarAudio);
        Assert.Equal("old.mp3", conflict.RelatedPath);
        audio[800] ^= 1;
        File.WriteAllBytes(Path.Combine(root, "中文.mp3"), Tagged(audio, 90));
        using var different = await Intake.InspectAsync(root, backend, new DrivePolicy());
        Assert.True(different.CanAttach);
    }

    [Fact]
    public async Task MassMovesRequireFreshConsentAndDoNotAuthorizeDeletion()
    {
        var policy = new DrivePolicy(threshold: 1);
        var moves = Enumerable.Range(0, 32).Select(i => ($"a{i}.mp3", $"b{i}.mp3")).ToArray();
        Assert.False(policy.CanSendChanges(["remove"], moves));
        var batch = Assert.Single(policy.Waiting);
        Assert.True(batch.Renames);
        Assert.True(policy.Approve(await policy.ReviewAsync(batch)));
        moves[0] = ("a0.mp3", "other.mp3");
        Assert.False(policy.CanSendChanges(["remove"], moves));
        Assert.True(policy.Approve(await policy.ReviewAsync(Assert.Single(policy.Waiting))));
        Assert.False(policy.CanSendChanges(["remove"], moves));
        Assert.True(policy.Approve(await policy.ReviewAsync(Assert.Single(policy.Waiting, p => !p.Renames))));
        Assert.True(policy.CanSendChanges(["remove"], moves));
        Assert.Empty(policy.Waiting);
        Assert.False(policy.CanSendChanges([], moves));
        Assert.True(policy.CanSendChanges([], []));
        Assert.Empty(policy.Waiting);
        for (var i = 0; i < 7; i++) Assert.True(policy.CanSendChanges([], [($"a{i}.mp3", $"a{i}.locked")]));
        Assert.False(policy.CanSendChanges([], [("a8.mp3", "a8.locked")]));
    }

    [Fact]
    public async Task CancelledManualWaitNeverAcknowledgesThePendingCursor()
    {
        using var drive = Drive();
        var db = Path.Combine(temp, "checkpoint.db");
        try
        {
            var store = new OpenCfDrive.Core.Storage.SqliteMetadataStore(db);
            store.Initialize();
            using var stop = new CancellationTokenSource();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0;
            var modes = new List<bool>();
            var monitor = new ChangeMonitor(drive, (manual, ct) =>
            {
                calls++;
                modes.Add(manual);
                started.TrySetResult();
                return running.Task.WaitAsync(ct);
            }, store);
            handler = _ => Task.FromResult(Json(new { startPageToken = "12" }));
            var waiting = monitor.CheckAsync(true, stop.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            Assert.False(running.Task.IsCompleted);
            Assert.Null(monitor.State.LastSuccess);
            Assert.StartsWith("1", store.GetConfig("KittyFeedV1"));
            running.SetResult();
            handler = _ => Task.FromResult(Json(new { changes = Array.Empty<object>(), newStartPageToken = "13" }));
            await monitor.CheckAsync(false, default);
            Assert.Equal(2, calls);
            Assert.Equal(new[] { true, false }, modes);
            Assert.NotNull(monitor.State.LastSuccess);
            Assert.StartsWith("0", store.GetConfig("KittyFeedV1"));
        }
        finally { OpenCfDrive.Core.Storage.SqliteMetadataStore.ReleasePool(db); }
    }

    [Fact]
    public async Task PollRetriesUnfinishedPassEvenAfterFeedAdvanced()
    {
        using var drive = Drive();
        await drive.DescribeAsync();
        int calls = 0;
        var monitor = new ChangeMonitor(drive, (_, _) =>
            ++calls == 1 ? Task.FromException(new HttpRequestException("proxy switched")) : Task.CompletedTask);
        handler = req => Task.FromResult(HttpUtility.ParseQueryString(req.RequestUri!.Query)["pageToken"] switch
        {
            null => Json(new { startPageToken = "1" }),
            "1" => Json(new { changes = new[] { new { fileId = "x", file = new { parents = new[] { Root } } } }, newStartPageToken = "2" }),
            _ => Json(new { changes = Array.Empty<object>(), newStartPageToken = "3" })
        });
        await monitor.CheckAsync(false, default);
        await monitor.CheckAsync(false, default);
        Assert.Equal("Offline", monitor.State.Error);
        await monitor.CheckAsync(false, default);
        await monitor.CheckAsync(false, default);
        Assert.Null(monitor.State.Error);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LostRenameReplyRequiresSameIdAtDestination(bool sameId)
    {
        using var drive = Drive();
        entries["old.mp3"] = FileRow("song", "old.mp3");
        handler = req =>
        {
            if (req.Method == HttpMethod.Patch)
            {
                entries.TryRemove("old.mp3", out _);
                entries["新歌.mp3"] = FileRow(sameId ? "song" : "other", "新歌.mp3");
                throw new HttpRequestException("lost reply");
            }
            Assert.Equal("/drive/v3/files/song", req.RequestUri!.AbsolutePath);
            return Task.FromResult(Json(FileRow("song", "新歌.mp3")));
        };
        var rename = drive.MoveFileAsync("", "old.mp3", "新歌.mp3");
        if (sameId) await rename;
        else await Assert.ThrowsAsync<DriveException>(() => rename);
        Assert.Equal(1, writes);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(4096, false)]
    [InlineData(GoogleDrive.MultipartLimit, true)]
    public async Task OneWriteForSmallItems(int length, bool existing)
    {
        using var drive = Drive();
        const string name = "文件 # 01.dat";
        var file = Path.Combine(temp, name);
        var bytes = new byte[length];
        new Random(42).NextBytes(bytes);
        await File.WriteAllBytesAsync(file, bytes);
        if (existing) entries[name] = FileRow("item", name);
        handler = async req =>
        {
            Assert.Equal(existing ? HttpMethod.Patch : HttpMethod.Post, req.Method);
            Assert.Contains("uploadType=multipart", req.RequestUri!.Query);
            var parts = Assert.IsType<MultipartContent>(req.Content).ToArray();
            Assert.Equal(2, parts.Length);
            var metadata = await parts[0].ReadFromJsonAsync<JsonElement>();
            Assert.Equal(!existing, metadata.TryGetProperty("name", out _));
            Assert.Equal(bytes, await parts[1].ReadAsByteArrayAsync());
            return Json(FileRow("item", name, length, digest: Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))));
        };
        await drive.UploadFileAsync("", "", file);
        Assert.Equal(1, writes);
    }

    [Fact]
    public async Task SameLengthReceiptWithDifferentHashDoesNotProveOurWrite()
    {
        using var drive = Drive();
        drive.Recovery = new RecoveryStore(Path.Combine(temp, "recovery"));
        const string name = "draft.txt";
        var path = Path.Combine(temp, name);
        await File.WriteAllTextAsync(path, "draft");
        var stamp = File.GetLastWriteTimeUtc(path);
        handler = async req =>
        {
            Assert.IsType<MultipartContent>(req.Content);
            await File.WriteAllTextAsync(path, "saved");
            File.SetLastWriteTimeUtc(path, stamp);
            return Json(FileRow("doc1", name, 5, digest: new string('b', 64)));
        };
        var error = await Assert.ThrowsAsync<DriveException>(() => drive.UploadFileAsync("", "", path));
        Assert.Equal("Changed", error.Code);
        Assert.Null(new DrivePolicy { Server = drive }.ConfirmedBeforeEdit(error));
        Assert.Equal("saved", await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveDuringFinalRequestDoesNotMarkNewerBytesAsSent(bool replace)
    {
        using var drive = Drive();
        var recovery = drive.Recovery = new RecoveryStore(Path.Combine(temp, "recovery"));
        const string name = "notes.txt";
        var path = Path.Combine(temp, name);
        var original = "draft"u8.ToArray();
        var checksum = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(original));
        await File.WriteAllBytesAsync(path, original);
        var when = File.GetLastWriteTimeUtc(path);
        handler = async req =>
        {
            var parts = Assert.IsType<MultipartContent>(req.Content).ToArray();
            await File.WriteAllTextAsync(replace ? path + ".new" : path, "saved");
            if (replace) File.Move(path + ".new", path, true);
            File.SetLastWriteTimeUtc(path, when);
            Assert.Equal(original, await parts[1].ReadAsByteArrayAsync());
            return Json(FileRow("item", name, original.Length, digest: checksum));
        };
        var error = await Assert.ThrowsAsync<DriveException>(() => drive.UploadFileAsync("", "", path));
        Assert.Equal("FileBusy", error.Code);
        var confirmed = new DrivePolicy { Server = drive }.ConfirmedBeforeEdit(error);
        Assert.Equal(name, confirmed?.Path);
        Assert.Equal("item", confirmed?.ObjectId);
        Assert.Equal("sha256:" + checksum, confirmed?.Hash, ignoreCase: true);
        Assert.Null(new DrivePolicy().ConfirmedBeforeEdit(error));
        Assert.Equal("saved", await File.ReadAllTextAsync(path));
        Assert.Equal(checksum, Assert.Single(recovery.List(kind: CopyKind.Unsent)).Digest);
        Assert.Equal(1, writes);
    }

    [Theory]
    [InlineData("verified", false)]
    [InlineData("verified", true)]
    [InlineData("wrong-content", false)]
    [InlineData("newer-version", false)]
    [InlineData("missing", true)]
    public async Task MissingUploadDigestRequiresSameVersionProofBeforeBinding(string scenario, bool resumable)
    {
        const string name = "report.bin";
        var path = Path.Combine(temp, name);
        var bytes = new byte[resumable ? GoogleDrive.MultipartLimit + 1 : 17];
        await File.WriteAllBytesAsync(path, bytes);
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        var receipt = JsonSerializer.SerializeToNode(FileRow("item", name, bytes.Length))!.AsObject();
        receipt.Remove("sha256Checksum");
        int lookups = 0;
        handler = req =>
        {
            if (req.Method == HttpMethod.Get)
            {
                Assert.Equal("/drive/v3/files/item", req.RequestUri!.AbsolutePath);
                lookups++;
                if (scenario == "missing") return Task.FromResult(Json(receipt));
                return Task.FromResult(Json(FileRow("item", name, bytes.Length,
                    version: scenario == "newer-version" ? "3" : "2",
                    digest: scenario == "wrong-content" ? new string('b', 64) : digest)));
            }
            if (resumable && req.Method == HttpMethod.Post)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Headers = { Location = new Uri(DriveTransport.Upload + "?upload_id=fixture") } });
            Assert.Equal(resumable ? HttpMethod.Put : HttpMethod.Post, req.Method);
            return Task.FromResult(Json(receipt));
        };

        var db = Path.Combine(temp, "receipt.db");
        var store = new OpenCfDrive.Core.Storage.SqliteMetadataStore(db);
        store.Initialize();
        try
        {
            using var drive = Drive();
            drive.Bind(store);
            if (scenario == "verified")
            {
                await drive.UploadFileAsync("", "", path);
                Assert.Equal("item", store.ObjectAt(name));
            }
            else
            {
                var error = await Assert.ThrowsAsync<DriveException>(() => drive.UploadFileAsync("", "", path));
                Assert.Equal(scenario == "missing" ? "Incomplete" : "Changed", error.Code);
                Assert.Null(store.ObjectAt(name));
            }
            Assert.Equal(1, lookups);
            Assert.Equal(resumable ? 2 : 1, writes);
        }
        finally { OpenCfDrive.Core.Storage.SqliteMetadataStore.Delete(db); }
    }

    [Theory]
    [InlineData("items=0-262144", null)]
    [InlineData("bytes=0-262144", "bytes=0-262145")]
    [InlineData("bytes=0-99", null)]
    [InlineData(null, null)]
    public async Task InvalidAcknowledgementCannotRewindOrSkipBytes(string? range, string? second)
    {
        using var drive = Drive();
        var path = Path.Combine(temp, "partial.bin");
        await File.WriteAllBytesAsync(path, new byte[GoogleDrive.MultipartLimit + 128]);
        int puts = 0;
        handler = req =>
        {
            if (req.Method == HttpMethod.Post)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Headers = { Location = new Uri(DriveTransport.Upload + "?upload_id=fixture") } });
            Assert.Equal(HttpMethod.Put, req.Method);
            Assert.True(++puts <= 2, "Invalid acknowledgement triggered another upload.");
            var ack = new HttpResponseMessage((HttpStatusCode)308);
            if (puts == 1) ack.Headers.TryAddWithoutValidation("Range", "bytes=0-262143");
            else
            {
                if (range != null) ack.Headers.TryAddWithoutValidation("Range", range);
                if (second != null) ack.Headers.TryAddWithoutValidation("Range", second);
            }
            return Task.FromResult(ack);
        };
        var error = await Assert.ThrowsAsync<DriveException>(() => drive.UploadFileAsync("", "", path));
        Assert.Equal("Range", error.Code);
        Assert.Equal(2, puts);
    }

    [Fact]
    public async Task RejectsWrongUploadChecksumEvenAtSameLength()
    {
        using var drive = Drive();
        var path = Path.Combine(temp, "song.mp3");
        await File.WriteAllTextAsync(path, "music");
        handler = req => Task.FromResult(Json(FileRow("song", "song.mp3", 5)));
        var error = await Assert.ThrowsAsync<DriveException>(() => drive.UploadFileAsync("", "", path));
        Assert.Equal("Changed", error.Code);
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("LPT².dat")]
    [InlineData("..")]
    [InlineData("尾部 ")]
    [InlineData("尾部.")]
    [InlineData("bad:ads")]
    [InlineData("x/y")]
    [InlineData("a\\b")]
    [InlineData("a\u0001b")]
    [InlineData("a?b*")]
    public async Task InvalidRemoteDirectoryIsIsolatedWithoutWrites(string name)
    {
        using var drive = Drive();
        handler = _ => Task.FromResult(Json(new { files = new[] {
            FileRow("bad", name, folder: true), FileRow("ok", "正常 music.mp3") } }));
        Assert.Equal("正常 music.mp3", Assert.Single(await drive.ListDirectoryAsync("", "", new())).Name);
        Assert.True(drive.HasOmissions(""));
        Assert.Equal(1, drive.OmittedCount);
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task MixedPagesContinueAndClearWarningAfterRepair()
    {
        using var drive = Drive();
        var names = new[] { "aux.txt", "NUL", "a/b", "folder.", "file:ads", "..", new string('x', 256) };
        bool repaired = false;
        handler = req =>
        {
            var query = HttpUtility.ParseQueryString(req.RequestUri!.Query);
            int page = int.Parse(query["pageToken"] ?? "0");
            var files = Enumerable.Range(page * 999, 999)
                .Select(i => FileRow($"id{i}", $"正常 {i}.txt")).ToList();
            if (page % 3 == 0)
                files.Insert(page * 50, FileRow("special" + page, repaired ? $"fixed{page}" : names[page / 3], folder: page % 2 == 0));
            return Task.FromResult(Json(new { files, nextPageToken = page == 20 ? null : (page + 1).ToString() }));
        };
        var ok = await drive.ListDirectoryAsync("", "", new());
        Assert.Equal(20979, ok.Count);
        Assert.Equal("正常 20978.txt", ok.Last().Name);
        Assert.Equal(7, drive.OmittedCount);
        repaired = true;
        Assert.Equal(20986, (await drive.ListDirectoryAsync("", "", new())).Count);
        Assert.False(drive.HasOmissions(""));
        Assert.Equal(0, writes);
    }

    [Theory]
    [InlineData("resume")]
    [InlineData("expired")]
    [InlineData("local-edit")]
    [InlineData("other-device")]
    [InlineData("during-transfer")]
    [InlineData("lost-final-ack")]
    public async Task ReopenAfterProxyInterruption(string scenario)
    {
        var db = Path.Combine(temp, "ticket.db");
        var store = new OpenCfDrive.Core.Storage.SqliteMetadataStore(db);
        store.Initialize();
        var bytes = new byte[GoogleDrive.ChunkSize + 555];
        new Random(331).NextBytes(bytes);
        const string name = "现场 01.bin";
        string file = Path.Combine(temp, name);
        await File.WriteAllBytesAsync(file, bytes);
        int sessions = 0, probes = 0, tails = 0;
        bool restarted = false;
        using var stop = new CancellationTokenSource();
        handler = async req =>
        {
            if (req.Method == HttpMethod.Post)
                return new(HttpStatusCode.OK) { Headers = { Location = new Uri(DriveTransport.Upload + "?upload_id=private" + ++sessions) } };
            var body = await req.Content!.ReadAsByteArrayAsync();
            var range = req.Content.Headers.ContentRange!;
            if (range.From == null)
            {
                Assert.Empty(body);
                Assert.True(restarted);
                probes++;
                if (scenario == "expired") return new(HttpStatusCode.NotFound);
                if (scenario == "during-transfer") entries[name] = FileRow("other", name);
            }
            else if (range.From == 0)
            {
                Assert.True(bytes.AsSpan(0, GoogleDrive.ChunkSize).SequenceEqual(body));
                if (!restarted) stop.Cancel();
                else Assert.Equal(2, sessions);
            }
            else
            {
                tails++;
                Assert.Equal(GoogleDrive.ChunkSize, range.From);
                Assert.True(bytes.AsSpan(GoogleDrive.ChunkSize).SequenceEqual(body));
                return Json(FileRow("new", name, bytes.Length, digest: Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))));
            }
            var ack = new HttpResponseMessage((HttpStatusCode)308);
            ack.Headers.TryAddWithoutValidation("Range", $"bytes=0-{GoogleDrive.ChunkSize - 1}");
            return ack;
        };
        try
        {
            using (var first = Drive())
            {
                first.Bind(store);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.UploadFileAsync("", "", file, stop.Token));
            }
            restarted = true;
            using var second = Drive();
            second.Bind(new OpenCfDrive.Core.Storage.SqliteMetadataStore(db));
            if (scenario == "local-edit")
            {
                var time = File.GetLastWriteTimeUtc(file);
                bytes[12] ^= 1;
                await File.WriteAllBytesAsync(file, bytes);
                File.SetLastWriteTimeUtc(file, time);
            }
            if (scenario == "lost-final-ack")
            {
                entries[name] = FileRow("committed", name, bytes.Length,
                    digest: Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)));
                await second.UploadFileAsync("", "", file);
                Assert.Equal("committed", store.ObjectAt(name));
                Assert.Equal(2, writes);
                return;
            }
            if (scenario == "other-device") entries[name] = FileRow("other", name);
            if (scenario is "other-device" or "during-transfer")
            {
                var ex = await Assert.ThrowsAsync<DriveException>(() => second.UploadFileAsync("", "", file));
                Assert.Equal("Changed", ex.Code);
                Assert.Equal(0, tails);
                Assert.Equal(1, sessions);
                return;
            }
            await second.UploadFileAsync("", "", file);
            if (scenario == "local-edit") Assert.Equal(0, second.ReusedHashBytes);
            Assert.Equal(scenario == "local-edit" ? 0 : 1, probes);
            Assert.Equal(scenario == "resume" ? 1 : 2, sessions);
            Assert.Equal(1, tails);
        }
        finally { OpenCfDrive.Core.Storage.SqliteMetadataStore.Delete(db); }
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("edit")]
    [InlineData("replace")]
    [InlineData("replace-before-final")]
    [InlineData("live-edit")]
    public async Task InterruptedSourceOnlyResumesTheSameBytes(string scenario)
    {
        const string name = "offline.bin";
        var path = Path.Combine(temp, name);
        var bytes = new byte[GoogleDrive.ChunkSize + 128];
        new Random(405).NextBytes(bytes);
        await File.WriteAllBytesAsync(path, bytes);
        var time = File.GetLastWriteTimeUtc(path);
        var original = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        var db = Path.Combine(temp, "offline.db");
        var store = new OpenCfDrive.Core.Storage.SqliteMetadataStore(db);
        store.Initialize();
        var recovery = new RecoveryStore(Path.Combine(temp, "recovery"));
        using var drive = Drive();
        drive.Bind(store);
        drive.Recovery = recovery;
        int probes = 0, chunks = 0;
        void Edit(bool replace)
        {
            if (replace) File.Move(path, path + ".old");
            bytes[100] ^= 1;
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, time);
        }
        handler = async req =>
        {
            if (req.Method == HttpMethod.Post)
                return new(HttpStatusCode.OK) { Headers = { Location = new Uri(DriveTransport.Upload + "?upload_id=private") } };
            var range = req.Content!.Headers.ContentRange!;
            if (range.From == null)
            {
                if (++probes == 1) throw new HttpRequestException("still offline");
                // The old source must no longer block an in-place save.
                using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                if (scenario != "unchanged") Edit(scenario == "replace");
            }
            else if (++chunks == 1)
            {
                if (scenario == "live-edit")
                {
                    using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                    Edit(false);
                }
                else if (scenario == "replace-before-final") Edit(true);
                else throw new HttpRequestException("connection dropped");
            }
            else
            {
                Assert.Equal("unchanged", scenario);
                Assert.Equal(GoogleDrive.ChunkSize, range.From);
                Assert.Equal(bytes[GoogleDrive.ChunkSize..], await req.Content.ReadAsByteArrayAsync());
                return Json(FileRow("new", name, bytes.Length, digest: original));
            }
            var ack = new HttpResponseMessage((HttpStatusCode)308);
            ack.Headers.TryAddWithoutValidation("Range", $"bytes=0-{GoogleDrive.ChunkSize - 1}");
            return ack;
        };
        try
        {
            if (scenario == "unchanged") await drive.UploadFileAsync("", "", path);
            else
            {
                var error = await Assert.ThrowsAsync<DriveException>(() => drive.UploadFileAsync("", "", path));
                Assert.Equal("FileBusy", error.Code);
            }
            Assert.Equal(scenario == "unchanged" ? 2 : 1, chunks);
            Assert.Equal(scenario is "replace-before-final" or "live-edit" ? 0 : 2, probes);
            Assert.Equal(original, Assert.Single(recovery.List(kind: CopyKind.Unsent)).Digest);
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        finally { OpenCfDrive.Core.Storage.SqliteMetadataStore.Delete(db); }
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("replace")]
    [InlineData("cancel")]
    public async Task StagingRejectsMixedBytesAndReleasesSourceBetweenBlocks(string operation)
    {
        var path = Path.Combine(temp, "staging.bin");
        var folder = Path.Combine(temp, "recovery");
        var recovery = new RecoveryStore(folder);
        var bytes = new byte[32 * 1024 * 1024];
        new Random(447).NextBytes(bytes);
        await File.WriteAllBytesAsync(path, bytes);
        var time = File.GetLastWriteTimeUtc(path);
        using var ct = new CancellationTokenSource();
        using var source = File.OpenRead(path);
        var version = OpenCfDrive.Core.Models.LocalFileVersion.Of(source.SafeFileHandle)!.Value;
        var stage = recovery.FreezeAsync(source, version, ct.Token);
        try
        {
            Assert.False(source.CanRead);
            // Wait for a real partially written image, not a fixed delay.
            for (int i = 0; i < 1000 && !stage.IsCompleted && !Directory.EnumerateFiles(folder, "*.part")
                .Any(p => new FileInfo(p).Length > 0); i++) await Task.Delay(1);
            Assert.False(stage.IsCompleted);
            if (operation == "cancel")
            {
                ct.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stage);
            }
            else
            {
                bytes[0] ^= 1;
                if (operation == "replace")
                {
                    var tmp = path + ".new";
                    File.WriteAllBytes(tmp, bytes);
                    File.SetLastWriteTimeUtc(tmp, time);
                    File.Move(tmp, path, true);
                }
                else
                {
                    for (int i = 0; ; i++)
                    {
                        try
                        {
                            using var writer = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None);
                            writer.WriteByte(bytes[0]);
                            break;
                        }
                        catch (IOException) when (i < 100 && !stage.IsCompleted) { await Task.Delay(1); }
                    }
                    File.SetLastWriteTimeUtc(path, time);
                }
                var error = await Assert.ThrowsAnyAsync<IOException>(() => stage);
                if (error is DriveException failure) Assert.Equal("FileBusy", failure.Code);
            }
            Assert.Empty(Directory.EnumerateFiles(folder, "*.part"));
            Assert.Empty(recovery.List());
            Assert.True(bytes.AsSpan().SequenceEqual(File.ReadAllBytes(path)));
        }
        finally
        {
            ct.Cancel();
            try { using var abandoned = await stage; }
            catch (Exception e) when (e is IOException or OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task StagedRevisionAndInterruptedUploadShareOneImmutableFile()
    {
        var path = Path.Combine(temp, "revision.bin");
        var folder = Path.Combine(temp, "recovery");
        var recovery = new RecoveryStore(folder);
        var bytes = new byte[GoogleDrive.ChunkSize + 42];
        new Random(42).NextBytes(bytes);
        await File.WriteAllBytesAsync(path, bytes);
        string expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        using (await recovery.PrepareRevisionAsync(path, default))
        {
            Assert.Equal(expected, Assert.Single(recovery.List(kind: CopyKind.Revision)).Digest);
            string blob = Assert.Single(Directory.EnumerateFiles(folder, "*.bin"));
            using var source = File.OpenRead(path);
            var version = OpenCfDrive.Core.Models.LocalFileVersion.Of(source.SafeFileHandle)!.Value;
            using var snapshot = await recovery.FreezeAsync(source, version, default);
            Assert.Equal(blob, Assert.IsType<FileStream>(snapshot.Data).Name);
            Assert.Empty(Directory.EnumerateFiles(folder, "*.part"));
            using (var edit = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None))
                edit.WriteByte((byte)(bytes[0] ^ 1));
            Assert.Equal("FileBusy", Assert.Throws<DriveException>(snapshot.Check).Code);
            await snapshot.PreserveAsync();
            await snapshot.PreserveAsync();
            Assert.Equal(expected, Assert.Single(recovery.List(kind: CopyKind.Unsent)).Digest);
            Assert.Single(Directory.EnumerateFiles(folder, "*.bin"));
            Assert.Equal(expected, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(snapshot.Data)));
        }
        using var newer = File.OpenRead(path);
        using (var next = await recovery.FreezeAsync(newer,
            OpenCfDrive.Core.Models.LocalFileVersion.Of(newer.SafeFileHandle)!.Value, default))
        {
            Assert.NotEqual(expected, next.Digest);
            Assert.Single(Directory.EnumerateFiles(folder, "*.part"));
        }
        Assert.Empty(Directory.EnumerateFiles(folder, "*.part"));
    }

    private sealed class BrokenReceipt(bool reset) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(reset ? new IOException("Connection reset") : new HttpIOException(HttpRequestError.ResponseEnded));
    }

    private sealed class StuckReceipt : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    [Fact]
    public async Task ReceiptDeadlineAndCallerCancellationAreDistinct()
    {
        using var first = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StuckReceipt()) };
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            DriveTransport.ParseAsync(first, default, TimeSpan.FromMilliseconds(40)).WaitAsync(TimeSpan.FromSeconds(5)));
        using var second = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StuckReceipt()) };
        using var cancel = new CancellationTokenSource();
        var reading = DriveTransport.ParseAsync(second, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(false, "short")]
    [InlineData(true, "short")]
    [InlineData(true, "reset")]
    public async Task ResumeAtPartialChunkThenRecoverTruncatedFinalReceiptWithoutReplaying(bool inMemory, string failure)
    {
        const int accepted = 1024 * 1024;
        const string name = "resume.bin";
        using var drive = Drive();
        if (inMemory) drive.Recovery = new RecoveryStore(Path.Combine(temp, "resume-recovery"));
        var bytes = new byte[(inMemory ? 2 * 1024 * 1024 : GoogleDrive.ChunkSize) + 55];
        new Random(39).NextBytes(bytes);
        var file = Path.Combine(temp, name);
        await File.WriteAllBytesAsync(file, bytes);
        int requests = 0;
        handler = async req =>
        {
            if (++requests == 1)
            {
                Assert.Equal(HttpMethod.Post, req.Method);
                return new(HttpStatusCode.OK) { Headers = { Location = new Uri(DriveTransport.Upload + "?upload_id=fixture") } };
            }
            Assert.Equal(HttpMethod.Put, req.Method);
            var range = req.Content!.Headers.ContentRange!;
            var body = await req.Content.ReadAsByteArrayAsync();
            switch (requests)
            {
                case 2:
                    Assert.Equal(0, range.From);
                    throw new HttpRequestException("interrupted body");
                case 3:
                    Assert.Empty(body);
                    Assert.Null(range.From);
                    var partial = new HttpResponseMessage((HttpStatusCode)308);
                    partial.Headers.TryAddWithoutValidation("Range", $"bytes=0-{accepted - 1}");
                    return partial;
                case 4:
                    Assert.Equal(accepted, range.From);
                    Assert.True(bytes.AsSpan(accepted).SequenceEqual(body));
                    return new(HttpStatusCode.OK) { Content = new StreamContent(new BrokenReceipt(failure == "reset")) };
                default:
                    Assert.Equal(5, requests);
                    Assert.Empty(body);
                    Assert.Null(range.From);
                    return Json(FileRow("new", name, bytes.Length, digest:
                        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))));
            }
        };
        await drive.UploadFileAsync("", "", file);
        Assert.Equal(5, requests);
    }

    [Fact]
    public async Task TruncatedSocketReceiptQueriesSameUploadWithoutReplayingFinalPut()
    {
        const string name = "recording.bin";
        var file = Path.Combine(temp, name);
        var bytes = new byte[GoogleDrive.ChunkSize + 1937];
        new Random(145).NextBytes(bytes);
        await File.WriteAllBytesAsync(file, bytes);
        var received = new byte[bytes.Length];
        var session = new Uri(DriveTransport.Upload + "?upload_id=local");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var local = new HttpClient(new ProxySettings(ProxyMode.Direct).CreateHandler());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        int puts = 0;
        handler = async req =>
        {
            if (req.Method == HttpMethod.Post)
            {
                Assert.Equal(1, writes);
                return new(HttpStatusCode.OK) { Headers = { Location = session } };
            }
            Assert.Equal(HttpMethod.Put, req.Method);
            Assert.Equal(session, req.RequestUri);
            Assert.True(++puts <= 4);
            // Send only the production content and its headers to loopback.
            using var put = new HttpRequestMessage(HttpMethod.Put, $"http://{listener.LocalEndpoint}/session")
                { Content = req.Content };
            var response = local.SendAsync(put, HttpCompletionOption.ResponseHeadersRead, ct);
            using var peer = await listener.AcceptTcpClientAsync(ct);
            using var stream = peer.GetStream();
            var header = new byte[4096];
            int used = 0;
            do
            {
                await stream.ReadExactlyAsync(header.AsMemory(used++, 1), ct);
            } while (!header.AsSpan(0, used).EndsWith("\r\n\r\n"u8));
            var text = Encoding.ASCII.GetString(header, 0, used);
            int from = puts == 1 ? 0 : GoogleDrive.ChunkSize;
            int count = puts switch { 1 => GoogleDrive.ChunkSize, 2 => bytes.Length - from, _ => 0 };
            var range = count == 0 ? "*" : $"{from}-{from + count - 1}";
            Assert.Contains($"Content-Range: bytes {range}/{bytes.Length}\r\n", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"Content-Length: {count}\r\n", text, StringComparison.OrdinalIgnoreCase);
            await stream.ReadExactlyAsync(received.AsMemory(from, count), ct);
            string reply;
            if (puts == 1)
                reply = $"308 Resume Incomplete\r\nConnection: close\r\nRange: bytes=0-{count - 1}\r\nContent-Length: 0\r\n\r\n";
            else if (puts is 2 or 3)
            {
                Assert.True(bytes.AsSpan().SequenceEqual(received));
                // The final bytes are durable but closing a lengthless HTTP/1.1
                // response mid-JSON surfaces as a parser error, not HttpIOException.
                reply = "200 OK\r\nConnection: close\r\n\r\n{\"id\":";
            }
            else
            {
                var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(received));
                var json = JsonSerializer.Serialize(FileRow("committed", name, received.Length, digest: digest));
                reply = $"200 OK\r\nConnection: close\r\nContent-Length: {json.Length}\r\n\r\n{json}";
            }
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 " + reply), ct);
            return await response;
        };
        var db = Path.Combine(temp, "socket.db");
        var store = new OpenCfDrive.Core.Storage.SqliteMetadataStore(db);
        store.Initialize();
        try
        {
            using var drive = Drive();
            drive.Bind(store);
            await drive.UploadFileAsync("", "", file, ct);
            Assert.Equal(5, writes); // Final receipt and first empty probe both broke; only the second probe succeeded.
            Assert.Equal("committed", store.ObjectAt(name));
        }
        finally { OpenCfDrive.Core.Storage.SqliteMetadataStore.Delete(db); }
    }

    [Fact]
    public async Task RepeatedlyTruncatedReceiptsStopAfterSevenProbes()
    {
        using var drive = Drive();
        var file = Path.Combine(temp, "bounded.bin");
        await File.WriteAllBytesAsync(file, new byte[GoogleDrive.MultipartLimit + 1]);
        var session = new Uri(DriveTransport.Upload + "?upload_id=bounded");
        int puts = 0;
        handler = req =>
        {
            if (req.Method == HttpMethod.Post)
            {
                Assert.Equal(1, writes);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Headers = { Location = session } });
            }
            Assert.Equal(HttpMethod.Put, req.Method);
            Assert.Equal(session, req.RequestUri);
            Assert.True(++puts <= 8);
            Assert.Equal(puts == 1, req.Content!.Headers.ContentRange!.From.HasValue);
            var truncated = new StringContent("{\"id\":");
            truncated.Headers.ContentLength = null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = truncated });
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await Assert.ThrowsAsync<HttpRequestException>(() => drive.UploadFileAsync("", "", file, deadline.Token));
        Assert.Equal(8, puts);
    }

    [Fact]
    public void ABriefOutageSpansSeveralProbesButBackoffIsBounded()
    {
        var delays = Enumerable.Range(0, 7).Select(GoogleDrive.ProbeDelay).ToArray();
        Assert.InRange(delays.Sum(d => d.TotalSeconds), 20, 25);
        Assert.All(delays, d => Assert.InRange(d.TotalSeconds, 0.5, 5));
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
            return Json(FileRow("new", "sample.bin", bytes.Length, digest: Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))));
        };
        await drive.UploadFileAsync("", "", file);
        Assert.Equal(4, requests);
    }
}
