# MiniDesk P0 源码与 API 调查

调查日期：2026-11-19。先读取源码及官方文档，再实现 MiniDesk 的原生接口。源码快照位于工作区 `.research/`，不参与构建或发布。

## 源码快照

* BetterGI：`babalae/better-genshin-impact`，默认分支 `refactor/20260930`，commit `becb56f3f6102582c0e3540d00183c7249bde74c`，GPL-3.0。
* LocalRDP：`charles-cty/LocalRDP`，`main`，commit `eb555fc9a8a2c2b0afe44f7380470d26c66443c0`，MIT。

路径均相对于对应仓库根目录。以下内容为实际文件调查，不推断不存在的模块。

| 仓库 / 文件 | 已核实内容 |
|---|---|
| BetterGI `BetterGenshinImpact/Service/ChildSession/ChildSessionNativeMethods.cs` | `EnableChildSessions` 调用 WTSEnableChildSessions(true)；`IsChildSessionsEnabled` 查询启用；`TryGetChildSessionId` 查子 ID；`TerminateChildSession` 可带预期 ID。包含读取端口、检测 RDP Wrapper 及输入窗口辅助逻辑。 |
| BetterGI `BetterGenshinImpact/View/Controls/ChildSession/RdpActiveXHost.cs` | `RdpActiveXHost : AxHost`；`ConnectToChildSession` 初始化客户端，查询 IMsRdpExtendedSettings，按引用传 VARIANT_BOOL 设置 ConnectToChildSession；`CreateSink` / `DetachSink` 管理事件连接点；`OnLoginComplete` / `OnDisconnected` 处理登录与断开。使用 MsRdpClient10 非脚本化控件。 |
| BetterGI `BetterGenshinImpact/Service/ChildSession/ChildSessionService.cs` | 服务协调窗口、连接、进程启动；使用实际登录完成事件等待，而非把传输层 OnConnected 当作登录完成。 |
| BetterGI `BetterGenshinImpact/Service/ChildSession/ChildSessionEnvironmentCheck.cs` | 运行环境、Windows 版本、API 导出等检查；源码文字称部分导出需 Windows 10 1803。这与 Learn 的最低版本表不能等同，MiniDesk 使用实际导出探测。 |
| BetterGI `BetterGenshinImpact/View/Windows/ChildSessionWindow.xaml(.cs)` | WPF 窗口与 WinForms 控件集成。 |
| BetterGI `BetterGenshinImpact/Service/ChildSession/ChildSessionProcessLauncher.cs` | 独立的子会话程序启动模块，P0 不复用。 |
| LocalRDP `src/env.cpp` | Child Session 启用、查询与环境检查；获取子 ID 失败返回无会话。 |
| LocalRDP `src/rdp_host.cpp` | ATL ActiveX 宿主；CLSID 10/9/8 候选；`PutExtendedBool` QI 并设置扩展属性；WM_DPICHANGED、窗口 DPI、UpdateSessionDisplaySettings 处理动态尺寸与比例。 |
| LocalRDP `src/rdp_events.hpp` / `.cpp` | IDispatch 事件 sink，Advise/Unadvise，连接、登录、断开和错误回调；扩展接口基于 IUnknown，put_Property 在 get_Property 之前。 |
| LocalRDP `src/session_launch.cpp` / `session_entry.cpp` | 子会话内进程启动与 helper；与 MiniDesk P0 的手动启动记事本不同。 |

BetterGI 的宿主有桌面尺寸、重连与输入辅助实现；本次未确认该文件内有完整的 WM_DPICHANGED / UpdateSessionDisplaySettings 动态 DPI 流程，不能声称其与 LocalRDP 完全相同。MiniDesk P0 采用固定初始分辨率与 SmartSizing，动态 DPI 留待 P1。

## 官方接口依据

