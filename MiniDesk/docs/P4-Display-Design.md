# P4 显示与 DPI 设计

## 官方依据

- [Child Sessions](https://learn.microsoft.com/en-us/windows/win32/termserv/child-sessions)：一个系统同时只有一个活动且连接的 Child Session。多个管理窗或 Profile 不是多个独立桌面。
- [UpdateSessionDisplaySettings](https://learn.microsoft.com/en-us/previous-versions/windows/desktop/legacy/mt703457(v=vs.85))：七个 ULONG 参数。通过 QueryInterface 核对 Client9，再调用动态方法；接口存在仍不保证服务器接受。
- [SmartSizing](https://learn.microsoft.com/en-us/windows/win32/termserv/imsrdpclientadvancedsettings-smartsizing) 与 [ZoomLevel](https://learn.microsoft.com/en-us/windows/win32/termserv/imsrdpextendedsettings-property)：互斥，不能叠加。ZoomLevel 在 RDP 自身全屏模式下无效，因此产品全屏仅改变 WPF 容器。
- [WindowsFormsHost 布局](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/layout-considerations-for-the-windowsformshost-element)：独立 HWND airspace，WPF Clip/变换不能替代原生裁剪；WinForms 使用硬件像素。
- [UI 线程键盘预处理](https://learn.microsoft.com/en-us/dotnet/api/system.windows.interop.componentdispatcher.threadpreprocessmessage) 与 [IsChild](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-ischild)：限定当前 RDP HWND 子树，不注册系统全局键盘钩子。
- [WPF/WinForms 官方键盘互操作源码](https://github.com/dotnet/wpf/blob/main/src/Microsoft.DotNet.Wpf/src/WindowsFormsIntegration/System/Windows/Integration/ApplicationInterop.cs)：先运行 WinForms 消息过滤，再转发宿主；P4 最终采用本 UI 线程 IMessageFilter，但原生焦点下 F11 仍未全面通过。
- [KeyboardHookMode](https://learn.microsoft.com/en-us/windows/win32/termserv/imsrdpclientsecuredsettings-keyboardhookmode)：0 保留本机 Windows 组合键，P4 采用该值，不抢占主桌面的 Alt+Tab。

## 四种策略

| 模式 | 远端尺寸 | 本地布局 |
|---|---|---|
| Fit（默认） | 不修改 | min(viewportW/remoteW, viewportH/remoteH)，居中并允许黑边 |
| Actual | 不修改 | 1.0 硬件像素；原生视口居中裁切，当前不提供滚动条 |
| Fill | 不修改 | max(...)，等比放大/缩小，在原生 Panel 内裁切 |
| Dynamic | 实际请求服务器修改 | 与 Fit 同样保持比例，直至确认到达；失败也不拉伸 |

SmartSizing 处理缩小；放大使用官方 ZoomLevel 的整数百分比，Fit 向下取整、Fill 向上取整以保持边界关系。产品将放大限制在 300%，超出时明确提示使用 Dynamic。ZoomLevel 设置后读回；拒绝时比例显示未知而不是伪造设置成功。WinForms Panel.ClientSize 已为物理像素，不再乘 WPF DPI；Core.FromDip 供 DIP 输入边界换算及测试，按当前 DPI 分别换算 X/Y。没有 Viewbox/RenderTransform 或非等比 ScaleTransform 包裹 ActiveX。

PerMonitorV2 在嵌入 EXE manifest 中启用。监听宿主 DPI/视口变化，在最终物理像素尺寸稳定后重新布局。原生 Panel 对过大 HWND 负责裁切，避免 WPF 叠层导致工具栏被 RDP 窗口覆盖。

## 动态更新

预设为 1280×720、1366×768、1600×900、1920×1080、2560×1440 和自定义。保留已验证连接路径的保守范围 800–3840 × 600–2160；这是客户端输入范围，不是系统成功保证。

1. 从当前唯一显示面的物理 ClientSize 读取视口，排除隐藏/零尺寸。
2. 350ms 防抖，只提交最后尺寸；规范化到上述范围。
3. Connected 且无在途请求，尺寸差至少 16px 时才请求。
4. UpdateSessionDisplaySettings 使用物理桌面宽高，物理毫米按 96dpi 推导，并使用 100/100 的远端 scale 参数，不叠加当前 WPF DPI。
5. 返回 S_OK 只进入 Pending。OnRemoteDesktopSizeChange 才更新 Actual；服务器确认不同尺寸则显示实际值并提示显式重连。
6. 4 秒无确认或 COM 失败后停止自动请求，保留已确认尺寸；不循环重连。用户切换模式或明确重连后可以重试。
7. 在途时的后续视口变化在确认后重新调度，避免用过时尺寸结束调整。

底部显示 Actual / Viewport / EffectiveScale / Mode。首次连接或重连没有尺寸事件时显示未知。请求宽高仅用于连接和布局参考，绝不直接冒充 Actual。

## 真机观察

2026-11-20，在 build 26200 实际连接 Session 2，原始 1920×1080；Dynamic 请求 896×600 并收到同值事件，桌面图标/任务栏重新布局可见。Fit 的黑边、Actual/Fill 的视口裁切已观察。初版 SmartSizing 放大与原生焦点 F11 的问题在实机中发现后补充 ZoomLevel/局部线程消息处理；最终结果见 P4-Test-Report，不将源码或属性探测等同于完整 DPI/输入验收。
