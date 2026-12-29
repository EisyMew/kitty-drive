using KittyDrive.Sync.Google;
using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;

namespace OpenCfDrive.Tests;

// One dedicated OAuth grant and the Windows shell are shared by these tests.
[CollectionDefinition("Google Drive live", DisableParallelization = true)]
public sealed class GoogleLiveCollection { }

internal sealed record GoogleLiveFolder(GoogleLogin Login, string Folder, string Home, SessionOptions Options)
{
    // Fault probes can interrupt a single request without changing the system network.
    internal static HttpMessageHandler Transport() => new ProxySettings().CreateHandler();

    // Validate the opt-in parent before creating a separate private folder for each run.
    internal static async Task<GoogleLiveFolder> CreateAsync(string scenario, CancellationToken ct, HttpClient? http = null)
    {
        var input = Environment.GetEnvironmentVariable("KITTY_LIVE_RENAME_FOLDER");
        Skip.If(string.IsNullOrWhiteSpace(input), "Requires a private Google Drive test folder.");
        var parent = GoogleDrive.ParseId(input!);
        Assert.NotEqual("root", parent);
        var login = new GoogleLogin(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KittyDrive", "LiveTest", "Google"), http ?? DriveTransport.Client);
        Assert.True(login.Account is { Writable: true });
        await login.ReadCapacityAsync(ct);
        var api = login.Transport();
        const string folderType = "application/vnd.google-apps.folder";
        const string fields = "id,name,mimeType,parents,ownedByMe,shared,trashed";
        var box = await api.GetAsync($"files/{parent}?fields={fields}", ct);
        Assert.True(box.Required("id") == parent && box.Required("name") == "Kitty Drive - Rename QA" &&
            box.Required("mimeType") == folderType &&
            box.Flag("ownedByMe") && !box.Flag("shared") && !box.Flag("trashed"));
        var name = scenario + "-" + Guid.NewGuid().ToString("N");
        var child = await api.WriteAsync(HttpMethod.Post, "files?fields=" + fields,
            new { name, mimeType = folderType, parents = new[] { parent } }, ct);
        var folder = GoogleDrive.ParseId(child.Required("id"));
        Assert.True(folder != "root" && folder != parent && child.Required("name") == name &&
            child.Required("mimeType") == folderType && child.GetProperty("parents")[0].GetString() == parent &&
            child.Flag("ownedByMe") && !child.Flag("shared") && !child.Flag("trashed"));
        var query = Uri.EscapeDataString($"'{folder}' in parents and trashed=false");
        var first = await api.GetAsync($"files?q={query}&fields=files(id),nextPageToken,incompleteSearch", ct);
        Assert.True(!first.Flag("incompleteSearch") && first.Optional("nextPageToken") == null &&
            first.GetProperty("files").GetArrayLength() == 0);

        var home = Path.Combine(Environment.GetEnvironmentVariable("KITTY_TEST_HOME") ?? Path.GetTempPath(),
            "Google" + scenario, name);
        Assert.False(Directory.Exists(home));
        var root = Directory.CreateDirectory(Path.Combine(home, "Mount")).FullName;
        Assert.False(DrivePolicy.Registered(root));
        var options = new SessionOptions(root, $"Kitty Drive - {scenario} QA", Path.Combine(home, "Data"), []);
        return new(login, folder, home, options);
    }
}
