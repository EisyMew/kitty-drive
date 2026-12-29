<img src="KittyDrive.WinUI/Assets/Kitty.png" width="74" align="right" alt="">

# Kitty Drive

在 Windows 11 的文件资源管理器里双向同步 Google Drive。文件打开时才下载，出门前可以右键保留离线副本。

**0.2.55 预览版** · Windows 11 x64 · [English](docs/README.en.md) · [连接指南](docs/getting-started.md) · [报告问题](https://github.com/EisyMew/kitty-drive/issues/new?template=bug_report.yml)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/overview-dark.png">
  <img src="docs/images/overview-light.png" width="100%" alt="Kitty Drive 概览：连接 Google Drive 或体验本机同步，查看资源管理器里的三种文件状态">
</picture>

## 从源码运行

在 Windows 11 x64 上安装 Git、[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) 和 [PowerShell 7.2 或更高版本](https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-windows)，然后执行：

```powershell
git clone https://github.com/EisyMew/kitty-drive.git
cd kitty-drive
pwsh -NoProfile -File .\installer\kitty\Publish.ps1
```

打开 `artifacts\kitty-日期时间\Kitty-Drive`，运行 `KittyDrive.WinUI.exe`。同级目录还有便携 ZIP，换电脑时请完整解压。升级前先等传输结束，从托盘退出旧版。便携版和安装版共用当前用户的配置。

- **先试一下**：选 **体验本机同步 → 打开体验盘**。两个目录都在本机，无需 Google 账号。
- **连接自己的 Google Drive**：准备个人桌面 OAuth 客户端、独立的云端文件夹和空的本机 NTFS 目录。按[图文指南](docs/getting-started.md)先做只读预检，再决定是否开启双向同步。预览版目前只连接一个真实云端目录。

## 释放空间，还是删除文件？

| 想做什么 | 在资源管理器里怎么做 | 结果 |
| --- | --- | --- |
| 临时看一份文件 | 联网打开带云朵图标的文件 | 下载到本机，之后可以离线打开 |
| 带整个文件夹出门 | 右键选 **始终保留在此设备上** | 等待下载完成，断网后也能使用 |
| 腾出磁盘空间 | 右键选 **释放空间** | 移除本机内容，保留云端原件和本机入口 |
| 两边都不再需要 | **删除**，到 **同步保护** 核对方向和清单 | 默认逐批确认，确认后删除会同步到另一端 |

按需读取和同步需要 Kitty Drive 保持运行。**请在同步目录外另存重要文件。** 本机恢复区只能保留客户端拿到过的完整内容，无法恢复从未下载的云端文件。

[![同步保护：核对待确认的更改、查看冲突与错误、另存历史版本](docs/images/protection.png)](docs/getting-started.md#删除与恢复)

[连接页与授权步骤](docs/getting-started.md#准备个人客户端) · [找回文件或还原索引](docs/getting-started.md#删除与恢复) · [暂停或解除关联](docs/getting-started.md#暂停或解除关联) · [外观设置](docs/images/settings.png)

## 这一版解决了什么？

上传成功但没收到回执时，可以继续保存第二版；仅修改大小写的改名中断后，可以改回原名或再换一个名字。详见 [上传回执 #16](https://github.com/EisyMew/kitty-drive/issues/16#issuecomment-8179564032)、[改回原名 #17](https://github.com/EisyMew/kitty-drive/issues/17#issuecomment-8179564952) 和 [再次改名 #18](https://github.com/EisyMew/kitty-drive/issues/18#issuecomment-8179566212)。

[0.2.55 的同步引擎](https://github.com/EisyMew/kitty-drive/commit/8f590a5cad25b5ce2a40d2a2275161bf75169a65) 在真实 Google Drive 的隔离样本上通过了 15 项回归。建议先用可丢弃的文件夹试用，尤其是已有其他同步客户端的电脑。

## 开发与许可

[WinUI 3 界面](KittyDrive.WinUI) · [Google Drive 接入](KittyDrive.Sync) · [Windows Cloud Files 引擎](OpenCfDrive.Core) · [测试与恢复范围](docs/kitty-drive.md) · [贡献指南](CONTRIBUTING.md)

Kitty Drive 是独立开发的非官方客户端，基于 [OpenCfDrive](https://github.com/dkgs2000/OpenCfDrive/tree/7bfb12a960725190b4a903ed2abc67ff77218549)，沿用 [MIT 许可证](LICENSE)。再分发时请保留原版权声明和[第三方许可说明](installer/kitty/THIRD-PARTY-NOTICES.txt)。
