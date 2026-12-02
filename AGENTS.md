# WinKit 开发入口

## 项目与依据
- Windows 11 x64、.NET 10、WPF；主项目为 `src/WinKit/WinKit.csproj`。
- 从本仓库根目录执行命令；先读 `README.md` 与相关 `tools/*Probe` 说明。
- 以当前分支源码和工作流为准；`.agents/worktrees/`、`.workbuddy/` 内的独立工作树不自动复制、合并或清理。
- 保留已有未提交改动；并行代理先明确写入范围，由集成人集中运行完整构建。

## 构建与打包
- `dotnet build WinKit.slnx -c Release --nologo` 构建应用和基础 Probe，其余探针单独构建。
- SDK 可使用 PATH 中的 .NET 10，或 `%USERPROFILE%/dotnet-sdk/dotnet.exe`。
- `build.cmd` 生成不带运行时的 win-x64 单 EXE 与更新元数据；运行需 .NET 10 Desktop Runtime（Windows x64）。
- CI 的 push/PR/手动留空只验证源码；标签或手动指定现有 `release_tag` 才 publish、打包和发布。
- 打包脚本会启动真实 GUI 并调整指定产物的完整性标签，不等于纯编译。
- 发布约束与完整验证入口在 `.github/workflows/release.yml`；不把单次本地构建视为发布验收。

## 验证边界
- 按改动选择已有回归检查；先阅读入口的副作用，避免只为实现细节添加测试。
- `tools/StartupProbe/Test-StartupIdentity.ps1` 仅验证纯身份策略，不启动应用或改令牌。
- `tools/Generate-AppIcon.py --verify-only` 需要 Pillow >= 10.1，只校验实际 ICO 帧数及项目资源声明，不重写资源。
- IntegrationProbe 使用已编译产品 DLL 和隔离夹具；运行方法见其 README。
- PerformanceProbe 会打开真实 WPF 窗口并读取本机数据，比较前须核对程序集哈希与探针契约。
- StartupProbe 是无参数正常启动；监测、历史、更新检查和 UI 设置沿用当前用户配置。
- Probe 的 `--selftest` / `--journal-selftest` / `--selftest-cleanup-selftest` 包含专用 HKCU 键写入；`--ui-settings-selftest`、`--recovery-selftest`、`--diff-disk-selftest` 与独立 RecoveryProbe 仅用专用文件夹具。
- `WinKit.exe --maintain` 会真实清理文件，不作为构建或回归检查。
- 真实系统、注册表、安装卸载或安全配置操作仅在任务明确授权的环境运行；普通浏览不等于无落盘。
- 不修改主机/用户持久 TEMP、权限、设置或安全策略来掩盖验收失败。
- 测试进程可用专用夹具目录；保留并报告默认环境中的失败，不把隔离通过写成默认环境通过。服务/任务 journal 夹具通过仅证明持久化与逆操作契约，真实恢复需另行验收。

## 交付
- 报告修改机制、验证结果、阅读覆盖、待审问题及未验收边界；没有运行的检查如实说明。
- 更新与实现直接相关的文档；按合并后的源码核实能力，报告完成不等于已合并。审计范围与历史/本轮证据见 `PROJECT_REVIEW.md`；本机忽略输出标记 local、未入库。
- `tools/Clean-Workspace.ps1` 默认只盘点；清理需已核实的精确文件、`-Apply -Reason -ManifestPath`，仅删未跟踪副本，不改 ACL。
- 保留唯一包/比较基线、更新夹具、`.workbuddy/audit-integration`、报告/日志/截图/补丁、独立工作树及在用 `bin/obj`；用途不明继续保留，详见 README。
