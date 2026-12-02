<div align="center">
  <img src="src/WinKit/Assets/WinKit.png" alt="WinKit 应用图标" width="104" />
  <h1>WinKit 系统管家</h1>
  <p><strong>Windows 11 上的轻量系统管理工具</strong></p>
  <p><a href="README.md">简体中文（默认）</a> · <a href="README.en.md">English</a> · <a href="https://github.com/JourneyHua/WinKit/releases/latest">下载最新版</a></p>
  <p>Windows 11 x64 · .NET 10 Desktop Runtime · MIT License</p>
</div>

WinKit 将系统概览、常见维护、配置与诊断入口集中在一个桌面应用中。正常双击以普通权限启动；需要管理员权限的操作会按需请求提权。

## 快速开始

1. 确认设备运行 **Windows 11 x64**。
2. 安装 [.NET 10 Desktop Runtime（Windows x64）](https://dotnet.microsoft.com/download/dotnet/10.0)。WinKit 的发布包不包含运行时；只安装普通 .NET Runtime 不够。
3. 从[最新正式版](https://github.com/JourneyHua/WinKit/releases/latest)下载 **WinKit-v&lt;版本&gt;-win-x64.exe**，并放到准备长期保留的位置。它是单文件 EXE，无需解压。
4. 双击启动。日常浏览可用普通权限；需要提升权限时，按界面提示决定是否继续。执行变更前请阅读操作说明与确认范围。

> Windows 可能因文件声誉、下载来源标记或本机安全策略显示 SmartScreen 提示，行为因设备而异。请先核实文件来自[本仓库的正式发布页](https://github.com/JourneyHua/WinKit/releases/latest)；不要为启动应用而关闭系统安全保护。可参阅 [Microsoft SmartScreen 说明](https://learn.microsoft.com/en-us/windows/security/operating-system-security/virus-and-threat-protection/microsoft-defender-smartscreen/)。

## 核心能力

| 分类 | 示例 |
| --- | --- |
| **体检与安全** | 一键体检、可选的每周维护、系统概览、事件与更新诊断、异常与端口监测、安全处置与恢复 |
| **应用与驱动** | 应用与运行库管理、软件更新、驱动包备份与管理 |
| **开发环境与 AI Agent** | 检测本机开发语言与 AI 工具，并对受支持组合提供相应管理 |
| **资源管理器** | 右键菜单、“此电脑”、左侧导航栏、快速访问及任务栏/通知区域相关设置 |
| **系统设置** | 环境变量与 PATH、启动项与服务、注册表、系统还原点和常用调优 |
| **文件与磁盘** | 缓存清理、大文件与重复文件查找、文件占用解锁、文件对比、磁盘健康、备份与还原 |
| **网络与诊断** | 网络连通性检查、系统诊断及本机异常证据查看 |

各页面会按系统能力、权限和数据可用情况显示结果；无法读取的数据应视为“未知”，而不是自动视为正常。

## 更新

WinKit 默认最多每 24 小时检查一次本仓库的正式稳定版，可在设置中关闭。检查更新不会自动替换当前程序：需要由你发起下载，并在准备好后重启应用完成更新。更新包不包含 .NET 运行时。

## 安全与重要边界

- **支持快照的改动**会在写入前保存备份，可按应用内说明撤销或还原；备份保存在当前用户的 <code>%LOCALAPPDATA%&#92;WinKit&#92;Backups</code> 下。驱动卸载前会先导出驱动包。
- **并非所有操作都能撤销。**结束进程、缓存清理以及第三方软件的安装或卸载，不属于应用快照的撤销范围；执行前请核对确认信息。
- WinKit 不安装后台服务。托盘驻留和登录 Windows 后启动均为可选项，默认关闭；监测只在 WinKit 进程运行时进行。
- Windows 会限制部分系统设置：例如，WinKit 可以取消任务栏固定项，但不能通过受支持接口固定或排序任务栏图标。权限、系统策略及设备差异也可能影响功能可用性。
- 文件对比用于查看差异，不是同步或合并工具；重复文件检测不会自动删除文件。检测到开发或 AI 工具，也不代表 WinKit 一定能管理它；具体操作取决于已核实的来源与受支持组合。
- 监测与日志只提供有限的本机证据，不能单独证明入侵、内存泄漏或公网可达；读取失败、权限不足和数据缺失都不代表系统正常。

## 项目链接

- [源代码仓库](https://github.com/JourneyHua/WinKit)
- [下载正式版](https://github.com/JourneyHua/WinKit/releases/latest)
- [MIT License](LICENSE)
