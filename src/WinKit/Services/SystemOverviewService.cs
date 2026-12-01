using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using WinKit.Core;

namespace WinKit.Services;

public sealed class OverviewItem
{
    public string Label { get; init; } = "";
    public string Value { get; init; } = "";
    public string Detail { get; init; } = "";

    /// <summary>ok / warn / bad / unknown（未能确认）/ 空（普通信息）</summary>
    public string Level { get; init; } = "";

    public string LevelText => Level switch
    {
        "ok" => "正常",
        "warn" => "注意",
        "bad" => "异常",
        "unknown" => "未能确认",
        _ => ""
    };
}

public sealed class OverviewCard
{
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public IReadOnlyList<OverviewItem> Items { get; init; } = Array.Empty<OverviewItem>();
}

/// <summary>
/// 系统概览：只读汇总 OS / CPU / 内存 / 磁盘 / 显卡 / 运行时长 / 待重启 / 安全状态。
/// 全部走注册表、Environment 与 Win32，不联网、不写任何东西。
/// </summary>
public sealed class SystemOverviewService
{
    private const string CurrentVersion = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
    private const string CpuKey = @"HARDWARE\DESCRIPTION\System\CentralProcessor\0";
    private const string DisplayClass = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    private static readonly SemaphoreSlim LoadGate = new(1, 1);
    private static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(8);
    private readonly object _snapshotGate = new();
    private List<OverviewCard>? _lastGoodSnapshot;

    public async Task<List<OverviewCard>> LoadBoundedAsync(CancellationToken cancellationToken = default)
    {
        if (!await LoadGate.WaitAsync(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false))
            return StaleSnapshot("上一次静态采集仍在运行；保留上次成功概览，避免重复堆积采集任务。");

        try
        {
            var loaded = await ReportCollectionWorker.ReadAsync<List<OverviewCard>>("overview", LoadTimeout, cancellationToken).ConfigureAwait(false);
            lock (_snapshotGate) _lastGoodSnapshot = loaded;
            return loaded;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) { return StaleSnapshot($"静态采集未完成；保留上次成功数据并标注过期。{ex.Message}"); }
        finally { LoadGate.Release(); }
    }

    private List<OverviewCard> StaleSnapshot(string detail)
    {
        List<OverviewCard>? previous;
        lock (_snapshotGate) previous = _lastGoodSnapshot;
        var result = previous is null
            ? new List<OverviewCard>()
            : previous.Select(card => new OverviewCard { Title = card.Title, Subtitle = card.Subtitle, Items = card.Items }).ToList();
        result.Add(new OverviewCard
        {
            Title = "采集状态",
            Subtitle = "此结果不代表检查正常",
            Items = new[] { new OverviewItem { Label = "静态概览", Value = previous is null ? "尚无成功快照" : "显示上次成功数据（已过期）", Detail = detail, Level = "unknown" } }
        });
        return result;
    }

    public List<OverviewCard> Load()
    {
        return new List<OverviewCard>
        {
            BuildSystemCard(),
            BuildHardwareCard(),
            BuildStorageCard(),
            BuildHealthCard()
        };
    }

