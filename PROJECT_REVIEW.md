# WinKit 项目审查

2026-11-30 · ux-principles-review · e244f84 · v1.15.0

已完成当前工作区审查，并落实 17 组确定性修复。另列 45 项待审事项：5 项 P1、30 项 P2、10 项 P3。原有未提交修改已保留；没有自动合并其它分支。

## 阅读范围

当前主工作区全部源码、界面、主题、探针入口和项目文档；不把缓存、生成二进制、其它工作树源码算成当前主程序。

| 范围 | 覆盖 |
| --- | --- |
| Services | 81 个 C# 文件 |
| ViewModels | 32 个 C# 文件 |
| Views | 65 个文件：31 组 XAML/behind 与 3 个通用对话框 |
| Core | 8 个 C# 文件 |
| 应用入口 | 4 个顶层 C#、App/MainWindow XAML、3 个主题、manifest 与 csproj |
| 构建与验证 | 16 个 C# Probe 项目、StartupProbe、19 个 PowerShell 脚本、构建脚本、4 个 CI 工作流、根文档及相关探针说明 |

本文的“全部”指当前项目源码、界面、相关脚本、项目配置与文档；生成二进制、构建缓存和其它工作树不作为本分支源码。静态阅读和隔离回归无法证明所有真实机器路径都正确。

## 已修复

### F01 · 防止合法但异常的 UI 配置导致启动失败

读取时归一化 null 导航集合、未知枚举、无穷大或无效尺寸；保留合法多显示器负坐标，不在读取时重写配置。

