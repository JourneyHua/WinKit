# RemediationProbe

从仓库根目录构建并运行：

```powershell
dotnet build tools/RemediationProbe/RemediationProbe.csproj -c Release --nologo
dotnet tools/RemediationProbe/bin/Release/net10.0-windows/RemediationProbe.dll
```

探针链接生产 Remediation、SecurityActionsViewModel 与写入守卫源码，界面、命令执行器、提权状态、时钟及大多数文件存储均由假对象替代。不运行真实防火墙、计划任务、服务、frpc 或系统采集。脚本内容仅生成供语法检查，不执行系统脚本。

R15 回归另外使用生产恢复记录读取器和注入的假保护器，向 `artifacts/recovery-fixture-<GUID>` 写入合成记录，包含损坏、身份不符、结构无效、独占锁定和超大文件。验证可用记录仍返回，错误数在 VM 的独立恢复摘要可见，源文件不被读取逻辑删除。结束时只删除该次新建夹具目录，不访问用户恢复目录、不调用 Windows DPAPI。

摘要写入 `artifacts/latest-summary.json`，脚本文本写入 `artifacts/script-syntax-input.json`。保留既有输出，不自动清理。默认环境失败与单独进程 TEMP 夹具复测结果须分别报告；夹具通过不代表真实恢复或提权链路已验收。
