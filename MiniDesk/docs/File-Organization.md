# 文件整理记录

2026-11-20，基于现存文件盘点，按 P4.1 当前用途归类；没有修改会话实现，没有注销/终止 Windows 子会话，没有访问或搬移 %LOCALAPPDATA% 下的用户配置。

```text
Minidesk/
├── README.md                 工作区入口
├── .github/workflows/        当前 CI
├── .research/                只读参考源码副本
└── MiniDesk/
    ├── MiniDesk.sln          当前五工程解决方案
    ├── src/                  App / Core / Windows
    ├── tests/                Core.Tests / Integration.Tests
    ├── assets/icons/         原创品牌源文件及实际图标
    ├── installer/            当前 Inno 安装脚本
    ├── scripts/              构建、发布、验证和维护工具
    ├── docs/                 P4.1 文档与仍适用的核心参考
    ├── artifacts/P4.1/       当前版本发布包及验收证据
    └── archive/              按日期保留历史原路径
```

当前 artifacts/P4.1 保留 release（可运行目录、ZIP、SBOM、校验和）、final-tests、baseline-tests、screenshots、perf CSV、artifact-verification.json、portable-build.json 和当前 staging。staging 仍由安装器与发布元数据脚本使用，不能在未重新发布时随意移动。当前 bin/obj 是可重建的构建缓存，但没有将仍使用的缓存误标为旧版产物。

归档：31 个路径项、1064 个文件、约 487.32 MiB；另备份整理前 README。包括旧 P3/P4、P0/P1 产物、P4.1 中间测试、P0/P1/P3 文档、一次性脚本及两个旧空目录。逐项核对文件数与字节数，清单见 [manifest](../archive/2026-11-20-organized/manifest.json)。移动不释放磁盘空间，归档可以恢复。

仍保留 .research：Research.md 的真实来源调查需要这些参考副本；它们不参与发布。仍保留 P4 核心文档：P4.1 沿用其 Child Session、窗口所有权与分辨率实现。历史阶段说明与本轮实测结论保持区分，不覆写旧结果为 PASS。

整理后验证：Release 构建零警告、零错误；92 项自动化测试通过，记录位于 artifacts/P4.1/organization-tests。当前 ZIP 的 503 个文件哈希和发布校验和通过，ZIP 未重打包，原发布内容保持不变。31 个归档项逐项复核文件数与字节数；38 个活动文档相对链接检查通过，无失效链接。当前 P4.1 EXE 保留原位置。
