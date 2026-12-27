# Kitty Drive 开发与验收

## 活动页与资源管理器

不需要安装 Google Drive 桌面版。资源管理器的按需读取、保留和释放由 Windows Cloud Files 与 Kitty Drive 处理。若另装了 Google Drive，且出现打开菜单耗时很长的情况，可在“设置”中试用“停用 Google Drive 右键扩展”。它只针对已识别的 DriveFS 菜单组件，影响当前用户的所有文件夹。默认关闭，不覆盖第三方设置。关闭可移除 Kitty Drive 写入的屏蔽值。该设置保存在 MSIX 外，卸载前请先关闭。已有资源管理器进程可能缓存菜单，需要重新登录 Windows 才能看到变化。

概览显示最多 4 条，活动页显示最多 50 条，先显示传输中的文件，再按时间显示近期记录。队列计数包含目录操作，不能当作文件总数或完成百分比。检查和传输时按约 400 毫秒采样，空闲时约 950 毫秒，前一次未完成就跳过。小文件可能在两次采样之间完成。手动检查期间也更新进度。用 KITTY_SCALE_TEST=1 运行 MetadataScaleTests 可独立检查 500 万条索引及传输事件。事件测试只测内存中的记录与快照，原生窗口另外通过 --smoke-test 验证满载时是否复用控件。

## 从文件操作看实现

1. 在 WinUI 的“连接”页预检目录。`Workspace` 在单用户配置中维护一组本地路径、Google 文件夹 ID 和账号标识。`Intake` 比较本地文件 ID、长度、修改时间和云端 SHA-256，列出相同、需上传、仅联机、跳过、冲突和阻止项。只读计划可以估算上传量，但不能注册目录。
2. 用户确认后再核对一次计划。已匹配的文件用 Windows Cloud Files API 原地转成已同步的占位文件，不主动释放内容。每个目录有独立的 SQLite 索引和会话锁。新建目录、已有文件和已注册的同步根走不同的检查流程。
3. 打开仅联机文件，Windows 发起回调，`CloudSyncEngine` 通过 `IRangeSource` 获取内容。有明确修订版本时使用该版本的媒体接口。检查返回的字节范围、总大小和所需长度。只在已同步后使用系统的“释放空间”或“始终保留在此设备上”。
4. 本地变更进入原有持久化队列。Google 后端支持分页、按 ID 移动、回收站和分块续传。上传途中丢失确认时先询问服务端收了多少字节。变更流和手动刷新共用一个游标，目录轮询仍可继续工作。变更流不持久化，重启会重建游标，既有目录的核对仍依赖原引擎的同步调度。
5. 默认逐批确认双向删除。可选择放宽为一分钟内累计达到 5 项时确认，文件夹仍需确认。准备确认文件夹时列出子项，连同未展开的云端分支一起检查。执行前复核路径及 Google 文件 ID 和版本，或本地文件的大小及修改时间。发现保护项就阻止整棵树的操作。取消或重启不会保存批准。
6. 暂停时停止文件回调和会话，保留注册与配置。关闭窗口默认转入托盘，任务栏不可用时会提示最小化或退出。退出会停止按需读取。解除关联后保留本地已下载内容及云端原件，移除侧栏入口。体验盘的本地样本与历史配置不会自动销毁。

## 窗口和资源管理器

已登录且没有绑定目录时，可在连接页选择“在资源管理器中测试账号容量”。这个独立测试根只使用本机样例，应用及资源管理器状态接口的配额使用账号只读数据。普通体验盘仍使用本机磁盘容量。

- 已登录且尚未关联同步目录时，连接页会读取账号配额，可手动刷新。退出登录会清除界面缓存。

- “设置 → 外观与语言 → 窗口背景”支持即时切换亚克力、云母和云母 Alt，使用 WinUI 内置的 DesktopAcrylicBackdrop 和 MicaBackdrop。原有配置默认保留云母 Alt，独立于浅色与深色主题。切换时在内存中短暂保留旧窗口内容并交叉淡化，完成后释放。关闭动效后直接切换。

- 应用清单声明 PerMonitorV2。独立自检会比较窗口 DPI 和 WinUI 实际渲染倍率。截图使用当前显示器的物理像素尺寸。升级前请从托盘退出旧客户端，避免单实例机制重新打开原有窗口。