位置：[ThemeService.cs:63](<src/WinKit/Services/ThemeService.cs#L63>)；[UiSettingsChecks.cs:1](<tools/Probe/UiSettingsChecks.cs#L1>)。

### F02 · 修正表格密度与取消退出后的托盘行为

行高改用动态资源，现有行即时响应 30/34 切换且不累积 Style.BasedOn 链；关闭被取消后及时复位显式退出标记。

位置：[Controls.xaml:1](<src/WinKit/Themes/Controls.xaml#L1>)；[MainWindow.xaml.cs:1](<src/WinKit/MainWindow.xaml.cs#L1>)；[App.MotionSmoke.cs:76](<src/WinKit/App.MotionSmoke.cs#L76>)。

### F03 · 删除失败不再伪装成功

Reg.DeleteValue 对无法打开的键明确抛错；注册表体检及卸载残留清理改用 DeleteTreeOrThrow；文件关联/CLSID 扫描在跨 hive 时也严格遵守总上限。

位置：[Registry.cs:1](<src/WinKit/Core/Registry.cs#L1>)；[RegistryAuditService.cs:213](<src/WinKit/Services/RegistryAuditService.cs#L213>)；[AppManagerService.cs:603](<src/WinKit/Services/AppManagerService.cs#L603>)。

### F04 · 保护读取失败或类型异常的 PATH

拒绝把访问失败当成空 PATH 再覆盖；拒绝非文本值，正确释放读取句柄；托盘自启动设置也不会接管其它类型或其它程序的 Run 值。

位置：[EnvironmentService.cs:88](<src/WinKit/Services/EnvironmentService.cs#L88>)；[ResidentSettingsService.cs:1](<src/WinKit/Services/ResidentSettingsService.cs#L1>)。

### F05 · 修正卸载命令、目录归属和扫描深度

支持有空格的未加引号 EXE 路径和完整路径 msiexec /I→/X；路径前缀按目录边界匹配；真正限制递归深度；HKCU App Paths 优先；明确说明 Scoop -p 会清理 persist。

位置：[UninstallService.cs:88](<src/WinKit/Services/UninstallService.cs#L88>)；[InstalledSoftwareSnapshot.cs:147](<src/WinKit/Services/InstalledSoftwareSnapshot.cs#L147>)；[AppManagerViewModel.cs:703](<src/WinKit/ViewModels/AppManagerViewModel.cs#L703>)。

### F06 · 只有确认服务停止才允许继续删除

sc query 必须成功且字段明确为 STOPPED；查询失败、STOP_PENDING、未知或矛盾输出均不能继续删除服务登记；新增 30 项纯查询输出夹具已通过。

位置：[UninstallService.cs:162](<src/WinKit/Services/UninstallService.cs#L162>)；[UninstallCenterViewModel.cs:710](<src/WinKit/ViewModels/UninstallCenterViewModel.cs#L710>)。

### F07 · 保留操作失败和回滚失败两类错误

右键菜单启用/禁用失败时恢复原模型与真实 WPF 复选框；即使通知回调也抛异常仍保留原操作错误和回滚错误，并在 finally 恢复回调；10 项真实绑定/异常夹具已通过。

位置：[ContextMenuViewModel.cs:761](<src/WinKit/ViewModels/ContextMenuViewModel.cs#L761>)；[MenuModels.cs:96](<src/WinKit/Services/MenuModels.cs#L96>)；[tools/IntegrationProbe/Program.cs:242](<tools/IntegrationProbe/Program.cs#L242>)。

### F08 · 哈希失败不再被判为文件相同

无法读取明确显示 Unreadable；比较和去重保留磁盘根路径，跳过 reparse 路径、响应取消，正确释放枚举器并完整读取文件；大小阈值拒绝 NaN/无穷大。

位置：[DiffService.cs:1](<src/WinKit/Services/DiffService.cs#L1>)；[DuplicateFinderService.cs:1](<src/WinKit/Services/DuplicateFinderService.cs#L1>)；[DuplicateViewModel.cs:1](<src/WinKit/ViewModels/DuplicateViewModel.cs#L1>)。

### F09 · 停止按顺序猜测磁盘与 SMART 归属

只接受唯一的序列号/PNP 身份匹配；无法匹配、缺失指标、未知健康状态与 255 磨损值不会再生成乐观结论；ATA 属性最多解析 30 个槽。

位置：[DiskHealthService.cs:1](<src/WinKit/Services/DiskHealthService.cs#L1>)；[SmartAttributeService.cs:1](<src/WinKit/Services/SmartAttributeService.cs#L1>)；[SmartAttributeViewModel.cs:1](<src/WinKit/ViewModels/SmartAttributeViewModel.cs#L1>)。

### F10 · 修正无锁结果、清理状态和驱动备份失败

Restart Manager 的零占用正常返回；锁检测只读；清理使用系统实际公共数据目录并保护路径边界；驱动导出非零退出失败且备份目录加 GUID；系统还原警告不会显示成成功。

位置：[FileLockService.cs:1](<src/WinKit/Services/FileLockService.cs#L1>)；[SystemCleanService.cs:1](<src/WinKit/Services/SystemCleanService.cs#L1>)；[DriverManagerService.cs:314](<src/WinKit/Services/DriverManagerService.cs#L314>)；[SystemRestoreService.cs:1](<src/WinKit/Services/SystemRestoreService.cs#L1>)。

### F11 · 修正网络状态和外部命令等待

Wi-Fi 断开不会被 connected 子串误判；按状态字段判断；DNS/netsh 设置等待预算；hosts、缓存及系统盘使用实际 Windows/系统路径。

位置：[NetworkDiagnosticService.cs:1](<src/WinKit/Services/NetworkDiagnosticService.cs#L1>)；[SystemTweakService.cs:1](<src/WinKit/Services/SystemTweakService.cs#L1>)。

### F12 · 服务操作与缓存清理按实际状态判断

sc 返回成功后仍确认目标状态；停服失败拒绝删缓存；保留原始服务状态，仅恢复原本运行的服务，并报告恢复失败；页面互斥；CBS 在 Installed 状态过滤后去重。

位置：[WindowsUpdateService.cs:1](<src/WinKit/Services/WindowsUpdateService.cs#L1>)；[WindowsUpdateViewModel.cs:1](<src/WinKit/ViewModels/WindowsUpdateViewModel.cs#L1>)。

### F13 · 保留未知状态、部分失败和正确事件分类

内存异常、Defender 无法确认等显示未知；防火墙服务启动类型不再冒充防火墙已启用；事件按 provider 分类、按时间排序；报告保留部分磁盘失败并正确转义 Markdown/HTML/换行。

位置：[SystemOverviewService.cs:1](<src/WinKit/Services/SystemOverviewService.cs#L1>)；[EventLogService.cs:1](<src/WinKit/Services/EventLogService.cs#L1>)；[HealthReportService.cs:135](<src/WinKit/Services/HealthReportService.cs#L135>)。

### F14 · 修复历史顺序、空数据和取消处理

历史分片按小时和实际更新时间排列；空 Data、损坏 envelope/版本被计入跳过；脱敏导出保留实际 RDP 登录类型；修复已取消时不再启动进程；操作引导定位到对应页签，保存前归一化设置草稿。

位置：[DiagnosticHistoryStore.cs:79](<src/WinKit/Services/DiagnosticHistory/DiagnosticHistoryStore.cs#L79>)；[RemediationModels.cs:88](<src/WinKit/Services/RemediationModels.cs#L88>)；[DiagnosticsViewModel.cs:187](<src/WinKit/ViewModels/DiagnosticsViewModel.cs#L187>)；[DiagnosticsViewModel.cs:268](<src/WinKit/ViewModels/DiagnosticsViewModel.cs#L268>)。

### F15 · IPC 显式拒绝 JSON null 字段

更新安装器协议校验使用可空安全的长度约束；9 种 null 消息通过真实管道帧回归，不再以 NullReferenceException 中断。

位置：[AppUpdateInstallerProtocol.cs:73](<src/WinKit/Services/AppUpdateInstallerProtocol.cs#L73>)；[tools/UpdateInstallerProbe/Program.cs:94](<tools/UpdateInstallerProbe/Program.cs#L94>)。

### F16 · 修正自检误通过和错误环境说明

未知/多余参数返回 2；空托盘和空固定项不再被误判失败；补充 UI 配置回归和 CI 入口，修正 StartupProbe 触发范围、探针路径、说明和副作用；新增开发入口，移除重复忽略规则与无用常量。

位置：[tools/Probe/Program.cs:1](<tools/Probe/Program.cs#L1>)；[release.yml:1](<.github/workflows/release.yml#L1>)；[package-variants.yml:1](<.github/workflows/package-variants.yml#L1>)；[README.md:1](<README.md#L1>)；[AGENTS.md:1](<AGENTS.md#L1>)。

### F17 · 修正概览权限入口和诊断空选择的绑定错误

概览的四个 Window 祖先绑定明确指向 DataContext；诊断建议改用四个空安全文本属性，选择变更时发出通知。更新旧探针以验证现有分组、静音、过期证据及折叠明细合同，最终真实 WPF 集成 133 项通过且绑定错误为 0。

位置：[OverviewView.xaml:42](<src/WinKit/Views/OverviewView.xaml#L42>)；[DiagnosticsViewModel.cs:86](<src/WinKit/ViewModels/DiagnosticsViewModel.cs#L86>)；[DiagnosticsView.xaml:23](<src/WinKit/Views/DiagnosticsView.xaml#L23>)；[tools/IntegrationProbe/Program.cs:410](<tools/IntegrationProbe/Program.cs#L410>)。

## 验证结果

| 检查 | 结果 | 证据与范围 |
| --- | --- | --- |
| 完整构建 | 通过 | 最终冻结源码：dotnet build WinKit.slnx -c Release --nologo，0 警告 / 0 错误，21.43 秒。 |
| 基础 Probe --selftest | 通过 | system dotnet 托管当前 Release DLL，全部通过，跳过 0。 |
| UI 配置 / 撤销 | 通过 | 9 项配置检查；46 项撤销检查，专用 HKCU 夹具实际执行。 |
| 参数校验 | 通过 | 未知参数和多余参数退出码均为 2。 |
| Motion smoke | 通过 | 现有 DataGrid 行 30→34、Style 不变；中断、减少动画、布局稳定及虚拟化；亮暗截图。 |
| UpdateProbe / UpdateInstallerProbe | 通过（托管 DLL 路径） | 21/21；18/18 组、513 断言，含 9 种 null 帧。未执行真实更新。 |
| Monitor / Remediation / Exposure | 通过 | 31 组/133 断言；14 组/873 断言；85 项。 |
| AppData / Npm / Environment | 通过 | AppData 87 项（含 30 项服务状态解析）；Npm 50 项；Environment 127 项。 |
| Results / Process / Report | 通过 | Results 确定性文件与 SMART 夹具；Process 53 项；Report 10 组。 |
| Startup identity / 静态检查 | 通过 | 身份政策 21 项；PowerShell AST 19/19；文档链接 6/6；9 帧图标及 native icon load。 |
| IntegrationProbe | 通过 | 133 项通过，0 失败，0 绑定错误；14 项布局记录。Release 来源与加载 SHA-256/MVID 相同，用户 UiSettings 配置哈希保持不变。 |

最终集成检查加载了本次构建的相同程序集（来源和加载 SHA-256 / MVID 一致），133 项通过、0 失败、0 绑定错误，14 项布局记录；真实用户界面配置指纹未变化。

- [最终集成原始报告](<tools/IntegrationProbe/artifacts/audit-verified/integration-report.json>)
- [首次失败报告（保留，用于复核修复前后差异）](<tools/IntegrationProbe/artifacts/audit-final/integration-report.json>)
- [窄窗口合成夹具截图](<tools/IntegrationProbe/artifacts/audit-verified/overview-1024x680.png>)
- [动画与行高原始日志](<tools/IntegrationProbe/artifacts/audit-motion/motion.log>)

程序集 SHA-256：`58CD4B0C061862EC2F4D3E7DCFD10F091BD89DA9EAE3B541238500FC85241F94`；MVID：`306c5fbe-23e6-465c-a2b2-4482db22abaf`。

各专项探针在对应修改完成后执行；最终主项目和界面集成在全部产品代码冻结后执行。未因随后仅增加报告而重复运行整个测试集。

## 待审清单

P1：优先决定基线，或处理可能作用于错误对象及无法按时结束的路径。P2：功能正确性、可恢复性、状态准确性与响应问题。P3：较低优先级的策略、体验与清理候选。

### 索引

| 编号 | 优先级 | 模块 | 问题 |
| --- | --- | --- | --- |
| [R01](#r01) | P1 | 基线与交付 | 确认后续工作的主分支基线 |
| [R02](#r02) | P1 | 注册表与恢复 | 体检中的“不存在”证明不足，可能误删有效登记 |
| [R03](#r03) | P1 | 进程与系统 | 端口页仅凭旧 PID 结束进程 |
| [R04](#r04) | P1 | 应用与卸载 | winget 模糊名称匹配可能绑定错误软件 |
| [R05](#r05) | P1 | 外部命令 | 通用命令执行器的超时不覆盖输出读取 |
| [R06](#r06) | P2 | 应用与卸载 | winget 普通非零退出被当作正常空结果 |
| [R07](#r07) | P2 | 应用与卸载 | Scoop 的 cmd 启动契约需要验证 |
| [R08](#r08) | P2 | 应用与卸载 | Scoop 安装根与用户/全局范围没有完整进入身份 |
| [R09](#r09) | P2 | 应用与卸载 | 安装/更新失败后的自动降级可能改变用户动作 |
| [R10](#r10) | P2 | 应用与卸载 | 动态命令参数和软件源承诺不一致 |
| [R11](#r11) | P2 | 注册表与恢复 | 卸载检查把拒绝读取视为登记消失 |
| [R12](#r12) | P2 | 应用与卸载 | Windows App Runtime 架构标签可能不准确 |
| [R13](#r13) | P2 | 交互反馈 | 打开工具或系统页面失败仍显示成功 |
| [R14](#r14) | P2 | 监测与诊断 | 磁盘读取失败可能让低空间告警错误解除 |
| [R15](#r15) | P2 | 监测与诊断 | 单个恢复记录损坏会隐藏其余有效记录 |
| [R16](#r16) | P2 | 监测与诊断 | 历史告警列表丢失事件状态和事件时间 |
| [R17](#r17) | P2 | 性能 | 历史导出长时间持有监测共享锁 |
| [R18](#r18) | P2 | 监测与诊断 | 历史解密后的内部记录仍缺少结构校验 |
| [R19](#r19) | P2 | 系统状态 | 系统还原启用状态缺少明确证据 |
| [R20](#r20) | P2 | 文件分析 | 目录比较缺少扫描覆盖度 |
| [R21](#r21) | P2 | 文件与系统 | 清理扫描丢失跳过数量 |
| [R22](#r22) | P2 | 文件分析 | 重复文件校验与回收之间仍有竞争窗口 |
| [R23](#r23) | P2 | 文件分析 | 硬链接会夸大可节省空间 |
| [R24](#r24) | P2 | 磁盘健康 | 厂商 SMART 属性的寿命百分比仍有假设 |
| [R25](#r25) | P2 | 系统报告 | 事件先截取前十组可能漏掉低频严重故障 |
| [R26](#r26) | P2 | 性能 | 健康报告的取消不覆盖单项同步采集 |
| [R27](#r27) | P2 | Windows 更新 | COM 历史回退不保证离线或按时返回 |
| [R28](#r28) | P2 | 交互反馈 | 服务页加载中切换任务子页会丢失加载请求 |
| [R29](#r29) | P2 | 系统状态 | 启动服务管理器仍会把查询失败当已停止 |
| [R30](#r30) | P2 | 资源管理器 | 默认关联的选择来源与 ProgID 定义来源混在一起 |
| [R31](#r31) | P2 | 资源管理器 | 此电脑节点按显示名去重会合并不同身份 |
| [R32](#r32) | P2 | 性能 | 策略扫描仍未在达到上限后停止全部遍历 |
| [R33](#r33) | P2 | 基线与交付 | 打包脚本等待 GUI 没有截止时间 |
| [R34](#r34) | P2 | 注册表与恢复 | 恢复文件时直接覆盖目标，未使用原子替换 |
| [R35](#r35) | P2 | 注册表与恢复 | 备份目录读取失败与空目录无法区分 |
| [R36](#r36) | P3 | 应用更新 | 未来时间戳会长时间抑制自动检查 |
| [R37](#r37) | P3 | 应用更新 | 偏好文件锁冲突没有短暂重试 |
| [R38](#r38) | P3 | 文件分析 | 改变去重筛选条件后旧结果没有过期标记 |
| [R39](#r39) | P3 | 环境变量 | 自定义开发路径/目标配置缺少完整语义验证 |
| [R40](#r40) | P3 | 应用与卸载 | 版本按字符串排序会选错最新版 |
| [R41](#r41) | P3 | 交互反馈 | 配置导出对“覆盖”的 UI 承诺不一致 |
| [R42](#r42) | P3 | 系统报告 | 采集覆盖不足时仍可能得到 100/A |
| [R43](#r43) | P3 | 探针与文档 | 基础自检异常时部分测试夹具可能遗留 |
| [R44](#r44) | P3 | 冗余候选 | 三个无调用辅助方法值得统一移除或补合同 |
| [R45](#r45) | P3 | 本地产物 | 大型输出和零字节文件应按用途清理 |

<a id="r01"></a>

### R01 · P1 · 确认后续工作的主分支基线

模块：基线与交付。

触发条件：当前 ux-principles-review 为 e244f84 / v1.15.0；origin/master 和干净的 ux-consistent-actions 工作树为 44e55b7 / v1.17.0，领先 5 个提交，涉及 109 个文件。

证据与影响：本轮按当前分支修复，既有未提交修改已保留；直接合并可能引入大量未在本轮验收的行为。

建议：选择继续维护当前分支还是将补丁移植到 v1.17.0；先比较差异、建立独立集成分支再验收。

位置：[README.md:1](<README.md#L1>)。

<a id="r02"></a>

### R02 · P1 · 体检中的“不存在”证明不足，可能误删有效登记

模块：注册表与恢复。

触发条件：File.Exists/Directory.Exists 会把拒绝访问及其它无法确认情况返回 false；LocalServer32 带参数和相对 DLL 名也会被当作文件路径。

证据与影响：CLSID 条目可被标为 Safe/CanRemove=true，并删除整个 CLSID；启动、卸载登记及 PATH 也复用不充分的存在性判断。

建议：先建存在/缺失/未知模型；正确解析命令和 DLL 搜索语义，未知禁止删除；核对同一 CLSID 所有 server/元数据，并以隔离夹具覆盖参数、相对路径与拒绝访问。

位置：[RegistryAuditService.cs:87](<src/WinKit/Services/RegistryAuditService.cs#L87>)；[RegistryAuditService.cs:318](<src/WinKit/Services/RegistryAuditService.cs#L318>)；[RegistryAuditService.cs:429](<src/WinKit/Services/RegistryAuditService.cs#L429>)。

<a id="r03"></a>

### R03 · P1 · 端口页仅凭旧 PID 结束进程

模块：进程与系统。

触发条件：列表和确认框之间 PID 可能被复用；条目未存进程创建时间，CanKill 主要判断 PID>4。

证据与影响：执行直接 GetProcessById(item.Pid).Kill(true)，可能结束替代进程，也未明确拒绝当前应用自身。

建议：扫描时记录创建时间与身份，执行前通过同一进程句柄复核；拒绝自身，无法证明身份则中止并刷新。

位置：[SystemTweakViewModel.cs:249](<src/WinKit/ViewModels/SystemTweakViewModel.cs#L249>)；[SystemTweakService.cs:42](<src/WinKit/Services/SystemTweakService.cs#L42>)。

<a id="r04"></a>

### R04 · P1 · winget 模糊名称匹配可能绑定错误软件

模块：应用与卸载。

触发条件：精确名称和 PackageFullName 未匹配时使用双向 Contains。

证据与影响：例如 Git 与 GitHub Desktop 可能被视为同一项，错误 WingetId 会继续用于更新动作。

建议：优先可信包身份；不确定匹配保留为独立 winget 行，由用户核对；增加同名、包含名和不同 publisher 夹具。

位置：[AppManagerService.cs:376](<src/WinKit/Services/AppManagerService.cs#L376>)。

<a id="r05"></a>

### R05 · P1 · 通用命令执行器的超时不覆盖输出读取

模块：外部命令。

触发条件：WaitForExitAsync 有超时，但超时/正常退出路径均继续无期限 await ReadToEndAsync；输出也未设大小上限。

证据与影响：子进程继承管道、进程树结束失败或持续输出时仍可能挂住或消耗大量内存；同步 UI 调用方会被一并阻塞。

建议：为进程、输出和清理设置同一总预算，限制捕获量并关闭句柄；保持 ConfigureAwait(false)，用继承管道子进程和超大输出夹具验证。

位置：[AppManagerService.cs:681](<src/WinKit/Services/AppManagerService.cs#L681>)。

<a id="r06"></a>

### R06 · P2 · winget 普通非零退出被当作正常空结果

模块：应用与卸载。

触发条件：仅 exitCode==-1 被当失败，其他非零返回仍解析 stdout。

证据与影响：随后清除旧版本/包 ID 并返回 Error=null，网络或源错误可表现为没有可更新软件。

建议：分类已知退出码；失败保留旧结果并标过期，显示真实错误。

位置：[AppManagerService.cs:308](<src/WinKit/Services/AppManagerService.cs#L308>)。

<a id="r07"></a>

### R07 · P2 · Scoop 的 cmd 启动契约需要验证

模块：应用与卸载。

触发条件：部分路径直接启动 scoop.cmd，却设置 UseShellExecute=false。

证据与影响：Windows 批处理通常需要命令解释器；当前夹具没有覆盖真实批处理的参数与特殊字符语义。

建议：采用受控 cmd/PowerShell 调用并统一参数编码；用独立临时 .cmd 覆盖空格、引号及元字符，避免真实安装。

位置：[ScoopService.cs:198](<src/WinKit/Services/ScoopService.cs#L198>)；[AppManagerService.cs:670](<src/WinKit/Services/AppManagerService.cs#L670>)。

<a id="r08"></a>

### R08 · P2 · Scoop 安装根与用户/全局范围没有完整进入身份

模块：应用与卸载。

触发条件：只取首个候选根，动作未完整带 --global，也未完整支持自定义 SCOOP 路径。

证据与影响：同名全局/用户包可能选错目标或显示不完整。

建议：以根目录、包名和作用域作为身份，扫描和动作保持一致，再补多根夹具。

位置：[ScoopService.cs:36](<src/WinKit/Services/ScoopService.cs#L36>)；[AppManagerService.cs:465](<src/WinKit/Services/AppManagerService.cs#L465>)；[AppManagerViewModel.cs:714](<src/WinKit/ViewModels/AppManagerViewModel.cs#L714>)。

<a id="r09"></a>

### R09 · P2 · 安装/更新失败后的自动降级可能改变用户动作

模块：应用与卸载。

触发条件：stdout 的成功字样可能盖过非零退出；失败后可能切交互方式或从 upgrade 变成 install。

证据与影响：失败原因没有先分类，重试可能执行与最初不同的动作。

建议：先以退出状态和可信错误分类结果；仅在有明确契约的情况下改变交互方式或安装动作，并向用户说明。

位置：[AppManagerService.cs:478](<src/WinKit/Services/AppManagerService.cs#L478>)；[RuntimeCheckService.cs:426](<src/WinKit/Services/RuntimeCheckService.cs#L426>)；[SystemToolCatalogService.cs:457](<src/WinKit/Services/SystemToolCatalogService.cs#L457>)。

<a id="r10"></a>

### R10 · P2 · 动态命令参数和软件源承诺不一致

模块：应用与卸载。

触发条件：部分包名/选择器手工拼接引号，声称官方源的动作未固定 --source winget。

证据与影响：特殊字符和其它已配置源会影响实际选择。

建议：统一 ArgumentList/解释器参数合同，明确限定源或修正文案；补特殊字符与多源夹具。

位置：[AppManagerService.cs:478](<src/WinKit/Services/AppManagerService.cs#L478>)；[RuntimeCheckService.cs:426](<src/WinKit/Services/RuntimeCheckService.cs#L426>)；[AppManagerView.xaml:255](<src/WinKit/Views/AppManagerView.xaml#L255>)。

<a id="r11"></a>

### R11 · P2 · 卸载检查把拒绝读取视为登记消失

模块：注册表与恢复。

触发条件：用 !Reg.Exists 判定卸载已完成。

证据与影响：Reg.Exists 无法表达 Denied，访问失败可能触发过早的后续清理。

建议：改用三态读取，未知显示无法确认并禁止依赖“已卸载”的动作。

位置：[AppManagerViewModel.cs:810](<src/WinKit/ViewModels/AppManagerViewModel.cs#L810>)。

<a id="r12"></a>

### R12 · P2 · Windows App Runtime 架构标签可能不准确

模块：应用与卸载。

触发条件：收集所有架构但统一标 x64。

证据与影响：x86/ARM64 项可能被展示成满足 x64 依赖。

建议：读取包架构并按检测目标筛选，保留其它架构为独立结果。

位置：[RuntimeCheckService.cs:349](<src/WinKit/Services/RuntimeCheckService.cs#L349>)。

<a id="r13"></a>

### R13 · P2 · 打开工具或系统页面失败仍显示成功

模块：交互反馈。

触发条件：Native.OpenPath 吞异常并返回 false，多个调用者仅依赖 catch 或直接忽略 bool。

证据与影响：默认应用设置、hosts/快捷入口或系统工具可能没有打开，但状态仍声称成功。

建议：传回并检查结果，失败时显示错误；用注入启动器验证成功与失败。

位置：[SystemToolCatalogService.cs:489](<src/WinKit/Services/SystemToolCatalogService.cs#L489>)；[FileAssocService.cs:130](<src/WinKit/Services/FileAssocService.cs#L130>)；[SystemTweakViewModel.cs:332](<src/WinKit/ViewModels/SystemTweakViewModel.cs#L332>)。

<a id="r14"></a>

### R14 · P2 · 磁盘读取失败可能让低空间告警错误解除

模块：监测与诊断。

触发条件：无法读取的卷从采样列表省略；规则只评估返回的卷，MetricUnknown 未覆盖磁盘。

证据与影响：上一轮磁盘告警可能因本轮缺样被当作 Resolved。

建议：建立稳定卷身份和逐卷未知状态；缺样保留旧告警并标过期，恢复需有足够的新证据。

位置：[MonitoringWindowsCollector.cs:105](<src/WinKit/Services/Monitoring/MonitoringWindowsCollector.cs#L105>)；[AnomalyRuleEngine.cs:131](<src/WinKit/Services/Anomaly/AnomalyRuleEngine.cs#L131>)；[AnomalyRuleEngine.cs:219](<src/WinKit/Services/Anomaly/AnomalyRuleEngine.cs#L219>)。

<a id="r15"></a>

### R15 · P2 · 单个恢复记录损坏会隐藏其余有效记录

模块：监测与诊断。

触发条件：Load 对解密、JSON 和身份错误逐项抛异常，中止整个加载。

证据与影响：一个坏 .record 使有效恢复记录也无法展示。

建议：逐记录验证、保留可用记录并单列错误计数；禁止静默丢弃恢复能力。

位置：[RemediationStorage.cs:65](<src/WinKit/Services/RemediationStorage.cs#L65>)。

<a id="r16"></a>

### R16 · P2 · 历史告警列表丢失事件状态和事件时间

模块：监测与诊断。

触发条件：ReadRecentAlerts 只返回 record.Alert，丢弃 Observed/Resolved 和 record.Time。

证据与影响：同一告警的出现/解除记录看起来重复，用户无法还原事件过程。

建议：返回历史事件模型，区分观察与解除，并按事件时间展示。

位置：[DiagnosticHistoryStore.cs:85](<src/WinKit/Services/DiagnosticHistory/DiagnosticHistoryStore.cs#L85>)。

<a id="r17"></a>

### R17 · P2 · 历史导出长时间持有监测共享锁

模块：性能。

触发条件：ExportRedacted 在整个读取、解密和输出期间持有 _gate，容量可达 256 MiB。

证据与影响：导出期间监测追加、清理和其它同锁操作会等待。

建议：锁内只生成安全的段快照，锁外进行有预算的导出，设计追加/清理并发合同。

位置：[DiagnosticHistoryStore.cs:105](<src/WinKit/Services/DiagnosticHistory/DiagnosticHistoryStore.cs#L105>)。

<a id="r18"></a>

### R18 · P2 · 历史解密后的内部记录仍缺少结构校验

模块：监测与诊断。

触发条件：外层 envelope 已修复；内层 Alert:null、null 集合/元素仍可穿过反序列化；超大段会中止整次读取。

证据与影响：读取或脱敏导出可能再次崩溃，单段损坏影响其它段。

建议：逐记录做 schema 校验并计入跳过；超大/损坏段隔离报告，保留可用结果。

位置：[DiagnosticHistoryStore.cs:181](<src/WinKit/Services/DiagnosticHistory/DiagnosticHistoryStore.cs#L181>)；[DiagnosticHistoryStore.cs:197](<src/WinKit/Services/DiagnosticHistory/DiagnosticHistoryStore.cs#L197>)。

<a id="r19"></a>

### R19 · P2 · 系统还原启用状态缺少明确证据

模块：系统状态。

触发条件：缺失 DisableSR 被当成已启用，未核对各卷实际状态，WMI 失败被弱化。

证据与影响：页面可能乐观显示开启或空还原点，而真实状态未知。

建议：分离策略、卷配置和还原点采集结果，无法读取时显示未知及错误。

位置：[SystemRestoreService.cs:56](<src/WinKit/Services/SystemRestoreService.cs#L56>)；[SystemRestoreService.cs:100](<src/WinKit/Services/SystemRestoreService.cs#L100>)。

<a id="r20"></a>

### R20 · P2 · 目录比较缺少扫描覆盖度

模块：文件分析。

触发条件：扫描跳过无权限、reparse 和部分系统项，但未汇总排除项。

证据与影响：已读文件相同可能被理解为整个目录完全一致。

建议：结果附带已扫/跳过/失败计数；有缺口时只声明已比较部分一致。

位置：[DiffService.cs:251](<src/WinKit/Services/DiffService.cs#L251>)。

<a id="r21"></a>

### R21 · P2 · 清理扫描丢失跳过数量

模块：文件与系统。

触发条件：扫描层的 Skipped 信息没有完整进入页面结果。

证据与影响：无法访问的区域可能显示 0 字节，掩盖覆盖不足。

建议：保留并展示无法读取的路径/计数，区分已扫描为空与未能扫描。

位置：[SystemCleanService.cs:255](<src/WinKit/Services/SystemCleanService.cs#L255>)。

<a id="r22"></a>

### R22 · P2 · 重复文件校验与回收之间仍有竞争窗口

模块：文件分析。

触发条件：核对内容的句柄在交给 Shell 回收前释放。

证据与影响：其它进程可在校验后替换目标；现有回归已覆盖校验时变化，未封闭最终操作窗口。

建议：研究可保持身份约束的删除/回收接口；以文件 ID 和安全句柄复核，并评估回收站语义。

位置：[DuplicateFinderService.cs:337](<src/WinKit/Services/DuplicateFinderService.cs#L337>)。

<a id="r23"></a>

### R23 · P2 · 硬链接会夸大可节省空间

模块：文件分析。

触发条件：相同底层文件的多个硬链接按独立副本统计。

证据与影响：预计可释放空间可能高于实际，选择保留副本的逻辑也缺少物理身份信息。

建议：增加卷 ID/文件 ID 去重，明确逻辑重复与实际占用估计。

位置：[DuplicateFinderService.cs:87](<src/WinKit/Services/DuplicateFinderService.cs#L87>)。

<a id="r24"></a>

### R24 · P2 · 厂商 SMART 属性的寿命百分比仍有假设

模块：磁盘健康。

触发条件：173/177/231/233 等属性的 normalized value 仍可能被当作剩余百分比。

证据与影响：不同厂商/型号含义不统一；身份匹配修复不能证明这个换算正确。

建议：仅对可信型号映射显示寿命，其他情况展示原始值与未知。

位置：[SmartAttributeService.cs:252](<src/WinKit/Services/SmartAttributeService.cs#L252>)。

<a id="r25"></a>

### R25 · P2 · 事件先截取前十组可能漏掉低频严重故障

模块：系统报告。

触发条件：按次数排序后 Take(10)，之后才进入严重级别/扣分。

证据与影响：第 11 组及以后即使严重也不影响摘要和评分。

建议：对全部分组统计严重性与分数，再限制展示数量。

位置：[EventLogService.cs:54](<src/WinKit/Services/EventLogService.cs#L54>)；[HealthReportService.cs:171](<src/WinKit/Services/HealthReportService.cs#L171>)。

<a id="r26"></a>

### R26 · P2 · 健康报告的取消不覆盖单项同步采集

模块：性能。

触发条件：取消令牌只在阶段之间检查，系统概览等同步读取本身可能长时间阻塞。

证据与影响：某采集器卡住时用户取消仍不能及时完成。

建议：给采集器单独预算、取消和部分结果模型，避免只在外层丢弃仍运行的 Task。

位置：[HealthReportService.cs:53](<src/WinKit/Services/HealthReportService.cs#L53>)；[HealthReportService.cs:93](<src/WinKit/Services/HealthReportService.cs#L93>)。

<a id="r27"></a>

### R27 · P2 · COM 历史回退不保证离线或按时返回

模块：Windows 更新。

触发条件：回退查询 IsInstalled=1，但没有 Online=false 或明确预算。

证据与影响：安装状态过滤并不等于离线；页面可能长期等待。

建议：明确在线/离线合同并给 COM 采集建立可清理预算；参考 Microsoft 的 IUpdateSearcher.Online 说明。

位置：[WindowsUpdateService.cs:226](<src/WinKit/Services/WindowsUpdateService.cs#L226>)；[WindowsUpdateViewModel.cs:114](<src/WinKit/ViewModels/WindowsUpdateViewModel.cs#L114>)。

参考：[Microsoft IUpdateSearcher.Online 协议说明](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-uamg/86ef745a-c8bd-4285-9859-9467b9677bb0)。

<a id="r28"></a>

### R28 · P2 · 服务页加载中切换任务子页会丢失加载请求

模块：交互反馈。

触发条件：SubView 已改变，但 LoadTasksAsync 因 IsBusy 直接返回。

证据与影响：旧加载结束后不补目标页，任务空表可能停留直到用户再次切页或刷新。

建议：记录最后请求并在当前加载完成后执行，或把子页加载状态分离。

位置：[StartupServiceViewModel.cs:78](<src/WinKit/ViewModels/StartupServiceViewModel.cs#L78>)；[StartupServiceViewModel.cs:190](<src/WinKit/ViewModels/StartupServiceViewModel.cs#L190>)；[StartupServiceView.xaml:35](<src/WinKit/Views/StartupServiceView.xaml#L35>)。

<a id="r29"></a>

### R29 · P2 · 启动服务管理器仍会把查询失败当已停止

模块：系统状态。

触发条件：sc query 忽略退出码/stderr，空 stdout 形成空 runningSet；start/stop 返回 0 后直接更新 IsRunning。

证据与影响：列表读取失败可显示全停止；过渡状态可能显示成操作已经完成。

建议：查询失败明确显示未知/错误；操作后按 SCM 状态复核。此项与已修复的卸载服务删除检查是不同调用路径。

位置：[StartupServiceManager.cs:310](<src/WinKit/Services/StartupServiceManager.cs#L310>)；[StartupServiceManager.cs:371](<src/WinKit/Services/StartupServiceManager.cs#L371>)；[StartupServiceManager.cs:400](<src/WinKit/Services/StartupServiceManager.cs#L400>)。

<a id="r30"></a>

### R30 · P2 · 默认关联的选择来源与 ProgID 定义来源混在一起

模块：资源管理器。

触发条件：UserChoice 源为 HKCU，随后也只用 HKCU 读取 ProgID 定义。

证据与影响：定义仅在 HKLM 的有效默认程序会缺少名称、命令和图标。

建议：分离用户选择来源与定义解析；定义按 HKCU 优先、HKLM 回退。

位置：[FileAssocService.cs:67](<src/WinKit/Services/FileAssocService.cs#L67>)；[FileAssocService.cs:95](<src/WinKit/Services/FileAssocService.cs#L95>)。

<a id="r31"></a>

### R31 · P2 · 此电脑节点按显示名去重会合并不同身份

模块：资源管理器。

触发条件：不同 CLSID 同名时只留首项；备份节点也参与该去重。

证据与影响：独立节点或可恢复节点可能被活跃同名项遮掉。

建议：按 CLSID 聚合身份，仅对已知系统别名做明确映射。

位置：[ThisPcService.cs:130](<src/WinKit/Services/ThisPcService.cs#L130>)；[ThisPcService.cs:155](<src/WinKit/Services/ThisPcService.cs#L155>)。

<a id="r32"></a>

### R32 · P2 · 策略扫描仍未在达到上限后停止全部遍历

模块：性能。

触发条件：LoadPolicies 在单个递归分支返回后仍遍历其它子键/hive，且未设置 Truncated。

证据与影响：扫描上限不等于总工作量上限，结果也没有完整性提示。

建议：将全局预算/截断状态贯穿递归，达到上限即停止其它分支；补多 hive、多子树夹具。

位置：[RegistryAuditService.cs:352](<src/WinKit/Services/RegistryAuditService.cs#L352>)。

<a id="r33"></a>

### R33 · P2 · 打包脚本等待 GUI 没有截止时间

模块：基线与交付。

触发条件：motion smoke 的 Start-Process -Wait 没有超时。

证据与影响：异常弹窗或 UI 挂起会让打包流水线无限等待。

建议：为已记录身份的子进程建立截止时间、错误日志和只清理自身进程的路径。

位置：[build-variants.ps1:59](<build-variants.ps1#L59>)。

<a id="r34"></a>

### R34 · P2 · 恢复文件时直接覆盖目标，未使用原子替换

模块：注册表与恢复。

触发条件：RestoreFile 使用 File.WriteAllBytes 直接写目标；快照保存本身已是临时文件替换。

证据与影响：磁盘写入或进程中断可能留下部分目标文件；保留快照支持重试，但中断时目标不是完整旧版/新版。

建议：研究同目录写临时文件、刷盘和原子替换，并明确 ACL、ADS、链接与特殊文件语义后再改恢复策略。

位置：[Snapshots.cs:329](<src/WinKit/Core/Snapshots.cs#L329>)。

<a id="r35"></a>

### R35 · P2 · 备份目录读取失败与空目录无法区分

模块：注册表与恢复。

触发条件：ListBackups 捕获所有异常后返回空列表。

证据与影响：无权限或 I/O 故障时页面会看似没有备份，影响恢复判断。

建议：返回可用记录加明确读取错误，避免以空集合隐藏故障。

位置：[Snapshots.cs:719](<src/WinKit/Core/Snapshots.cs#L719>)。

<a id="r36"></a>

### R36 · P3 · 未来时间戳会长时间抑制自动检查

模块：应用更新。

触发条件：LastCheck 在未来时，现有节流策略会继续等待至未来时间后 24 小时；已有夹具把此行为作为合同。

证据与影响：时钟回拨或配置迁移会导致很久不检查更新。

建议：由产品确定未来时间容差/归一化政策，再同步实现与测试。

位置：[AppUpdatePreferences.cs:69](<src/WinKit/Services/AppUpdatePreferences.cs#L69>)。

<a id="r37"></a>

### R37 · P3 · 偏好文件锁冲突没有短暂重试

模块：应用更新。

触发条件：并发实例持有文件锁时立即失败。

证据与影响：用户可能偶发看到无法保存更新偏好。

建议：如需支持多实例写入，增加有界退避和冲突合并；否则明确单实例合同。

位置：[AppUpdatePreferences.cs:75](<src/WinKit/Services/AppUpdatePreferences.cs#L75>)。

<a id="r38"></a>

### R38 · P3 · 改变去重筛选条件后旧结果没有过期标记

模块：文件分析。

触发条件：最小大小或隐藏文件条件改变后仍保留上次扫描结果。

证据与影响：用户可能把旧结果理解为当前条件所得。

建议：提示条件已变更、结果待重新扫描，或记录每份结果对应条件。

位置：[DuplicateViewModel.cs:98](<src/WinKit/ViewModels/DuplicateViewModel.cs#L98>)。

<a id="r39"></a>

### R39 · P3 · 自定义开发路径/目标配置缺少完整语义验证

模块：环境变量。

触发条件：JSON 数组中的 null 元素或重复 ID 未在 Load 明确拒绝。

证据与影响：后续访问可空引用失败，重复 ID 可能路由到错误项。

建议：逐项验证并显示损坏条目，保留原配置，不直接覆盖。

位置：[DevelopmentPathRegistry.cs:16](<src/WinKit/Services/Development/DevelopmentPathRegistry.cs#L16>)；[EnvironmentTargetService.cs:18](<src/WinKit/Services/Development/EnvironmentTargetService.cs#L18>)。

<a id="r40"></a>

### R40 · P3 · 版本按字符串排序会选错最新版

模块：应用与卸载。

触发条件：词法排序会把 8.0.9 排在 8.0.10 前。

证据与影响：已安装版本摘要可能选到较旧项。

建议：按 Version/语义版本解析，保留无法解析版本的明确回退策略。

位置：[RuntimeCheckService.cs:185](<src/WinKit/Services/RuntimeCheckService.cs#L185>)；[RuntimeCheckService.cs:360](<src/WinKit/Services/RuntimeCheckService.cs#L360>)。

<a id="r41"></a>

### R41 · P3 · 配置导出对“覆盖”的 UI 承诺不一致

模块：交互反馈。

触发条件：保存对话框允许选已有路径，但服务的经过测试合同是 CreateNew。

证据与影响：确认覆盖后仍会失败。

建议：保留安全的 CreateNew，调整 UI 为选择新文件名；若要允许覆盖则另设明确合同。

位置：[EnvironmentManagerViewModel.cs:1](<src/WinKit/ViewModels/EnvironmentManagerViewModel.cs#L1>)；[DevelopmentAgentConfigService.cs:1](<src/WinKit/Services/Development/DevelopmentAgentConfigService.cs#L1>)。

<a id="r42"></a>

### R42 · P3 · 采集覆盖不足时仍可能得到 100/A

模块：系统报告。

触发条件：仅 bad/warn 扣分，未知与不可用项不参与覆盖度。

证据与影响：大量数据未采集的报告可能看起来满分。

建议：产品决定展示覆盖率、无法评分或条件化等级，避免把缺证据当健康。

位置：[HealthReportService.cs:77](<src/WinKit/Services/HealthReportService.cs#L77>)。

<a id="r43"></a>

### R43 · P3 · 基础自检异常时部分测试夹具可能遗留

模块：探针与文档。

触发条件：注册表写入测试段未整体放在 finally 清理范围内。

证据与影响：中途异常可遗留 GUID 测试键、lnk 和备份；正常路径会清理。

建议：把专用夹具生命周期包入 finally，保留身份检查；不要扩大删除范围。

位置：[tools/Probe/Program.cs:254](<tools/Probe/Program.cs#L254>)。

<a id="r44"></a>

### R44 · P3 · 三个无调用辅助方法值得统一移除或补合同

模块：冗余候选。

触发条件：当前主分支代码/探针搜索未发现 NotifyFolderChanged、DecodeOem、AtomicMove 的调用。

证据与影响：NotifyFolderChanged 忽略 folder，DecodeOem 的 GetEncoding(0) 在现代 .NET 并非 OEM；保留易误用入口没有明显收益。

建议：先核对较新工作树和外部消费者，再删除方法及专属 P/Invoke，或给真实需求建立明确测试。

位置：[Native.cs:34](<src/WinKit/Core/Native.cs#L34>)；[Shortcuts.cs:225](<src/WinKit/Core/Shortcuts.cs#L225>)；[AppUpdateInstallerNative.cs:337](<src/WinKit/Services/AppUpdateInstallerNative.cs#L337>)。

<a id="r45"></a>

### R45 · P3 · 大型输出和零字节文件应按用途清理

模块：本地产物。

触发条件：盘点时 dist 2,484,304,909 B；publish 339,527,261 B；.agents 256,722,986 B；.workbuddy 158,685,245 B；根目录另有 -m 零字节文件和 3,557 B 日志。

证据与影响：合计约 3.02 GiB，包含独立工作树与可能的发布/恢复证据，不能按名字全部删除。

建议：先保留唯一发布物、当前工作树和本轮证据，再清理可再生成产物；本轮只盘点，未删除这些既存文件。

位置：[.gitignore:1](<.gitignore#L1>)。

## 环境与未验收边界

- 首轮仓库 apphost 运行在继承的 Low integrity 下：默认 TEMP 创建失败、HKCU 写入被拒绝，安装器 RmStartSession Win32Exception(29): The system cannot write to the specified device.；不把这些失败删掉或写成通过。
- 没有调整 ACL、令牌、安全策略或用户持久 TEMP。后续以普通 system dotnet 托管同一 DLL、仅为测试进程设置工作区夹具 TEMP/TMP，通过托管逻辑和隔离测试；这不等于 apphost、单 EXE 解压或 MOTW 验收。
- 直接运行 [ValidatePowerShell.ps1](<tools/RemediationProbe/ValidatePowerShell.ps1>) 被 unsigned execution policy 拒绝；未绕过。静态 AST 检查通过，不等于脚本实际执行通过。
- 未运行真实软件安装/卸载、系统清理、服务/防火墙/网络配置修改、更新端到端执行或发布；未在此机器对正常启动/PerformanceProbe 做可比较性能验收。
- 无可用 YAML 运行时解析器；CI 工作流仅做静态阅读和相关入口检查，未在 GitHub Actions 上运行。
- 开始前已有 11 个 tracked 文件的修改和多个 untracked 图标/脚本/诊断文件；本次保留并在其上小改，最终 diff 包含用户已有工作，不能把总 diff 都归因于本轮。

## 建议处理顺序

1. 确定继续维护当前 v1.15.0 分支，还是将本轮补丁移植到较新的 v1.17.0；保留现有工作区并在独立分支集成。
2. 优先复核 R02–R05：注册表缺失判定、端口进程身份、winget 包身份、命令执行器的总超时。
3. 按恢复与状态准确性处理 P2，再处理策略、性能和清理候选；具体行为变化配套独立夹具。
4. 正常 apphost / 单 EXE / 默认环境启动及真实系统写入验收，在对应交付环境单独完成。

既存大型输出仅做盘点；独立工作树、用户图标/脚本和原有修改均未自动删除。

开发与验证入口见 [AGENTS.md:1](<AGENTS.md#L1>)，使用说明见 [README.md:1](<README.md#L1>)。
