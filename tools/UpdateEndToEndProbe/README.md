# 更新端到端探针

此项目是专门的低版本 WinKit 身份夹具（1.11.0，并非产品版本）。发布合同与产品一致：win-x64、net10.0-windows、framework-dependent、WPF、未压缩单文件、无内嵌运行时；要求事先安装 x64 .NET 10 Desktop Runtime。当前产品版本为 1.19.0。

Run-UpdateEndToEnd.ps1 是真实集成入口：连接官方发布源、创建专属临时应用目录、启动本项目的夹具、执行生产协调器/Ready/commit/替换/恢复路径、重启真实候选并读取 UI Automation 与进程身份。它会执行下载 EXE、请求提升（若场景需要）并在隔离副本上进行真实文件替换。仅在用户明确授权的发布验收环境运行；不作为普通构建或本轮无替换验证步骤。

```powershell
pwsh -File tools/UpdateEndToEndProbe/Run-UpdateEndToEnd.ps1 -PublishedProbe <已发布的本项目WinKit.exe> -ExpectedVersion <官方目标版本>
```

报告 schemaVersion=2 要求 deployment=framework-dependent-single-file、requiredRuntime=Microsoft.WindowsDesktop.App/10.0/win-x64、runtimeCompatibilityChecked=true，加上既有 release/hash/size、隔离根/目标路径、进程/SID/完整性级别、Ready/commit 与退出证明；观察脚本还验证候选重启、UI 成功通知及保护文件清理。报告中的运行时字段来自生产 preflight 的成功返回，最终替换事务仍独立重查。

无运行时/运行时移除拒绝通过 UpdateInstallerProbe 的可控 seam 覆盖，不卸载或修改机器运行时。损坏/错误运行时合同/架构通过 UpdateProbe 的模拟网络夹具覆盖。旧自包含更新器需一次手动迁移；不生成自包含桥接资产。本项目不在普通 push/PR 的纯源码验证中发布或执行。
