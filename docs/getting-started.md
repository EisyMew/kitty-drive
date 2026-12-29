# 开始使用 Kitty Drive

[从源码运行](#从源码运行) · [先试体验盘](#不登录也能试用) · [连接 Google Drive](#准备个人客户端) · [删除与恢复](#删除与恢复) · [暂停或解除关联](#暂停或解除关联) · [English](getting-started.en.md)

直接试用：[下载测试版](https://github.com/EisyMew/kitty-drive/releases/tag/kitty-v0.2.58)，完整解压 win-x64.zip 后打开 KittyDrive.WinUI.exe。已安装旧版的用户请先退出托盘程序。

## 从源码运行

在 Windows 11 x64 上安装 Git、[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) 和 [PowerShell 7.2 或更高版本](https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-windows)，然后执行：

```powershell
git clone https://github.com/EisyMew/kitty-drive.git
cd kitty-drive
pwsh -NoProfile -File .\installer\kitty\Publish.ps1
```

打开 `artifacts\kitty-日期时间\Kitty-Drive`，运行 `KittyDrive.WinUI.exe`。同级目录还有便携 ZIP，换电脑时请完整解压。便携版和安装版共用当前用户的配置，升级前先等传输结束，从托盘退出旧版。

首次启动或声明更新后，先阅读 **同步风险与免责声明**。同意后才会开始或恢复同步。选择退出不会记录同意，之后也可以在 **设置** 中重看声明。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/overview-dark.png">
  <img src="images/overview-light.png" width="100%" alt="概览：连接 Google Drive、体验本机同步，以及资源管理器里三种状态图标的含义">
</picture>

## 不登录也能试用

在 **概览** 选 **体验本机同步 → 打开体验盘**，再点 **打开文件夹**。你会在资源管理器里看到[首页那几个示例文件](images/explorer.png)。打开 **从这里开始.txt**，看看蓝云朵怎么变成绿勾。

试着改一行 **本地笔记.txt**，保存后从 **连接 → 打开模拟云端** 看另一份。也可以从另一端新建文件，再点 **立即同步**。两个目录都在本机，**仅本机** 文件夹里的内容不会传到另一端。

体验模式可以添加多组互不嵌套的目录。普通体验盘显示所在磁盘的容量，账号容量体验盘只读取 Google 配额，样例仍在本机。

## 准备个人客户端

预览版可以连接一个 Google Drive 文件夹。先在 Google Drive 新建一个文件夹，放入一份普通文本文件。在本机 NTFS 磁盘新建一个空目录。用这两个目录走完预检、下载和回传，再决定是否接入日常文件。

1. 用要同步的账号打开 [Google Cloud 个人模式](https://console.cloud.google.com/auth/overview/personal)，应用类型选 **桌面应用**。创建后立即下载客户端 JSON，或保存 Client ID 和 Client Secret。
2. 在同一项目启用 [Google Drive API](https://console.cloud.google.com/apis/library/drive.googleapis.com)。
3. 打开 Kitty Drive 的 **连接** 页。选 **导入客户端 JSON**，或展开 **个人 Google Cloud 客户端** 手动填写。保存的凭据受 Windows DPAPI 保护。下载的原始 JSON 仍需自行保管，不要放进同步目录、代码仓库或 Issue。

![连接页中导入客户端 JSON、创建个人 OAuth 客户端与启用 Drive API 的入口](images/connection.png)

[个人模式](https://support.google.com/cloud/answer/15544987)只允许项目创建者使用。已有 External 或 Internal 项目不能转成个人模式，可以另建项目或沿用符合条件的原项目。若 External 项目仍处于 Testing，Drive 刷新令牌通常会在 [7 天后过期](https://developers.google.com/identity/protocols/oauth2#expiration)。组织的账号管理政策仍然适用。

## 预检和连接

**先确认权限范围。** 只读预检申请 `drive.readonly`，双向同步另行申请 `drive`，后者允许修改和删除文件。两种 [Google 授权](https://developers.google.com/workspace/drive/api/guides/api-specific-auth)都覆盖账号中的 Drive 数据。Kitty Drive 在应用内把文件操作限制到你确认的目录树，读取账号变更流时只请求文件和父目录标识、移除标志及分页游标。

1. 选 **登录并只读预检**，在系统浏览器授权。将具体的 Google Drive 文件夹链接或 ID 粘贴到客户端，选择刚建的本机目录。不能使用账号根目录。“计算机”下的文件夹能否写入，取决于你对其中项目的实际权限。
2. 检查排除项。每行写一条相对路径，遇到 Cryptomator 保险库请排除整个目录。
3. 选 **预检更改**。这一步不会写入云端。第一次使用空的本机目录时，待上传清单应该为空。如果列出了你不认识的文件，先核对两端路径。
4. 确认要启用写入后，选 **授权双向同步**，在浏览器完成授权。重新 **预检更改**，核对清单，选 **开始双向同步** 并确认两个路径。

**接入已有文件夹前**，请先做独立备份，在原同步客户端中彻底解除该目录的同步。只暂停原客户端，它仍可能恢复写入。发现 `.tmp.driveupload` 或 `.tmp.drivedownload` 会阻止原地接入，切勿为绕过检查删除它们。

| 预检时的文件 | 开始同步后 |
| --- | --- |
| 仅本机有 | 上传到选定的云端目录 |
| 仅云端有 | 在资源管理器显示，打开时按需下载 |
| 两端路径和内容都相同 | 保留本机原件 |
| 同路径内容不同，或名称有歧义 | 先核对两份内容、另存或排除，再重新预检 |

预检按本地已有的目录层级展开，不会提前遍历全部云端子目录。重名、仅大小写不同的同名项、无权读取的项目、不适用于 Windows 的名称、Google 原生文档和快捷方式，都可能在预检或以后打开目录时阻止读取。

## 确认文件能双向同步

1. 在 **概览** 点 **打开文件夹**，联网打开刚放入云端的文本文件。等状态从云朵变为本机可用。
2. 在文件末尾写一行，保存并关闭。到 **活动** 查看上传，等 **同步已完成** 后在 Drive 网页核对内容。
3. 右键选 **释放空间**，再打开，确认刚才的修改仍在。如果要离线使用，选 **始终保留在此设备上**，下载完成后再断网。如果没看到这两项，展开右键菜单里的 **Kitty Drive**。

<img src="images/explorer-menu.png" width="216" alt="资源管理器中 Kitty Drive 的两个右键操作">

同步和按需下载都需要应用运行。点 **立即同步** 后选择 **停止等待** 只会让窗口恢复操作，后台同步仍在继续。

便携版在 **概览** 里看容量。安装已签名的 MSIX 包后，也可以点资源管理器地址栏的同步状态，查看剩余空间或直接打开 Kitty Drive。

<img src="images/explorer-status.png" width="344" alt="资源管理器的同步状态面板，已遮去 Google 账号容量数字">

## 删除与恢复

删除会传播到另一端。默认每批删除都要确认，文件夹始终需要确认。在 **同步保护 → 待确认的更改** 核对方向和文件清单，**仅允许这一次** 只放行当前批次。取消会保留待确认状态。Google Drive 端的删除会移入回收站。

![同步保护页的本机恢复与核验、待确认的更改、冲突与错误及排除路径](images/protection.png)

- **文件和预期不符**：用 **核验文件** 比较已跟踪的完整文件，并查找本机未跟踪项。核验不会主动下载仅云端文件。若旧版留下 `.opencfdrive-rename` 文件，先比对两份内容和 Google 版本记录，不要只凭后缀删除。
- **找回一份副本**：在 **回收与历史版本** 按名称或路径查找，选 **选择另存位置**，保存到同步目录外。尚未传出的内容可尝试 **保留待上传文件**。本机副本未额外加密，退出账号后仍保留。仅云端、未下载完整或客户端没观察到的内容可能没有副本。
- **清理恢复区**：到 **管理空间** 先选时间范围，再点 **预览清单**。确认后每次最多清理 100 条旧版本，保留每个原路径的最新版本和所有未上传、已删除、被替换的副本。用量提醒不会自动清理。
- **本地索引无法读取**：到 **冲突与错误** 找到对应目录，选 **检查备份**。只有通过核验的备份才能 **还原索引**。检查后手动 **继续同步**。索引只恢复同步记录，无法找回文件。没有可用备份时请保留原索引和目录，不要清空重建。

## 暂停或解除关联

- **临时停止**：选 **暂停**。已完整下载的文件仍可打开。暂停状态会跨重启保留。授权过期时，先暂停，在 **连接** 中用原账号重新授权，再 **继续同步**。
- **移除连接**：把想留在本机的内容下载完并独立备份，等待启动扫描和传输结束，处理待确认的操作，然后在 **连接** 中选 **解除关联**。云端原件保留。
- **切换版本**：等传输结束，从托盘选 **退出 Kitty Drive**。便携版与安装版共用当前 Windows 用户的数据，避免交替运行新旧版本。

## 界面与外观

在 **设置** 中可以切换简体中文和英语、浅色和深色主题，以及亚克力、云母或云母 Alt 背景。页面动效遵循 Windows 动画设置。

![设置页中的界面语言、窗口背景、应用主题和动效](images/settings.png)

[返回项目首页](../README.md) · [查看恢复范围与测试记录](kitty-drive.md) · [报告问题](https://github.com/EisyMew/kitty-drive/issues/new?template=bug_report.yml)
