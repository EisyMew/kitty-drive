# 参与 Kitty Drive 开发

可以用中文或英文提交 Issue 和 Pull Request。Bug reports and pull requests are welcome in English or Chinese.

## 提交问题

先查[已知问题](https://github.com/EisyMew/kitty-drive/issues?q=is%3Aissue)。测试结束后，每个新故障单独[提交 Issue](https://github.com/EisyMew/kitty-drive/issues/new?template=bug_report.yml)，复测已有问题则在原 Issue 下评论。写明客户端版本或提交、Windows 版本、运行方式、最小步骤、预期和实际结果、复现次数。没有运行过的推测请标明“待复现”。

请用测试文件名描述两端变化。只附必要的脱敏证据，检查截图、路径和日志中是否包含账号、文件名、Google 对象 ID 或链接。不要上传 OAuth JSON、令牌、上传会话地址、数据库、转储或完整日志。

**安全问题请勿公开提交。** 如果仓库的 **Security** 页提供 **Report a vulnerability**，请使用该私密入口；否则先联系维护者约定私下报告方式，不要在 Issue 中放入漏洞细节或敏感数据。

## 构建与验证

客户端界面在 [KittyDrive.WinUI](KittyDrive.WinUI)，Google Drive 接入在 [KittyDrive.Sync](KittyDrive.Sync)，Windows Cloud Files 同步引擎在 [OpenCfDrive.Core](OpenCfDrive.Core)。

用 Windows 11 x64、.NET 10 SDK 和 PowerShell 7.2+，从仓库根目录运行：

```powershell
dotnet build OpenCfDrive.slnx -m:1
pwsh -NoProfile -File .\installer\kitty\Test.ps1
```

- **本机验证**：`Test.ps1` 运行 Kitty Drive 和相关共享引擎测试，使用临时 NTFS 目录注册并注销 Cloud Files 同步根，不需要 Google 账号或 rclone。修改界面时加 `-Window` 检查窗口与托盘，并手动核对简体中文、英语和浅深色主题。
- **真实 Google Drive**：仅在获得明确授权后，使用独立测试账号授权和专用文件夹，按[实测说明](docs/kitty-drive.md#在真实-google-drive-上回归)串行运行。不要复制日常凭据或使用个人同步目录。写明实际执行和跳过的用例，区分本机验证和真实请求。
- **发布目录**：按[构建步骤](docs/getting-started.md#从源码运行)运行 `Publish.ps1`。加 `-MakeMsix` 可生成待签名的开发包，不会安装或签名。
- **共享引擎**：保留原 WinForms 和服务端入口及 rclone 后端行为。修改相关代码时还要按[上游测试说明](docs/testing.md)运行受影响的测试。这个仓库没有启用上游的测试和发布工作流。

## 提交改动

1. 每个 PR 解决一个问题。大改动先开 Issue 说明使用场景。链接复现步骤，解释根因和修复方式。
2. 同步行为改动要带能在旧版失败的回归用例。涉及重试、恢复或改名时，核对两端内容与对象标识、重启后的状态，以及是否还有未完成的操作。无法判定哪个版本正确时保留两份内容。
3. 用明确的事件或状态等待操作完成。说明新增的远端请求成本，保留现有请求上限和失败路径，避免靠固定延时判断同步完成。
4. 列出实际运行的命令和结果，更新受影响的[中文指南](docs/getting-started.md)、[英文指南](docs/getting-started.en.md)和[开发记录](docs/kitty-drive.md)。如果使用了 AI 工具，请说明使用范围和自己核实的内容。

## 项目来源与许可

[OpenCfDrive 原始说明](https://github.com/dkgs2000/OpenCfDrive/blob/7bfb12a960725190b4a903ed2abc67ff77218549/README.md)介绍了上游客户端和服务。[早期 Kitty Drive 实验脚本](https://github.com/EisyMew/kitty-drive/tree/8f590a5cad25b5ce2a40d2a2275161bf75169a65/experiments/kitty-drive)保存在 Git 历史中，不是当前客户端的构建步骤。

提交 PR 表示你有权按本项目的 [MIT 许可证](LICENSE)发布所贡献的内容。再分发时请保留原版权声明和[第三方许可说明](installer/kitty/THIRD-PARTY-NOTICES.txt)。
