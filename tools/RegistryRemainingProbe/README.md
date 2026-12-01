# RegistryRemainingProbe

针对审查 R02、R13（FileAssocService）、R28–R32 的独立纯夹具回归。直接编译本分支相关产品源码，不引用另一工作树，也不要求先构建主应用。本轮还覆盖六处 Run/RunOnce、NT 前缀与路径边界、非文本启动值、32 位 CLSID 保守判断、PATH 确认语义、状态排序、查看提示与协作取消；边界替身继续拒绝真实写入。

## 安全边界

注册表、快照和进程启动使用内存边界替身；注册表写入、快照恢复、真实进程启动、提权、通知系统和打开 GUI 均拒绝执行。实际调用产品读取、判断、状态确认及 ViewModel 排队加载代码，不执行真实清理、服务启动/停止、任务启禁用、安装或卸载。

ClsidFixtures 只在进程 TEMP 下本次运行的唯一子目录（WinKit-RegistryRemaining-<GUID>）写一个 exists.dll 文本占位文件，不加载该文件；结束时在 finally 中删除该子目录，删除失败只打印 WARN，不改变断言结果。快照替身仅提供可比较的内存树序列化证据，不能代替真实备份/恢复验收。不调用启动文件夹枚举、Shell OpenWith、产品真实写入回调或完整应用。真实 UI、SCM、系统区域语言、注册表权限和通知区异常由集成验收另行覆盖。

## 运行

从仓库根目录，以普通权限 PowerShell 运行。若 PATH 无 .NET 10，将 dotnet 替换成系统 C:/Program Files/dotnet/dotnet.exe。

~~~powershell
dotnet build tools/RegistryRemainingProbe/RegistryRemainingProbe.csproj -c Release --nologo
$fixtureRoot = Join-Path (Get-Location) ('tools/RegistryRemainingProbe/artifacts/fixture-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixtureRoot -Force | Out-Null
$env:TEMP = $fixtureRoot
$env:TMP = $fixtureRoot
dotnet tools/RegistryRemainingProbe/bin/Release/net10.0-windows/RegistryRemainingProbe.dll
~~~

TEMP/TMP 仅设置在该测试 shell 及其子进程，未改用户/机器持久设置。该 shell 创建的夹具根目录和日志保留供复核，不自动删除；探针自建的唯一子目录在结束时删除。

## 历史 R01–R45 回归结果

以下为历史审计证据，不是本轮 188 项最终合并版结果。该次 Release 构建：0 警告、0 错误，2.64 秒。使用系统 .NET 10.0.403 宿主和进程专用 TEMP，55/55 通过、0 失败。实际输出保留在 artifacts/latest-results.txt。

| 问题 | 断言数 | 主要覆盖 |
| --- | ---: | --- |
| R02 | 21 | 三态文件判断、相对/裸命令与模块参数保守未知、LocalServer 参数、CLSID 有效/拒绝访问兄弟、激活元数据、仅服务器子键删除、父指纹变更阻断、跨 hive 15000 项上限 |
| R13 FileAssoc | 2 | Native.OpenPath 成功/失败传播 |
| R28 | 4 | 忙碌切页排队、任务页继续加载、同类请求合并、成功缓存复用；生产实现串行执行，不允许新旧加载并发覆盖 |
| R29 | 12 | 严格字段名、重复服务/状态拒绝、数字与符号一致、简繁状态字段、query 失败未知、pending 禁用切换、提交后轮询确认 |
| R30 | 8 | UserChoice-only 扩展名、HKCU/HKLM 独立定义优先级、逐值回退、不可读覆盖不回退、清理重验时新增 HKCU 覆盖阻断 |
| R31 | 2 | 同显示名不同 CLSID 与隐藏备份保留，相同 CLSID 去重 |
| R32 | 6 | 键和值共用 3000 全局预算、空树预算、跨 hive 停止、截断说明、最大深度 |

上述历史验证未运行默认 apphost、主项目完整构建、真实 GUI 或真实系统操作。开发期间缺 Main 的中间构建失败不计为通过；上述结果来自完成后的最终构建及实际执行。
