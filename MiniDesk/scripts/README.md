# 脚本索引

在 MiniDesk 工程根目录运行：

| 工具 | 用途 |
|---|---|
| Build-Portable.ps1 | 发布当前自包含 win-x64 程序并生成 ZIP，默认 artifacts/P4.1 |
| Generate-ReleaseMetadata.ps1 | 从当前 staging 生成 SBOM、发布信息及 SHA256SUMS |
| Verify-Release.ps1 | 验证 ZIP 全部文件哈希、发布校验和及禁止载荷 |
| Build-Installer.ps1 | 使用已有 Inno 编译器及 portable-build.json 中的 staging 编译安装器 |
| Check-Source.ps1 | XAML XML、PowerShell 语法、源码私钥文件排除检查 |
| Generate-Icons.ps1 | 从原创几何图形生成 SVG、PNG 与多层 ICO |
| Verify-Icons.py | 验证 SVG、PNG 尺寸及 ICO 图像层 |
| Measure-Resources.ps1 | 对指定 PID 采样 CPU、工作集、Private 与句柄 |
| Create-P41-Resources.py | 维护设计资源生成器；先审阅变更，避免覆盖人工精修 |

常规构建不需要执行任何 Python 生成器，实际 XAML/图标资源均已入工程。发布顺序为 Build-Portable → Generate-ReleaseMetadata → Verify-Release。图标生成需 Windows System.Drawing，Python 验证器仅依赖标准库。

一次性的旧布局和语言迁移脚本已移至 [历史脚本](../archive/2026-11-20-organized/scripts)，不参与构建或发布。