* [Child Sessions](https://learn.microsoft.com/en-us/windows/win32/termserv/child-sessions)：只能通过父会话中的 RDP ActiveX 创建，连接前设置扩展属性。启用需要管理员权限；不需要伪造普通远程登录。
* [WTSEnableChildSessions](https://learn.microsoft.com/en-us/windows/win32/api/wtsapi32/nf-wtsapi32-wtsenablechildsessions)：BOOL(BOOL)。
* [WTSIsChildSessionsEnabled](https://learn.microsoft.com/en-us/windows/win32/api/wtsapi32/nf-wtsapi32-wtsischildsessionsenabled)：BOOL(PBOOL)。
* [WTSGetChildSessionId](https://learn.microsoft.com/en-us/windows/win32/api/wtsapi32/nf-wtsapi32-wtsgetchildsessionid)：BOOL(PULONG)，无子会话文档值为 ULONG(-1)。
* [WTSEnumerateSessionsW](https://learn.microsoft.com/en-us/windows/win32/api/wtsapi32/nf-wtsapi32-wtsenumeratesessionsw)：HANDLE、DWORD reserved=0、DWORD version=1、结构体数组指针输出、DWORD count 输出；WTSFreeMemory 释放。
* [WTSQuerySessionInformationW](https://learn.microsoft.com/en-us/windows/win32/api/wtsapi32/nf-wtsapi32-wtsquerysessioninformationw)：HANDLE、DWORD ID、WTS_INFO_CLASS、指针输出、DWORD bytes 输出；查询 WTSConnectState=8 并释放内存。
* [WTSDisconnectSession](https://learn.microsoft.com/en-us/windows/win32/api/wtsapi32/nf-wtsapi32-wtsdisconnectsession) / [WTSLogoffSession](https://learn.microsoft.com/en-us/windows/win32/api/wtsapi32/nf-wtsapi32-wtslogoffsession)：BOOL(HANDLE,DWORD,BOOL wait)。FALSE 表示提交请求，不代表完成。
* [IMsRdpExtendedSettings](https://learn.microsoft.com/en-us/windows/win32/termserv/imsrdpextendedsettings)：IID 302D8188-0052-4807-806A-362B628F9AC5，IUnknown 接口；MsRdpClient10NotSafeForScripting CLSID A0C63C30-F08D-4AB4-907C-34905D770C7D。
* [Property](https://learn.microsoft.com/en-us/windows/win32/termserv/imsrdpextendedsettings-property)：put_Property(BSTR,VARIANT*) / get_Property(BSTR,VARIANT*)；ConnectToChildSession 使用 VT_BOOL。true 将连接转入本机子会话。
* [OnLoginComplete](https://learn.microsoft.com/en-us/windows/win32/termserv/imstscaxevents-onlogincomplete) 与 [OnDisconnected](https://learn.microsoft.com/en-us/windows/win32/termserv/imstscaxevents-ondisconnected)：事件 sink 区分传输、登录与连接终止。

所有 WTS 导入集中在 WtsNative；BOOL 明确封送为 Win32 BOOL，ULONG/DWORD 使用 uint。调用前检查系统 DLL 导出；没有复制未知签名。系统返回的内存始终在 finally 释放。端口服务 Running 不参与 Supported 判定。

## 技术差异和许可

MiniDesk 使用 C# / WPF WindowsFormsHost / AxHost，不使用 LocalRDP 的 ATL、令牌 helper 或自定义剪贴板桥。不复制 BetterGI 的 GPL 实现、修复器、键鼠 hook 或资源。独立编写公开 API 封装与业务状态机；接口 GUID、签名及 DISPID 是互操作所需定义。若未来移植 GPL 源码，必须先评估衍生作品、分发源码及 GPL 兼容许可要求。MIT 代码复用也需要保留版权与许可；当前发布包不包含两个项目代码或二进制。

## 实测差异

Windows 11 10.0.26200 的只读检查中，WTSGetChildSessionId 在无子会话时返回 FALSE / ERROR_NOT_FOUND(1168)。初始集成探针因此失败；修正为只将 1168 归一化成无子会话，权限/服务等其他错误继续抛出。此行为是当前机器观察，不是对所有版本的保证。

当前父 Session=1，Active；ChildEnabled=True；无 Child ID；Remote=0。GUI 启动被工具权限阻止，不能据此确认 COM 事件、桌面或输入可用。
