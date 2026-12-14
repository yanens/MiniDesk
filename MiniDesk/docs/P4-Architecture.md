# P4 架构与修改清单

版本：0.4.0-preview.1，Windows 11 x64 / .NET 10 / WPF。保留原有 ConnectToChildSession、WTS 能力检测、LoginComplete + child ID 双重核验、操作互斥及注销安全检查。

## 会话与窗口

App 单实例 → MainWindow → 唯一 DesktopRuntime → 唯一 SessionManager / ChildSessionController / ChildSessionBackend。DesktopWindow 不创建 ViewModel、SessionManager 或独立 Windows Session，与主窗共享现有状态和命令。每次只有一个 DesktopDisplayHost 与 RDP ActiveX；主窗和弹出窗互为显示位置，不复制画面。

采用方案 B。切换时明确确认：断开 RDP → 等待一次 1 秒异步释放期 → 解除原 WindowsFormsHost/原生面板 → 释放原 AxHost → 新建唯一 AxHost → 挂载目标窗口 → 核对原 child 仍存在 → 单次重连 → 再核对 Session ID。没有自动重试循环，不注销、不绕过系统会话限制。初版即时重建曾返回 code 3 / extended 258；增加释放等待后在本机重测弹出和返回成功。该现象不证明系统报错的唯一根因，其他环境仍可能需要手动恢复。

关闭独立桌面窗请求返回嵌入式显示。正常退出 MiniDesk 释放显示与连接，不调用注销；系统关机继续使用既有不阻止关闭的清理路径。全屏改变 WPF 窗口样式，RDP 的自身 FullScreen 保持关闭。F11/Escape 在 WPF 控件中经 PreviewKeyDown；另提供仅匹配当前 RDP HWND 子树的 UI 线程 WinForms IMessageFilter，并在释放时注销，不使用全局 hook 或 SendInput。实测原生 RDP 焦点下的 F11 仍未可靠捕获，不能将过滤器实现当作通过证据。KeyboardHookMode=0 将 Windows 系统快捷键留在本机。

## 显示系统

Core/Displays 提供纯数学尺寸/比例、DIP→像素、350ms 防抖、单个在途请求、16px 阈值与 4 秒确认超时。DesktopDisplayHost 使用 WinForms 黑色面板进行原生裁剪：Fit 等比缩放、Actual 固定 100%、Fill 等比裁剪；Dynamic 调用 IMsRdpClient9。小于 100% 使用 SmartSizing，放大使用互斥的 ZoomLevel 并读回验证，整数百分比与 300% 是本产品的保守上限。失败不冒充实际缩放。详见 P4-Display-Design.md。

远端实际尺寸仅来自 OnRemoteDesktopSizeChange。请求值、布局参考值、确认值分离；重连不发尺寸事件时显示未知。Dynamic 不以本地拉伸代替真实远端分辨率。失败保留实际画面，提示显式重连；重连使用当前视口的规范化物理尺寸。

## 配置与 UI

Profile schema 2 读取 v0/v1 并忽略已废弃字段；保留名称、ID、默认项、分辨率、剪贴板、全屏偏好，增加 ScaleMode 和独立窗口位置/尺寸。v1 resolution.mode=window 迁移为 Dynamic。保存只写新模型，Agent/应用自动启动字段不再输出。产品 settings.json 仍为 v3，忽略旧 agentEnabled 并在保存时清除，不破坏语言/主题等设置。

四页：桌面、配置预设、日志、设置。导航收起后保留图标；窄桌面工具栏将次要显示操作收进更多菜单。注销仅在更多菜单且确认。未连接时显示明确提示，不用白色空白或静态截图冒充桌面。主题、多语言、托盘、自启动、诊断和 HTTPS 更新检查继续保留。

## 实际文件

| 文件 | 修改 |
|---|---|
| MiniDesk.sln、App/Windows csproj | 删除四个废弃工程和复制/引用依赖，保留五个工程 |
| Core/Profiles/ProfileStore.cs、Settings/ProductSettings.cs | 配置迁移、显示/窗口配置，移除废弃模型 |
| Core/Displays/DisplayGeometry.cs | 比例、像素、防抖、请求确认状态 |
| Core/Windows/DesktopPresentationState.cs | 独立/嵌入所有权及互斥迁移 |
| Core/Interfaces/IDesktopBackend.cs、Windows/Sessions/ChildSessionBackend.cs | 轻量实际使用后端接口，最大活动会话数为 1 |
| Windows/Sessions/ChildSessionController.cs | 稳定控制器、可替换显示宿主、实际尺寸事件分离 |
| Windows/Rdp/RdpActiveXHost.cs、Native/WindowScope.cs | 动态尺寸、缩放读回、局部窗口快捷键范围 |
| App/Controls/DesktopDisplayHost.cs | 原生面板裁剪与物理尺寸布局 |
| App/Services/DesktopWindowManager.cs、DesktopRuntime.cs | 唯一显示所有权、重连与窗口生命周期 |
| App/MainWindow.xaml/.cs、Views/DesktopWindow.xaml/.cs | 四页管理窗、独立桌面窗与全屏 |
| App/Views、ViewModels、Themes、Core/Localization/*.json | 无 Agent UI、紧凑布局、主题/翻译 |
| tests/*/DisplayTests.cs、ProfileTests.cs、CompositionTests.cs | 显示、迁移、真实激活管道、依赖检查 |
| scripts/*.ps1、installer/MiniDesk.iss、../.github/workflows | 0.4.0 发布、Agent 排除检查及 CI 路径 |

已删除源码：MiniDesk.Agent（Program/Hosting/Commands/Processes）、MiniDesk.Contracts/Ipc、Windows/Ipc（Bridge/ACL/Peer）、Core/Applications、应用页与图标加载器、Agent.Tests、TestProcess 及专属管道测试。单实例 SHOW 管道不属于 Agent，仍保留。历史 P0–P3 文档、发布包和用户日志没有删除；已将废弃工程 bin/obj 和当前输出中的旧 Agent/Contracts 可逆归档到 artifacts/Legacy-P3-build-*；新 P4 包从全新目录发布且拒绝这些文件。没有终止用户自行启动的旧 Agent 进程。
