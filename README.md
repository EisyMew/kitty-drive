# Kitty Drive

Windows 11 x64 的 Google Drive 按需同步客户端。基于 [OpenCfDrive](https://github.com/dkgs2000/OpenCfDrive/tree/7bfb12a960725190b4a903ed2abc67ff77218549) 独立开发，保留上游 Git 历史，沿用 [MIT 许可证](LICENSE)。

**0.2.55 预览版** 修复了改名中断后再次改名的问题。改回原名时，客户端会把云端原件移回去；换成第三个名字时，完成后不会再因为上次改名的重试记录而无法解除关联。

Google Drive 已收到文件、客户端却没拿到上传回执时，恢复同步后可以立即继续编辑，无需先刷新所在目录。如果旧版已经留下 `.opencfdrive-rename` 文件，先核对两份文件的内容与版本记录，不要只凭文件名删除其中一份。

客户端启动时会先查找离线更改，扫描结束前不能解除关联。连续保存文件时，排队中的写入也计入同步状态，避免过早显示“同步已完成”。

在“同步保护”中可以检查并还原损坏的本地索引、设置恢复区用量提醒、预览并清理旧版本。下载中断时会尝试补读同一修订的缺失内容，分块上传回执中断时先向原会话查询结果。

升级前请等传输结束并从托盘退出旧版。便携版与安装版共用当前用户的数据，请勿交替使用旧版和新版管理同一连接。先用独立测试目录，重要文件另做备份。

首次启动及声明更新后，需阅读并同意“同步风险与免责声明”才会开始或恢复同步。退出不会记录同意，可在设置中重看。请在同步目录之外保留独立备份。

## 先体验

1. 完整解压便携包，运行 `KittyDrive.WinUI.exe`。在概览选择 **体验本机同步**，再点 **打开体验盘**。本机新建的两个目录分别模拟本地端和云端。
2. 点击 **打开文件夹**。在资源管理器中打开文件，右键选择 **释放空间**，再打开同一文件。用 **始终保留在此设备上** 测试离线副本。
3. 修改本地笔记，从 **连接 → 打开模拟云端** 核对另一份。也可从模拟云端新增文件，点击 **立即同步** 后在本地打开。
4. 删除一个测试文件，在 **同步保护** 中查看方向和完整清单。点取消会保留待确认状态。**仅允许这一次** 只对当前批次生效。
5. 使用 **暂停**、**继续同步** 和 **解除关联** 分别测试临时停止、重连和移除侧栏入口。解除关联前请确认需要离线保留的文件已下载并备份。

打开 **同步保护 → 核验文件** 可检查已跟踪文件的内容差异，并找出本地未跟踪的文件。进入 **回收与历史版本** 可按文件名或路径查找并另存副本。仅云端文件、未被程序观察到的编辑和先前版本没有保存过的内容无法从本机恢复。恢复区占用本机磁盘，退出账号后仍保留，详见[恢复范围与测试方法](docs/kitty-drive.md)。

- **腾出空间**：在 **同步保护 → 管理空间** 选择时间范围，点击 **预览清单**。确认后仅清理列出的旧版本，每个原路径保留最新版本，未上传、已删除和被替换的副本始终保留。用量提醒不会自动删除文件。
- **无法读取索引**：在 **同步保护 → 冲突与错误** 找到受影响的目录，点击 **检查备份**。只有能验证上次正常关闭时的备份，才能确认还原。还原只恢复同步记录，原文件不变。检查后再点 **继续同步**。没有可用备份时请保留原目录和索引，不要清空重建。

普通体验盘显示所在磁盘的空间。账号容量体验盘读取 Google 配额，样例仍留在本机。体验模式可添加多个独立同步盘和原路径文件夹，路径不能互相包含。实际 Google 同步仍只连接一个目录。按需打开文件时应用需要保持运行。

## 功能

| 位置 | 可以做什么 |
| --- | --- |
| 概览 | 查看状态、最近活动和容量，打开同步目录，立即同步或暂停 |
| 活动 | 查看上传、下载、速度和最近的传输 |
| 同步保护 | 查看冲突副本和错误，逐批确认删除。默认每批确认，文件夹始终需要确认 |
| 连接 | 管理体验盘、独立同步盘和原路径文件夹，配置 Google 账号、目录和排除项 |
| 设置 | 跟随系统或切换简体中文和英语、浅色和深色，选择亚克力、云母或云母 Alt，设置代理、动效、托盘和登录后启动 |
| 文件资源管理器 | 独立盘显示侧栏入口，原路径文件夹显示同步状态，支持 Windows 原生释放与离线保留 |

窗口采用 C#、WinUI 3、XAML 和 Mica。页面切换、猫咪、状态标记、同步图标和容量条使用 WinUI Storyboard，遵循 Windows 动画设置。界面不依赖 Electron。系统托盘无响应时应用会重试，可先最小化窗口。便携版在应用内显示配额。[资源管理器状态弹窗](https://learn.microsoft.com/en-us/uwp/schemas/appxpackage/uapmanifestschema/element-cloudfiles2-storageproviderstatusuisourcefactory)需要部署已签名的 MSIX 包。

## 接入 Google Drive

1. 每位使用者自行创建桌面 OAuth 客户端。Kitty Drive 不提供共享 Client ID、密钥或令牌。使用要同步的账号打开 [Google 个人模式](https://console.cloud.google.com/auth/overview/personal)，选桌面应用，创建后立即下载 JSON 或保存 Client ID 和 Client Secret。
2. 在同一项目启用 [Google Drive API](https://console.cloud.google.com/apis/library/drive.googleapis.com)。在 **连接 → 个人 Google Cloud 客户端** 导入 JSON 或手动填写。保存的凭据由 Windows DPAPI 保护，原 JSON 仍由你保管，切勿上传到仓库或发给开发者。
3. 在系统浏览器用项目创建者的账号登录。[个人模式](https://support.google.com/cloud/answer/15544987)只允许创建者使用，无需提交 OAuth 应用验证。已有 External / Internal 项目不能切换为个人模式，可以继续使用或另建项目。External Testing 下的 Drive 刷新令牌通常 [7 天后过期](https://developers.google.com/identity/protocols/oauth2#expiration)。组织管理政策仍然适用。
- 先用 **登录并只读预检**。粘贴一个具体的 Drive 文件夹链接或 ID，选择独立的本机 NTFS 目录。预检读取目录和文件摘要，不写入云端。账号的根目录不可用。在“计算机”下选择的目录能否写入取决于该账号对具体项目的实际权限。
- **授权双向同步** 会发起一次新的系统浏览器授权。预检请求 `drive.readonly`，双向同步请求 `drive`。这两种授权的范围都在账号层面。应用将文件操作限定在确认的目录树内，账号级变更流只请求文件与父目录标识、移除标志和分页游标。
- 连接前先备份。**同一目录不能交给两个同步客户端管理**。先在原客户端解除该目录的同步，单纯暂停仍有恢复写入的可能。发现 `.tmp.driveupload` 或 `.tmp.drivedownload` 会阻止原地接入，不要为绕过检查而删除目录。排除项使用相对路径，每行一项。请排除整个 Cryptomator 保险库目录。
- 再次预检并查看清单。内容相同的已有文件保留在原路径，只有本地有的内容列为上传，只有云端有的按需获取。相同路径内容不同、同名大小写冲突、无权读取、Google 原生文档、快捷方式和不安全名称会停止相应的预检或目录读取。预检按本地已有的目录层级展开，未打开的纯云端子树不会预先全部扫描。
- 只有手动确认后才会注册新目录。暂时不需要的文件请使用 **释放空间**。**删除** 会传播到另一端。Google Drive 端使用回收站操作。恢复授权时先暂停，再在“连接”中用同一账号重新授权，最后继续同步。

详见[快速使用说明](installer/kitty/START-HERE.txt)和[开发与验收记录](docs/kitty-drive.md)。

## 从源码构建

在 Windows 11 x64 安装 .NET 10 SDK 和 PowerShell 7.2+，执行以下命令。

```powershell
dotnet build OpenCfDrive.slnx -m:1
dotnet test OpenCfDrive.Tests --filter 'FullyQualifiedName~Kitty'
pwsh -NoProfile -File ./installer/kitty/Publish.ps1
```

`artifacts` 下会生成全新的目录、独立运行的 x64 ZIP 和校验文件。可选 `-MakeMsix` 会额外调用 Windows SDK 验证并生成待签名的开发包，不执行签名、安装、改证书或开启开发者模式。

## 目录和许可证

- [KittyDrive.WinUI](KittyDrive.WinUI) 为新客户端入口。[KittyDrive.Sync](KittyDrive.Sync) 承担 Google API、本机模拟、接入检查和会话管理。
- [OpenCfDrive.Core](OpenCfDrive.Core) 保留原有的 Cloud Files 接入、计划、索引和冲突处理，增加可选的后端与保护策略。原 WinForms 和服务项目仍可单独构建，见[上游说明](README.upstream.md)。
- [早期实验](experiments/kitty-drive/README.md) 保留验证过程。上游 GitHub Actions 仍存放在 `.github/workflows-disabled`，没有启用公共发布。
- 项目代码使用 MIT 许可证。再分发运行时和依赖时，请同时保留原始声明和[第三方许可说明](installer/kitty/THIRD-PARTY-NOTICES.txt)。

## English

Kitty Drive is a native WinUI 3 preview of on-demand Google Drive sync for Windows 11 x64. Unzip the entire portable build and run `KittyDrive.WinUI.exe`. Select **Try the playground** to test the Explorer integration, sync, pinning, freeing space and deletion review with two local folders. No Google account is needed. Read the [English quick start](installer/kitty/START-HERE.txt) before trying a real account. Live Drive checks have covered isolated samples only. Large stress tests use a local simulator. Keep backups and use a disposable folder first.
