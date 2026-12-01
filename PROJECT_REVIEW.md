# WinKit 项目审查记录

历史审计基线：2026-12-01 · 本地 master · v1.17.0

本文保留首轮 17 组修复与历史 R01–R45 的 **45/45 完成**记录，并单列后续 188 项修订。历史章节的“已完成”、计数、源码规模、提交与测试只描述当时基线，不是本轮验收，也不表示旧行为仍是当前限制。当前使用行为以 [README.md](README.md) 和当前分支源码为准；未合并的分组报告不构成现有能力。

## 本轮 188 项修订（2026-12-02 完成记录）

本轮与下文历史 R01–R45 采用不同清单。188 项建议修订及相应文档同步已完成；最终源码验证 HEAD 为 `1bc3381085ff8d5231790e425c5553100cbabb9f`，文档由集成人统一作本地提交。以下是本次合并版的实际结果，不能解释为所有运行入口或真实系统、UAC、公开发布均已验收。

### 合并版验证与仍受阻入口

| 检查 | 本次结果 |
| --- | --- |
| 23 个项目 Release 构建 | 23/23 通过；每项 0 警告、0 错误。PerformanceProbe 与 UpdateEndToEndProbe 在此仅构建，不代表已运行。 |
| 原入口统一检查 | 28 项中 27 项通过；唯一非零为 `run-UpdateInstallerProbe`，退出 1，11/20 组、466 断言，9 组仍报 `RmStartSession=29`（`The system cannot write to the specified device`）。 |
| 同一最终 HEAD 的标准 dotnet 直接 DLL 补充对照 | 保持原只读 EXE 夹具，不重编译或放松断言，20/20 组、525 断言，退出 0；原受阻的 9 条事务路径均实际执行。该结果单列，不将原入口改记为通过。 |
| WPF IntegrationProbe | 本次实际 890 项 PASS，`Failures=[]`、`BindingErrors=[]`、`SourceAndLoadedMatch=true`，启动守卫有效，真实用户设置前后指纹一致。 |

- 首轮在 `e1f020f` 构建 23 项时，NavigationProbe 因跨程序集不可见的 `ThisPcService.IsWindowsComponentModule` 报 `CS0117`，该轮未运行测试。集成人在 `1bc3381` 仅为探针链接真实 `ThisPcService.cs`，未扩大 public API 或改变产品行为；定向构建 0 警告/0 错误、36 断言通过，之后完成上表统一重跑。
- 原仓库 apphost 的 9 组 Restart Manager 失败，与未修改 `4e4670b` 对照的同 9 组一致（原版 9/18 组）。此前 `443bf74` 标准宿主对照也为 20/20；本次最终 HEAD 已再次直接执行并通过，不能仅引用早期实验代替最终证据。未分别采集两个子进程令牌，不据宿主差异认定 MIC 根因。
- 本次 WPF 源与加载 DLL 的 SHA256 同为 `0304E155E81B0C5E5F3F0B5413B11E89916A9A0A193559A4BE650A122C34CC64`，MVID 为 `a4b0416d-4e0c-44b4-8c46-c2c8f54db8c4`；`SettingsBefore` / `SettingsAfter` 同为 `DD39B0F6F4E363924E0555F706A5D50CEB44E29AEADC1CDED331955ECADA2669`。
- 验证使用进程专用 TEMP，不改主机/用户持久 TEMP、ACL、完整性标签或安全策略；隔离夹具通过不代替默认 TEMP/apphost 环境通过。tooling 首次 SDK restore 日志曾出现 `Installed an ASP.NET Core HTTPS development certificate.`；报告保留该提示，后续设置 `DOTNET_GENERATE_ASPNET_CERTIFICATE=false`，未删除或修改该证书，不能声称本轮验证全程零系统副作用。
- 本次未执行真实 WinKit 正常启动、更新重启/UAC、PerformanceProbe、UpdateEndToEndProbe、打包或公开发布验收；真实注册表、服务、计划任务、安全配置恢复与硬件操作仍须相应专用环境。服务/任务 journal 夹具只证明持久化与逆操作契约。

### 证据归属

代码、探针、脚本与本文件属于入库材料；以下链接均为本机 local、受忽略规则保护且未入库的报告/日志，不随克隆提供。分组验证只适用于其报告版本，最终结果以上述 HEAD 和本次汇总为准。

- 最终合并版：[统一检查汇总](.workbuddy/review-20261201/verification-final/summary.json)、[原入口安装器失败](.workbuddy/review-20261201/verification-final/run-UpdateInstallerProbe.log)、[同 HEAD 直接 DLL 对照](.workbuddy/review-20261201/verification-final/run-UpdateInstallerProbe-direct.log)、[WPF 实际集成报告](.workbuddy/review-20261201/verification-final/integration/integration-report.json)。
- 首轮记录：[首轮构建汇总](.workbuddy/review-20261201/verification-first-build-20261202-0301/summary.json)、[NavigationProbe 原始构建错误](.workbuddy/review-20261201/verification-first-build-20261202-0301/build-NavigationProbe.log)；开发证书提示见[首次 restore 日志](.workbuddy/review-20261201/wt/tooling/.workbuddy/review-20261201/verify/restore-WinKit.log)。
- 较早宿主对照：[说明报告](.workbuddy/review-20261201/fix-reports/installer-host-comparison.md)、[443bf74 运行日志](.workbuddy/review-20261201/verification-environment/installer-direct-dotnet-utf8.log)。分组报告及进度位于同一本机忽略目录 `.workbuddy/review-20261201/fix-reports/`。

## 历史 R01–R45 审计范围

以下“交付与基线”至“验收边界”保留原审计事实；远端 CI 后续另列。历史证据链接区分入库文件和本机 local 输出，后者未入库，克隆仓库不会自动取得，也不保证当前机器仍保留。

## 交付与基线

- 以 origin/master 的 `44e55b7`（v1.17.0）为基线，先用 `c7f4243` 保存原有工作，再以 `c62224f` 合并到本地 master，逐个解决冲突并保留双方安全边界。实现提交为 `05cbd83`。原有未提交修改未被覆盖；其它工作树未改动。
- 最终 Release 构建 **0 警告、0 错误**；实际 DLL 的 WPF 集成 **890 项通过、0 失败、0 绑定错误**，15 条布局记录，用户设置哈希前后相同。
- 已移除 65 个核实后的本地副本/缓存文件，逻辑长度合计 **1,069,643,198 字节（约 1,020.1 MiB）**；保留唯一包、更新夹具、原始失败日志、补丁和其它工作树。
- R22 采用关闭自动回收的安全收口；R19/R24/R42 对无法可靠判断的数据保留未知，避免以推测替代结果。

## 阅读与处理覆盖

以已合并的 master 为交付基线，保留原有修改及 v1.17.0 安全边界，完成首轮 17 组修复与 R01–R45 全部处理。当前主工作区源码、视图、主题、相关探针、脚本、文档和输出用途均已核对；其它工作树及生成二进制单独保留。

