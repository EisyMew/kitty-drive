using System.Diagnostics;
using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.CloudFiles;

namespace OpenCfDrive.Tests;

public sealed class KittyRootConcurrencyTests
{
    private const string Worker = "KITTY_ROOT_WORKER";

    [Fact]
    public void EnumerationRetriesAndFailsClosed()
    {
        int reads = 0;
        ShellRoots.Inspect(() =>
        {
            if (++reads == 1) throw new System.Runtime.InteropServices.COMException();
        });
        Assert.Equal(2, reads);
        Assert.Throws<System.Runtime.InteropServices.COMException>(() =>
            ShellRoots.Inspect(() => throw new System.Runtime.InteropServices.COMException()));
        Assert.Throws<KittyDrive.Sync.DriveException>(() =>
            ShellRoots.Inspect(() => throw new KittyDrive.Sync.DriveException("ForeignRoot")));
    }

    [Fact]
    public void DelayedRemovalAndErrorsAreVerified()
    {
        int attempts = 0;
        ShellRoots.RetryRemoval(() =>
        {
            if (++attempts == 1) throw new System.Runtime.InteropServices.COMException();
        }, () => attempts >= 3, () => throw new InvalidOperationException());
        Assert.Equal(3, attempts);
        bool removed = false;
        ShellRoots.RetryRemoval(() =>
        {
            removed = true;
            throw new System.Runtime.InteropServices.COMException();
        }, () => removed, () => throw new InvalidOperationException());
        Assert.True(removed);
    }

    [Fact]
    public void PersistentComFailureIsNotSuccess()
    {
        var failure = new System.Runtime.InteropServices.COMException();
        int attempts = 0;
        var error = Assert.Throws<IOException>(() => ShellRoots.RetryRemoval(
            () => { attempts++; throw failure; }, () => false, () => true));
        Assert.Equal(4, attempts);
        Assert.Same(failure, error.InnerException);
        Assert.Throws<KittyDrive.Sync.DriveException>(() => ShellRoots.RetryRemoval(
            () => throw new KittyDrive.Sync.DriveException("ForeignRoot"), () => false, () => true));
        Assert.Throws<UnauthorizedAccessException>(() => ShellRoots.RetryRemoval(
            () => throw new UnauthorizedAccessException(), () => false, () => true));
    }

    [Fact]
    public void OnlyConfirmedEmptyLeavesAreEligibleForCleanup()
    {
        string clsid = Guid.NewGuid().ToString("B");
        Assert.True(ShellRoots.StubShape(0, 0, null));
        Assert.True(ShellRoots.StubShape(0, 1, clsid));
        Assert.False(ShellRoots.StubShape(1, 1, clsid));
        Assert.False(ShellRoots.StubShape(0, 2, clsid));
        Assert.False(ShellRoots.StubShape(0, 1, "unknown"));
        Assert.False(ShellRoots.StubShape(0, 1, null));
        bool cleared = false;
        ShellRoots.RetryRemoval(() => throw new System.Runtime.InteropServices.COMException(
            "Missing", unchecked((int)0x80070490)), () => cleared, () => cleared = true);
        Assert.True(cleared);
    }

    [Fact]
    public async Task ConcurrentShellCycles()
    {
        if (Environment.GetEnvironmentVariable(Worker) is { } gate)
        {
            var root = Directory.CreateTempSubdirectory("KittyRoot-").FullName;
            var id = DrivePolicy.ShellId(root);
            try
            {
                File.WriteAllText(Path.Combine(gate, Environment.ProcessId + ".ready"), "");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                while (!File.Exists(Path.Combine(gate, "start"))) await Task.Delay(50, timeout.Token);
                var policy = new DrivePolicy { ExpectedRegistration = false };
                try
                {
                    policy.Register(Path.Combine(gate, "shared"), Guid.NewGuid(), Guid.NewGuid(), "Kitty contested");
                    File.WriteAllText(Path.Combine(gate, Environment.ProcessId + ".owner"), "");
                }
                catch (KittyDrive.Sync.DriveException e) when (e.Code == "ReviewAgain") { }

                for (int i = 0; i < 5; i++)
                {
                    policy.Register(root, Guid.NewGuid(), Guid.NewGuid(), "Kitty isolated worker");
                    Assert.True(DrivePolicy.Registered(root));
                    OtherProviders.Check(root, true);
                    var conflict = Assert.Throws<KittyDrive.Sync.DriveException>(() =>
                        OtherProviders.Check(Path.Combine(gate, "shared"), false));
                    Assert.Equal("ForeignRoot", conflict.Code);
                    Assert.Equal("ForeignRoot", Assert.Throws<KittyDrive.Sync.DriveException>(() =>
                        OtherProviders.Check(gate, false)).Code);
                    DrivePolicy.Unregister(root);
                    DrivePolicy.Unregister(root);
                    Assert.False(SyncRootRegistrar.IsShellRegistered(id));
                    Assert.False(SyncRootRegistrar.IsSyncRoot(root));
                }
            }
            catch (Exception ex)
            {
                throw new IOException($"Worker {root}, HRESULT {ex.HResult:X8}", ex);
            }
            finally
            {
                DrivePolicy.Unregister(root);
                if (!SyncRootRegistrar.IsShellRegistered(id) && !SyncRootRegistrar.IsSyncRoot(root))
                    Directory.Delete(root);
            }
            return;
        }

        var barrier = Directory.CreateTempSubdirectory("KittyBarrier-");
        var shared = Directory.CreateDirectory(Path.Combine(barrier.FullName, "shared")).FullName;
        var workers = new List<(Process Process, Task<string> Output, Task<string> Error)>();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        try
        {
            for (int i = 0; i < 3; i++)
            {
                var start = new ProcessStartInfo("dotnet")
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    ArgumentList = { "vstest", typeof(KittyRootConcurrencyTests).Assembly.Location,
                        "--TestCaseFilter:FullyQualifiedName=" + typeof(KittyRootConcurrencyTests).FullName + "." + nameof(ConcurrentShellCycles) }
                };
                start.Environment[Worker] = barrier.FullName;
                var child = Process.Start(start)!;
                workers.Add((child, child.StandardOutput.ReadToEndAsync(), child.StandardError.ReadToEndAsync()));
            }
            while (barrier.GetFiles("*.ready").Length < workers.Count && workers.All(w => !w.Process.HasExited))
                await Task.Delay(50, limit.Token);
            File.WriteAllText(Path.Combine(barrier.FullName, "start"), "");
            await Task.WhenAll(workers.Select(w => w.Process.WaitForExitAsync(limit.Token)));
            foreach (var child in workers)
                Assert.True(child.Process.ExitCode == 0, await child.Output + await child.Error);
            Assert.Equal(workers.Count, barrier.GetFiles("*.ready").Length);
            Assert.Single(barrier.GetFiles("*.owner"));
            Assert.True(DrivePolicy.Registered(shared));
        }
        finally
        {
            foreach (var child in workers) child.Process.Dispose();
            DrivePolicy.Unregister(shared);
            Assert.False(SyncRootRegistrar.IsShellRegistered(DrivePolicy.ShellId(shared)));
            Directory.Delete(shared);
            foreach (var file in barrier.GetFiles("*.ready").Concat(barrier.GetFiles("*.owner"))) file.Delete();
            File.Delete(Path.Combine(barrier.FullName, "start"));
            barrier.Delete();
        }
    }
}
