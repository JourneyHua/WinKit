# 工作区维护隔离检查

[Test-Cleanup.ps1](Test-Cleanup.ps1) 验证 [Clean-Workspace.ps1](../Clean-Workspace.ps1) 的默认只盘点、精确预览、受保护路径拒绝、全列表预检、重解析点拒绝、精确文件删除及持久清单行为。

从仓库根目录，在允许本地脚本正常执行的 Windows PowerShell 5.1+ 或 PowerShell 7 宿主运行：

```powershell
& ./tools/WorkspaceCleanupProbe/Test-Cleanup.ps1
```

检查只在本次创建的 `.workbuddy/cleanup-probe-<GUID>` 中写入文本形式的假 DLL、日志和源码夹具；临时目录链接也只指向同一个夹具。测试读取 Git 状态，不修改索引、注册表、ACL 或执行策略。无参数盘点会读取现有输出的文件数与大小，不写入它们。`finally` 清除本次隔离目录，`.workbuddy/workspace-cleanup/probe-<GUID>.json` 清单继续保留作为证据。

最后输出 `WORKSPACE_CLEANUP_PROBE_OK` 表示本次检查全部通过；失败会返回非零并显示原因。若当前宿主因签名或执行策略拒绝脚本，应保留该失败，选择符合现有策略的已安装宿主验证，不调整策略或解除文件阻止。