| 范围 | 历史覆盖 |
| --- | --- |
| Services | 83 个 C# 文件（含子目录） |
| ViewModels | 32 个 C# 文件 |
| Views | 65 个文件：31 组 XAML/behind 与 3 个通用对话框 |
| Core | 9 个 C# 文件 |
| 应用入口 | 4 个顶层 C#、App/MainWindow XAML、3 个主题、manifest 与项目配置 |
| 构建与验证 | 22 个 C# Probe 项目；StartupProbe、WorkspaceCleanupProbe、构建脚本、CI 工作流及对应说明 |

生成二进制、缓存和其它工作树不冒充当前源码；22 个 Probe 项目已核对入口和用途，不表示所有探针均在最终提交上重新运行。

## R01–R45 完成清单

原优先级保留用于追溯；各条状态均为“已完成”。

### R01 · 确认后续工作的主分支基线

**已完成 · 原 P1 · 基线与交付**

已将 v1.17.0 的 origin/master（44e55b7）作为基线，保留原有修改提交 c7f4243，再以 c62224f 合并到本地 master；逐个解决冲突并保留双方的安全边界。

验证：已核对合并父节点、分支和版本，合并及最终源码均完成 Release 构建。

位置：[README.md](<README.md>)。

### R02 · 体检中的“不存在”证明不足，可能误删有效登记

**已完成 · 原 P1 · 注册表与恢复**

缺失判断保留存在/缺失/未知三态；裸命令和不确定模块保持未知。CLSID 必须核对全部服务器、激活元数据及父级指纹，只删除已确认失效的服务器子键，变化或不可读即拒绝。

验证：RegistryRemainingProbe：21 项覆盖兄弟服务器、元数据、父级指纹变化及跨 hive 上限；全部通过。

位置：[RegistryAuditService.cs](<src/WinKit/Services/RegistryAuditService.cs>)；[RegistryCleanupSafety.cs](<src/WinKit/Services/RegistryCleanupSafety.cs>)。

### R03 · 端口页仅凭旧 PID 结束进程

**已完成 · 原 P1 · 进程与系统**

端口动作沿用同一已核实进程句柄，核对 PID、启动时间、完整映像路径和当前端口归属，拒绝自身及未知身份，并等待已确认目标退出。

验证：ReportProbe 13 项端口身份夹具和 ProcessProbe 的身份/终止保护夹具通过；没有结束真实业务进程。

位置：[ProcessTargetIdentity.cs](<src/WinKit/Services/ProcessTargetIdentity.cs>)；[SystemTweakService.cs](<src/WinKit/Services/SystemTweakService.cs>)；[SystemTweakViewModel.cs](<src/WinKit/ViewModels/SystemTweakViewModel.cs>)。

### R04 · winget 模糊名称匹配可能绑定错误软件

**已完成 · 原 P1 · 应用与卸载**

取消双向名称 Contains 绑定；只有已核实的软件源与准确 winget ID 可以合并身份，无法证明对应关系的条目独立展示。

验证：AppDataProbe 通过 Git/GitHub Desktop 等名称碰撞及来源身份夹具。

位置：[AppManagerService.cs](<src/WinKit/Services/AppManagerService.cs>)。

### R05 · 通用命令执行器的超时不覆盖输出读取

**已完成 · 原 P1 · 外部命令**

总预算同时覆盖进程退出、两路输出读取和收尾；每路最多 256 Ki 字符，溢出或超时返回明确失败，等待与清理均有上限。同步调用链使用 ConfigureAwait(false)。

验证：AppDataProbe 通过双流超限、超时、继承输出管道等夹具；8 秒子进程管道案例在约 1.4 秒返回。

位置：[AppManagerService.cs](<src/WinKit/Services/AppManagerService.cs>)。

### R06 · winget 普通非零退出被当作正常空结果

**已完成 · 原 P2 · 应用与卸载**

非零退出、未知状态和畸形输出保留错误及已有更新信息；只有明确成功的空结果才清空列表。

验证：AppDataProbe 通过未知退出码、失败、畸形输出、明确空结果夹具。

位置：[AppManagerService.cs](<src/WinKit/Services/AppManagerService.cs>)。

### R07 · Scoop 的 cmd 启动契约需要验证

**已完成 · 原 P2 · 应用与卸载**

Scoop 改为定位并调用所选根下的已验证 scoop.ps1，经受控 PowerShell 编码命令执行；限定包名、动作及退出码，不直接用 UseShellExecute=false 启动 cmd。

验证：AppDataProbe 通过命令编码、参数验证、启动失败和退出码夹具；未执行真实安装。

位置：[ScoopService.cs](<src/WinKit/Services/ScoopService.cs>)；[AppManagerService.cs](<src/WinKit/Services/AppManagerService.cs>)。

### R08 · Scoop 安装根与用户/全局范围没有完整进入身份

**已完成 · 原 P2 · 应用与卸载**

Scoop 身份包含根目录、用户/全局范围和包名，发现自定义 SCOOP/SCOOP_GLOBAL，动作显式传入对应范围与环境。

验证：AppDataProbe 通过多根、全局/用户、同名包及范围选择夹具。

位置：[ScoopService.cs](<src/WinKit/Services/ScoopService.cs>)；[AppManagerViewModel.cs](<src/WinKit/ViewModels/AppManagerViewModel.cs>)。

### R09 · 安装/更新失败后的自动降级可能改变用户动作

**已完成 · 原 P2 · 应用与卸载**

软件安装和更新以成功退出码为准；失败不会因为输出中出现成功词就视为完成，也不自动从更新改为安装或启动交互降级。

验证：AppDataProbe 通过非零成功词、升级失败、启动失败和不降级夹具。

位置：[AppManagerService.cs](<src/WinKit/Services/AppManagerService.cs>)；[RuntimeCheckService.cs](<src/WinKit/Services/RuntimeCheckService.cs>)；[SystemToolCatalogService.cs](<src/WinKit/Services/SystemToolCatalogService.cs>)。

### R10 · 动态命令参数和软件源承诺不一致

**已完成 · 原 P2 · 应用与卸载**

动态 winget 调用使用 ArgumentList 独立编码参数，并显式指定 --source winget，使界面来源承诺与执行一致。

验证：AppDataProbe 检查实际 ProcessStartInfo 参数边界、特殊字符及来源参数。

位置：[AppManagerService.cs](<src/WinKit/Services/AppManagerService.cs>)；[RuntimeCheckService.cs](<src/WinKit/Services/RuntimeCheckService.cs>)；[SystemToolCatalogService.cs](<src/WinKit/Services/SystemToolCatalogService.cs>)。

### R11 · 卸载检查把拒绝读取视为登记消失

**已完成 · 原 P2 · 注册表与恢复**

卸载后确认改用三态检查；拒绝访问保留为未知，只有明确不存在才能声称登记已移除。

