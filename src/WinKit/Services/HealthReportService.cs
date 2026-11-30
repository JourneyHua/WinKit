using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinKit.Services;

public sealed class ReportItem
{
    public string Label { get; init; } = "";
    public string Value { get; init; } = "";
    public string Detail { get; init; } = "";
    public string Level { get; init; } = "";
    public string StatusText => Level switch { "bad" => "异常", "warn" => "注意", "ok" => "正常", "unknown" => "未能确认", _ => "" };
}

public sealed class ReportSection
{
    public string Title { get; init; } = "";
    public string ModuleKey { get; init; } = "";
    public string Summary { get; init; } = "";
    public string Level { get; init; } = "ok";
    public List<ReportItem> Items { get; init; } = new();
}

public sealed class HealthReport
{
    public DateTime GeneratedAt { get; init; } = DateTime.Now;
    public string Machine { get; init; } = Environment.MachineName;
    public string User { get; init; } = Environment.UserName;
    private readonly int _score = 100;
    private readonly string _grade = "A";
    // 未完成的检查不输出数字或等级；JSON 也不能把缺失证据包装成 100 分。
    public int? Score { get => IsComplete ? _score : null; init => _score = value ?? 100; }
    public string Grade { get => IsComplete ? _grade : "未完成"; init => _grade = value; }
    public List<ReportSection> Sections { get; init; } = new();

    public int WarnCount => Sections.SelectMany(s => s.Items).Count(i => i.Level == "warn");
    public int BadCount => Sections.SelectMany(s => s.Items).Count(i => i.Level == "bad");

    public int UnknownCount => Sections.Count == 0 ? 1 : Sections.Sum(s =>
        s.Items.Count(i => i.Level == "unknown") + (s.Level == "unknown" && !s.Items.Any(i => i.Level == "unknown") ? 1 : 0));
    public bool IsComplete => Sections.Count > 0 && UnknownCount == 0;

    public string SummaryText => !IsComplete
        ? BadCount == 0 && WarnCount == 0
            ? $"检查不完整 · {UnknownCount} 项未能确认"
            : $"{BadCount} 项异常 · {WarnCount} 项注意 · {UnknownCount} 项未能确认"
        : BadCount == 0 && WarnCount == 0
            ? "已完成的快速检查未发现异常"
            : $"{BadCount} 项异常 · {WarnCount} 项注意";
}

