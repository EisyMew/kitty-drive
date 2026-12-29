using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;
using OpenCfDrive.Core.CloudFiles;

namespace OpenCfDrive.Tests;

public sealed partial class KittyIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PausedExplorerCanEnumerateRootAndLocalFiles(bool finishFirstSync)
    {
        string? root = null;
        try
        {
            await using var app = new Workspace(Path.Combine(home, "Paused"));
            await app.StartLabAsync(true, default);
            root = app.Profile!.Root;
            if (finishFirstSync) await app.Session!.CheckNowAsync(default);
            await app.PauseAsync();

            // Never open the root before pausing. That would let Explorer's
            // first enumeration populate it and mask a dependency on the provider.
            var files = new CloudPlaceholderService();
            Assert.False(files.QueryState(root).Partial);
            if (finishFirstSync)
            {
                Assert.True(files.QueryState(Path.Combine(root, "离线资料")).Partial);
                Assert.True(files.QueryState(Path.Combine(root, "空间测试.bin")).Partial);
            }
            await InExplorerAsync(root, """
                $root = $pwd.Path
                $folder = Join-Path $root '仅本机'
                if ([IO.Directory]::GetDirectories($root) -notcontains $folder) { throw 'Missing local folder' }
                $file = Join-Path $folder '不会上传.txt'
                if ([IO.Directory]::GetFiles($folder) -notcontains $file) { throw 'Missing local file' }
                if (![IO.File]::ReadAllText($file)) { throw 'Local file unavailable' }
                if (![IO.File]::ReadAllText((Join-Path $root '本地笔记.txt'))) { throw 'Local note unavailable' }
                """);
        }
        finally
        {
            if (root != null) DrivePolicy.Unregister(root);
        }
    }
}