- `KittyDrive.WinUI` 使用 C#、WinUI 3 和 XAML。`Words` 负责中英文资源、数字和日期。`Strings.resx` 为英语回退，`Strings.zh-Hans.resx` 为简体中文。增加语言时需补齐资源、语言菜单和选择逻辑。文件名保持创建时的文字。
- `Motion` 负责页面方向切换、状态回弹、同步旋转、猫咪浮动和容量插值。通过系统动画设置和应用开关控制。动画关闭时直接显示最终状态。
- `Shell/TrayIcon.cs` 使用 Windows 通知区和 Win32 菜单。注册失败会重试，任务栏重建后会再次注册。选择登录后启动时才写入当前用户的 Run 项。
- 便携版通过 `StorageProviderSyncRootManager` 注册侧栏、云文件图标和自定义状态列。容量在应用内显示。`Shell/ExplorerStatus.cs` 向 Windows 提供状态、配额和启动命令。打包版通过 [cloudFiles 扩展](https://learn.microsoft.com/en-us/uwp/schemas/appxpackage/uapmanifestschema/element-cloudfiles-extension)和 COM 声明接入。验收时从侧栏打开体验盘，点击地址栏的同步状态，检查原生弹窗中的进度条、剩余容量和打开应用命令。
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
| 签名 MSIX | 已验证自签安装、0.2.5 升级到 0.2.6、复用便携版体验盘、侧栏名称与只读配额。跨进程调用状态工厂能读到配额和命令。Windows 11 26300 上已在资源管理器中点开“同步已完成”，看到真实配额、容量条和“打开 Kitty Drive”。 |
| 真实账号隔离测试 | 已核对本地上传、云端改写后按需读取的 SHA-256、两个方向的删除拦截和回收站恢复。仅使用生成的样例。 |
| 待进一步验证 | 真实账号并发写入与冲突恢复、大目录长时间运行、可用的任务栏上实际显示与操作图标 |

## 0.2.34 大目录与并发写入

- 首次接入按批处理文件，先转换子文件再处理目录。匹配的普通文件在转换时复核文件 ID、长度、写入时间和 NTFS 更改时间。文件已被其他程序打开写入时，停止这次接入。请等写入结束后重新预检。日常同步中的在写文件会等待重试，其他文件可以继续。
- 大目录的启动检查最多暂存 65,536 项本地版本信息。查询未命中时回到逐项核对。手动同步期间合并大目录的重复刷新请求，最长合并 6 秒。这个时限仅指排队，实际列目录和传输还需要时间。
- 原生菜单验收会记录命令返回耗时，在命令返回后检查离线固定、释放和读回。另有独立的文件属性测试，方便分辨右键扩展响应慢和按需读取失败。
- 500 万项测试针对 SQLite 文件元数据及云端标识。另用本机的两个 NTFS 目录验证实际读写和完整性，两个测试分别衡量索引和文件系统的表现。均不衡量 Google 服务的网络速度。

在隔离的测试机上可分别运行以下命令。先为数据库和测试文件预留空间。生成器会在新目录的两端各写入 20 GB，并产生部分不能作为真实程序运行的随机数据。请勿执行这些样例。测试路径应位于所有同步根之外。

```powershell
$previousScaleSetting = $env:KITTY_SCALE_TEST
$env:KITTY_SCALE_TEST = '1'
try {
    dotnet test OpenCfDrive.Tests -c Release -m:1 --filter 'FullyQualifiedName~MetadataScaleTests' --logger 'console;verbosity=detailed'
} finally {
    $env:KITTY_SCALE_TEST = $previousScaleSetting
}

# Python 3.11+ 与 FFmpeg，使用全新目录
$sample = Join-Path $env:TEMP ("KittyCorpus-" + [guid]::NewGuid().ToString('N'))
python ./installer/kitty/StressCorpus.py $sample --flat 36000 --tiny
python ./installer/kitty/StressCorpus.py $sample --flat 36000 --tiny --verify
```

生成和核对语料不会自动接入客户端，也不会删除样例。模拟同步时以 `Kitty20GB` 为临时本地根，以 `Simulator` 为 `LabBackend` 目录。一次修改 384 个独立的小文件，在模拟端已收到一部分时并发复制同盘的 2 GiB 文件。两端一致后，在模拟端写回原始数据、主动同步，并逐文件读取本地副本核对内容。注销临时同步根后再做最终清单校验。

## 签名版体验盘

使用 desktop3:CloudFiles 和 cloudFiles2:StorageProviderStatusUISourceFactory。四个未使用的 Handler 需要显式填写全零 Clsid。在本机仅改清单对照时，省略 Clsid 能通过打包，但按 ID 和文件夹查询同步根均返回 0x80070490。显式填零后两个查询均成功，资源管理器主动调用状态接口。

账号容量体验盘在“文档”下创建 Kitty Drive Playground，模拟云端和授权信息仍留在应用数据目录。普通离线体验盘和已保存的旧路径不自动迁移。

Windows 11 上，MSIX 清单仅对 %LOCALAPPDATA%\KittyDrive 排除文件写入虚拟化，让 Cloud Files 驱动、便携版和签名版访问同一个体验目录。卸载前先在连接页解除关联。此目录位于包数据之外，卸载后可能保留配置和本机数据。

## 已知边界

- 列表不完整、同名项、Google 原生文档、快捷方式、不可读文件或不安全的 Windows 文件名可能阻断所在目录。只读检查不代表有双向写入权限。
- 接入时只允许干净且未交给其他程序管理的本地 NTFS 目录。发现其他同步根、暂存目录、重解析点或加密保险库会停止或跳过相应操作。排除目录需事先填写，勿为通过预检而删除原始内容。
- 调用 Drive API 之前复核版本与计划。分次查询与最终写入之间仍可能有其他客户端改动，无法提供跨设备的原子事务。测试之前保留独立备份。
- 此版本没有自动将原 WinForms 客户端配置转换成新连接。便携包不含登录信息，不安装系统服务、证书或 Explorer 扩展包。