验证：AppDataProbe 通过存在、缺失、拒绝读取三态及 UI 状态夹具。

位置：[AppManagerService.cs](<src/WinKit/Services/AppManagerService.cs>)；[AppManagerViewModel.cs](<src/WinKit/ViewModels/AppManagerViewModel.cs>)。

### R12 · Windows App Runtime 架构标签可能不准确

**已完成 · 原 P2 · 应用与卸载**

Windows App Runtime 按体系结构和包族识别，x64 结果只由对应架构证据生成。

验证：AppDataProbe 通过 x86/x64/ARM64 与包族混合夹具。

位置：[RuntimeCheckService.cs](<src/WinKit/Services/RuntimeCheckService.cs>)。

### R13 · 打开工具或系统页面失败仍显示成功

**已完成 · 原 P2 · 交互反馈**

工具、文件关联和系统页面使用实际启动结果；返回 false 或抛错会显示失败，只有成功启动才更新成功状态。

验证：AppDataProbe、RegistryRemainingProbe 的启动器成功/失败夹具及 ReportProbe 对应检查通过。

位置：[SystemToolCatalogService.cs](<src/WinKit/Services/SystemToolCatalogService.cs>)；[FileAssocService.cs](<src/WinKit/Services/FileAssocService.cs>)；[SystemTweakViewModel.cs](<src/WinKit/ViewModels/SystemTweakViewModel.cs>)。

### R14 · 磁盘读取失败可能让低空间告警错误解除

**已完成 · 原 P2 · 监测与诊断**

磁盘样本带稳定卷身份和可用状态；缺失、不可读或换卷保持旧告警为证据过期，只有同一卷的新鲜健康样本才能解除。

验证：MonitorProbe 新增六类未知、同卷换挂载点和健康恢复夹具通过；未拔盘或改变真实卷权限。

位置：[MonitoringModels.cs](<src/WinKit/Services/Monitoring/MonitoringModels.cs>)；[MonitoringWindowsCollector.cs](<src/WinKit/Services/Monitoring/MonitoringWindowsCollector.cs>)；[AnomalyRuleEngine.cs](<src/WinKit/Services/Anomaly/AnomalyRuleEngine.cs>)。

### R15 · 单个恢复记录损坏会隐藏其余有效记录

**已完成 · 原 P2 · 监测与诊断**

恢复记录逐文件隔离，校验文件名、内部 ID、枚举、时间和字段；坏记录跳过计数并显示读取摘要，保留原件及其它有效记录。设定记录数和单文件大小上限。

验证：RemediationProbe 用真实读取器和替身加密器验证 2 有效+7 异常记录、排序、摘要和原件保留；未操作用户恢复记录。

位置：[RemediationStorage.cs](<src/WinKit/Services/RemediationStorage.cs>)；[SecurityActionsViewModel.cs](<src/WinKit/ViewModels/SecurityActionsViewModel.cs>)；[SecurityActionsView.xaml](<src/WinKit/Views/SecurityActionsView.xaml>)。

### R16 · 历史告警列表丢失事件状态和事件时间

**已完成 · 原 P2 · 监测与诊断**

历史保留事件时间、Observed/Resolved 状态与告警内容，按事件时间排序；界面独立展示事件时间及状态。

验证：MonitorProbe 通过旧 LastSeen、较晚解除事件的顺序/中文状态夹具；界面流程列入最终 Integration。

位置：[DiagnosticHistoryStore.cs](<src/WinKit/Services/DiagnosticHistory/DiagnosticHistoryStore.cs>)；[DiagnosticsViewModel.cs](<src/WinKit/ViewModels/DiagnosticsViewModel.cs>)；[DiagnosticsView.xaml](<src/WinKit/Views/DiagnosticsView.xaml>)。

### R17 · 历史导出长时间持有监测共享锁

**已完成 · 原 P2 · 性能**

共享锁仅用于获取分段句柄和固定读取长度；解密、脱敏和输出移到锁外。导出设 30 秒、10 万记录、1024 分段、256 MiB 输入等预算，超限明确报告部分结果，失败清理本次部分输出。

验证：MonitorProbe 通过受阻解密期间并发追加/清空、稳定快照、记录/字节/时间上限以及取消和部分文件清理。

位置：[DiagnosticHistoryStore.cs](<src/WinKit/Services/DiagnosticHistory/DiagnosticHistoryStore.cs>)；[DiagnosticsViewModel.cs](<src/WinKit/ViewModels/DiagnosticsViewModel.cs>)。

### R18 · 历史解密后的内部记录仍缺少结构校验

**已完成 · 原 P2 · 监测与诊断**

解密后继续校验内外时间、Alert/State、枚举、字符串、证据和嵌套 Detail 集合；坏行及超大/不可读分段计数跳过并继续读取。读取和导出共享校验。

验证：MonitorProbe 通过 10 类坏 Alert、17 类坏 Detail、超大分段与有效后续记录；输出保留跳过数量。

位置：[DiagnosticHistoryStore.cs](<src/WinKit/Services/DiagnosticHistory/DiagnosticHistoryStore.cs>)。

### R19 · 系统还原启用状态缺少明确证据

**已完成 · 原 P2 · 系统状态**

还原点列表、全局策略、配置和分卷保护状态分开表示；缺少注册表值不再证明已启用，无法取得卷状态或 WMI 结果时显示未知及原因。

验证：ResultsProbe 新文件安全夹具及 Integration 的还原状态 UI 检查覆盖未知、部分失败和已知结果。

位置：[SystemRestoreService.cs](<src/WinKit/Services/SystemRestoreService.cs>)；[SystemRestoreViewModel.cs](<src/WinKit/ViewModels/SystemRestoreViewModel.cs>)。

### R20 · 目录比较缺少扫描覆盖度

**已完成 · 原 P2 · 文件分析**

目录比较返回已扫描/跳过/失败范围与原因；重解析点、系统项和不可访问项不再静默消失，覆盖不完整时明确说明结论范围。

验证：ResultsProbe 覆盖重解析点、不可读/排除项和比较结果；Integration 核对覆盖提示及旧结果清除。

位置：[DiffService.cs](<src/WinKit/Services/DiffService.cs>)；[DiffViewModel.cs](<src/WinKit/ViewModels/DiffViewModel.cs>)。

### R21 · 清理扫描丢失跳过数量

**已完成 · 原 P2 · 文件与系统**

清理扫描结果带跳过、失败计数及原因，界面保留读取问题；未知大小不伪装为成功扫描得到 0 字节。

验证：ResultsProbe 和 Integration 核对部分扫描、错误原因、覆盖提示与失败结果。

位置：[SystemCleanService.cs](<src/WinKit/Services/SystemCleanService.cs>)；[SystemCleanViewModel.cs](<src/WinKit/ViewModels/SystemCleanViewModel.cs>)；[SystemCleanView.xaml](<src/WinKit/Views/SystemCleanView.xaml>)。

### R22 · 重复文件校验与回收之间仍有竞争窗口

