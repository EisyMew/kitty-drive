<img src="KittyDrive.WinUI/Assets/Kitty.png" width="64" align="right" alt="">

# Kitty Drive

连上 Google Drive，按 <kbd>Win</kbd> + <kbd>E</kbd>。资源管理器左边多了一只猫，点开就是你选的文件夹。

Windows 11 x64 · [下载 0.2.58 测试版](https://github.com/EisyMew/kitty-drive/releases/tag/kitty-v0.2.58) · **[开始使用](docs/getting-started.md)** · [反馈问题](https://github.com/EisyMew/kitty-drive/issues/new?template=bug_report.yml) · [English](docs/README.en.md)

![Windows 11 资源管理器中的本机体验盘：左侧是 Kitty Drive，地址栏显示同步已完成，文件旁有云朵和绿勾](docs/images/explorer.png)

照常按 <kbd>Ctrl</kbd> + <kbd>S</kbd> 保存，改动就会同步到 Google Drive。在网页上改个文件名，电脑这边也跟着变。

<img src="docs/images/explorer-menu.png" width="28%" align="right" alt="Kitty Drive 右键菜单：始终保留在此设备上、释放空间">

图里的 **本地笔记.txt** 有个绿勾，断网也能改。倒是 **离线资料** 旁边还飘着朵云，里面的文件要打开才会下载。

明天要坐高铁？右键点这个文件夹，选 **始终保留在此设备上**，等它下完再走。

回来想腾点地方，右键选 **释放空间**，云端原件还在。按 <kbd>Delete</kbd> 会同步删除，默认要先[核对清单](docs/getting-started.md#删除与恢复)。

<details>
<summary>更多截图：地址栏里的剩余空间、客户端和同步保护</summary>

装了已签名的 MSIX，点地址栏的猫就能看 Google Drive 还剩多少空间。便携版在 **概览** 里看。

<img src="docs/images/explorer-status.png" width="344" alt="地址栏里的同步状态、Google 账号容量和打开 Kitty Drive 的入口，已遮去用量数字">

改错了文件？到 **同步保护 → 回收与历史版本** 找找。留存的旧版可以另存一份，不会覆盖现在的文件。

<p>
  <img src="docs/images/overview-dark.png" width="52%" alt="Kitty Drive 概览和三种文件状态">
  <img src="docs/images/protection.png" width="45%" alt="同步保护中的回收与历史版本、待确认的更改和排除路径">
</p>

</details>

图里的[本机体验盘](docs/getting-started.md#不登录也能试用)不用登录。连接自己的 Google Drive 需要[个人 OAuth 客户端](docs/getting-started.md#准备个人客户端)。

[MIT](LICENSE) · 基于 [OpenCfDrive](https://github.com/dkgs2000/OpenCfDrive/tree/7bfb12a960725190b4a903ed2abc67ff77218549) 开发的非官方客户端 · [第三方声明](installer/kitty/THIRD-PARTY-NOTICES.txt) · [参与开发](CONTRIBUTING.md)
