using System.Diagnostics;
using System.IO;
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
    public string StatusText => Level switch { "bad" => "异常", "warn" => "注意", "ok" => "正常", "unknown" => Value.Contains("未能确认", StringComparison.Ordinal) ? "" : "未能确认", _ => "" };
}

public sealed class ReportSection
{
    public string Title { get; init; } = "";
    public string ModuleKey { get; init; } = "";
    public string Summary { get; init; } = "";
    public string Level { get; init; } = "ok";
    public List<ReportItem> Items { get; init; } = new();
    // 展示可截断，评分必须包含全部已检查的分组。
    public int? AssessedBadCount { get; init; }
    public int? AssessedWarnCount { get; init; }
    public int BadCount => AssessedBadCount ?? Items.Count(i => i.Level == "bad");
    public int WarnCount => AssessedWarnCount ?? Items.Count(i => i.Level == "warn");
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

    public int WarnCount => Sections.Sum(s => s.WarnCount);
    public int BadCount => Sections.Sum(s => s.BadCount);

    public int UnknownCount => Sections.Count == 0 ? 1 : Sections.Sum(s =>
        s.Items.Count(i => i.Level == "unknown") + ((s.Items.Count == 0 || s.Level == "unknown") && !s.Items.Any(i => i.Level == "unknown") ? 1 : 0));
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
        => BuildAsync(progress, token).GetAwaiter().GetResult();

    public Task<HealthReport> BuildAsync(Action<string>? progress = null, CancellationToken token = default)
        => BuildAsync(progress, token, (source, budget, cancellation) =>
            ReportCollectionWorker.ReadAsync<ReportSection>(source, budget, cancellation));