**已完成 · 原 P2 · 文件分析**

关闭不能保证文件身份连续性的自动回收：服务入口明确拒绝，重复文件与大文件界面禁用回收并解释原因，保留定位和人工检查能力。

验证：ResultsProbe 验证匹配/变化/锁定/别名等情况下均不回收；Integration 直接调用三个动作入口，在三种宿主状态下核对真实文件、结果、忙碌状态和窗口数均保持。

位置：[DuplicateFinderService.cs](<src/WinKit/Services/DuplicateFinderService.cs>)；[DuplicateViewModel.cs](<src/WinKit/ViewModels/DuplicateViewModel.cs>)；[SystemCleanViewModel.cs](<src/WinKit/ViewModels/SystemCleanViewModel.cs>)；[CleanupMutationGuardFixture.cs](<tools/IntegrationProbe/CleanupMutationGuardFixture.cs>)。

### R23 · 硬链接会夸大可节省空间

**已完成 · 原 P2 · 文件分析**

按卷序列号和完整 128 位 File ID 去除同一物理文件的路径别名；无法证明物理身份时保持保守估计，硬链接不重复计入可节省空间。

验证：ResultsProbe 创建专用真实硬链接和 junction 验证去重、别名排除与估算边界。

位置：[DuplicateFinderService.cs](<src/WinKit/Services/DuplicateFinderService.cs>)。

### R24 · 厂商 SMART 属性的寿命百分比仍有假设

**已完成 · 原 P2 · 磁盘健康**

缺少可靠厂商/型号解释时不把 ATA 厂商归一化值换算成剩余寿命百分比，保留原始属性和未知状态。

验证：ResultsProbe 验证厂商属性未知、标准 NVMe 指标及缺失数据，不依赖主机实际 SMART。

位置：[SmartAttributeService.cs](<src/WinKit/Services/SmartAttributeService.cs>)。

### R25 · 事件先截取前十组可能漏掉低频严重故障

**已完成 · 原 P2 · 系统报告**

评分与严重事件计数使用全部分组，完成汇总后才限制展示前十组，低频严重事件仍影响结果。

验证：ReportProbe 18 项全分组评分夹具通过，包括严重故障位于第十一组以后。

位置：[HealthReportService.cs](<src/WinKit/Services/HealthReportService.cs>)。

### R26 · 健康报告的取消不覆盖单项同步采集

**已完成 · 原 P2 · 性能**

同步采集改由固定来源白名单的独立只读工作进程执行，每项 8 秒并限制输出；取消、超时或溢出终止并等待本次工作进程，不留下无期限等待任务。入口在产品正常启动副作用之前分流。

验证：ReportProbe 27 项工作进程预算夹具、6/6 专用子进程确认退出；ProcessProbe 保护检查通过。

位置：[HealthReportService.cs](<src/WinKit/Services/HealthReportService.cs>)；[App.xaml.cs](<src/WinKit/App.xaml.cs>)；[SystemOverviewService.cs](<src/WinKit/Services/SystemOverviewService.cs>)。

### R27 · COM 历史回退不保证离线或按时返回

**已完成 · 原 P2 · Windows 更新**

COM 搜索回退显式设置并读回 Online=false，历史读取也走有预算的只读工作进程，失败显示原因而不无限等待。

验证：ReportProbe 4 项替身 COM 夹具及工作进程超时/取消夹具通过。

位置：[WindowsUpdateService.cs](<src/WinKit/Services/WindowsUpdateService.cs>)；[WindowsUpdateViewModel.cs](<src/WinKit/ViewModels/WindowsUpdateViewModel.cs>)。

### R28 · 服务页加载中切换任务子页会丢失加载请求

**已完成 · 原 P2 · 交互反馈**

加载时的子页请求排队合并，完成后优先加载当前选择；串行加载，成功空结果与未加载区分并正确缓存。

验证：RegistryRemainingProbe 4 项覆盖忙碌切页、继续排队、合并及缓存复用。

位置：[StartupServiceViewModel.cs](<src/WinKit/ViewModels/StartupServiceViewModel.cs>)。

### R29 · 启动服务管理器仍会把查询失败当已停止

**已完成 · 原 P2 · 系统状态**

服务状态包含 Unknown 和 pending；严格解析字段、唯一服务、数字与状态符号。命令提交后重新查询确认，失败、矛盾或仍 pending 都不当作已停止/已完成。

验证：RegistryRemainingProbe 12 项覆盖简繁字段、伪字段、重复/冲突、查询失败、pending 和最终状态确认。

位置：[StartupServiceManager.cs](<src/WinKit/Services/StartupServiceManager.cs>)；[StartupServiceView.xaml](<src/WinKit/Views/StartupServiceView.xaml>)。

### R30 · 默认关联的选择来源与 ProgID 定义来源混在一起

**已完成 · 原 P2 · 资源管理器**

扩展名选择来源与 ProgID 定义来源分开；逐值执行 HKCU 优先/HKLM 回退，不可读用户覆盖不回退。清理前重新解析当前定义，新增用户覆盖会拒绝旧确认。

验证：RegistryRemainingProbe 8 项覆盖 UserChoice-only、逐值回退、拒绝读取和确认后新增 HKCU 覆盖。

位置：[FileAssocService.cs](<src/WinKit/Services/FileAssocService.cs>)。

### R31 · 此电脑节点按显示名去重会合并不同身份

**已完成 · 原 P2 · 资源管理器**

此电脑节点按 CLSID 去重，保留显示名相同但身份不同的节点和隐藏备份。

验证：RegistryRemainingProbe 2 项同名不同 CLSID/隐藏备份夹具通过。

位置：[ThisPcService.cs](<src/WinKit/Services/ThisPcService.cs>)。

### R32 · 策略扫描仍未在达到上限后停止全部遍历

**已完成 · 原 P2 · 性能**

键和值共用跨 hive 的 3000 项总预算，耗尽后停止所有遍历并显示截断；深度边界同样受控。

验证：RegistryRemainingProbe 6 项验证值上限、空树预算、跨 hive、深度、停止遍历及提示。

位置：[RegistryAuditService.cs](<src/WinKit/Services/RegistryAuditService.cs>)。

### R33 · 打包脚本等待 GUI 没有截止时间

**已完成 · 原 P2 · 基线与交付**

打包 GUI 检查默认 90 秒，可限定 1–600 秒；保留原进程句柄并核对 PID、创建时间和映像路径后才停止，最多等待 5 秒退出，失败日志与输出留存。

验证：Test-BoundedProcess：正常、非零退出、超时 3 场景及 20 项身份保护检查通过。

位置：[build-variants.ps1](<build-variants.ps1>)；[Invoke-BoundedProcess.ps1](<tools/StartupProbe/Invoke-BoundedProcess.ps1>)。

### R34 · 恢复文件时直接覆盖目标，未使用原子替换

**已完成 · 原 P2 · 注册表与恢复**

