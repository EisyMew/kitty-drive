using System.Text.Json;
using KittyDrive.Sync.Google;
using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.CloudFiles;

namespace KittyDrive.Sync.Host;

public sealed record DriveProfile(string Key, string Root, string Label, string[] Exclusions, string FolderId,
    string AccountId, bool Demo, bool Paused = false, int DeleteThreshold = 1, bool PreviewQuota = false, bool CleanPause = false);
public sealed record Preferences(string Language = "system", string Theme = "system", bool Motion = true,
    bool ToTray = true, DriveProfile? Drive = null, string Backdrop = "mica-alt", int NoticeVersion = 0, ProxySettings? Proxy = null)
{
    public long RecoveryReminderBytes { get; init; }
}
public sealed record Review(DriveProfile Profile, IntakePlan Plan, CloudCapacity? Capacity);

/// <summary>The UI and tray share one owner. Closing the window never starts another provider or another watcher.</summary>
public sealed partial class Workspace : IAsyncDisposable
{
    private readonly SemaphoreSlim changes = new(1);
    public string Home { get; }
    public Func<string, string>? Translate { get; set; }
    private string SettingsPath => Path.Combine(Home, "settings.json");
    public Preferences Settings { get; private set; }
    public DriveProfile? Profile => Settings.Drive;
    public DriveSession? Session { get; private set; }
    public GoogleLogin Google { get; }
    public bool UsePreviewQuota => Profile is { Demo: true, PreviewQuota: true } && Google.Account != null;

    public async Task SignOutAsync()
    {
        await changes.WaitAsync().ConfigureAwait(false);
        try
        {
            using var transition = BeginConnectionChange();
            Exception? copyError = null;
            // Keep registrations and the account binding for a safe resume.
            if (Profile is { Demo: false } profile)
            {
                if (Session is { } live)
                {
                    try { await Task.Run(() => ProtectQueue(live, default)).ConfigureAwait(false); }
                    catch (Exception ex) { copyError = ex; }
                }
                SetProfile(profile with { Paused = true, CleanPause = false });
                await StopAsync().ConfigureAwait(false);
            }
            await Google.SignOutAsync().ConfigureAwait(false);
            if (copyError != null) throw new DriveException("LogoutRecoveryError", copyError);
        }
        finally { changes.Release(); }
    }
    private readonly ProxyRoute route;
    private readonly HttpClient client;

