# P4 验收报告

日期：2026-11-20。环境：Windows 11 Pro x64 Build 26200，.NET SDK 10.0.403 / Runtime 10.0.14。版本：0.4.0-preview.1。本文区分实际执行结果与待执行项目；构建通过不代表 Child Session 验收通过。

## 自动化与构建

基线 P3：93 项测试。移除 Agent 及专用 IPC 测试、增加显示和迁移测试后，P4 共 91 项通过：Core 89、Windows Integration 2，失败 0、跳过 0。Integration 包含移除依赖检查与实际单实例激活管道；COM 控件另行进行了实际连接验证。这些检查不等于完整 GUI 验收。最终运行记录位于 archive/2026-11-20-organized/artifacts/P4/test-results/P4-final*.trx。

Release 构建零警告、零错误。工程共五个：App、Core、Windows、Core.Tests、Integration.Tests。覆盖会话互斥、重复请求、失败恢复、超时、取消等待、错误映射、Session ID 校验、配置迁移、缩放几何、动态尺寸确认和显示所有权状态。

可复现命令（在解决方案目录）：

```powershell
dotnet build MiniDesk.sln -c Release -warnaserror
dotnet test MiniDesk.sln -c Release --no-build
./scripts/Check-Source.ps1
./scripts/Build-Portable.ps1
./scripts/Generate-ReleaseMetadata.ps1
```

## Windows 实机结果

本轮实际连接为子会话 Session 2 / Parent 1。用户明确要求正常退出旧 P3、继续验证 P4且不执行注销；本轮没有调用注销。子桌面账户与主桌面不同，保留这一实际需求，不要求两者同名。P4 不负责创建账户或自动启动子桌面程序。

| 项目 | 结果 | 证据及范围 |
|---|---|---|
| 启动、四页 UI、无 Agent 依赖 | PASS | 实际启动 P4；单实例冲突时识别旧 P3，正常退出后启动正确版本 |
| Child Session 连接与显示 | PASS | 真实桌面、任务栏和用户程序可见；Session 2 / Parent 1 |
| 不同账户场景 | PASS | 本机不同账户的实际子桌面可连接；不代表任意账户权限矩阵 |
| Dynamic 分辨率 | PASS | 1920×1080 到 896×600，收到真实远端尺寸事件并观察到桌面布局变化 |
| Fit / Actual / Fill | PASS | 896×600 桌面在 896×494 视口中分别等比缩小、100% 裁剪、填充裁剪 |
| ActiveX 放大 | PASS | 修正 ZoomLevel 与 SmartSizing 冲突后，110% 读回确认；恢复窗口为约 94.7% Fit |
| 弹出与返回 | PASS | 增加一次异步释放等待后两方向自动重连，前后均 Session 2；没有新增会话 |
| 断开、失败恢复、重连 | PASS | 实际断开及手动重连；早期切换失败后 UI 仍可操作 |
| 全屏按钮与 WPF 焦点快捷键 | PASS | 独立窗全屏按钮、WPF 焦点 Escape；主窗工具栏焦点 F11 实测有效 |
| RDP 原生内容焦点 F11 | FAIL | 局部消息过滤仍未可靠触发；不能把源码存在过滤器视为通过 |
| 注销目标会话 | NOT RUN | 遵照用户不注销要求；自动化 Session ID 拒绝路径通过 |
| 新建 Notepad、输入隔离完整回归 | NOT RUN | 历史 P0/P1 有用户 PID=40016 / Session=3 证据；本轮子桌面已有用户程序，未重新执行该完整流程 |
| 100/125/150/200% 混合 DPI、4K 输入矩阵 | NOT RUN | 已有 DPI 数学测试和超宽屏实际布局观察，不能替代完整矩阵 |
| 20 次以上切换、长时 COM/句柄泄漏 | NOT RUN | 仅有有限次切换和短期采样 |
| 睡眠恢复、各 Windows Build、配置 GUI 全流程 | NOT RUN | 配置自动化通过，跨 Build 与全部实际操作尚待补齐 |
| 系统 DLL / 安全策略修改 | PASS | 实现与本轮操作未采用补丁、策略修改或服务绕过；不是全面安全审计 |

早期即时销毁/重建宿主两次得到 Disconnected=3、Extended=258；手动恢复可连接。加入一次 1 秒异步释放等待后，本机弹出和返回复测成功。没有修改授权设置；不能推断该等待能解决其他机器的 258。另一次放大后重复设置 SmartSizing 产生 0x80070032，已修正设置顺序并复测 110% 成功。上述失败保留记录，不以最终复测抹去兼容性风险。

## 资源采样

按任务原始验收编号汇总：

| ID | 结果 | 范围 |
|---|---|---|
| P4-01 | PASS | 实际四页 UI；不等于所有主题/语言/窄屏组合均验证 |
| P4-02 | PASS | 已移除 Agent 源工程、依赖、打包入口，真实连接不需要 Agent |
| P4-03 | PASS | Session 2 真实连接 |
| P4-04 | PASS | 独立窗口弹出 |
| P4-05 | PASS | 返回主窗口且保持目标 ID |
| P4-06 | NOT RUN | 配置迁移/保存单测通过，实机完整切换不同配置未执行 |
| P4-07 | PASS | 单宿主、共享管理器，两窗状态同步；不宣称多个独立会话 |
| P4-08 | PASS | Fit 实际显示及数学测试 |
| P4-09 | PASS | 动态 896×600 远端事件确认 |
| P4-10 | NOT RUN | 跨不同 DPI 显示器矩阵未执行 |
| P4-11 | FAIL | 按钮可进入退出，原生 RDP 焦点快捷键仍有缺陷 |
| P4-12 | NOT RUN | 本轮未注销/操作主会话；完整输入隔离与破坏性边界验收未执行 |
| P4-13 | NOT RUN | 短期句柄稳定；未完成长期泄漏测试 |
| P4-14 | NOT RUN | 已采集 P4 数据，但没有可比较的 P3 同场景基线 |

脚本 Measure-Resources.ps1 只读取明确的 MiniDesk PID；CPU 按逻辑处理器数量归一化。每组 30 秒、10 个采样，数据位于 archive/2026-11-20-organized/artifacts/P4/perf-*.csv。

| 场景 | 平均 CPU | CPU 峰值 | 平均工作集 MiB | 平均 Private MiB | 句柄范围 |
|---|---:|---:|---:|---:|---:|
| P4 候选版，断开空闲 | 0.1915% | 1.094% | 164.453 | 105.556 | 971–979 |
| 最终代码，连接且子桌面用户程序持续活动 | 2.6934% | 4.482% | 306.437 | 450.092 | 1949–1949 |

第一组早于最后输入策略及 Zoom 修正，是候选版数据。第二组不是静态空闲桌面，包含宿主内 RDP 解码开销，不包含子桌面用户程序进程的内存。30 秒句柄稳定不证明没有长期泄漏。缺少同场景 P3 对照，性能不退化结论为 NOT RUN；不能声称达到低于 150 MiB 的工作集目标。

## 发布结论

交付 P4 可构建工程及 win-x64 自包含便携预览包。完整原生焦点快捷键、混合 DPI、长时生命周期及安装升级验收尚未通过，不能标记为全面产品验收 PASS。安装器编译器缺失；此前安装操作被自动审批以 `blocked by policy` 拒绝，未尝试绕过。安装脚本已更新，但安装 EXE 测试为 BLOCKED。正式签名和源码许可证选择未完成。
