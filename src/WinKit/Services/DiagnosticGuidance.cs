namespace WinKit.Services;

/// <summary>A grouped warning with a factual explanation and a safe next step.</summary>
public sealed record DiagnosticIssue
{
    public required string RuleId { get; init; }
    public required string Title { get; init; }
    public required string Reason { get; init; }
    public required string Recommendation { get; init; }
    public required string ActionLabel { get; init; }
    public required string Target { get; init; }
    public required int Count { get; init; }
    public required AnomalySeverity Severity { get; init; }
    public required bool IsStale { get; init; }
    public AnomalyAlert? Alert { get; init; }
    public string SeverityText => Severity switch { AnomalySeverity.Critical => "严重", AnomalySeverity.Warning => "警告", _ => "信息" };
    public string CountText => Count > 1 ? $"{Count} 项" : "";
}

/// <summary>Maps established monitoring facts to explanations and navigation only; it never performs remediation.</summary>
public static class DiagnosticGuidance
{
    public static string RuleIdFor(AnomalyAlert alert)
    {
        var separator = alert.Id.IndexOf(':');
        return separator > 0 ? alert.Id[..separator] : alert.Id;
    }

    public static IReadOnlyList<DiagnosticIssue> Group(IEnumerable<AnomalyAlert> alerts)
    {
        ArgumentNullException.ThrowIfNull(alerts);
        return alerts.Where(alert => !alert.IsMuted && (alert.Severity is AnomalySeverity.Warning or AnomalySeverity.Critical))
            .GroupBy(RuleIdFor, StringComparer.Ordinal)
            .Select(group =>
            {
                var ordered = group.OrderByDescending(alert => alert.Severity)
                    .ThenBy(alert => alert.IsStale)
                    .ThenByDescending(alert => alert.LastSeen)
                    .ThenBy(alert => alert.Id, StringComparer.Ordinal).ToArray();
                var representative = ordered[0];
                var guidance = ForRule(group.Key, representative);
                return new DiagnosticIssue
                {
                    RuleId = group.Key,
                    Title = guidance.Title,
                    Reason = guidance.Reason + (ordered.Any(alert => alert.IsStale) ? " 部分相关证据已过期，当前情况需要重新采集确认。" : ""),
                    Recommendation = guidance.Recommendation,
                    ActionLabel = guidance.ActionLabel,
                    Target = guidance.Target,
                    Count = ordered.Length,
                    Severity = ordered.Max(alert => alert.Severity),
                    IsStale = ordered.Any(alert => alert.IsStale),
                    Alert = representative
                };
            })
            .OrderByDescending(issue => issue.Severity)
            .ThenBy(issue => issue.IsStale)
            .ThenByDescending(issue => issue.Alert?.LastSeen)
            .ThenBy(issue => issue.RuleId, StringComparer.Ordinal)
            .ToArray();
    }

    public static DiagnosticIssue ForAlert(AnomalyAlert alert)
    {
        ArgumentNullException.ThrowIfNull(alert);
        var rule = RuleIdFor(alert);
        var guidance = ForRule(rule, alert);
        return new DiagnosticIssue
        {
            RuleId = rule, Title = guidance.Title, Reason = alert.Detail + (alert.IsStale ? " 该证据已过期，当前情况需要重新采集确认。" : ""),
            Recommendation = guidance.Recommendation, ActionLabel = guidance.ActionLabel,
            Target = guidance.Target, Count = 1, Severity = alert.Severity,
            IsStale = alert.IsStale, Alert = alert
        };
    }

    private static (string Title, string Reason, string Recommendation, string ActionLabel, string Target) ForRule(string rule, AnomalyAlert alert) => rule switch
    {
        "process.handles" => ("进程句柄偏多", alert.Detail, "核对进程名称、PID、启动时间和句柄趋势。高句柄数或增长本身不证明资源泄漏。", "查看进程", "processes"),
        "process.commit" => ("进程私有提交偏高", alert.Detail, "核对进程实例、私有提交和采样趋势；趋势只能说明数值变化，不能单独证明泄漏。", "查看进程", "processes"),
        "process.threads" => ("进程线程数偏高", alert.Detail, "核对进程实例和线程数变化，并确认是否影响当前工作负载。", "查看进程", "processes"),
        "system.commit" => ("系统提交余量不足", alert.Detail, "核对系统提交总量、上限和可用余量，同时查看占用较高的进程。提交上限不等同物理内存。", "查看进程", "processes"),
        "system.physical" => ("可用物理内存偏低", alert.Detail, "核对当前工作负载及进程内存占用；先确认应用影响再决定后续操作。", "查看进程", "processes"),
        "system.disk" => ("磁盘可用空间偏低", alert.Detail, "先检查目标卷的大文件和可清理项目；扫描并预览清理内容后再决定是否删除。", "检查清理项", "clean"),
        "security.firewall" => ("防火墙配置需要检查", alert.Detail, "查看 Windows 安全中心中的防火墙配置文件，并结合当前网络与组织策略判断。", "打开防火墙设置", "windowsdefender://network"),
        "security.defender" => ("实时防护状态需要检查", alert.Detail, "查看 Windows 安全中心的病毒与威胁防护状态；其他防病毒软件或组织策略可能提供保护。", "打开安全中心", "windowsdefender://threatsettings"),
        "login.failures" => ("检测到多次登录失败", alert.Detail, "核对原始事件的来源、账户和时间；失败事件也可能来自错误配置或输错密码。", "查看登录证据", "diagnostics"),
        "login.success-after-failures" => ("失败后出现关联成功登录", alert.Detail, "核对同一来源与账户的事件记录和登录类型；时间关联不能单独证明入侵或因果关系。", "查看登录证据", "diagnostics"),
        "collector.unavailable" => ("采集源不可用或证据过期", alert.Detail, "检查采集状态和最近一次成功时间；保留的旧证据不能代表当前状态。", "查看采集状态", "diagnostics"),
        "coverage" => ("采集覆盖存在缺口", alert.Detail, "查看缺失来源和权限提示；未读取的数据保持未知，不能视为正常。", "查看采集状态", "diagnostics"),
        _ when rule.StartsWith("exposure.", StringComparison.Ordinal) => (alert.Title, alert.Detail, "查看本机网络与隧道证据。监听或配置记录本身不代表公网可达。", "查看网络证据", "diagnostics"),
        _ => (alert.Title, alert.Detail, "先核对原始采集证据与时间，再选择合适的处理方式。", "查看诊断证据", "diagnostics")
    };
}