    private static OverviewCard BuildSystemCard()
    {
        var product = Reg.GetString(RegPath.Hklm(CurrentVersion), "ProductName") ?? "Windows";
        var display = Reg.GetString(RegPath.Hklm(CurrentVersion), "DisplayVersion") ?? "";
        var build = Reg.GetString(RegPath.Hklm(CurrentVersion), "CurrentBuildNumber") ?? "";
        var ubr = Reg.GetInt(RegPath.Hklm(CurrentVersion), "UBR");
        var edition = Reg.GetString(RegPath.Hklm(CurrentVersion), "EditionID") ?? "";
        var install = Reg.GetString(RegPath.Hklm(CurrentVersion), "InstallDate");

        // Win11 的 ProductName 仍然写着 "Windows 10"，按内部版本号纠正
        if (int.TryParse(build, out var buildNumber) && buildNumber >= 22000)
            product = product.Replace("Windows 10", "Windows 11", StringComparison.OrdinalIgnoreCase);

        var buildText = string.IsNullOrWhiteSpace(build) ? "" : $"{build}.{ubr ?? 0}";
        var installText = "";
        if (long.TryParse(install, out var installSeconds))
        {
            try
            {
                installText = DateTimeOffset.FromUnixTimeSeconds(installSeconds).LocalDateTime.ToString("yyyy-MM-dd");
            }
            catch (Exception)
            {
                // 时间戳异常时留空
            }
        }

        var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
        var bootTime = DateTime.Now - uptime;

        return new OverviewCard
        {
            Title = "系统",
            Subtitle = "版本、计算机与运行时长",
            Items = new List<OverviewItem>
            {
                new() { Label = "操作系统", Value = $"{product} {display}".Trim(), Detail = $"内部版本 {buildText} · {edition}" },
                new() { Label = "计算机名", Value = Environment.MachineName, Detail = Environment.UserDomainName },
                new() { Label = "当前用户", Value = Environment.UserName, Detail = Native.IsElevated() ? "已提权（管理员）" : "未提权（普通用户）" },
                new() { Label = "系统安装于", Value = string.IsNullOrWhiteSpace(installText) ? "未知" : installText, Detail = "" },
                new()
                {
                    Label = "已运行",
                    Value = $"{(int)uptime.TotalDays} 天 {uptime.Hours} 小时 {uptime.Minutes} 分",
                    Detail = $"开机时间 {bootTime:yyyy-MM-dd HH:mm}"
                }
            }
        };
    }

    private static OverviewCard BuildHardwareCard()
    {
        var cpuName = Reg.GetString(RegPath.Hklm(CpuKey), "ProcessorNameString")?.Trim() ?? "未知处理器";
        var cpuMhz = Reg.GetInt(RegPath.Hklm(CpuKey), "~MHz");

        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        var memOk = GlobalMemoryStatusEx(ref mem) && mem.ullTotalPhys > 0 && mem.ullAvailPhys <= mem.ullTotalPhys;
        var totalRam = memOk ? mem.ullTotalPhys : 0;
        var freeRam = memOk ? mem.ullAvailPhys : 0;
        var usedPercent = totalRam > 0 ? (int)Math.Round((totalRam - freeRam) * 100.0 / totalRam) : 0;

        var gpus = new List<string>();
        foreach (var sub in Reg.SubKeyNames(RegPath.Hklm(DisplayClass)))
        {
            if (sub.Length != 4 || !sub.All(char.IsDigit)) continue;
            var name = Reg.GetString(RegPath.Hklm($@"{DisplayClass}\{sub}"), "DriverDesc");
            if (!string.IsNullOrWhiteSpace(name) && !gpus.Contains(name!)) gpus.Add(name!);
        }

        return new OverviewCard
        {
            Title = "硬件",
            Subtitle = "处理器、内存与显卡",
            Items = new List<OverviewItem>
            {
                new()
                {
                    Label = "处理器",
                    Value = cpuName,
                    Level = cpuName == "未知处理器" ? "unknown" : "",
                    Detail = $"{Environment.ProcessorCount} 个逻辑处理器" + (cpuMhz is > 0 ? $" · 约 {cpuMhz} MHz" : "")
                },
                new()
                {
                    Label = "内存",
                    Value = memOk ? $"{ThisPcService.FormatSize((long)totalRam)}（已用 {usedPercent}%）" : "未读取",
                    Detail = memOk ? $"可用 {ThisPcService.FormatSize((long)freeRam)}" : "系统未返回有效的内存状态",
                    Level = !memOk ? "unknown" : ""
                },
                new()
                {
                    Label = "显卡",
                    Value = gpus.Count == 0 ? "未识别" : string.Join(" / ", gpus.Take(2)),
                    Level = gpus.Count == 0 ? "unknown" : "",
                    Detail = gpus.Count > 2 ? $"共 {gpus.Count} 个显示适配器" : ""
                }
            }
        };
    }