    internal static async Task<HealthReport> BuildAsync(Action<string>? progress, CancellationToken token,
        Func<string, TimeSpan, CancellationToken, Task<ReportSection>> collect)
    {
        token.ThrowIfCancellationRequested();
        var sources = new[]
        {
            ("report-overview", "系统概览", "overview"),
            ("report-disks", "磁盘健康", "diskhealth"),
            ("report-events", "事件日志（近 7 天）", "events"),
            ("report-updates", "Windows 更新", "wupdate"),
            ("report-startup", "启动项", "startup")
        };
        var completed = 0;
        progress?.Invoke("正在并行采集 5 个体检分区…");
        var tasks = sources.Select(async entry =>
        {
            var (source, title, module) = entry;
            token.ThrowIfCancellationRequested();
            try
            {
                return await collect(source, TimeSpan.FromSeconds(8), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { return UnavailableSection(title, module, ex.Message); }
            finally { progress?.Invoke($"已完成 {Interlocked.Increment(ref completed)}/{sources.Length} 个体检分区"); }
        }).ToArray();
        // WhenAll 保持输入顺序，并在取消时等待所有 worker 完成退出清理。
        var sections = await Task.WhenAll(tasks).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return AssembleReport(sections.ToList());
    }

    internal static HealthReport AssembleReport(List<ReportSection> sections)
    {
        var score = Math.Max(0, 100 - sections.Sum(s => s.BadCount) * 8 - sections.Sum(s => s.WarnCount) * 3);
        return new HealthReport { Sections = sections, Score = score,
            Grade = score >= 90 ? "A" : score >= 75 ? "B" : score >= 60 ? "C" : "D" };
    }

    private static ReportSection UnavailableSection(string title, string module, string detail) => new()
    {
        Title = title, ModuleKey = module, Level = "unknown", Summary = "未能完成检查",
        Items = [new ReportItem { Label = title, Value = "未能确认", Detail = detail, Level = "unknown" }]
    };

    // 仅由固定来源的内部只读 worker 调用，父进程负责预算和强制清理。
    internal static async Task<ReportSection> ReadWorkerSectionAsync(string source) => source switch
    {
        "report-overview" => BuildOverview(), "report-disks" => await BuildDisksAsync().ConfigureAwait(false),
        "report-events" => await BuildEventsAsync().ConfigureAwait(false), "report-updates" => BuildUpdates(),
        "report-startup" => BuildStartup(),
        _ => throw new ArgumentException("不支持的报告采集来源", nameof(source))
    };

    private static ReportSection BuildOverview()
    {
        // 卷占用由磁盘分区、待重启由更新分区统一评估，概览不重复列出。
        var cards = new SystemOverviewService().Load().Where(card => card.Title != "存储").ToList();
        var items = new List<ReportItem>();

        foreach (var card in cards)
        {
            foreach (var item in card.Items)
            {
                if (item.Label == "待重启") continue;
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

    private static async Task<ReportSection> BuildDisksAsync()
    {
        var (disks, volumes, error) = await new DiskHealthService().LoadAsync().ConfigureAwait(false);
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

    private static async Task<ReportSection> BuildEventsAsync()
    {
        return BuildEventSection(await new EventLogService().ReadAsync(days: 7).ConfigureAwait(false));
    }

    internal static ReportSection BuildEventSection(EventLogReadResult result)
    {
        var groups = result.Groups;
        var items = new List<ReportItem>();

        foreach (var group in groups)
        {
            items.Add(new ReportItem
            {
                Label = group.Category,
                Value = $"{group.Provider} #{group.EventId} · {group.CountText}",
                Detail = $"最后出现 {group.LastText}",
                // 事件量大的分类不代表本机有病：蓝屏/意外关机记为异常，应用崩溃/更新失败/磁盘存储记为注意，其余只列出
                Level = group.Category is "蓝屏 / 意外关机" ? "bad"
                    : group.Category is "应用崩溃" or "更新失败" or "磁盘 / 存储" ? "warn"
                    : ""
            });
        }

        if (groups.Count == 0 && result.SuccessfulLogs > 0 && result.Error is null)
            items.Add(new ReportItem { Label = "读取范围", Value = "已读取的日志中未发现错误或严重事件", Level = "ok" });
        var allBad = items.Count(i => i.Level == "bad");
        var allWarn = items.Count(i => i.Level == "warn");
        var overallLevel = Worst(items);
        var hidden = Math.Max(0, items.Count - 10);
        items = items.Take(10).ToList();
        if (hidden > 0)
            items.Add(new ReportItem { Label = "其余分组", Value = $"另 {hidden} 组已纳入评分",
                Detail = $"全部分组：{allBad} 项异常、{allWarn} 项注意；展示前 10 组。" });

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
            Level = overallLevel == "bad" ? "bad" : overallLevel == "warn" ? "warn" : Worst(items),
            AssessedBadCount = allBad,
            AssessedWarnCount = allWarn + (result.LimitedLogs > 0 ? 1 : 0),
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

        var pendingReboot = service.PendingReboot();
        items.Add(new ReportItem
        {
            Label = "待重启",
            Value = pendingReboot ? "有挂起的重启" : "无",
            Level = pendingReboot ? "warn" : "ok"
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
            sb.AppendLine($"> {section.Summary.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\n> ")}");
            sb.AppendLine();
            sb.AppendLine("| 检查项 | 结果 | 说明 |");
            sb.AppendLine("|---|---|---|");

            foreach (var item in section.Items)
            {
                var level = item.Level switch { "bad" => "❌", "warn" => "⚠️", "ok" => "✅", "unknown" => item.Value.Contains("未能确认", StringComparison.Ordinal) ? "❔" : "❔ 未能确认", _ => "" };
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

/// <summary>同步注册表、卷、COM 读取隔离在本程序的只读子进程中；超时/取消先终止并确认退出。</summary>
internal static class ReportCollectionWorker
{
    internal const string Switch = "--internal-read-worker";
    internal const int MaxOutputCharacters = 1024 * 1024;
    private static readonly HashSet<string> Sources = new(StringComparer.Ordinal)
    { "overview", "update-history", "report-overview", "report-disks", "report-events", "report-updates", "report-startup" };

    internal static bool IsInvocation(string[] arguments) => arguments.Contains(Switch, StringComparer.Ordinal);

    internal static async Task<int> RunAsync(string[] arguments)
    {
        if (arguments.Length != 2 || arguments[0] != Switch || !Sources.Contains(arguments[1])) return 2;
        try
        {
            object data = arguments[1] switch
            {
                "overview" => new SystemOverviewService().Load(),
                "update-history" => WindowsUpdateService.ReadInstalledInWorker(),
                _ => await HealthReportService.ReadWorkerSectionAsync(arguments[1]).ConfigureAwait(false)
            };
            var json = JsonSerializer.Serialize(data, data.GetType());
            if (json.Length > MaxOutputCharacters) return 3;
            using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
            output.Write(json);
            return 0;
        }
        catch (Exception ex)
        {
            using var error = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false));
            error.Write(ex.Message.Length <= 2048 ? ex.Message : ex.Message[..2048]);
            return 1;
        }
    }

    internal static ProcessStartInfo CreateStartInfo(string source)
    {
        if (!Sources.Contains(source)) throw new ArgumentException("不支持的只读采集来源", nameof(source));
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法定位当前程序");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var name = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name;
            if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("无法定位采集程序集名称");
            var assembly = Path.Combine(AppContext.BaseDirectory, name + ".dll");
            if (!File.Exists(assembly)) throw new InvalidOperationException("无法定位采集程序集");
            start.ArgumentList.Add(assembly);
        }
        start.ArgumentList.Add(Switch);
        start.ArgumentList.Add(source);
        return start;
    }

    internal static async Task<T> ReadAsync<T>(string source, TimeSpan budget, CancellationToken cancellationToken,
        Func<ProcessStartInfo>? createStartInfo = null)
    {
        if (!Sources.Contains(source)) throw new ArgumentException("不支持的只读采集来源", nameof(source));
        if (budget <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(budget));
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(budget);
        using var process = new Process { StartInfo = createStartInfo?.Invoke() ?? CreateStartInfo(source) };
        if (!process.Start()) throw new InvalidOperationException("无法启动只读采集进程");
        async Task<string> ReadStream(StreamReader reader, int limit)
        {
            try { return await ReadBoundedAsync(reader, limit, deadline.Token).ConfigureAwait(false); }
            catch { deadline.Cancel(); throw; }
        }
        var output = ReadStream(process.StandardOutput, MaxOutputCharacters);
        var error = ReadStream(process.StandardError, 4096);
        var exit = process.WaitForExitAsync(deadline.Token);
        try
        {
            // 任一流越界应立即停止进程，不能等到另一个未结束的任务。
            var reads = Task.WhenAll(output, error);
            var first = await Task.WhenAny(reads, exit).ConfigureAwait(false);
            await first.ConfigureAwait(false);
            await reads.ConfigureAwait(false);
            await exit.ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"只读采集失败（退出码 {process.ExitCode}）：{await error.ConfigureAwait(false)}");
            return JsonSerializer.Deserialize<T>(await output.ConfigureAwait(false))
                ?? throw new InvalidDataException("只读采集返回了空结果");
        }
        catch (Exception ex)
        {
            deadline.Cancel();
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                if (!process.WaitForExit(3000))
                    throw new InvalidOperationException("只读采集进程未能在清理预算内退出");
            }
            catch (Exception cleanup)
            {
                throw new InvalidOperationException("未能确认只读采集进程已退出，未将采集视为完成", new AggregateException(ex, cleanup));
            }
            // 清理后观察所有异步流与等待；没有遗留的同步采集 Task。
            try { await Task.WhenAll(output, error, exit).ConfigureAwait(false); } catch (Exception) { }
            if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
            // 输出越界先取消其余等待；仍保留造成取消的原始流错误。
            var failure = output.Exception?.GetBaseException() ?? error.Exception?.GetBaseException() ?? ex;
            if (failure is OperationCanceledException) throw new TimeoutException($"只读采集超过 {budget.TotalSeconds:0.##} 秒，采集进程已退出", failure);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            throw;
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int limit, CancellationToken token)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (count == 0) return text.ToString();
            if (text.Length + count > limit) throw new InvalidDataException("只读采集输出超过大小上限");
            text.Append(buffer, 0, count);
        }
    }
}
