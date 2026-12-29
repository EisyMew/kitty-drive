<img src="../KittyDrive.WinUI/Assets/Kitty.png" width="64" align="right" alt="">

# Kitty Drive

Connect Google Drive and press <kbd>Win</kbd> + <kbd>E</kbd>. The cat in the File Explorer sidebar opens the folder you picked.

Windows 11 x64 · [Download 0.2.58 preview](https://github.com/EisyMew/kitty-drive/releases/tag/kitty-v0.2.58) · **[Get started](getting-started.en.md)** · [Report a bug](https://github.com/EisyMew/kitty-drive/issues/new?template=bug_report.yml) · [简体中文](../README.md)

![Kitty Drive’s local playground in Windows 11 File Explorer, with the cat in the sidebar, sync status in the address bar and availability icons next to files](images/explorer.png)

Hit <kbd>Ctrl</kbd> + <kbd>S</kbd> as usual to save your changes. Kitty Drive syncs them back to Google Drive. Rename the file on the web and the new name shows up on your PC.

<img src="images/explorer-menu.png" width="28%" align="right" alt="Kitty Drive context menu on a Chinese Windows desktop: Always keep on this device and Free up space">

The green check next to the selected file means you can edit it offline. The folder above it says “Offline materials” in Chinese, but that little cloud means the files download when you open them.

Catching a train? Right-click the folder, choose **Always keep on this device** and let it finish downloading before you leave.

Back home, choose **Free up space** to remove the local copies. <kbd>Delete</kbd> affects both sides, so by default Kitty Drive [asks you to review the list](getting-started.en.md#deleting-and-recovering-files) first.

<details>
<summary>More screenshots: storage in the address bar, Overview and Sync protection</summary>

With a signed MSIX installation, click the cat in the address bar to check your Google storage. In the portable build, open **Overview** instead.

<img src="images/explorer-status.png" width="344" alt="Sync status, Google storage with personal figures obscured, and a shortcut to Kitty Drive">

Need an earlier draft? Look under **Sync protection → File history**. You can save a copy of an available version without replacing your current file.

<p>
  <img src="images/overview-en-dark.png" width="52%" alt="Kitty Drive Overview and file status icons">
  <img src="images/protection.png" width="45%" alt="Sync protection in Chinese, with file history, pending changes and exclusions">
</p>

</details>

[Try the local playground](getting-started.en.md#try-it-without-an-account) without signing in. To connect Google Drive, you’ll need [your own OAuth client](getting-started.en.md#connect-google-drive).

[MIT](../LICENSE) · Unofficial client based on [OpenCfDrive](https://github.com/dkgs2000/OpenCfDrive/tree/7bfb12a960725190b4a903ed2abc67ff77218549) · [Third-party notices](../installer/kitty/THIRD-PARTY-NOTICES.txt) · [Contributing](../CONTRIBUTING.md)
