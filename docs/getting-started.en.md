# Get started with Kitty Drive

[Build and run](#build-and-run) · [Try it locally](#try-it-without-an-account) · [Connect Google Drive](#connect-google-drive) · [File recovery](#deleting-and-recovering-files) · [简体中文](getting-started.md)

[Download the preview](https://github.com/EisyMew/kitty-drive/releases/tag/kitty-v0.2.58), extract the win-x64.zip archive and run KittyDrive.WinUI.exe. Quit any earlier version from the system tray first.

## Build and run

On Windows 11 x64, install Git, the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and [PowerShell 7.2 or later](https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-windows).

```powershell
git clone https://github.com/EisyMew/kitty-drive.git
cd kitty-drive
pwsh -NoProfile -File .\installer\kitty\Publish.ps1
```

Run `KittyDrive.WinUI.exe` from the new `Kitty-Drive` folder under `artifacts`. The script also creates a portable ZIP. Extract the whole archive before running it. Portable and installed builds share the same Windows user profile, so finish transfers and quit the old build from the tray before upgrading.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/overview-en-dark.png">
  <img src="images/overview-en-light.png" width="100%" alt="Kitty Drive overview with Google Drive setup, the local playground and the three file states in Explorer">
</picture>

## Try it without an account

In **Overview**, choose **Try the playground → Open playground**, then **Open folder**. Open **Start here.txt** in [File Explorer](images/explorer.png) and watch the cloud icon change to a green check. You can now open that file offline.

Edit **My notes.txt** and save it. Under **Connection → Simulated cloud**, check the other copy. Both folders are on your PC. Files in **Local only** stay out of the simulated cloud.

## Connect Google Drive

This preview syncs **one Google Drive folder**. Start with a new cloud folder containing a plain text file and an empty local NTFS folder. Back up important files elsewhere. Disconnect any other sync provider managing the same folder. If you see `.tmp.driveupload` or `.tmp.drivedownload`, leave them intact and choose a different folder.

1. Create your own **Desktop app** client in [Google’s personal mode](https://console.cloud.google.com/auth/overview/personal). Download the JSON and enable the [Google Drive API](https://console.cloud.google.com/apis/library/drive.googleapis.com) in that project. Keep the JSON and tokens private and outside any synced folder.
2. In **Connection**, select **Import client JSON**, then **Sign in for read-only preview**. Sign in through your browser as the project creator. Google’s [read-only and read/write permissions](https://developers.google.com/workspace/drive/api/guides/api-specific-auth) cover the account. Kitty Drive limits file operations to the folder you confirm.
3. Enter a specific Drive folder link or ID, not the Drive root. Select your local folder, exclude any encrypted vaults in full and choose **Preview changes**. With an empty local folder, the upload list should be empty. Check for duplicate names, shortcuts and Google-native documents before continuing.
4. Select **Authorize two-way sync**, preview again, then select **Start two-way sync** and confirm both paths.

## Check that changes travel both ways

In **Overview**, select **Open folder** and open the text file. Add a line, save and close the file. Once Kitty Drive shows **Up to date**, check your edit on the Drive website. Rename the file there and check the new name in Explorer.

Right-click the synced file. If Windows groups the commands, open the **Kitty Drive** submenu. **Always keep on this device** downloads files for offline use. Wait until the download finishes. **Free up space** removes the local content and keeps the cloud original. Keep the app running for sync and on-demand reads.

For storage usage, open **Overview**. With a signed MSIX installation you can also click the sync status in the address bar to see the [storage panel](images/explorer-status.png).

## Deleting and recovering files

Deleting a file affects both sides. By default, review the direction and file list under **Sync protection → Pending changes** before allowing each batch. Files deleted from Google Drive go to Trash.

Under **Sync protection → File history**, choose an available version and select **Save a copy**. Save it outside your synced folders. Local recovery cannot restore files that were never downloaded. If an earlier build left a file ending in `.opencfdrive-rename`, compare both copies and their revision histories before removing either.

[Kitty Drive](README.en.md) · [Report a bug](https://github.com/EisyMew/kitty-drive/issues/new?template=bug_report.yml) · [Contributing](../CONTRIBUTING.md)