恢复先验证全部负载，在同目录创建专用临时文件并完整写入 Flush(true)，已有目标使用 File.Replace，新目标无覆盖移动；拒绝无法保证语义的重解析点、硬链接、命名数据流路径、EFS 等目标，基础文件已有 ADS 会保留。2026-12-01 的远端 CI 后续发现旧式 DACL 兼容性问题，已收紧为仅允许受保护或带 AI 标记的现有目标进入替换；见下方后续记录。

验证：RecoveryChecks 17 项通过：原子替换、ACL/创建时间、ADS、共享冲突、只读/多链接/目录拒绝、坏负载和临时文件清理。

位置：[Snapshots.cs](<src/WinKit/Core/Snapshots.cs>)；[RecoveryChecks.cs](<tools/Probe/RecoveryChecks.cs>)。

### R35 · 备份目录读取失败与空目录无法区分

**已完成 · 原 P2 · 注册表与恢复**

备份列表返回目录级和逐文件读取问题；只有明确缺失目录才是空列表，坏条目具名显示且保留有效行，成功刷新清除旧错误。

验证：核心夹具及 Integration 的 4 项备份读取检查覆盖目录异常、有效+损坏混合列表、原件保留和刷新恢复。

位置：[Snapshots.cs](<src/WinKit/Core/Snapshots.cs>)；[BackupViewModel.cs](<src/WinKit/ViewModels/BackupViewModel.cs>)；[BackupReadFixture.cs](<tools/IntegrationProbe/BackupReadFixture.cs>)。

### R36 · 未来时间戳会长时间抑制自动检查

**已完成 · 原 P3 · 应用更新**

未来时间超过 5 分钟时，在锁内把检查基线修复为当前 UTC 并允许一次恢复；较小钟差继续节流，之后遵守 24 小时间隔。

验证：UpdateProbe 偏好夹具通过小钟差、未来跳变、一次恢复及后续节流。

位置：[AppUpdatePreferences.cs](<src/WinKit/Services/AppUpdatePreferences.cs>)。

### R37 · 偏好文件锁冲突没有短暂重试

**已完成 · 原 P3 · 应用更新**

仅针对共享/锁冲突执行 10–50 ms 退避，总等待上限 1 秒；获得锁后重读并只更新目标字段，不删除锁文件或覆盖其它并发修改。

验证：UpdateProbe 偏好 3 组、58 项断言覆盖争用、上限、非锁错误及并发字段保留。

位置：[AppUpdatePreferences.cs](<src/WinKit/Services/AppUpdatePreferences.cs>)；[PreferenceFixtures.cs](<tools/UpdateProbe/PreferenceFixtures.cs>)。

### R38 · 改变去重筛选条件后旧结果没有过期标记

**已完成 · 原 P3 · 文件分析**

去重最小体积或隐藏项条件变化会清除旧结果并提示重新扫描，繁忙时不接受范围变化，防止旧结果继续被当作当前范围。

验证：Integration 覆盖两个筛选条件变化后的结果、状态和命令失效。

位置：[DuplicateViewModel.cs](<src/WinKit/ViewModels/DuplicateViewModel.cs>)。

### R39 · 自定义开发路径/目标配置缺少完整语义验证

**已完成 · 原 P3 · 环境变量**

开发路径与目标配置校验 null 项、重复 ID、必要字段和语义，错误向界面传播并保留原始文件，不用默认值覆盖损坏输入。

验证：EnvironmentProbe 153 项完整回归通过，包含新增非法配置、原始字节保留和可见错误夹具。

位置：[DevelopmentPathRegistry.cs](<src/WinKit/Services/Development/DevelopmentPathRegistry.cs>)；[EnvironmentTargetService.cs](<src/WinKit/Services/Development/EnvironmentTargetService.cs>)；[DevelopmentCommandRunner.cs](<src/WinKit/Services/Development/DevelopmentCommandRunner.cs>)。

### R40 · 版本按字符串排序会选错最新版

**已完成 · 原 P3 · 应用与卸载**

版本按数值段和预发布语义比较，避免 8.0.9 排在 8.0.10 之前；未知格式保守处理。

验证：AppDataProbe 通过数值段、稳定版/预发布与架构组合夹具。

位置：[RuntimeCheckService.cs](<src/WinKit/Services/RuntimeCheckService.cs>)。

### R41 · 配置导出对“覆盖”的 UI 承诺不一致

**已完成 · 原 P3 · 交互反馈**

配置导出明确为另存新备份，使用唯一默认名并提示选择未存在路径；底层仍以 CreateNew 防止竞态覆盖已有文件。

验证：EnvironmentProbe 的配置导出与保留已有文件回归通过；实际保存对话框由界面代码读回确认。

位置：[EnvironmentManagerViewModel.cs](<src/WinKit/ViewModels/EnvironmentManagerViewModel.cs>)；[DevelopmentAgentConfigService.cs](<src/WinKit/Services/Development/DevelopmentAgentConfigService.cs>)。

### R42 · 采集覆盖不足时仍可能得到 100/A

**已完成 · 原 P3 · 系统报告**

报告覆盖不完整时分数为 null、等级为“未完成”，UI/JSON/Markdown 同步表达未知；概览的缺失计数也不当作零或健康。

验证：ReportProbe 覆盖缺项、未知、完整评分及序列化/Markdown 语义；Integration 核对错误页面和概览。

位置：[HealthReportService.cs](<src/WinKit/Services/HealthReportService.cs>)；[SystemOverviewService.cs](<src/WinKit/Services/SystemOverviewService.cs>)；[ReportViewModel.cs](<src/WinKit/ViewModels/ReportViewModel.cs>)。

### R43 · 基础自检异常时部分测试夹具可能遗留

**已完成 · 原 P3 · 探针与文档**

基础自检把 GUID 注册表键、两个 Classes 视图、快捷方式、备份和工作目录放入独立 finally 清理步骤；单项清理失败不阻断后续，错误可见并返回失败。

验证：--selftest-cleanup-selftest 的七个受控异常阶段和清理异常案例通过；完整 --selftest 通过且无跳过。

位置：[Program.cs](<tools/Probe/Program.cs>)。

### R44 · 三个无调用辅助方法值得统一移除或补合同

**已完成 · 原 P3 · 冗余候选**

移除无调用且合同不完整的 NotifyFolderChanged、DecodeOem、AtomicMove 及其独占 MoveFileEx 声明，避免留下误导入口。

验证：全项目调用搜索无残留；主构建和核心回归通过，另经恢复/备份只读复核。

位置：[Native.cs](<src/WinKit/Core/Native.cs>)；[Shortcuts.cs](<src/WinKit/Core/Shortcuts.cs>)；[AppUpdateInstallerNative.cs](<src/WinKit/Services/AppUpdateInstallerNative.cs>)。

### R45 · 大型输出和零字节文件应按用途清理

**已完成 · 原 P3 · 本地产物**

