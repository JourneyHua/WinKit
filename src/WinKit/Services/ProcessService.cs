using System.ComponentModel;
using System.Diagnostics;

namespace WinKit.Services;

/// <summary>进程列表的一行。枚举指标保持快照；独立监测注释可更新，不重新读取进程。</summary>
public sealed class ProcessItem : INotifyPropertyChanged
{
    private ProcessMonitoringAnnotation _monitoring = new("尚未采集监测", "监测数据尚不可用；未知值不代表正常。");

    public event PropertyChangedEventHandler? PropertyChanged;
    public string MonitoringText => _monitoring.Text;
    public string MonitoringDetailText => _monitoring.Detail;
    public bool HasMonitoringAlert => _monitoring.HasAlert;
    public bool HasCriticalMonitoringAlert => _monitoring.IsCritical;
    public bool IsMonitoringStale => _monitoring.IsStale;

    internal void SetMonitoringAnnotation(ProcessMonitoringAnnotation annotation)
    {
        if (_monitoring == annotation) return;
        _monitoring = annotation;
        foreach (var name in new[] { nameof(MonitoringText), nameof(MonitoringDetailText),
                     nameof(HasMonitoringAlert), nameof(HasCriticalMonitoringAlert), nameof(IsMonitoringStale) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public int Pid { get; init; }
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string Company { get; init; } = "";
    public string ExecutablePath { get; init; } = "";
    public long WorkingSetBytes { get; init; }
    public int ThreadCount { get; init; }
    /// <summary>Windows process handle count; null means the protected/exited process denied this independent read.</summary>
    public int? HandleCount { get; init; }
    /// <summary>Private commit charge (Process.PrivateMemorySize64), not working-set RAM.</summary>
    public long? CommitBytes { get; init; }
    public string HandleCountText => HandleCount?.ToString("N0") ?? "不可读";
    public string CommitText => CommitBytes is long bytes ? ThisPcService.FormatSize(bytes) : "不可读";
    public string ReadIssuesText { get; init; } = "";
    public bool HasReadIssues => !string.IsNullOrWhiteSpace(ReadIssuesText);
    public string MetricsStatusText => HasReadIssues
        ? $"部分字段不可读：{ReadIssuesText}"
        : HandleCount is null || CommitBytes is null
            ? "部分进程指标因权限不足或进程退出而不可读"
            : "句柄数与私有提交量可读";
    public string StartTimeText { get; init; } = "";
    public long? StartTimeUtcTicks { get; init; }
    public ProcessTargetIdentity Identity => new(Pid, StartTimeUtcTicks, ExecutablePath);

    public bool WorkingSetReadable { get; init; } = true;
    public bool ThreadCountReadable { get; init; } = true;
    public string MemoryText => WorkingSetReadable ? ThisPcService.FormatSize(WorkingSetBytes) : "不可读";
    public string ThreadCountText => ThreadCountReadable ? ThreadCount.ToString("N0") : "不可读";

    /// <summary>按名字/描述/公司/路径/PID 一起做一次小写包含匹配，筛选框只写一段字符串就够用。</summary>
    public bool Matches(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return true;

        var key = keyword.Trim();
        if (int.TryParse(key, out var pid)) return Pid == pid;

        return Name.Contains(key, StringComparison.OrdinalIgnoreCase)
               || Description.Contains(key, StringComparison.OrdinalIgnoreCase)
               || Company.Contains(key, StringComparison.OrdinalIgnoreCase)
               || ExecutablePath.Contains(key, StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed record ProcessMonitoringAnnotation(
    string Text, string Detail, bool HasAlert = false, bool IsCritical = false, bool IsStale = false);

/// <summary>
/// 进程枚举与结束。
///
/// 只用 System.Diagnostics.Process，不碰 WMI：枚举几百个进程时 WMI 慢一个数量级，
/// 而这里要的信息（名字、内存、线程数、启动时间、映像路径）Process 全都有。
/// 读取某些系统进程的 MainModule 会抛权限异常，这很正常，跳过即可。
/// </summary>
public sealed class ProcessService
{
    public (List<ProcessItem> Items, string? Error) Load()
    {
        var items = new List<ProcessItem>();
        var unidentified = 0;

        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                int pid;
                try { pid = process.Id; }
                catch (Exception)
                {
                    // 没有 PID 就无法保留该行身份；其他字段失败则只标注缺失字段。
                    unidentified++;
                    continue;
                }

                var identity = ProcessTargetIdentity.Capture(process);
                var issues = new List<string>();
                var name = TryReadString(() => process.ProcessName, $"进程 {pid}", "进程名", issues);
                // MainModule 每次访问都会重新枚举模块；版本资源只读一次，读不到时描述和公司都记为缺失。
                FileVersionInfo? version = null;
                try { version = process.MainModule?.FileVersionInfo; }
                catch (Exception) { issues.Add("描述"); issues.Add("公司"); }
                var description = version?.FileDescription ?? "";
                var company = version?.CompanyName ?? "";
                var executablePath = identity.ExecutablePath;
                if (string.IsNullOrWhiteSpace(executablePath)) issues.Add("映像路径");
                var workingSet = TryReadValue(() => process.WorkingSet64, "内存", issues);
                var threadCount = TryReadValue(() => process.Threads.Count, "线程数", issues);
                var handleCount = TryReadValue(() => process.HandleCount, "句柄数", issues);
                var commitBytes = TryReadValue(() => process.PrivateMemorySize64, "私有提交量", issues);
                var startTime = identity.StartTimeUtcTicks is long ticks ? new DateTime(ticks, DateTimeKind.Utc) : (DateTime?)null;
                if (!startTime.HasValue) issues.Add("启动时间");

                items.Add(new ProcessItem
                {
                    Pid = pid,
                    Name = name,
                    Description = description.Length > 0 ? description : name,
                    Company = company,
                    ExecutablePath = executablePath,
                    WorkingSetBytes = workingSet ?? 0L,
                    WorkingSetReadable = workingSet.HasValue,
                    ThreadCount = threadCount ?? 0,
                    ThreadCountReadable = threadCount.HasValue,
                    HandleCount = handleCount,
                    CommitBytes = commitBytes,
                    StartTimeText = startTime?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "",
                    StartTimeUtcTicks = startTime?.Ticks,
                    ReadIssuesText = string.Join("、", issues.Distinct(StringComparer.Ordinal))
                });
            }
        }

        var list = items.OrderByDescending(i => i.WorkingSetBytes).ToList();
        var error = unidentified > 0
            ? $"有 {unidentified} 个进程连 PID 也无法读取，未能识别"
            : null;
        return (list, error);
    }

    public (bool Ok, string Message) Kill(ProcessItem item, bool wholeTree)
        => TerminateProcess(item.Identity, wholeTree);

    /// <summary>expected 必须来自查询快照，不能在执行结束时临时捕获。</summary>
    public static (bool Ok, string Message) TerminateProcess(ProcessTargetIdentity expected, bool wholeTree = false)
        => TerminateProcess(expected, wholeTree, id => new ProcessTerminationTarget(id));

    internal static (bool Ok, string Message) TerminateProcess(ProcessTargetIdentity expected, bool wholeTree,
        Func<int, IProcessTerminationTarget> openTarget)
    {
        var processId = expected.ProcessId;
        if (processId == Environment.ProcessId)
            return (false, "不能结束 WinKit 自己");
        if (processId <= 4)
            return (false, "无效 PID 或系统保留进程，不能结束");
        if (!expected.IsKnown)
            return (false, "无法确认进程启动身份，请刷新查询后重试");

        try
        {
            // openTarget 必须持有实例句柄，身份核对与终止不重新按 PID 打开。
            using var process = openTarget(processId);
            var validation = expected.Validate(process.Identity);
            if (!validation.Ok) return validation;
            if (process.HasExited)
                return (false, $"PID {processId} 已退出，请刷新查询");
            process.Kill(wholeTree);
            return process.WaitForExit(3000)
                ? (true, $"已结束进程（PID {processId}）")
                : (false, $"已发出结束请求，但 PID {processId} 在 3 秒内没有退出，请刷新确认");
        }
        catch (ArgumentException)
        {
            return (false, $"PID {processId} 已不存在，请刷新查询");
        }
        catch (Exception ex)
        {
            return (false, $"无法确认或结束 PID {processId}：{ex.Message}。请刷新查询后重试");
        }
    }

    internal static string TryReadString(Func<string?> read, string fallback, string field, ICollection<string> issues)
    {
        try { return read() ?? fallback; }
        catch (Exception) { issues.Add(field); return fallback; }
    }

    internal static T? TryReadValue<T>(Func<T> read, string field, ICollection<string> issues) where T : struct
    {
        try { return read(); }
        catch (Exception) { issues.Add(field); return null; }
    }

    public static string Summarize(IReadOnlyList<ProcessItem> items)
    {
        if (items.Count == 0) return "没有进程";

        var readable = items.Where(i => i.WorkingSetReadable && i.WorkingSetBytes >= 0).ToArray();
        var coverage = $"工作集可读 {readable.Length}/{items.Count}（{(double)readable.Length / items.Count:P0}）";
        if (readable.Length == 0) return $"共 {items.Count} 个进程，内存合计未知 · {coverage}";

        var totalMemory = readable.Sum(i => i.WorkingSetBytes);
        return $"共 {items.Count} 个进程，可读工作集合计 {ThisPcService.FormatSize(totalMemory)} · {coverage}（不可读项未计入）";
    }
}
