using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;
using OpenCfDrive.Core.CloudFiles;
using Windows.Storage.Provider;

namespace KittyDrive.Sync.Safety;

internal static class ShellRoots
{
    private static readonly string Sid = CurrentSid();
    private static string CurrentSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User!.Value;
    }
    private static readonly string Gate = @"Global\KittyDrive.ShellRoots." + Sid;

    // WinRT can race even for unrelated paths. Keep file adoption and transfers
    // outside the mutex. A mutex is thread-affine, so never await inside it.
    internal static void Serialize(Action change)
    {
        using var mutex = new Mutex(false, Gate);
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(15))) throw new IOException("Explorer registration is busy");
        }
        catch (AbandonedMutexException) { /* Owner died. Re-read the actual state below. */ }
        try { change(); }
        finally { mutex.ReleaseMutex(); }
    }

    // Enumeration can fail while another process is updating a different root.
    // Keep iteration inside the gate too. A failed read never means an empty list.
    internal static void Inspect(Action read) => Serialize(() =>
    {
        for (int attempt = 0; ; attempt++)
        {
            try { read(); return; }
            catch (COMException) when (attempt < 3) { Thread.Sleep(50 << attempt); }
        }
    });

    // GetCurrentSyncRoots can omit valid registrations under LocalAppData.
    // Read just this user's path values, never enumerate the actual directories.
    internal static IEnumerable<(string Id, string Path)> UserMappings()
    {
        using var manager = Registry.LocalMachine.OpenSubKey(SyncRootRegistrar.ShellRegistryKey);
        if (manager == null) yield break;
        foreach (var id in manager.GetSubKeyNames())
        {
            using var users = manager.OpenSubKey($@"{id}\UserSyncRoots");
            if (users?.GetValue(Sid) is string path && Path.IsPathFullyQualified(path))
                yield return (id, path);
        }
    }

    internal static bool Registered(string path)
    {
        using var users = Registry.LocalMachine.OpenSubKey(
            $@"{SyncRootRegistrar.ShellRegistryKey}\{DrivePolicy.ShellId(path)}\UserSyncRoots");
        if (users?.GetValue(Sid) is not string actual) return false;
        if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)),
            Path.TrimEndingDirectorySeparator(actual), StringComparison.OrdinalIgnoreCase))
            throw new DriveException("ForeignRoot");
        return true;
    }

    internal static void Unregister(string path) => Serialize(() =>
    {
        var id = DrivePolicy.ShellId(path);
        if (!SyncRootRegistrar.IsShellRegistered(id)) return;
        RetryRemoval(() =>
        {
            if (!SyncRootRegistrar.IsShellRegistered(id)) return; // let the CF registration settle
            if (!Registered(path) && !IsStub(id)) throw new DriveException("ForeignRoot");
            StorageProviderSyncRootManager.Unregister(id);
        }, () => !SyncRootRegistrar.IsShellRegistered(id) && !SyncRootRegistrar.IsSyncRoot(path),
        () => RemoveStub(path, id));
    });

    internal static void RetryRemoval(Action remove, Func<bool> gone, Func<bool> clearStub)
    {
        Exception? failure = null;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (attempt != 0) Thread.Sleep(50 << (attempt - 1));
            if (gone()) return;
            try { remove(); }
            catch (Exception ex) when (ex is not DriveException &&
                (ex is COMException or IOException || ex.HResult == unchecked((int)0x80070490)))
            {
                failure = ex;
                if (gone()) return;
                if (ex.HResult == unchecked((int)0x80070490) && clearStub() && gone()) return;
                continue;
            }
            if (gone()) return;
        }
        throw new IOException("Explorer still owns the drive", failure);
    }

    internal static bool StubShape(int children, int values, object? clsid) =>
        children == 0 && (values == 0 || (values == 1 && clsid is string value && Guid.TryParse(value, out _)));

    private static bool IsStub(string id)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"{SyncRootRegistrar.ShellRegistryKey}\{id}");
        return key != null && StubShape(key.SubKeyCount, key.ValueCount, key.GetValue("NamespaceCLSID"));
    }

    // Only a leaf for this exact path and SID, after WinRT says element not found.
    // Never sweep the registry or remove a key with user mappings.
    private static bool RemoveStub(string path, string id)
    {
        if (!IsStub(id) || !Directory.Exists(path) || SyncRootRegistrar.IsSyncRoot(path) ||
            StorageProviderSyncRootManager.GetCurrentSyncRoots().Any(r => r.Id == id)) return false;
        using var parent = Registry.LocalMachine.OpenSubKey(SyncRootRegistrar.ShellRegistryKey, writable: true);
        if (parent == null || !IsStub(id)) return false;
        parent.DeleteSubKey(id, throwOnMissingSubKey: false);
        return true;
    }
}