建立默认仅盘点、精确文件路径和逐项哈希/时间/大小/链接/Git 核验的清理工具。实际删除 65 个旧输出文件，释放 1,069,643,198 字节逻辑长度；保留唯一包、更新夹具、证据、独立工作树及在用输出。

验证：WorkspaceCleanupProbe 26/26；逐文件计划、前后盘点及 65 项全部 deleted 回执齐全，同哈希保留源复核。

入库实现：[Clean-Workspace.ps1](<tools/Clean-Workspace.ps1>)；[README.md](<README.md>)。本机 local 清理回执（忽略输出，未入库）：[applied-20261130.json](<.workbuddy/workspace-cleanup/applied-20261130.json>)。

## 保留的首轮修复

### F01 · 防止合法但异常的 UI 配置导致启动失败

读取时归一化 null 导航集合、未知枚举、无穷大或无效尺寸；保留合法多显示器负坐标，不在读取时重写配置。

位置：[ThemeService.cs](<src/WinKit/Services/ThemeService.cs>)；[UiSettingsChecks.cs](<tools/Probe/UiSettingsChecks.cs>)。

### F02 · 修正表格密度与取消退出后的托盘行为

行高改用动态资源，现有行即时响应 30/34 切换且不累积 Style.BasedOn 链；关闭被取消后及时复位显式退出标记。

位置：[Controls.xaml](<src/WinKit/Themes/Controls.xaml>)；[MainWindow.xaml.cs](<src/WinKit/MainWindow.xaml.cs>)；[App.MotionSmoke.cs](<src/WinKit/App.MotionSmoke.cs>)。

### F03 · 删除失败不再伪装成功

Reg.DeleteValue 对无法打开的键明确抛错；注册表体检及卸载残留清理改用 DeleteTreeOrThrow；文件关联/CLSID 扫描在跨 hive 时也严格遵守总上限。

位置：[Registry.cs](<src/WinKit/Core/Registry.cs>)；[RegistryAuditService.cs](<src/WinKit/Services/RegistryAuditService.cs>)；[AppManagerService.cs](<src/WinKit/Services/AppManagerService.cs>)。

### F04 · 保护读取失败或类型异常的 PATH

拒绝把访问失败当成空 PATH 再覆盖；拒绝非文本值，正确释放读取句柄；托盘自启动设置也不会接管其它类型或其它程序的 Run 值。

位置：[EnvironmentService.cs](<src/WinKit/Services/EnvironmentService.cs>)；[ResidentSettingsService.cs](<src/WinKit/Services/ResidentSettingsService.cs>)。

### F05 · 修正卸载命令、目录归属和扫描深度

支持有空格的未加引号 EXE 路径和完整路径 msiexec /I→/X；路径前缀按目录边界匹配；真正限制递归深度；HKCU App Paths 优先；明确说明 Scoop -p 会清理 persist。

位置：[UninstallService.cs](<src/WinKit/Services/UninstallService.cs>)；[InstalledSoftwareSnapshot.cs](<src/WinKit/Services/InstalledSoftwareSnapshot.cs>)；[AppManagerViewModel.cs](<src/WinKit/ViewModels/AppManagerViewModel.cs>)。

### F06 · 只有确认服务停止才允许继续删除

sc query 必须成功且字段明确为 STOPPED；查询失败、STOP_PENDING、未知或矛盾输出均不能继续删除服务登记；新增 30 项纯查询输出夹具已通过。

位置：[UninstallService.cs](<src/WinKit/Services/UninstallService.cs>)；[UninstallCenterViewModel.cs](<src/WinKit/ViewModels/UninstallCenterViewModel.cs>)。

### F07 · 保留操作失败和回滚失败两类错误

右键菜单启用/禁用失败时恢复原模型与真实 WPF 复选框；即使通知回调也抛异常仍保留原操作错误和回滚错误，并在 finally 恢复回调；10 项真实绑定/异常夹具已通过。

位置：[ContextMenuViewModel.cs](<src/WinKit/ViewModels/ContextMenuViewModel.cs>)；[MenuModels.cs](<src/WinKit/Services/MenuModels.cs>)；[Program.cs](<tools/IntegrationProbe/Program.cs>)。

### F08 · 哈希失败不再被判为文件相同

无法读取明确显示 Unreadable；比较和去重保留磁盘根路径，跳过 reparse 路径、响应取消，正确释放枚举器并完整读取文件；大小阈值拒绝 NaN/无穷大。

位置：[DiffService.cs](<src/WinKit/Services/DiffService.cs>)；[DuplicateFinderService.cs](<src/WinKit/Services/DuplicateFinderService.cs>)；[DuplicateViewModel.cs](<src/WinKit/ViewModels/DuplicateViewModel.cs>)。

### F09 · 停止按顺序猜测磁盘与 SMART 归属

只接受唯一的序列号/PNP 身份匹配；无法匹配、缺失指标、未知健康状态与 255 磨损值不会再生成乐观结论；ATA 属性最多解析 30 个槽。

位置：[DiskHealthService.cs](<src/WinKit/Services/DiskHealthService.cs>)；[SmartAttributeService.cs](<src/WinKit/Services/SmartAttributeService.cs>)；[SmartAttributeViewModel.cs](<src/WinKit/ViewModels/SmartAttributeViewModel.cs>)。

### F10 · 修正无锁结果、清理状态和驱动备份失败

Restart Manager 的零占用正常返回；锁检测只读；清理使用系统实际公共数据目录并保护路径边界；驱动导出非零退出失败且备份目录加 GUID；系统还原警告不会显示成成功。

位置：[FileLockService.cs](<src/WinKit/Services/FileLockService.cs>)；[SystemCleanService.cs](<src/WinKit/Services/SystemCleanService.cs>)；[DriverManagerService.cs](<src/WinKit/Services/DriverManagerService.cs>)；[SystemRestoreService.cs](<src/WinKit/Services/SystemRestoreService.cs>)。

### F11 · 修正网络状态和外部命令等待

Wi-Fi 断开不会被 connected 子串误判；按状态字段判断；DNS/netsh 设置等待预算；hosts、缓存及系统盘使用实际 Windows/系统路径。

位置：[NetworkDiagnosticService.cs](<src/WinKit/Services/NetworkDiagnosticService.cs>)；[SystemTweakService.cs](<src/WinKit/Services/SystemTweakService.cs>)。

### F12 · 服务操作与缓存清理按实际状态判断

sc 返回成功后仍确认目标状态；停服失败拒绝删缓存；保留原始服务状态，仅恢复原本运行的服务，并报告恢复失败；页面互斥；CBS 在 Installed 状态过滤后去重。

位置：[WindowsUpdateService.cs](<src/WinKit/Services/WindowsUpdateService.cs>)；[WindowsUpdateViewModel.cs](<src/WinKit/ViewModels/WindowsUpdateViewModel.cs>)。

### F13 · 保留未知状态、部分失败和正确事件分类

