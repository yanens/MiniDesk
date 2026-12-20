# MiniDesk

Windows 11 x64 多账号 RDP 工作台与游戏日常任务队列管理工具（.NET 10 / WPF），当前版本 **0.6.1**。

## 目录结构

- [MiniDesk/](MiniDesk/README.md)：主客户端工程（[MiniDesk.sln](MiniDesk/MiniDesk.sln)），包含独立 RDP 窗口、任务队列、游戏账号切换与 Fluent 2 界面。
- [tools/daily-orchestrator/](tools/daily-orchestrator/README.md)：Python 3.12 伴生任务执行器（`--serve` 回环服务、`Job Object` 进程树清理、游戏账号注册表切换）。
- [tools/mouse-receiver/](tools/mouse-receiver/README.md)：Python 3.12 3D 相对鼠标接收端（用于 3D 游戏视角转发）。
- [.github/workflows/](.github/workflows)：自动构建、测试与版本发布工作流。

## 核心特性（v0.6.1）

- **单页 Fluent 2 主窗口**：顶部 48 px 工具栏（快捷连接药丸、连接管理、开始/跳过/停止队列、设置）+ 全高任务队列与 3-Tab 工作区（默认 **执行日志** / **任务设置** / **游戏账号**）。
- **独立 RDP 窗口与后台保活**：每个连接在独立窗口打开，支持窄边框 / 无边框沉浸全屏（`F11`）、观战锁定、远端系统键（`Alt+Tab`/`Win` 及工具栏快捷菜单）、最小化后台保活（配合 `RemoteDesktop_SuppressWhenMinimized = 2` 不中断远端渲染）。
- **3D 相对鼠标桥接**：前台限定 Raw Input 捕获 + 本地回环转发，支持在 **设置 › 常规 › 快捷键** 自定义开关热键（默认 **`Alt+F12`**）。
- **手动任务队列与多账号切换**：一键串联执行 BetterGI、March7thAssistant、ZZZ-OneDragon、MaaPetit 等外部工具，支持同游戏多任务、多账号自动切换、任务通过后自动滚动刷新登录快照以及原地更新快照（注册表凭据仅在目标账户内以 DPAPI 加密保存）。

## 快速构建与测试

在 `MiniDesk` 目录下运行：

```powershell
dotnet build MiniDesk.sln -c Release -warnaserror
dotnet test MiniDesk.sln -c Release --no-build
./scripts/Check-Source.ps1
python scripts/Verify-Icons.py
python -m unittest discover -s ..\tools\daily-orchestrator\tests
python -m unittest discover -s ..\tools\mouse-receiver\tests
```

打包便携版与安装程序（需本机安装 Inno Setup 6）：

```powershell
./scripts/Build-Portable.ps1
./scripts/Build-Installer.ps1
./scripts/Generate-ReleaseMetadata.ps1
./scripts/Verify-Release.ps1
```

详细使用说明、安全边界与变更日志见 [MiniDesk/README.md](MiniDesk/README.md) 与 [MiniDesk/CHANGELOG.md](MiniDesk/CHANGELOG.md)。
