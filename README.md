# MiniDesk 工作区

主工程位于 [MiniDesk](MiniDesk/README.md)，解决方案为 [MiniDesk.sln](MiniDesk/MiniDesk.sln)。当前版本 **P4.1 / 0.4.1-preview.3**。

- 运行：[MiniDesk.App.exe](MiniDesk/artifacts/P4.1/release/MiniDesk-Portable-win-x64/MiniDesk.App.exe)。
- 文档：[文档索引](MiniDesk/docs/README.md)。
- 构建与验证：[脚本说明](MiniDesk/scripts/README.md)。
- 旧文件：[归档索引](MiniDesk/archive/README.md)。
- `.github/workflows`：当前构建、测试及发布工作流。
- `.research`：源码调查参考副本，不参与构建或发布，不是 MiniDesk 运行依赖。

从 MiniDesk 目录运行 dotnet build / dotnet test。所有归档均在工作区内，未删除用户配置或 Windows 会话。
