# ResultsProbe

运行：`dotnet run --project tools/ResultsProbe/ResultsProbe.csproj -c Release`。

此独立项目直接链接文件扫描、还原结果解析与 SMART 服务，验证大文件 Top-K/300 上限/取消、相同大小与时间但内容不同、双哈希读取失败、比较的扫描/跳过/失败覆盖、清理空目录与未读全状态、深度与连接点跳过、卷与完整 128 位文件 ID 去重、硬链接体积估计、身份不匹配拒绝、自动回收 fail-closed，以及 SMART 属性边界/身份匹配/未映射厂商寿命含义。还原状态使用 JSON 桩验证策略、全局配置、每卷未知状态与还原点列表互不混淆。另有注册表清理分类纯内存夹具。

AppManagerService 为桩，不运行 PowerShell 或真实系统命令；不执行文件清理、真实回收、安装或系统还原。会调用自动回收服务的拒绝分支，确认已验证的重复文件也保持不变；硬链接和连接点仅在当次 GUID 夹具内部创建，不修改权限、主机设置或外部目录。物理身份夹具要求 Windows 且文件系统支持硬链接/连接点；不能运行时会明确失败，不静默跳过。R38 扫描条件过期与还原 ViewModel 的界面命令约束由 IntegrationProbe 的 SystemResultUxFixture 验证。

夹具仅写入本探针输出目录中的唯一 WinKit.ResultsProbe.* 子目录，并在结束时打印路径，保留供审查，不自动删除。运行会生成标准 bin/obj 编译产物。
