<div align="center">
  <img src="src/WinKit/Assets/WinKit.png" alt="WinKit app icon" width="104" />
  <h1>WinKit System Manager</h1>
  <p><strong>A lightweight system management app for Windows 11</strong></p>
  <p><a href="README.md">简体中文</a> · <a href="README.en.md">English</a> · <a href="https://github.com/JourneyHua/WinKit/releases/latest">Latest release</a></p>
  <p>Windows 11 x64 · .NET 10 Desktop Runtime · MIT License</p>
</div>

WinKit brings system overview, common maintenance, configuration, and diagnostics into one desktop app. A normal double-click starts it with standard user permissions; operations that need administrator rights request elevation when needed.

## Quick start

1. Make sure your device runs **Windows 11 x64**.
2. Install the [.NET 10 Desktop Runtime for Windows x64](https://dotnet.microsoft.com/download/dotnet/10.0). WinKit releases do not include the runtime; installing only the standard .NET Runtime is not sufficient.
3. Download **WinKit-v&lt;version&gt;-win-x64.exe** from the [latest stable release](https://github.com/JourneyHua/WinKit/releases/latest) and place it somewhere you intend to keep it. It is a single-file executable; no extraction is required.
4. Double-click to launch. Everyday browsing works with standard permissions. When an operation needs elevation, review the prompt and decide whether to continue. Read each operation's explanation and scope before applying changes.

> Windows may show a SmartScreen warning depending on file reputation, download-origin marking, and local security policy. Behavior varies by device. Verify that the file came from the [official releases page](https://github.com/JourneyHua/WinKit/releases/latest); do not disable system protection just to launch the app. See [Microsoft's SmartScreen overview](https://learn.microsoft.com/en-us/windows/security/operating-system-security/virus-and-threat-protection/microsoft-defender-smartscreen/).

## What you can do

| Area | Examples |
| --- | --- |
| **Health and security** | One-click health checks, optional weekly maintenance, system overview, event and update diagnostics, anomaly and port monitoring, security actions and recovery |
| **Apps and drivers** | App and runtime management, software updates, driver-package backup and management |
| **Developer tools and AI agents** | Detect local language environments and AI tools, with management for supported combinations |
| **File Explorer** | Context menus, This PC, the navigation pane, Quick Access, and related taskbar/notification-area settings |
| **System settings** | Environment variables and PATH, startup apps and services, registry settings, restore points, and common tuning options |
| **Files and disks** | Cache cleanup, large- and duplicate-file discovery, file unlock, file comparison, disk health, backup and restore |
| **Network and diagnostics** | Connectivity checks, system diagnostics, and local anomaly evidence |

Each page reports results according to available system interfaces, permissions, and data. Unreadable or missing data should be treated as **unknown**, not automatically as healthy.

## Updates

By default, WinKit checks this repository's stable releases no more than once every 24 hours. You can turn these checks off in Settings. An update check does not replace the current app automatically: you explicitly start the download, then restart WinKit when ready to apply it. Update packages do not include the .NET runtime.

## Safety and important limitations

- **Changes that support snapshots** are backed up before they are written and can be undone or restored as described in the app. Backups are stored under <code>%LOCALAPPDATA%&#92;WinKit&#92;Backups</code> for the current user. Driver packages are exported before driver removal.
- **Not every action is reversible.** Ending a process, cleaning caches, and installing or uninstalling third-party software are outside the app's snapshot undo scope. Review the confirmation details before proceeding.
- WinKit does not install a background service. Tray residency and starting with Windows are optional and off by default; monitoring runs only while the WinKit process is running.
- Windows restricts some system settings. For example, WinKit can unpin taskbar items, but supported interfaces do not allow it to pin or reorder taskbar icons. Permissions, system policy, and device differences can also affect feature availability.
- File comparison shows differences; it is not a synchronization or merge tool. Duplicate-file discovery does not delete files automatically. Detecting a developer or AI tool does not guarantee that WinKit can manage it; available actions depend on verified sources and supported combinations.
- Monitoring and logs provide limited local evidence. They cannot by themselves prove an intrusion, a memory leak, or public network reachability. Read failures, insufficient permissions, and missing data do not mean the system is healthy.

## Project links

- [Source repository](https://github.com/JourneyHua/WinKit)
- [Stable releases](https://github.com/JourneyHua/WinKit/releases/latest)
- [MIT License](LICENSE)
