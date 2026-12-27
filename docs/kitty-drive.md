# Kitty Drive 0.2.2 开发与验收

## 从文件操作看实现

1. 在 WinUI 的“连接”页预检目录。`Workspace` 在单用户配置中维护一组本地路径、Google 文件夹 ID 和账号标识。`Intake` 比较本地文件 ID、长度、修改时间和云端 SHA-256，列出相同、需上传、仅联机、跳过、冲突和阻止项。只读计划可以估算上传量，但不能注册目录。
2. 用户确认后再核对一次计划。已匹配的文件用 Windows Cloud Files API 原地转成已同步的占位文件，不主动释放内容。每个目录有独立的 SQLite 索引和会话锁。新建目录、已有文件和已注册的同步根走不同的检查流程。
3. 打开仅联机文件，Windows 发起回调，`CloudSyncEngine` 通过 `IRangeSource` 获取内容。有明确修订版本时使用该版本的媒体接口。检查返回的字节范围、总大小和所需长度。只在已同步后使用系统的“释放空间”或“始终保留在此设备上”。
4. 本地变更进入原有持久化队列。Google 后端支持分页、按 ID 移动、回收站和分块续传。上传途中丢失确认时先询问服务端收了多少字节。变更流和手动刷新共用一个游标，目录轮询仍可继续工作。变更流不持久化，重启会重建游标，既有目录的核对仍依赖原引擎的同步调度。
5. 默认逐批确认双向删除。可选择放宽为一分钟内累计达到 5 项时确认，文件夹仍需确认。准备确认文件夹时列出子项，连同未展开的云端分支一起检查。执行前复核路径及 Google 文件 ID 和版本，或本地文件的大小及修改时间。发现保护项就阻止整棵树的操作。取消或重启不会保存批准。
6. 暂停时停止文件回调和会话，保留注册与配置。关闭窗口默认转入托盘，任务栏不可用时会提示最小化或退出。退出会停止按需读取。解除关联后保留本地已下载内容及云端原件，移除侧栏入口。体验盘的本地样本与历史配置不会自动销毁。

## 窗口和资源管理器

- “设置 → 外观与语言 → 窗口背景”支持即时切换亚克力、云母和云母 Alt，使用 WinUI 内置的 DesktopAcrylicBackdrop 和 MicaBackdrop。原有配置默认保留云母 Alt，独立于浅色与深色主题。

- 应用清单声明 PerMonitorV2。独立自检会比较窗口 DPI 和 WinUI 实际渲染倍率。截图使用当前显示器的物理像素尺寸。升级前请从托盘退出旧客户端，避免单实例机制重新打开原有窗口。

