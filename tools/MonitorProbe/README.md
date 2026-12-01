# MonitorProbe

从仓库根目录构建并运行：

```powershell
dotnet build tools/MonitorProbe/MonitorProbe.csproj -c Release --nologo
dotnet tools/MonitorProbe/bin/Release/net10.0/MonitorProbe.dll
```

探针链接生产监测、异常规则、历史存储与 Exposure 源码，使用假的采集提供者、固定时钟和临时 AES 密钥；不采集主机，不调用 DPAPI，不执行防火墙、服务或 frp 处置。历史及配置夹具只写入 `artifacts/fixtures-<GUID>`，结束时仅删除本次新建夹具；摘要写入 `artifacts/latest-summary.json`。不自动清理既有输出。

后台关闭回归实际调用 `Start()`，分别等待采集进入、循环发布、取消传播及迟到采集完成的 `TaskCompletionSource` 信号；停止与释放后再观察 200 ms，检查没有迟到回调且快照未被替换。该窗口用于有界异步回归，不宣称证明无限期内绝无回调。采样节奏保留最小间隔、无重叠、慢 Exposure 未阻塞轻采集的行为检查；启动间隔只打印为诊断信息，不以墙钟上限判定失败，10 秒等待仅用作探针防挂起超时。

R14–R18 相关回归覆盖：缺失、未知余量及盘符替换不能解除旧卷告警；同一卷 GUID 的有效新余量才可恢复；历史行独立保留事件状态及事件时间；解密后的空数组、空元素、空字符串字段及非法枚举逐条隔离；超大段单独计数。

导出暂停解密时验证追加与清除仍可完成，旧导出通过文件身份与长度边界读取原快照。默认读取上限为 30 秒、100,000 条、1,024 段及 256 MiB 输入，每段最多 1 MiB；时间预算在有界读及解密操作之间检查，不承诺中断正在执行的操作系统 I/O / DPAPI 调用。达到预算明确返回部分结果；不可读记录与不可读段分别统计。

若默认 apphost / 默认 TEMP 环境失败，保留该失败；只有在单独报告的进程内专用 TEMP 夹具环境中复测，不能将复测结果记作默认环境通过。
