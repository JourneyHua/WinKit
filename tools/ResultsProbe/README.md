# ResultsProbe

运行：`dotnet run --project tools/ResultsProbe/ResultsProbe.csproj -c Release`。

此独立项目直接链接文件扫描与 SMART 解析服务，使用自建文件夹具验证大文件 Top-K/300 上限/取消、相同大小与时间但内容不同、双哈希读取失败、重复文件分组，以及 SMART 属性表边界和磁盘身份匹配。AppManagerService 为桩，不运行 PowerShell 或真实系统命令；不调用清理、回收、安装或系统还原。

夹具仅写入本探针输出目录中的唯一 WinKit.ResultsProbe.* 子目录，并在结束时打印路径，保留供审查，不自动删除。运行会生成标准 bin/obj 编译产物。