内存异常、Defender 无法确认等显示未知；防火墙服务启动类型不再冒充防火墙已启用；事件按 provider 分类、按时间排序；报告保留部分磁盘失败并正确转义 Markdown/HTML/换行。

位置：[SystemOverviewService.cs](<src/WinKit/Services/SystemOverviewService.cs>)；[EventLogService.cs](<src/WinKit/Services/EventLogService.cs>)；[HealthReportService.cs](<src/WinKit/Services/HealthReportService.cs>)。

### F14 · 修复历史顺序、空数据和取消处理

历史分片按小时和实际更新时间排列；空 Data、损坏 envelope/版本被计入跳过；脱敏导出保留实际 RDP 登录类型；修复已取消时不再启动进程；操作引导定位到对应页签，保存前归一化设置草稿。

位置：[DiagnosticHistoryStore.cs](<src/WinKit/Services/DiagnosticHistory/DiagnosticHistoryStore.cs>)；[RemediationModels.cs](<src/WinKit/Services/RemediationModels.cs>)；[DiagnosticsViewModel.cs](<src/WinKit/ViewModels/DiagnosticsViewModel.cs>)。

### F15 · IPC 显式拒绝 JSON null 字段

更新安装器协议校验使用可空安全的长度约束；9 种 null 消息通过真实管道帧回归，不再以 NullReferenceException 中断。

位置：[AppUpdateInstallerProtocol.cs](<src/WinKit/Services/AppUpdateInstallerProtocol.cs>)；[Program.cs](<tools/UpdateInstallerProbe/Program.cs>)。

### F16 · 修正自检误通过和错误环境说明

未知/多余参数返回 2；空托盘和空固定项不再被误判失败；补充 UI 配置回归和 CI 入口，修正 StartupProbe 触发范围、探针路径、说明和副作用；新增开发入口，移除重复忽略规则与无用常量。

位置：[Program.cs](<tools/Probe/Program.cs>)；[release.yml](<.github/workflows/release.yml>)；[package-variants.yml](<.github/workflows/package-variants.yml>)；[README.md](<README.md>)；[AGENTS.md](<AGENTS.md>)。

### F17 · 修正概览权限入口和诊断空选择的绑定错误

概览的四个 Window 祖先绑定明确指向 DataContext；诊断建议改用四个空安全文本属性，选择变更时发出通知。更新旧探针以验证现有分组、静音、过期证据及折叠明细合同；首轮真实 WPF 集成 133 项通过，本轮最终扩展为 890 项通过，两轮绑定错误均为 0。

位置：[OverviewView.xaml](<src/WinKit/Views/OverviewView.xaml>)；[DiagnosticsViewModel.cs](<src/WinKit/ViewModels/DiagnosticsViewModel.cs>)；[DiagnosticsView.xaml](<src/WinKit/Views/DiagnosticsView.xaml>)；[Program.cs](<tools/IntegrationProbe/Program.cs>)。

## 历史 R01–R45 验证结果

| 检查 | 结果 | 范围与依据 |
| --- | --- | --- |
| 最终 Release 构建 | 通过 | WinKit.slnx 与 IntegrationProbe 均为 0 警告、0 错误；最终产品构建 12.89 秒，集成探针构建 2.47 秒。 |
| 最终 WPF 集成 | 890 项通过 | 实际 Release DLL；0 失败、0 绑定错误，15 条布局记录；StartupGuard 生效、源/加载程序集 SHA-256 一致，真实用户设置哈希前后相同。 |
| 基础 Probe | 通过 | 完整 --selftest 无 SKIP；UI 设置 9、journal 46、原子恢复 17；故意抛错后的 GUID 文件/HKCU 清理及 CLI 错参退出码 2 检查通过。 |
| RegistryRemainingProbe | 55/55 | 三态、CLSID 服务器/元数据/父指纹、切页排队、严格服务状态、HKCU 覆盖、CLSID 去重及全局预算。注册表和服务动作均为内存边界替身。 |
| AppDataProbe / EnvironmentProbe | 123 / 153 | 准确软件身份、命令参数/来源、Scoop 范围、双流/继承管道预算、退出码、架构/版本、拒绝读和损坏配置；使用隔离或内存夹具。 |
| MonitorProbe / RemediationProbe | 35 组 156 / 15 组 876 | 不可读卷与身份变化、历史记录与导出预算、解密/结构损坏隔离、恢复列表诊断与取消。临时加密替身，不声称真实 DPAPI 验收。 |
| ResultsProbe | 通过 | 新文件安全夹具 18 项及原有 Top-K、内容比较、身份、注册表分类等检查全部通过；真实硬链接/连接点只在 GUID 夹具内部创建，回收分支不删除文件。 |
| ReportProbe / ProcessProbe | 18 组 / 103 项 | 报告新增 62 项断言；端口身份、完整评分、离线 COM 契约、输出限额/取消/超时；6/6 专用模拟 worker 已退出，不结束真实业务进程。 |
| UpdateProbe | 21/21 组 | 假 HTTP 与只读 EXE 夹具；其中新增偏好策略 3 组 58 项，覆盖未来时间、锁冲突重试、并发字段保留。未执行夹具 EXE。 |
| SecurityBackupMutationProbe / JournalPrewriteProbe | 29/29 / 40/40 | 默认 TEMP/TMP、系统 dotnet 宿主，假外部边界；GUID 夹具清理完毕，源码/目标程序集哈希核对一致。 |
| 有时限进程 / 工作区清理 | 3 场景 20 项 / 26/26 | 使用现有 PowerShell 7.6.10，不更改执行策略；成功/非零/超时、同一进程身份、精确文件授权清理与拒绝路径夹具。 |
| 先前保留结果 | 历史证据 | 首轮 UpdateInstaller 18 组 513 项、Exposure 85、npm 50、图标 9 帧与身份策略 21 项通过。未将其计为本轮最终 DLL 的重新验收。 |
| 静态及交付一致性 | 通过 | 16 份文档、156 处本地引用、101 个唯一本地目标全部存在；5/5 PowerShell AST 无语法错误；发布门槛、git diff --check 与 HTML 脚本语法检查通过。 |

历史本机 local 集成证据（以下 3 份均为忽略输出，未入库）：[integration-report.json](<tools/IntegrationProbe/artifacts/master-delivery/integration-report.json>)；构建日志：[product-build.log](<tools/IntegrationProbe/artifacts/master-delivery/product-build.log>)、[integration-build.log](<tools/IntegrationProbe/artifacts/master-delivery/integration-build.log>)。

- Release DLL SHA-256：`4A13C1CF825DA384D3E23FD64EAC45972AF7C3580A58E51610D2FA3736585224`
- Release DLL MVID：`c269015b-b4b8-49d8-9c65-6aae1cd198b8`
- 源/加载程序集一致：`true`；StartupGuard：`true`

