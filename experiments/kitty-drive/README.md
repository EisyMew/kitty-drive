# Kitty Drive 早期实验

这里记录独立脚本的历史验证结果。当前 WinUI 3 客户端、双向同步和体验盘的用法见[项目首页](../../README.md)。

Windows 11 云文件实验。用独立临时目录验证资源管理器导航入口、释放空间、始终保留、按需读取和 Google Drive 内容校验。

## 进度

合并实验在单个媒体样本上验证了两轮释放与恢复，缓存命中时没有重复下载。容量已读入 Windows 配额对象，地址栏浮窗显示尚未验证。尚无双向上传、常驻服务或现有目录接管功能。请勿将真实同步目录作为实验目录。

## 本地实验

在 Windows 11 的 NTFS experiments/kitty-drive 目录中用 PowerShell 7 运行。需保留 Windows PowerShell 5.1。本地模拟运行 ./lab.ps1，无需 Google 授权。每次实验使用新的 pwsh 进程。

## Google Drive 只读实验

需要 Python 3.12、已开启 Drive API 的桌面 OAuth 客户端及测试账号。用当前 Windows 用户把 Google 桌面客户端 JSON 加密保存到本目录，例如

    Get-Content -Raw -LiteralPath $clientJsonPath | ConvertTo-SecureString -AsPlainText -Force | ConvertFrom-SecureString | Set-Content client.dpapi

先把 $clientJsonPath 设为仓库外的客户端文件路径。运行 python readtest.py，在本机浏览器打开 readtest.url.txt 中的链接并授权。授权范围为整个账号的 drive.readonly，短期令牌通过 DPAPI 存储。授权有效期内运行 pwsh -NoProfile -File ./merged.ps1。

脚本从名为 kitty 的唯一云端文件夹中选择一个小型媒体样本，下载到临时目录，调用原生菜单两次释放，分别测试固定及普通读取。实验依赖网络。正常结束会注销临时入口并删除样本，异常中断可能遗留副本。不会上传或删除云端文件。

## 离线合并测试

在 Windows 11 的交互式桌面会话中，使用独立的 PowerShell 7 进程运行

```powershell
pwsh -NoProfile -File ./merged.ps1 -Offline
```

这个模式仅使用 1,048,593 字节的合成文件和模拟容量，无需 Python、Google 凭据或网络。它会短暂注册 Kitty Drive Lab 导航入口，通过 Shell 调用两次释放和一次固定，并核对每次回读的内容。断开提供程序后，测试还会改写合成副本的一个字节，检查 Windows 返回 0x80070179 并保留修改。成功时输出 unsynced edit protected 和 cleaned，进程退出码为 0。测试覆盖配额对象的数值，未检查地址栏浮窗的视觉呈现。当前菜单匹配支持中文和英文。
