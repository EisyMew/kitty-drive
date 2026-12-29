<img src="../KittyDrive.WinUI/Assets/Kitty.png" width="74" align="right" alt="">

# Kitty Drive

Sync a Google Drive folder with File Explorer on Windows 11. Open a file to download it, or pin an entire folder before you go offline.

**0.2.55 preview** · Windows 11 x64 · [简体中文](../README.md) · [Quick start](../installer/kitty/START-HERE.txt) · [Report a bug](https://github.com/EisyMew/kitty-drive/issues/new?template=bug_report.yml)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/overview-en-dark.png">
  <img src="images/overview-en-light.png" width="100%" alt="Kitty Drive overview with Google Drive setup, the local playground and the three file states in Explorer">
</picture>

## Build and run

On Windows 11 x64, install Git, the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and [PowerShell 7.2 or later](https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-windows).

```powershell
git clone https://github.com/EisyMew/kitty-drive.git
cd kitty-drive
pwsh -NoProfile -File .\installer\kitty\Publish.ps1
```

Run `KittyDrive.WinUI.exe` from the new `Kitty-Drive` folder under `artifacts`. The script also creates a portable ZIP. Extract the whole archive before running it. Portable and installed builds share the same Windows user profile, so finish transfers and quit the old build from the tray before upgrading.

Choose **Try the playground** to try File Explorer integration without a Google account. Both sides of this connection are folders on your PC.

## Connect a Google Drive folder

Start with a disposable cloud folder and an empty local NTFS folder. This preview supports **one live folder pair**. Back up important data elsewhere. Disconnect any other sync provider managing the same folder, exclude entire encrypted vaults and leave provider staging folders intact.

1. Create your own **Desktop app** client in [Google’s personal mode](https://console.cloud.google.com/auth/overview/personal). Download the JSON and enable the [Google Drive API](https://console.cloud.google.com/apis/library/drive.googleapis.com) in that project.
2. In **Connection**, select **Import client JSON**, then **Sign in for read-only preview**. Sign in through your browser as the project creator. Keep the JSON, tokens and account details private.
3. Enter a specific Drive folder link or ID, select a local folder and choose **Preview changes**. The Drive root is not supported. Check for unexpected uploads, duplicate names, shortcuts or Google-native documents before continuing.
4. Select **Authorize two-way sync**, preview again, then select **Start two-way sync** and confirm both paths. Google's [read-only and read/write scopes](https://developers.google.com/workspace/drive/api/guides/api-specific-auth) cover the account. Kitty Drive limits file operations to the folder you confirm.

## Use File Explorer

- **Always keep on this device** downloads the selected files for offline use. Wait for the download to finish.
- **Free up space** removes the local content but leaves the cloud original available. Keep the app running for sync and on-demand reads.
- **Delete** affects both sides. By default, review the direction and file list in **Sync protection** before allowing each batch. Local recovery cannot restore files that were never downloaded.

The [0.2.55 sync engine](https://github.com/EisyMew/kitty-drive/commit/8f590a5cad25b5ce2a40d2a2275161bf75169a65) passed 15 regression checks using isolated files on Google Drive. See the results for [lost upload responses](https://github.com/EisyMew/kitty-drive/issues/16#issuecomment-8179564032), [reverting an interrupted rename](https://github.com/EisyMew/kitty-drive/issues/17#issuecomment-8179564952) and [renaming the file again](https://github.com/EisyMew/kitty-drive/issues/18#issuecomment-8179566212).

If an earlier build left a file ending in `.opencfdrive-rename`, compare both copies and their revision histories before removing either.

## Development and license

[WinUI 3](../KittyDrive.WinUI) · [Google Drive integration](../KittyDrive.Sync) · [Windows Cloud Files engine](../OpenCfDrive.Core) · [Contributing](../CONTRIBUTING.md)

Kitty Drive is an independent, unofficial client based on [OpenCfDrive](https://github.com/dkgs2000/OpenCfDrive/tree/7bfb12a960725190b4a903ed2abc67ff77218549). It retains the [MIT license](../LICENSE). Include the original copyright and [third-party notices](../installer/kitty/THIRD-PARTY-NOTICES.txt) when redistributing it.