    public void SetProxy(ProxySettings proxy)
    {
        var validated = proxy.Validate();
        lock (settingsLock)
        {
            Update(p => p with { Proxy = validated });
            route.Replace(validated);
        }
    }
    public string? LabCloud => Profile is { Demo: true } p ? Path.Combine(Playground(p.Key), "Simulator", "Cloud") : null;
    public string? LabTrash => Profile is { Demo: true } p ? Path.Combine(Playground(p.Key), "Simulator", "Trash") : null;
    private string Playground(string key) => Path.Combine(Home, "Playground", key);
    // On Windows 11 a root under LocalAppData can register yet be absent from
    // GetCurrentSyncRoots. Keep only the demo files visible, never its backing store.
    private static string PreviewRoot(string key)
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!Path.IsPathFullyQualified(documents)) throw new DriveException("BadRoot");
        return Path.Combine(documents, "Kitty Drive Playground", key, "Files");
    }

    private string State(string key) => Path.Combine(Home, "Profiles", key);

    public Workspace(string home)
    {
        Home = Path.GetFullPath(home);
        Settings = ReadSettings();
        string language = Path.Combine(Home, "language.txt");
        if (!File.Exists(SettingsPath) && File.Exists(language) && File.ReadAllText(language).Trim() is "zh-Hans" or "en")
            Settings = Settings with { Language = File.ReadAllText(language).Trim() };
        if (Profile is { } profile) Validate(profile);
        Companions = ReadCompanions();
        route = new((Settings.Proxy ?? new ProxySettings()).Validate());
        client = new HttpClient(route) { Timeout = TimeSpan.FromMinutes(3) };
        Google = new(Path.Combine(Home, "Google"), client);
    }

    private void Validate(DriveProfile profile)
    {
        if (!Guid.TryParseExact(profile.Key, "N", out _) || !Path.IsPathFullyQualified(profile.Root) ||
            (profile.Demo
                ? profile.Root != Path.Combine(Playground(profile.Key), "Files")
                  && (!profile.PreviewQuota || profile.Root != PreviewRoot(profile.Key))
                : Intake.Under(Home, profile.Root) || Intake.Under(profile.Root, Home)))
            throw new DriveException("BadRoot");
    }

    private Preferences ReadSettings() => File.Exists(SettingsPath)
        ? JsonSerializer.Deserialize<Preferences>(File.ReadAllText(SettingsPath)) ?? throw new DriveException("OldState")
        : new();

    private FileStream AcquireLease()
    {
        Directory.CreateDirectory(Home);
        try { return new FileStream(Path.Combine(Home, "connections.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { throw new DriveException("WorkspaceBusy", ex); }
    }

    // Hold across awaits, including the gap between closing the session and
    // unregistering the root. The per-session database lock ends before that gap.
    private FileStream BeginConnectionChange()
    {
        var lease = AcquireLease();
        try
        {
            var disk = ReadSettings().Drive;
            if (disk is { } stored && Profile is { } local
                ? stored with { Exclusions = local.Exclusions } != local || !stored.Exclusions.SequenceEqual(local.Exclusions)
                : disk != Profile)
                throw new DriveException("WorkspaceBusy");
            var known = Companions.Select(f => (f.Home, f.Root)).ToHashSet();
            if (!known.SetEquals(ReadCompanions().Select(f => (f.Home, f.Root))))
                throw new DriveException("WorkspaceBusy");
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private readonly object settingsLock = new();
    private void Update(Func<Preferences, Preferences> apply, bool connection = false)
    {
        lock (settingsLock)
        {
            using var lease = connection ? null : AcquireLease();
            // UI-only updates must never restore an obsolete paused profile.
            var next = apply(File.Exists(SettingsPath) ? ReadSettings() : Settings);
            var tmp = SettingsPath + ".new";
            File.WriteAllText(tmp, JsonSerializer.Serialize(next, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, SettingsPath, true);
            Settings = connection ? next : next with { Drive = Profile };
        }
    }

    public void SetPreferences(string language, string theme, bool motion, bool tray, string? backdrop = null) =>
        Update(p => p with { Language = language, Theme = theme, Motion = motion, ToTray = tray, Backdrop = backdrop ?? p.Backdrop });

    public void SetRecoveryReminder(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        Update(p => p with { RecoveryReminderBytes = bytes });
    }

    private const int CurrentNotice = 1;
    public bool NoticeAccepted => Settings.NoticeVersion >= CurrentNotice;
    public void AcceptNotice() => Update(p => p with { NoticeVersion = CurrentNotice });

    private void SetProfile(DriveProfile? profile) => Update(p => p with { Drive = profile }, connection: true);

    public static string[] Exclusions(string? value)
    {
        var rows = (value ?? "").Split(['\n','\r'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (rows.Any(r => Path.IsPathRooted(r) || r.Split('\\', '/').Any(s => s is "." or ".."))) throw new DriveException("BadExclusion");
        var paths = rows.Select(DrivePolicy.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        try { _ = new DrivePolicy(paths); }
        catch (ArgumentException) { throw new DriveException("BadExclusion"); }
        return paths;
    }

    public async Task<Review> PreviewAsync(string localFolder, string folderId, string? exclude,
        bool write, int deleteThreshold, IProgress<int>? progress, CancellationToken ct)
    {
        if (Profile != null) throw new DriveException("DisconnectFirst");
        var root = Intake.RootPath(localFolder);
        if (Intake.Under(Home, root) || Intake.Under(root, Home)) throw new DriveException("BadRoot");
        var rules = Exclusions(exclude);
        var policy = new DrivePolicy(rules);
        using var backend = new GoogleDrive(Google, folderId, policy, write);
        var description = await backend.DescribeAsync(ct).ConfigureAwait(false);
        if (description.IsDriveRoot) throw new DriveException("ChooseFolder");
        var capacity = await backend.CapacityAsync(ct).ConfigureAwait(false);
        var plan = await Intake.InspectAsync(root, backend, policy, progress, ct).ConfigureAwait(false);
        var profile = new DriveProfile(Guid.NewGuid().ToString("N"), root, description.Name, rules, GoogleDrive.ParseId(folderId),
            Google.Account!.Id, false, DeleteThreshold: deleteThreshold);
        return new(profile, plan, capacity);
    }

    public async Task StartLabAsync(bool chinese, CancellationToken ct, bool previewQuota = false)
    {
        if (Profile != null) throw new DriveException("DisconnectFirst");
        if (previewQuota && Google.Account == null) throw new DriveException("SignIn");
        var id = Guid.NewGuid().ToString("N");
        var lab = Playground(id);
        var files = previewQuota ? Intake.RootPath(PreviewRoot(id)) : Path.Combine(lab, "Files");
        if (Directory.Exists(files)) throw new DriveException("BadRoot");
        var profile = new DriveProfile(id, files, chinese ? "本机体验盘" : "Playground",
            [chinese ? "仅本机" : "Local only"], "", previewQuota ? Google.Account!.Id : "", true, PreviewQuota: previewQuota);
        Directory.CreateDirectory(profile.Root);
        string localOnly = Directory.CreateDirectory(Path.Combine(profile.Root, profile.Exclusions[0])).FullName;
        await File.WriteAllTextAsync(Path.Combine(localOnly, chinese ? "不会上传.txt" : "Not uploaded.txt"),
            chinese ? "这是排除目录。这里的改动只保留在本机，不会上传到模拟云端。"
                    : "This folder is excluded. Edits here stay on this PC and do not upload to the simulated cloud.", ct);
        var cloud = Directory.CreateDirectory(Path.Combine(lab, "Simulator", "Cloud")).FullName;
        string folder = Directory.CreateDirectory(Path.Combine(cloud, chinese ? "离线资料" : "Keep offline")).FullName;
        await File.WriteAllTextAsync(Path.Combine(cloud, chinese ? "从这里开始.txt" : "Start here.txt"),
            chinese ? "这是一个隔离体验盘。打开文件可以下载，右键选择“释放空间”可以移除本地内容。云端由本机另一个目录模拟。"
                    : "Open a file to download it. Use Free up space in Explorer to return it to online-only. This drive uses a local simulator.", ct);
        await File.WriteAllTextAsync(Path.Combine(folder, chinese ? "请尝试右键.txt" : "Try the context menu.txt"),
            chinese ? "选择“始终保留在此设备上”，再查看资源管理器中的状态。" : "Try Always keep on this device, then check Status in Explorer.", ct);
        byte[] sample = new byte[4 * 1024 * 1024];
        new Random(42).NextBytes(sample);
        await File.WriteAllBytesAsync(Path.Combine(cloud, chinese ? "空间测试.bin" : "Free space test.bin"), sample, ct);
        await File.WriteAllTextAsync(Path.Combine(profile.Root, chinese ? "本地笔记.txt" : "My notes.txt"),
            chinese ? "修改这份笔记，然后查看模拟云端中的副本。" : "Edit this note and check the other copy on the simulated server.", ct);
        using var preview = new LabBackend(Path.Combine(lab, "Simulator"), new(profile.Exclusions));
        var plan = await Intake.InspectAsync(profile.Root, preview, new(profile.Exclusions), ct: ct).ConfigureAwait(false);
        await AttachAsync(new(profile, plan, null), ct).ConfigureAwait(false);
    }

    private IKittyBackend Backend(DriveProfile profile)
    {
        Validate(profile);
        var policy = new DrivePolicy(profile.Exclusions, profile.DeleteThreshold);
        if (profile.Demo)
        {
            var lab = Path.Combine(Playground(profile.Key), "Simulator");
            if (!Directory.Exists(Path.Combine(lab, "Cloud"))) throw new DriveException("RemoteMissing");
            return new LabBackend(lab, policy);
        }
        if (Google.Account == null) throw new DriveException("SignIn");
        if (Google.Account.Id != profile.AccountId) throw new DriveException("WrongAccount");
        return new GoogleDrive(Google, profile.FolderId, policy, true);
    }

    public async Task AttachAsync(Review review, CancellationToken ct)
    {
        await changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transition = BeginConnectionChange();
            if (Session != null || Profile != null) throw new DriveException("DisconnectFirst");
            if (!review.Plan.CanAttach || review.Capacity?.Remaining < review.Plan.UploadBytes)
                throw new DriveException("ReviewAgain");
            var profile = review.Profile;
            Validate(profile);
            if (DrivePolicy.Registered(profile.Root)) throw new DriveException("ForeignRoot");
            SetProfile(profile with { Paused = true, CleanPause = false });
            try { await StartAsync(profile, review.Plan, ct).ConfigureAwait(false); }
            catch
            {
                if (!DrivePolicy.Registered(profile.Root)) SetProfile(null);
                throw;
            }
        }
        finally { changes.Release(); }
    }

    private async Task StartAsync(DriveProfile profile, IntakePlan? plan, CancellationToken ct)
    {
        var backend = Backend(profile);
        try
        {
            // A previous clean pause no longer certifies this drive once a new
            // session can write, even if startup fails before SetProfile below.
            if (profile.CleanPause) SetProfile(profile with { CleanPause = false });
            Session = await OpenSessionAsync(new(profile.Root, "Kitty Drive · " + profile.Label,
                State(profile.Key), profile.Exclusions, profile.DeleteThreshold) { Translate = Translate, RecoveryHome = Path.Combine(Home, "Recovery") }, backend, plan, ct).ConfigureAwait(false);
            SetProfile(profile with { Paused = false, CleanPause = false });
        }
        catch
        {
            if (Session != null) await StopAsync().ConfigureAwait(false);
            else backend.Dispose();
            throw;
        }
    }

    public Task ResumeAsync(CancellationToken ct) => ResumeStoppedAsync(ct);
    public Task ResumeOnLaunchAsync(CancellationToken ct) => ResumeStoppedAsync(ct, automatic: true);
    public Task ResumeCompanionAsync(PlaygroundFolder folder, CancellationToken ct) => ResumeStoppedAsync(ct, only: folder);

    private async Task ResumeStoppedAsync(CancellationToken ct, bool automatic = false, PlaygroundFolder? only = null)
    {
        await changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var transition = BeginConnectionChange();
            if (automatic && Profile is not { Paused: false }) return;
            if (only != null && (Session == null || !Companions.Contains(only))) throw new DriveException("ResumeFolders");
            if (Profile is { } profile && Session == null)
                await StartAsync(profile, null, ct).ConfigureAwait(false);
            Exception? failure = null;
            foreach (var folder in Companions.Where(f => f.Session == null))
            {
                if (only != null && folder != only) continue;
                try
                {
                    if (automatic)
                    {
                        // File.Exists also reports false on access errors. Only
                        // absence permits the foreground or tray to auto-start.
                        try { File.GetAttributes(folder.RepairPause); continue; }
                        catch (FileNotFoundException) { }
                    }
                    else File.Delete(folder.RepairPause);
                    await StartCompanionAsync(folder, null, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { failure ??= ex; }
            }
            if (failure != null) throw failure;
        }
        finally { changes.Release(); }
    }

    private async Task StopAsync()
    {
        var running = Companions.Select(f => f.Session).Append(Session).OfType<DriveSession>().ToArray();
        foreach (var folder in Companions) folder.Session = null;
        Session = null;
        await Task.WhenAll(running.Select(live => live.DisposeAsync().AsTask())).ConfigureAwait(false);
    }

    public async Task PauseAsync()
    {
        await changes.WaitAsync().ConfigureAwait(false);
        try
        {
            using var transition = BeginConnectionChange();
            if (Profile is not { } p || (p.Paused && Session == null)) return;
            if (Session == null) throw new DriveException("WorkspaceBusy");
            var primary = Session.CanDetach ? Session : null;
            SetProfile(p with { Paused = true, CleanPause = false });
            // Pending reviews are in memory. Only a known clean session can authorize
            // offline detach, even if the app is restarted while paused.
            var clean = Companions.Where(f => f.Session?.CanDetach == true)
                .Select(f => (Folder: f, Live: f.Session!)).ToArray();
            await StopAsync().ConfigureAwait(false);
            if (primary?.CanDetach == true) SetProfile(p with { Paused = true, CleanPause = true });
            foreach (var (folder, stopped) in clean)
            {
                if (!stopped.CanDetach) continue;
                try { File.WriteAllText(folder.CleanPause, folder.Root); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { /* Remain paused. Resume to verify the folder before detaching. */ }
            }
        }
        finally { changes.Release(); }
    }

    public async Task DetachAsync()
    {
        await changes.WaitAsync().ConfigureAwait(false);
        try
        {
            using var transition = BeginConnectionChange();
            if (Profile is not { } p) return;
            if (Companions.Count != 0) throw new DriveException("DetachCompanionFirst");
            if (Session is { } live ? !live.CanDetach : !p.Paused || !p.CleanPause)
                throw new DriveException("Pending");
            SetProfile(p with { Paused = true, CleanPause = false });
            await StopAsync().ConfigureAwait(false);
            await Task.Run(() => DrivePolicy.Unregister(p.Root)).ConfigureAwait(false);
            SetProfile(null);
        }
        finally { changes.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await changes.WaitAsync().ConfigureAwait(false);
        try { await StopAsync().ConfigureAwait(false); }
        finally { client.Dispose(); changes.Release(); }
    }
}
