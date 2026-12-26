# Kitty Drive

基于 [OpenCfDrive](https://github.com/dkgs2000/OpenCfDrive/tree/7bfb12a960725190b4a903ed2abc67ff77218549) 的独立衍生项目，沿用 [MIT 许可证](LICENSE)。保留上游提交历史，修改在本仓库维护。

## 当前状态

- [OpenCfDrive.slnx](OpenCfDrive.slnx) 包含上游桌面应用、同步服务、核心库和测试。构建方法见[上游说明](README.upstream.md)。应用名称、配置位置和更新逻辑尚沿用上游实现。
- [Kitty Drive 实验](experiments/kitty-drive/README.md) 包含 Windows 原生菜单、按需读取和 Google Drive 只读接入。实验与主程序仍分开运行，尚未接管已有非空目录。
- 上游 GitHub Actions 工作流存放在 .github/workflows-disabled，待配置自己的构建与发布流程后再启用。

## 无账号复测

在 Windows 11 上从仓库根目录运行以下命令。实验使用合成文件，临时注册导航入口并在结束后注销。

```powershell
pwsh -NoProfile -File ./experiments/kitty-drive/merged.ps1 -Offline
```

开发期间请使用独立的空目录。不要让两个客户端同时管理同一批文件。

## WinUI 3 状态页

[KittyDrive.WinUI](KittyDrive.WinUI) 是独立的 x64 桌面入口，使用 C#、WinUI 3 和 XAML。需要 Windows 11、.NET 10 SDK 和对应的 Windows App Runtime 2.7.2。主窗口从现有配置列出网盘，通过 Core 的命名管道读取服务状态、跟踪项目数与累计问题数。点击刷新会重新加载配置。它不会启动服务、写入同步设置或操作云端文件。

```powershell
dotnet build OpenCfDrive.slnx
dotnet run --project KittyDrive.WinUI --no-build
```

语言可选跟随系统、简体中文、英文。偏好单独保存在 %LOCALAPPDATA%\KittyDrive\language.txt。Strings.resx 为英文回退资源，Strings.zh-Hans.resx 为简体中文。增加语言时创建对应区域的资源文件并扩展语言选择器。

Debug 版本运行以下命令，可检查中英文资源、切换和回退、空配置和服务未启动。该测试使用临时生成的管道名称，不保存语言偏好。成功返回 0。

```powershell
dotnet run --project KittyDrive.WinUI --no-build -- --smoke-test
```

原有 WinForms 入口继续提供网盘配置、托盘、同步操作和容量显示，这些功能尚待逐步迁移。