    private static OverviewCard BuildStorageCard()
    {
        var items = new List<OverviewItem>();

        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                if (!drive.IsReady) continue;
                var total = drive.TotalSize;
                var free = drive.AvailableFreeSpace;
                var usedPercent = total > 0 ? (int)Math.Round((total - free) * 100.0 / total) : 0;
                var label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? "本地磁盘" : drive.VolumeLabel;

                items.Add(new OverviewItem
                {
                    Label = $"{drive.Name.TrimEnd('\\')} {label}",
                    Value = $"{ThisPcService.FormatSize(total)} · 已用 {usedPercent}%",
                    Detail = $"可用 {ThisPcService.FormatSize(free)} / 共 {ThisPcService.FormatSize(total)}",
                    Level = usedPercent >= 95 ? "bad" : usedPercent >= 85 ? "warn" : "ok"
                });
            }
            catch (Exception)
            {
                // 单个卷读不到就跳过
            }
        }

        if (items.Count == 0)
            items.Add(new OverviewItem { Label = "磁盘", Value = "未发现可用卷", Level = "unknown" });

        return new OverviewCard { Title = "存储", Subtitle = "各卷容量与占用", Items = items };
    }

    private static OverviewCard BuildHealthCard()
    {
        var items = new List<OverviewItem>();

        // 待重启：三个来源任一命中就说明有挂起的重启
        var pending = new List<string>();
        if (Reg.Exists(RegPath.Hklm(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending")))
            pending.Add("组件服务");
        if (Reg.Exists(RegPath.Hklm(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired")))
            pending.Add("Windows 更新");
        if (Reg.GetValue(RegPath.Hklm(@"SYSTEM\CurrentControlSet\Control\Session Manager"), "PendingFileRenameOperations") is string[] { Length: > 0 })
            pending.Add("文件重命名挂起");

        items.Add(new OverviewItem
        {
            Label = "待重启",
            Value = pending.Count == 0 ? "无" : "有",
            Detail = pending.Count == 0 ? "没有挂起的重启任务" : string.Join("、", pending),
            Level = pending.Count == 0 ? "ok" : "warn"
        });

        // Defender
        var defenderStart = Reg.GetInt(RegPath.Hklm(@"SYSTEM\CurrentControlSet\Services\WinDefend"), "Start");
        var defenderProcesses = Process.GetProcessesByName("MsMpEng");
        var defenderRunning = defenderProcesses.Length > 0;
        foreach (var process in defenderProcesses) process.Dispose();
        items.Add(new OverviewItem
        {
            Label = "Microsoft Defender",
            Value = defenderStart is null ? "未读取" : defenderStart == 4 ? "已禁用" : defenderRunning ? "运行中" : "未发现运行进程",
            Detail = defenderStart is null ? "系统未提供 Defender 服务状态" : defenderStart == 4 ? "服务启动类型为禁用" : "进程状态不代表实时保护状态；请在 Windows 安全中心确认",
            Level = defenderStart is null ? "unknown" : defenderStart == 4 ? "warn" : defenderRunning ? "ok" : "warn"
        });

        // 服务启动类型不能证明各网络配置文件的防火墙开关状态。
        var firewallStart = Reg.GetInt(RegPath.Hklm(@"SYSTEM\CurrentControlSet\Services\mpssvc"), "Start");
        items.Add(new OverviewItem
        {
            Label = "Windows 防火墙服务",
            Value = firewallStart is null ? "未读取" : firewallStart == 4 ? "已禁用" : "未禁用启动",
            Detail = firewallStart == 4 ? "mpssvc 服务启动类型为禁用" : "尚未检查各网络配置文件的防火墙开关，请在 Windows 安全中心确认",
            Level = firewallStart is null ? "unknown" : firewallStart == 4 ? "warn" : ""
        });

        // 只有固件 API 明确返回传统 BIOS 才判为不适用；读取失败不能当作不支持。
        var legacyBoot = GetFirmwareType(out var firmwareType) && firmwareType == 1;
        var secureBoot = Reg.GetInt(RegPath.Hklm(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State"), "UEFISecureBootEnabled");
        items.Add(new OverviewItem
        {
            Label = "安全启动",
            Value = legacyBoot ? "不适用（传统 BIOS 启动）" : secureBoot == 1 ? "已开启" : secureBoot == 0 ? "未开启" : "未能确认",
            Detail = legacyBoot ? "当前通过传统 BIOS 启动，安全启动仅适用于 UEFI。" : secureBoot is null ? "系统未提供可确认的安全启动状态" : "",
            Level = legacyBoot ? "" : secureBoot == 1 ? "ok" : secureBoot == 0 ? "warn" : "unknown"
        });

        return new OverviewCard { Title = "健康与安全", Subtitle = "重启、防护与启动安全", Items = items };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFirmwareType(out uint firmwareType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