其它历史本机 local 证据（以下 4 份均为忽略输出，未入库）：[latest-results.utf8.txt](<tools/RegistryRemainingProbe/artifacts/latest-results.utf8.txt>)；[report-probe.utf8.json](<tools/ReportProbe/artifacts/task19/report-probe.utf8.json>)；[selftest.log](<tools/Probe/artifacts/master-verified/selftest.log>)；[recovery-selftest.log](<tools/Probe/artifacts/master-verified/recovery-selftest.log>)。

## 输出清理

清理脚本默认仅盘点；执行需精确文件、用途和新清单。先核对 Git 跟踪状态、无重解析点、绝对路径、时间/大小/哈希，再记录每个结果；未递归删除目录、未改 ACL。

| 位置 | 已删除文件 | 逻辑字节 |
| --- | ---: | ---: |
| dist 中已核实副本/缓存 | 53 | 919,363,150 |
| .workbuddy 中已核实解包缓存 | 11 | 150,280,048 |
| 根目录空 -m | 1 | 0 |
| 合计 | 65 | 1,069,643,198 |

历史本机 local 清理证据（以下 3 个链接均为忽略输出，未入库）：[applied-20261130.json](<.workbuddy/workspace-cleanup/applied-20261130.json>)；前后盘点：[inventory-before-20261130.json](<.workbuddy/workspace-cleanup/inventory-before-20261130.json>)、[inventory-after-20261130.json](<.workbuddy/workspace-cleanup/inventory-after-20261130.json>)。唯一哈希包及元数据、所有 publish、其它工作树、更新夹具、审查补丁、日志、报告、截图及在用 bin/obj 继续保留。

## 验收边界

- 上述 R01–R45 验收记录截至实现提交 05cbd83 / 完成记录 5e5506f：当时仅完成本地合并和验证，尚未推送、打标签、创建 Release 或部署；随后已按要求推送，远端 CI 的后续问题与修订见下节。
- 最终 GUI 验收加载实际 Release DLL，通过系统 dotnet 启动并采用测试进程专用 TEMP/TMP；这不等于自包含单 EXE 的默认启动、提权、下载信誉/SmartScreen 或真实安装流程已经验收。
- 默认 apphost 在本工作区继承 Low 完整性，首轮发生 TEMP/HKCU 访问拒绝及 Restart Manager 错误 29；改用系统 dotnet 的对照结果已保留，未修改主机/用户 ACL、完整性策略、持久 TEMP 或安全策略来掩盖失败。
- 没有对真实软件执行安装/卸载、修改防火墙/服务/计划任务、真实用户恢复或系统还原；除专用 HKCU/文件夹具外，写入路径通过替身验证。真实硬件/权限、语言地区、DPAPI 和跨卷故障仍需对应环境的平台验收。
- 系统保护每卷状态及未可靠映射的厂商 SMART 寿命明确显示未知/原始值；数据缺失时报告不评分。重复与大文件自动回收均关闭，保留定位和人工核查入口。
- 恢复拒绝无法安全覆盖的 EFS、重解析点、多链接等目标；已验证受支持 ACL 的普通文件原子替换及共享冲突时保持原件，未覆盖 ReplaceFile 1176/1177 等罕见部分失败、不同 owner/group 的替换、恶意并发祖先连接点替换、所有文件系统与断电故障。
- 历史导出有固定输入/记录/时长预算并明确标记截断；OS 文件读取或 DPAPI 自身的阻塞不构成严格实时保证。

## 2026-12-01 · 远端 CI 后续（历史记录）

- `master` 的一次推送原先同时触发主工作流和变体打包；现在只有主工作流自动运行，变体工作流改为手动入口。分支/PR 检查会取消过期运行，标签发布采用串行保护；保留全部现有验收门槛，并为主构建设置 45 分钟上限。已推送的修订均已核实每个提交只有一次自动运行。
- 13 处 Actions 调用升级到已核实的 Node 24 版本；早期检查失败时，未生成的 smoke 日志/启动报告不再触发空产物上传。当时手动重跑已有标签会重新生成 Release 正文，彼时已在 README 明示；本轮 188 项已将重发改为保留正文、只替换附件，现行行为见 README。
- 实际失败并非重复推送冲突：Windows Server 2025 / .NET 10.0.15 下，`File.Replace` 对含 ADS、未受保护且无 AI 标记的旧式 DACL 目标新增了显式 ACE。日志证明创建 ADS 前后权限完全相同，变化发生在恢复阶段；没有放宽 ACE、owner/group 或继承标记断言来规避失败。
- 生产修复在创建暂存文件前及替换前只读检查目标 DACL；只要未受保护且无 AI 就拒绝，即使没有 ADS 或继承 ACE 也拒绝。不改原 ACL、不回退为原地覆盖。恢复专项增加完整 SDDL/flags（含 AI）、owner/group、原始 ACE、内容、ADS、创建时间和无暂存残留的拒绝断言；成功夹具只初始化自身新建的 GUID 文件为受支持的现代 ACL。
- 后续 CI 入口预检还修正两处探针契约：AppData 自启动仅在 dotnet 宿主下前置 DLL，apphost 直接接收模式参数，特殊字符逐项比较、输出上限及继承管道预算继续严格校验；Navigation 的菜单 ViewModel 与内部模型统一使用同一预编译产品程序集，避免链接源码跨程序集调用内部成员导致编译失败。AppData 默认环境三种宿主均通过 123 项；导航 26 项、报告 18 组、后续九个专项夹具及本修订的 WPF 集成均在本地通过。Navigation 默认 TEMP 访问拒绝仍单独保留，隔离夹具目录下的结果不替代默认环境验收。
- 此次边界不消除路径竞争，也未修复或验收 ReplaceFile 1176/1177 的罕见部分失败、不同 owner/group 的替换。这些仍需独立平台测试，不能从共享冲突用例推断所有失败都保留原件。最终远端状态以本次提交的 [Actions 运行](https://github.com/JourneyHua/WinKit/actions/workflows/release.yml) 为准；此前本地 890 项 GUI 结果属于上文交付基线，不充当本修订的验收结果。
- 补记（同日 c85a532、b787443）：普通 `master` 推送改为只构建框架依赖包（`FRAMEWORK_DEPENDENT_ONLY`），以 `UpdateProbe --preferences-only` 替代更新协议、替换事务和公开更新探针的构建/环境校验，并在界面夹具中验证框架依赖下载被拒绝；完整更新门槛此后只在 PR、标签与手动构建中运行，以 [release.yml](<.github/workflows/release.yml>) 为准。

## 后续入口

[README.md](<README.md>) 说明实际功能、验证和维护命令；[AGENTS.md](<AGENTS.md>) 记录构建入口与副作用边界；[集成探针说明](<tools/IntegrationProbe/README.md>) 说明实际 DLL 与 WPF 夹具契约；[release.yml](<.github/workflows/release.yml>) 是发布门槛依据。本记录保存历史 R01–R45 的仓库内审计结论，并在开头单列本轮 188 项修订状态；历史测试与本轮最终验证分别解读。历史交互页面由当时同一数据生成，项目记忆未改写。
