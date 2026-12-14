# P4 基线 — 2026-11-20

已审查 P0–P3 的 README、研究/架构/验收、SessionManager、ChildSessionController、RdpActiveXHost、ProfileStore、App/窗口/ViewModel、Agent/Contracts/IPC 和发布脚本。工作区没有 .git；git status 返回 not a git repository，无法列出 Git 未提交差异，不新建仓库覆盖现有工程。

实际执行：Release -warnaserror 构建 PASS，0 警告/0 错误；93 测试 PASS（Core 67、Agent 12、Integration 14）。原生只读 WTS/COM 测试不等于真实 Child Session 验收。P3 的 GUI、跨账户、DPI 和完整性能验收尚未完成。历史 P1 短样本约 201.66 MiB/3.455% CPU、连接快照 296.7 MiB，不能作为受控 P3 空闲基准。

现状：9 个工程；Agent 依赖 Contracts、Windows IPC、应用/进程页、自动启动、心跳和发布复制目标。现有 Profile v1 含 AgentAccount/AutoStartApps；产品设置 v3 含 AgentEnabled。旧配置必须可读，但 P4 保存不得再写这些字段。单实例 SHOW 激活管道属于主程序生命周期，将保留，不能与 Agent IPC 混淆。

显示缺陷：SmartSizing 始终开启，Host Dock=Fill；未独立计算 Fit/Fill/100% 比例。700ms resize 提交请求后未跟踪远端事件确认；请求尺寸与实际尺寸混用。窗口仅有主窗全屏，没有独立显示所有权。P4 保留已经验证的 WTS/ConnectToChildSession/登录及目标 ID 安全校验，不替换成普通 localhost RDP。

调查：[微软 Child Sessions](https://learn.microsoft.com/en-us/windows/win32/termserv/child-sessions) 限定系统同一时间一个活动且连接的 Child Session；[IMsRdpClient9 display API](https://learn.microsoft.com/en-us/previous-versions/windows/desktop/legacy/mt703457(v=vs.85)) 提供 UpdateSessionDisplaySettings；[WindowsFormsHost 布局限制](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/layout-considerations-for-the-windowsformshost-element) 说明 HWND airspace、DIP/物理像素差别及不可任意变换。

选择方案 B：共享唯一 Controller/SessionManager，显示位置改变时明确断开、释放旧显示 Host、创建新 Host、重连原 child；禁止同时出现两个连接。不能声称不断线或旧 child 必定存活；重连后核对 ID，身份变化则报告失败。Fit/Fill 在 WinForms 原生裁剪容器中按等比尺寸摆放 ActiveX，不使用 WPF Viewbox/RenderTransform。独立窗关闭=返回嵌入，不注销；全屏只改变当前显示窗口。真实窗口、输入、动态分辨率和 DPI 验收仍需交互环境，历史 GUI 自动化授权拒绝不会被绕过。
