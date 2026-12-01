# RemediationProbe

从仓库根目录构建并运行：

```powershell
dotnet build tools/RemediationProbe/RemediationProbe.csproj -c Release --nologo
dotnet tools/RemediationProbe/bin/Release/net10.0-windows/RemediationProbe.dll
pwsh -NoProfile -File tools/RemediationProbe/ValidatePowerShell.ps1
```

探针链接生产 Remediation、SecurityActionsViewModel 与写入守卫源码，界面、命令执行器、提权状态、时钟及大多数文件存储均由假对象替代。不运行真实防火墙、计划任务、服务、frpc 或系统采集。脚本内容仅生成供语法检查，不执行系统脚本。随后由 `ValidatePowerShell.ps1` 对捕获脚本和内嵌 EncodedCommand 做 PowerShell AST 解析，核对必需脚本并拒绝禁止的系统级命令及强制服务操作；缺失捕获或语法错误会直接失败。发布工作流在 RemediationProbe 成功后立即运行同一检查。

R15 回归另外使用生产恢复记录读取器和注入的假保护器，向 `artifacts/recovery-fixture-<GUID>` 写入合成记录，包含损坏、身份不符、结构无效、独占锁定和超大文件。验证可用记录仍返回，错误数在 VM 的独立恢复摘要可见，这些不可读记录不被读取逻辑删除。另在 `artifacts/retention-fixture-<GUID>` 验证认证后按创建时间取最新 512 条、超出显示数量仍保留原记录，以及仅恢复完成超过 30 日的已恢复记录及备份被清理，失败/已执行记录和近期已恢复记录仍保留。结束时只删除该次新建夹具目录，不访问用户恢复目录、不调用 Windows DPAPI。

摘要写入 `artifacts/latest-summary.json`，脚本文本写入 `artifacts/script-syntax-input.json`，AST 检查摘要写入 `artifacts/powershell-ast-summary.json`。保留既有输出，不自动清理。默认环境失败与单独进程 TEMP 夹具复测结果须分别报告；夹具通过不代表真实恢复或提权链路已验收。