- `KittyDrive.WinUI` 使用 C#、WinUI 3 和 XAML。`Words` 负责中英文资源、数字和日期。`Strings.resx` 为英语回退，`Strings.zh-Hans.resx` 为简体中文。增加语言时需补齐资源、语言菜单和选择逻辑。文件名保持创建时的文字。
- `Motion` 负责页面方向切换、状态回弹、同步旋转、猫咪浮动和容量插值。通过系统动画设置和应用开关控制。动画关闭时直接显示最终状态。
- `Shell/TrayIcon.cs` 使用 Windows 通知区和 Win32 菜单。注册失败会重试，任务栏重建后会再次注册。选择登录后启动时才写入当前用户的 Run 项。
- 便携版通过 `StorageProviderSyncRootManager` 注册侧栏、云文件图标和自定义状态列。容量在应用内显示。`Shell/ExplorerStatus.cs` 向 Windows 提供状态、配额和启动命令。打包版通过 [cloudFiles 扩展](https://learn.microsoft.com/en-us/uwp/schemas/appxpackage/uapmanifestschema/element-cloudfiles-extension)和 COM 声明接入。通过 MakeAppx 验证清单和进程内激活，不代表已经验证资源管理器地址栏的实际呈现。
- `installer/kitty/Publish.ps1` 收集 WinUI 的 XBF、PRI、资源程序集、运行时和第三方声明，生成 ZIP 和 SHA-256 校验文件。`-MakeMsix` 仅额外生成开发用待签名包。签名证书主题需匹配清单发布者，正式分发前还需单独验证安装、升级和卸载。

## 本地数据与权限

`%LOCALAPPDATA%\KittyDrive` 是默认配置目录，位于程序文件夹之外。

| 位置 | 内容 |
| --- | --- |
| `settings.json` | 语言、外观、动效、目录、账号标识、暂停状态和保护规则 |
| `Google\desktop.dat` 和 `Google\account.dat` | 当前用户的 Windows DPAPI 保护的 OAuth 客户端和授权信息 |
| `Profiles\<id>\state` | 每个连接的本地索引和变更记录 |
| `Playground\<id>\Files` | Windows 体验盘 |
| `Playground\<id>\Simulator` | 模拟的 Cloud、Trash 和未完成传输 |

配置与索引可能含路径。请勿随问题报告上传配置、索引、授权文件、回调链接或真实目录截图。退出账号会移除本机登录记录，若希望撤销服务端授权，请使用 [Google 账号的第三方关联管理](https://myaccount.google.com/connections)。同步目录当前关联账号时须先解除关联才能切换账号。

## 在本机复测

在 Windows 11 x64、NTFS 上使用 PowerShell 7.2+ 和 .NET 10 SDK。测试使用临时注册的真实 Windows 同步根、独立合成文件和进程内 HTTP 响应。无需配置 Google 账号或 rclone。开始前不要将测试输出目录放在任何同步目录下。

```powershell
dotnet build OpenCfDrive.slnx -c Release -m:1
pwsh -NoProfile -File ./installer/kitty/Test.ps1 -Window
pwsh -NoProfile -File ./installer/kitty/Publish.ps1 -MakeMsix
```

`Test.ps1` 会运行 Kitty 相关测试及选取的上游回归测试，生成 TRX。`-Window` 在独立配置中启动 Debug 窗口，检查语言、主题、窄窗口、系统动画、菜单、配额、4 MiB 文件下载、确认和取消、暂停、重连与注销。任务栏注册结果会单独写入日志。若需录制动效，将 `-Window` 换成 `-MotionPreview`。它按真实 WinUI 时间线抽取内容帧，在有 FFmpeg 时生成 MP4。帧使用纯色背景代替桌面材质，不含系统窗口边框和鼠标。

运行解压后的 `KittyDrive.WinUI.exe --self-check` 可在独立临时配置中验证窗口和双语资源。退出码 0 表示通过。该模式不登录账号或启动同步。

| 验收范围 | 覆盖情况 |
| --- | --- |
| 真实 Windows 文件系统 | 已有文件 ID 保留、占位文件读取、侧栏枚举、右键离线保留与释放、再打开内容校验、排除项、重启 |
| 本机双向同步 | 上传与下载、重命名、持久化、目录审核、保护项拦截、清单失效和模拟回收站 |
| Google 协议模拟 | OAuth 回调与并发刷新、范围校验、上传确认丢失、游标分页、权限变化、版本冲突、移动与回收站 |
| Windows 和 Google 适配器联合 | 在真实同步根上接入模拟 HTTP。验证本地上传、模拟远端更新、按需读取和经过确认的删除 |
| 真实账号只读 | 单独的授权验证了配额、特定目录、首层列表、变更接口。早期独立实验另测过一个真实文件的范围读取 |
| 待进一步验证 | 真实账号写入与冲突恢复、大目录长时间运行、已部署的地址栏弹窗、可用的任务栏上实际显示与操作图标 |

## 已知边界

- 列表不完整、同名项、Google 原生文档、快捷方式、不可读文件或不安全的 Windows 文件名可能阻断所在目录。只读检查不代表有双向写入权限。
- 接入时只允许干净且未交给其他程序管理的本地 NTFS 目录。发现其他同步根、暂存目录、重解析点或加密保险库会停止或跳过相应操作。排除目录需事先填写，勿为通过预检而删除原始内容。
- 调用 Drive API 之前复核版本与计划。分次查询与最终写入之间仍可能有其他客户端改动，无法提供跨设备的原子事务。测试之前保留独立备份。
- 此版本没有自动将原 WinForms 客户端配置转换成新连接。便携包不含登录信息，不安装系统服务、证书或 Explorer 扩展包。