/// <summary>
/// 体检报告：把各模块的快速检查汇总成一份可保存、可比对的报告。
/// 只跑"几秒内能出结果"的只读检查，不做全盘扫描（重复文件/大文件扫描仍需手动触发）。
/// </summary>
public sealed class HealthReportService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public HealthReport Build(Action<string>? progress = null, CancellationToken token = default)
    {
        var sections = new List<ReportSection>();

        progress?.Invoke("检查系统与硬件…");
        token.ThrowIfCancellationRequested();
        sections.Add(ReadSection(BuildOverview, "系统概览", "overview"));

        progress?.Invoke("检查磁盘健康…");
        token.ThrowIfCancellationRequested();
        sections.Add(ReadSection(BuildDisks, "磁盘健康", "diskhealth"));

        progress?.Invoke("检查事件日志…");
        token.ThrowIfCancellationRequested();
        sections.Add(ReadSection(BuildEvents, "事件日志（近 7 天）", "events"));

        progress?.Invoke("检查 Windows 更新…");
        token.ThrowIfCancellationRequested();
        sections.Add(ReadSection(BuildUpdates, "Windows 更新", "wupdate"));

        progress?.Invoke("检查启动项与服务…");
        token.ThrowIfCancellationRequested();
        sections.Add(ReadSection(BuildStartup, "启动项", "startup"));

        var bad = sections.SelectMany(s => s.Items).Count(i => i.Level == "bad");
        var warn = sections.SelectMany(s => s.Items).Count(i => i.Level == "warn");

        // 每项异常扣 8 分、注意扣 3 分，下限 0
        var score = Math.Max(0, 100 - bad * 8 - warn * 3);

        return new HealthReport
        {
            Sections = sections,
            Score = score,
            Grade = score >= 90 ? "A" : score >= 75 ? "B" : score >= 60 ? "C" : "D"
        };
    }

    private static ReportSection ReadSection(Func<ReportSection> read, string title, string moduleKey)
    {
        try { return read(); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new ReportSection
            {
                Title = title, ModuleKey = moduleKey, Level = "unknown", Summary = "未能完成检查",
                Items = [new ReportItem { Label = title, Value = "未能确认", Detail = ex.Message, Level = "unknown" }]
            };
        }
    }

    private static ReportSection BuildOverview()
    {
        var cards = new SystemOverviewService().Load();
        var items = new List<ReportItem>();

        foreach (var card in cards)
        {
            foreach (var item in card.Items)
            {
                items.Add(new ReportItem
                {
                    Label = $"{card.Title} · {item.Label}",
                    Value = item.Value,
                    Detail = item.Detail,
                    Level = NormalizeLevel(item.Level)
                });
            }
        }

        if (items.Count == 0)
            items.Add(new ReportItem { Label = "系统概览", Value = "未能读取", Level = "unknown" });

        return new ReportSection
        {
            Title = "系统概览",
            ModuleKey = "overview",
            Summary = $"{cards.Count} 组 / {items.Count} 项",
            Level = Worst(items),
            Items = items
        };
    }

    private static ReportSection BuildDisks()
    {
        var (disks, volumes, error) = new DiskHealthService().Load();
        return BuildDiskSection(disks, volumes, error);
    }

    private static ReportSection BuildDiskSection(IReadOnlyList<DiskHealthItem> disks,
        IReadOnlyList<VolumeHealthItem> volumes, string? error)
    {
        var items = new List<ReportItem>();

        foreach (var disk in disks)
        {
            items.Add(new ReportItem
            {
                Label = $"磁盘 · {disk.Name}",
                Value = $"{disk.SizeText} · {disk.SmartText} · 磨损 {disk.WearText} · {disk.TemperatureText}",
                Detail = $"通电 {disk.HoursText} · 读写错误 {disk.ErrorText}",
                Level = NormalizeLevel(disk.Level)
            });
            // 已确认的风险与采集完整度分别保留，不能让高温或磨损掩盖缺失的 SMART 证据。
            if (disk.PredictFailure is null && (disk.Level is "warn" or "bad"))
                items.Add(new ReportItem
                {
                    Label = $"SMART · {disk.Name}", Value = "未能确认",
                    Detail = disk.EvidenceText, Level = "unknown"
                });
        }

        if (disks.Count == 0 || !string.IsNullOrWhiteSpace(error))
        {
            items.Add(new ReportItem
            {
                Label = "磁盘 · 采集状态",
                Value = disks.Count == 0 ? "不可用" : "采集不完整",
                Detail = error ?? "系统未提供可确认的物理磁盘健康数据。",
                Level = "unknown"
            });
        }

        foreach (var volume in volumes)
        {
            items.Add(new ReportItem
            {
                Label = $"卷 · {volume.Name} {volume.Label}",
                Value = volume.UsageText,
                Level = NormalizeLevel(volume.Level)
            });
        }

        return new ReportSection
        {
            Title = "磁盘健康",
            ModuleKey = "diskhealth",
            Summary = DiskHealthService.Summarize(disks, volumes),
            Level = Worst(items),
            Items = items
        };
    }

    private static ReportSection BuildEvents()
    {
        var result = new EventLogService().Read(days: 7, maxPerLog: 300);
        var groups = result.Groups;
        var items = new List<ReportItem>();

        foreach (var group in groups.Take(10))
        {
            items.Add(new ReportItem
            {
                Label = group.Category,
                Value = $"{group.Provider} #{group.EventId} · {group.CountText}",
                Detail = $"最后出现 {group.LastText}",
                // 事件量大的分类不代表本机有病，只把“蓝屏/应用崩溃/更新失败”当成注意项
                Level = group.Category is "蓝屏 / 意外关机" ? "bad"
                    : group.Category is "应用崩溃" or "更新失败" or "磁盘 / 存储" ? "warn"
                    : ""
            });
        }

        if (result.SuccessfulLogs == 0 && result.Error is null)
            items.Add(new ReportItem { Label = "读取范围", Value = "未能读取事件日志", Level = "unknown" });
        if (result.Error is { } error)
        {
            items.Add(new ReportItem { Label = "读取范围", Value = "未能读取全部日志", Detail = error, Level = "unknown" });
        }
        if (result.LimitedLogs > 0)
        {
            items.Add(new ReportItem { Label = "读取范围", Value = $"{result.LimitedLogs} 个日志达到读取上限", Detail = $"每个日志仅统计最近 {result.MaxPerLog} 条", Level = "warn" });
        }

        return new ReportSection
        {
            Title = "事件日志（近 7 天）",
            ModuleKey = "events",
            Summary = result.SuccessfulLogs == 0 ? "未能读取事件日志"
                : groups.Count == 0 ? "已读取的日志中未发现错误或严重事件"
                : $"已读取 {groups.Sum(g => g.Count)} 条错误或严重事件，归并为 {groups.Count} 组",
            Level = Worst(items),
            Items = items
        };
    }

    private static ReportSection BuildUpdates()
    {
        var service = new WindowsUpdateService(new Core.ChangeJournal());
        var state = service.LoadState();
        var items = new List<ReportItem>();

        items.Add(new ReportItem
        {
            Label = "更新暂停",
            Value = state.PausedText,
            Level = !state.PauseStateKnown ? "unknown" : state.PausedUntil is not null ? "warn" : "ok"
        });

        items.Add(new ReportItem
        {
            Label = "更新服务",
            Value = state.ServiceStateText,
            Level = !state.ServiceStateKnown ? "unknown" : state.ServiceRunning ? "ok" : ""
        });

        items.Add(new ReportItem
        {
            Label = "下载缓存",
            Value = state.UpdateCacheText,
            Level = state.CacheSizeKnown ? "" : "unknown"
        });

        items.Add(new ReportItem
        {
            Label = "待重启",
            Value = service.PendingReboot() ? "有挂起的重启" : "无",
            Level = service.PendingReboot() ? "warn" : "ok"
        });

        var policy = service.PolicyNote();
        if (!string.IsNullOrWhiteSpace(policy))
            items.Add(new ReportItem { Label = "组策略", Value = policy! });

        return new ReportSection
        {
            Title = "Windows 更新",
            ModuleKey = "wupdate",
            Summary = state.PausedText,
            Level = Worst(items),
            Items = items
        };
    }

    private static ReportSection BuildStartup()
    {
        var journal = new Core.ChangeJournal();
        var manager = new StartupServiceManager(journal);
        var items = new List<ReportItem>();

        try
        {
            var startup = manager.LoadStartupEntries(out var sourceErrors);
            var resolver = new RegistryCleanupSafety();
            var states = startup.Select(i => resolver.InspectCommand(i.Command).State).ToArray();
            var missing = states.Count(state => state == CleanupPathState.Missing);
            var unknown = states.Count(state => state == CleanupPathState.Unknown);

            items.Add(new ReportItem
            {
                Label = "开机启动项",
                Value = $"{startup.Count} 项",
                Detail = missing == 0 ? "" : $"{missing} 项指向的命令已不存在",
                Level = missing == 0 ? "ok" : "warn"
            });
            if (unknown > 0)
                items.Add(new ReportItem { Label = "启动命令", Value = $"{unknown} 项未能确认",
                    Detail = "启动环境或权限不足以确认目标；不会标成失效项。", Level = "unknown" });
            if (sourceErrors.Count > 0)
                items.Add(new ReportItem { Label = "启动来源覆盖", Value = "部分来源未能读取",
                    Detail = "已保留可读取结果。" + string.Join("；", sourceErrors), Level = "unknown" });
        }
        catch (Exception ex)
        {
            items.Add(new ReportItem { Label = "开机启动项", Value = "读取失败", Detail = ex.Message, Level = "unknown" });
        }

        return new ReportSection
        {
            Title = "启动项",
            ModuleKey = "startup",
            Summary = items.FirstOrDefault()?.Value ?? "",
            Level = Worst(items),
            Items = items
        };
    }

    private static string NormalizeLevel(string level) =>
        level is "ok" or "warn" or "bad" or "unknown" ? level : "";

    private static string Worst(IEnumerable<ReportItem> items)
    {
        var list = items.ToList();
        if (list.Any(i => i.Level == "bad")) return "bad";
        if (list.Any(i => i.Level == "warn")) return "warn";
        if (list.Any(i => i.Level == "unknown")) return "unknown";
        return list.Any(i => i.Level == "ok") ? "ok" : "";
    }

    /// <summary>导出 Markdown：给人看，也能直接贴到 issue / 笔记里。</summary>
    public static string ToMarkdown(HealthReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# WinKit 体检报告");
        sb.AppendLine();
        sb.AppendLine($"- 生成时间：{report.GeneratedAt:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- 计算机：{report.Machine}（{report.User}）");
        sb.AppendLine(report.IsComplete
            ? $"- 评分：**{report.Score} / 100（{report.Grade} 级）**"
            : "- 评分：**暂不评分（检查不完整）**");
        sb.AppendLine($"- 结论：{report.SummaryText}");
        sb.AppendLine();

        foreach (var section in report.Sections)
        {
            var badge = section.Level switch { "bad" => "❌", "warn" => "⚠️", "ok" => "✅", "unknown" => "❔", _ => "ℹ️" };
            sb.AppendLine($"## {badge} {section.Title}");
            sb.AppendLine();
            sb.AppendLine($"> {section.Summary}");
            sb.AppendLine();
            sb.AppendLine("| 检查项 | 结果 | 说明 |");
            sb.AppendLine("|---|---|---|");

            foreach (var item in section.Items)
            {
                var level = item.Level switch { "bad" => "❌", "warn" => "⚠️", "ok" => "✅", "unknown" => "❔ 未能确认", _ => "" };
                var label = EscapeMarkdownCell(item.Label);
                var value = EscapeMarkdownCell(item.Value);
                var detail = EscapeMarkdownCell(item.Detail);
                var mark = string.IsNullOrEmpty(level) ? "" : level + " ";
                sb.AppendLine($"| {label} | {mark}{value} | {detail} |");
            }

            sb.AppendLine();
        }

        sb.AppendLine("---");
        sb.AppendLine("由 WinKit 生成。报告只包含只读检查结果，未做任何修改。");
        return sb.ToString();
    }

    private static string EscapeMarkdownCell(string text) => text
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
        .Replace("\\", "\\\\").Replace("|", "\\|")
        .Replace("\r\n", "<br>").Replace("\r", "<br>").Replace("\n", "<br>");

    public static string ToJson(HealthReport report) => JsonSerializer.Serialize(report, JsonOptions);

    /// <summary>默认保存位置：%LOCALAPPDATA%\WinKit\Reports。</summary>
    public static string ReportDirectory { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinKit", "Reports");
}
