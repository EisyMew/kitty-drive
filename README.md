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
