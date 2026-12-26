# Kitty Drive

Windows 11 云文件实验。用独立临时目录验证资源管理器导航入口、释放空间、始终保留、按需读取和 Google Drive 内容校验。

## 进度

合并实验在单个媒体样本上验证了两轮释放与恢复，缓存命中时没有重复下载。容量已读入 Windows 配额对象，地址栏浮窗显示尚未验证。尚无双向上传、常驻服务或现有目录接管功能。请勿将真实同步目录作为实验目录。

## 本地实验

在 Windows 11 的 NTFS 工作副本根目录中用 PowerShell 7 运行。需保留 Windows PowerShell 5.1。本地模拟运行 ./lab.ps1，无需 Google 授权。每次实验使用新的 pwsh 进程。

## Google Drive 只读实验

需要 Python 3.12、已开启 Drive API 的桌面 OAuth 客户端及测试账号。用当前 Windows 用户把 Google 桌面客户端 JSON 加密保存到本目录，例如

    Get-Content -Raw -LiteralPath $clientJsonPath | ConvertTo-SecureString -AsPlainText -Force | ConvertFrom-SecureString | Set-Content client.dpapi

先把 $clientJsonPath 设为仓库外的客户端文件路径。运行 python readtest.py，在本机浏览器打开 readtest.url.txt 中的链接并授权。授权范围为整个账号的 drive.readonly，短期令牌通过 DPAPI 存储。授权有效期内运行 pwsh -NoProfile -File ./merged.ps1。

脚本从名为 kitty 的唯一云端文件夹中选择一个小型媒体样本，下载到临时目录，调用原生菜单两次释放，分别测试固定及普通读取。实验依赖网络。正常结束会注销临时入口并删除样本，异常中断可能遗留副本。不会上传或删除云端文件。

## 源码来源

OpenCfDrive 目录仅包含 [dkgs2000/OpenCfDrive](https://github.com/dkgs2000/OpenCfDrive/tree/7bfb12a960725190b4a903ed2abc67ff77218549) 的互操作定义、测试回调源码及其 MIT 许可。脚本按源码片段构建测试，升级这两个文件时应重新验证。仓库默认只跟踪明确列出的文件，新增源码时请同步更新 .gitignore。

### 离线合并测试

在 Windows 11 的交互式桌面会话中，使用独立的 PowerShell 7 进程运行

```powershell
pwsh -NoProfile -File ./merged.ps1 -Offline
```

这个模式仅使用 1,048,593 字节的合成文件和模拟容量，无需 Python、Google 凭据或网络。它会短暂注册 Kitty Drive Lab 导航入口，通过 Shell 调用两次释放和一次固定，并核对每次回读的内容。断开提供程序后，测试还会改写合成副本的一个字节，检查 Windows 返回 0x80070179 并保留修改。成功时输出 unsynced edit protected 和 cleaned，进程退出码为 0。测试覆盖配额对象的数值，未检查地址栏浮窗的视觉呈现。当前菜单匹配支持中文和英文。

### 仓库关系

Kitty Drive 使用独立的 Git 历史。上游的两份 C# 文件按固定版本随仓库保存，没有引入 OpenCfDrive 的完整后台服务、界面或同步数据库。更新上游文件时保留许可证，核对回调片段，并重跑离线合并测试。
