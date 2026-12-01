using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace WinKit.Services;

public sealed record AnomalyEvaluation(IReadOnlyList<AnomalyAlert> Alerts, IReadOnlyList<AnomalyAlert> Notifications);

/// <summary>Deterministic rule evaluation over supplied snapshots. No host access, remediation, or causal attribution.</summary>
public sealed class AnomalyRuleEngine
{
    private readonly Dictionary<string, List<(DateTimeOffset Time, MonitoringProcessSample Sample)>> _trends = new();
    private readonly Dictionary<string, LoginEventItem> _logins = new();
    private Dictionary<string, AnomalyAlert> _active = new();
    private DateTimeOffset? _processTime;
    private DateTimeOffset? _exposureTime;

    public AnomalyEvaluation Evaluate(MonitoringSnapshot snapshot, MonitoringSettings? configuration = null)
    {
        var settings = (configuration ?? new()).Normalize();
        if (!settings.Enabled) { Reset(); return new([], []); }
        var now = snapshot.CapturedAt;
        var candidates = new Dictionary<string, AnomalyAlert>(StringComparer.Ordinal);
        void Add(string rule, string key, AnomalySeverity severity, string title, string detail, string source,
            IEnumerable<string> evidence, MonitoringProcessSample? process = null)
        {
            var id = $"{rule}:{key}";
            var muted = settings.MuteUntil > now || settings.MutedRules.Contains(rule, StringComparer.OrdinalIgnoreCase)
                || settings.MutedRules.Contains(id, StringComparer.OrdinalIgnoreCase);
            var state = snapshot.StateFor(source);
            var stale = ExposureSources.All.Contains(source) && !snapshot.IsSourceFresh(source);
            // A partial result can add known facts, but cannot refresh an established observation.
            if (stale && _active.TryGetValue(id, out var established))
            {
                candidates[id] = established with { IsStale = true, IsMuted = muted };
                return;
            }
            var observedAt = (stale ? state?.AttemptedAt : state?.LastSuccessfulAt) ?? now;
            var alert = new AnomalyAlert
            {
                Id = id, Severity = severity, Title = title, Detail = detail, Source = source,
                Evidence = evidence.Select(e => Clip(e, 1024)).Take(16).ToArray(), FirstSeen = observedAt, LastSeen = observedAt,
                ProcessId = process?.ProcessId, ProcessStartTimeUtcTicks = process?.StartTimeUtcTicks, IsMuted = muted, IsStale = stale
            };
            if (candidates.TryGetValue(id, out var previous))
                alert = alert with { Severity = (AnomalySeverity)Math.Max((int)severity, (int)previous.Severity),
                    Evidence = previous.Evidence.Concat(alert.Evidence).Distinct().Take(16).ToArray(),
                    Detail = previous.Detail == detail ? detail : previous.Detail + "；" + detail };
            candidates[id] = alert;
        }

        if (snapshot.IsSourceFresh("Processes"))
        {
            var sampledAt = snapshot.Collectors.First(c => c.Source == "Processes").LastSuccessfulAt ?? now;
            var isNewSample = sampledAt != _processTime;
            foreach (var p in snapshot.Processes.Take(8192))
            {
                if (!string.IsNullOrWhiteSpace(p.ExecutablePath) && settings.WhitelistedProcessPaths.Contains(p.ExecutablePath, StringComparer.OrdinalIgnoreCase)) continue;
                var identity = p.Identity;
                if (isNewSample && p.StartTimeUtcTicks is > 0)
                {
                    if (!_trends.TryGetValue(identity, out var values)) _trends[identity] = values = new();
                    if (values.Count == 0 || sampledAt > values[^1].Time) values.Add((sampledAt, p));
                    values.RemoveAll(s => s.Time < sampledAt.AddSeconds(-settings.GrowthWindowSeconds));
                    if (values.Count > 64) values.RemoveRange(0, values.Count - 64);
                }
                CheckMetric("handles", "句柄", p.HandleCount, settings.HandleWarning, settings.HandleCritical, settings.HandleGrowthMinimum, p, s => s.HandleCount);
                CheckMetric("commit", "私有提交内存", p.CommitBytes, settings.CommitWarningBytes, settings.CommitCriticalBytes, settings.CommitGrowthMinimumBytes, p, s => s.CommitBytes);
                CheckMetric("threads", "线程", p.ThreadCount, settings.ThreadWarning, settings.ThreadCritical, settings.ThreadGrowthMinimum, p, s => s.ThreadCount);
            }
            if (isNewSample)
            {
                _processTime = sampledAt;
                var identities = snapshot.Processes.Select(p => p.Identity).ToHashSet();
                foreach (var key in _trends.Keys.Where(k => !identities.Contains(k)).ToArray()) _trends.Remove(key);
            }

            void CheckMetric(string metric, string label, long? value, long warning, long critical, long minimum,
                MonitoringProcessSample p, Func<MonitoringProcessSample, long?> selector)
            {
                if (value is null or < 0) return;
                var evidence = new List<string> { $"PID={p.ProcessId}; start={p.StartTimeUtcTicks?.ToString() ?? "未知"}; {label}={value.Value.ToString(CultureInfo.InvariantCulture)}" };
                var reasons = new List<string>();
                var severity = AnomalySeverity.Warning;
                if (value >= warning) { reasons.Add($"{label}达到配置阈值 {warning}"); if (value >= critical) severity = AnomalySeverity.Critical; }
                if (_trends.TryGetValue(p.Identity, out var values) && values.Count >= 2)
                {
                    var previous = selector(values[^2].Sample);
                    var elapsed = values[^1].Time - values[^2].Time;
                    if (previous is >= 0 && elapsed > TimeSpan.Zero && elapsed <= TimeSpan.FromSeconds(settings.SampleIntervalSeconds * 3)
                        && value - previous >= minimum && value - previous >= Math.Max(1, previous.Value) * settings.SpikeRatio)
                        reasons.Add($"单次采样突增 {value - previous}（{elapsed.TotalSeconds:F0} 秒）");
                    var window = values.TakeLast(settings.GrowthSamples).ToArray();
                    if (window.Length >= settings.GrowthSamples && window[^1].Time - window[0].Time >= TimeSpan.FromSeconds(settings.SampleIntervalSeconds * (settings.GrowthSamples - 1)))
                    {
                        var metricValues = window.Select(v => selector(v.Sample)).ToArray();
                        var valid = metricValues.All(v => v is >= 0);
                        var monotonic = valid && Enumerable.Range(1, metricValues.Length - 1).All(i => metricValues[i] >= metricValues[i - 1]);
                        var strict = valid && Enumerable.Range(1, metricValues.Length - 1).Count(i => metricValues[i] > metricValues[i - 1]) >= metricValues.Length - 2;
                        var delta = valid ? metricValues[^1]!.Value - metricValues[0]!.Value : 0;
                        if (monotonic && strict && delta >= minimum && delta >= Math.Max(1, metricValues[0]!.Value) * settings.GrowthRatio)
                            reasons.Add($"连续 {window.Length} 次采样持续增长 {delta}；这是资源趋势，不证明泄漏");
                        if (valid) evidence.Add($"趋势 {window[0].Time:O}–{window[^1].Time:O}: {string.Join(",", metricValues)}");
                    }
                }
                if (reasons.Count > 0) Add("process." + metric, p.Identity, severity, $"{Clip(p.Name, 96)} {label}异常", string.Join("；", reasons), "Processes", evidence, p);
            }
            var missing = snapshot.Processes.Count(p => p.HandleCount is null || p.CommitBytes is null || p.ThreadCount is null);
            Coverage("Processes", snapshot.ProcessIssues.Concat(missing > 0 ? [$"{missing} 个进程的部分计数无法读取；未知值不按零处理"] : []));
        }

        if (snapshot.IsSourceFresh("System") && snapshot.System is { } system)
        {
            if (system.CommitLimitBytes is > 0 && system.CommitTotalBytes is >= 0)
            {
                var ratio = (double)system.CommitTotalBytes.Value / system.CommitLimitBytes.Value;
                if (ratio >= settings.CommitUsedWarningRatio) Add("system.commit", "system", ratio >= settings.CommitUsedCriticalRatio ? AnomalySeverity.Critical : AnomalySeverity.Warning,
                    "系统提交余量不足", $"已用提交 {ratio:P1}；剩余 {system.CommitAvailableBytes} 字节。提交上限包含分页文件，不等同物理内存。", "System",
                    [$"total={system.CommitTotalBytes}; limit={system.CommitLimitBytes}; available={system.CommitAvailableBytes}"]);
            }
            if (system.PhysicalAvailableBytes is >= 0 && system.PhysicalAvailableBytes <= settings.PhysicalAvailableWarningBytes)
                Add("system.physical", "system", AnomalySeverity.Warning, "可用物理内存偏低", $"可用 {system.PhysicalAvailableBytes} 字节", "System", [$"physicalAvailable={system.PhysicalAvailableBytes}; physicalTotal={system.PhysicalTotalBytes}"]);
            Coverage("System", system.Issues.Concat(system.CommitLimitBytes is not > 0 || system.CommitTotalBytes is null ? ["系统提交计数不可用，不能视为提交余量充足"] : [])
                .Concat(system.PhysicalAvailableBytes is null ? ["可用物理内存计数不可用"] : []));
        }
        if (snapshot.IsSourceFresh("Security") && snapshot.Security is { } security)
        {
            if (security.FirewallEnabled == false) Add("security.firewall", "system", AnomalySeverity.Warning, "部分防火墙配置文件已关闭", "只读检查发现至少一个配置文件未启用；请结合当前网络配置确认。", "Security", ["Get-NetFirewallProfile: Enabled=false"]);
            if (security.DefenderEnabled == false) Add("security.defender", "system", AnomalySeverity.Warning, "Defender 实时防护未启用", "可能由其他杀毒软件或组织策略接管；状态本身不证明入侵。", "Security", ["Get-MpComputerStatus: RealTimeProtectionEnabled=false"]);
            foreach (var disk in security.Disks.Where(d => d.HasCapacity))
            {
                var ratio = (double)disk.AvailableBytes / disk.TotalBytes;
                if (ratio <= settings.DiskAvailableWarningRatio) Add("system.disk", Hash(disk.Identity), ratio <= settings.DiskAvailableCriticalRatio ? AnomalySeverity.Critical : AnomalySeverity.Warning,
                    $"{Clip(disk.Name, 64)} 磁盘余量不足", $"可用 {ratio:P1}（{disk.AvailableBytes} 字节）", "Security", [$"volume={disk.Name}; available={disk.AvailableBytes}; total={disk.TotalBytes}"]);
            }
            var issues = security.Issues.Concat(security.FirewallEnabled is null ? ["防火墙状态未知，不能视为已开启"] : [])
                .Concat(security.DefenderEnabled is null ? ["Defender 状态未知（可能不可用或权限不足）"] : [])
                .Concat(security.Disks.Where(d => !d.HasCapacity).Select(d => $"卷 {d.Name} 容量未知；不能据此解除旧告警"));
            Coverage("Security", issues);
        }

        if (snapshot.Exposure is { } exposure)
        {
            if (_exposureTime != exposure.CollectedAt)
            {
                foreach (var login in exposure.LoginEvents.Take(10000))
                {
                    var key = login.RecordId.HasValue ? $"{login.Channel}:{login.RecordId}"
                        : Hash($"{login.Channel}|{login.EventId}|{login.TimeCreated:O}|{login.SourceAddress}|{login.Account}|{login.LogonType}|{login.Outcome}|{login.Workstation}|{login.ProcessName}");
                    _logins[key] = login;
                }
                _exposureTime = exposure.CollectedAt;
            }
            var retention = now.AddSeconds(-Math.Max(settings.LoginWindowSeconds, settings.LoginCorrelationSeconds) - settings.LoginWindowSeconds);
            foreach (var key in _logins.Where(p => p.Value.TimeCreated < retention || p.Value.TimeCreated > now).Select(p => p.Key).ToArray()) _logins.Remove(key);
            if (_logins.Count > 10000) foreach (var key in _logins.OrderBy(p => p.Value.TimeCreated).Take(_logins.Count - 10000).Select(p => p.Key).ToArray()) _logins.Remove(key);
            var remote = _logins.Values.Where(e => IPAddress.TryParse(e.SourceAddress, out _) && !settings.WhitelistedSourceAddresses.Any(a => SameAddress(a, e.SourceAddress))).ToArray();
            var groups = remote.Where(e => e.EventId == 4625 && e.TimeCreated >= now.AddSeconds(-settings.LoginWindowSeconds)).GroupBy(e => LoginKey(e));
            foreach (var group in groups.Where(g => g.Count() >= settings.LoginFailureCount))
            {
                var first = group.OrderBy(e => e.TimeCreated).First();
                Add("login.failures", Hash(group.Key), AnomalySeverity.Warning, "同一来源与账户出现多次登录失败",
                    $"{settings.LoginWindowSeconds} 秒窗口内 {group.Count()} 条 4625；失败也可能是错误配置或用户输错密码。", ExposureSources.Logins,
                    [$"source={first.SourceAddress}; account={first.Account}; count={group.Count()}; first={first.TimeCreated:O}; last={group.Max(e => e.TimeCreated):O}"]);
            }
            // Key each failure once instead of rebuilding both keys for every success/failure pair.
            var failuresByKey = remote.Where(e => e.EventId == 4625).ToLookup(e => LoginKey(e), StringComparer.Ordinal);
            foreach (var success in remote.Where(e => e.EventId == 4624 && e.TimeCreated >= now.AddSeconds(-settings.LoginCorrelationSeconds)))
            {
                var successKey = LoginKey(success);
                var failures = failuresByKey[successKey].Where(e => e.TimeCreated <= success.TimeCreated && e.TimeCreated >= success.TimeCreated.AddSeconds(-settings.LoginWindowSeconds)).ToArray();
                if (failures.Length < settings.LoginFailureCount) continue;
                Add("login.success-after-failures", Hash(successKey), AnomalySeverity.Warning, "多次失败后出现同来源同账户成功登录",
                    "这是日志的时间关联，不是入侵结论，也不能据此认定与进程资源异常存在因果关系。", ExposureSources.Logins,
                    [$"source={success.SourceAddress}; account={success.Account}; precedingFailures={failures.Length}; success={success.TimeCreated:O}; logonType={success.LogonType}"]);
            }
            var listeners = exposure.Connections.Take(8192)
                .Where(c => c.State.Equals("Listen", StringComparison.OrdinalIgnoreCase) || c.State.Equals("Listening", StringComparison.OrdinalIgnoreCase)
                    || c.Protocol.StartsWith("UDP", StringComparison.OrdinalIgnoreCase))
                .Where(c => IPAddress.TryParse(c.LocalAddress, out var local) && !IPAddress.IsLoopback(local))
                .Select(c => (Connection: c, Key: Hash($"{c.Protocol}|{c.LocalAddress}|{c.LocalPort}|{c.ProcessId}|{c.ProcessStartTimeUtcTicks}")))
                .DistinctBy(c => c.Key).ToArray();
            bool KnownListener(string key) => _active.ContainsKey("exposure.listener:" + key);
            var staleListenerCount = snapshot.IsSourceFresh(ExposureSources.Network) ? 0
                : _active.Values.Count(a => a.Id.StartsWith("exposure.listener:", StringComparison.Ordinal));
            // Stable selection prevents a row-order change from manufacturing resolution. Reserve room for stale established facts.
            var visibleListeners = listeners.Where(c => KnownListener(c.Key))
                .Concat(listeners.Where(c => !KnownListener(c.Key)).OrderBy(c => c.Key, StringComparer.Ordinal).Take(Math.Max(0, 256 - staleListenerCount)))
                .Take(256).ToArray();
            foreach (var (connection, key) in visibleListeners)
                Add("exposure.listener", key, AnomalySeverity.Information, "非回环地址存在本机监听端点",
                    "本机绑定不代表可以从公网访问；仍受路由、NAT 和防火墙限制。", ExposureSources.Network,
                    [$"{connection.Protocol} {connection.LocalAddress}:{connection.LocalPort}; PID={connection.ProcessId}; direction={connection.Direction}"]);
            foreach (var tunnel in exposure.Tunnels.Take(128).Where(t => t.Enabled && t.ConfirmedProcessConfig))
                Add("exposure.frp", Hash($"{tunnel.ProcessId}|{tunnel.ProcessStartTimeUtcTicks}|{tunnel.ConfigPath}|{tunnel.Name}"), AnomalySeverity.Information,
                    $"frp 隧道配置：{Clip(tunnel.Name, 96)}", "发现正在运行的 frpc 配置映射；配置不证明服务器已接受映射或公网可达。", ExposureSources.Frp,
                    [$"PID={tunnel.ProcessId}; type={tunnel.Type}; localPort={tunnel.LocalPort}; remotePort={tunnel.RemotePort}; confirmed={tunnel.ConfirmedProcessConfig}"]);
            Coverage("Exposure", exposure.Issues.Concat(ExposureSources.All.SelectMany(s => exposure.StateFor(s).Issues.Concat(exposure.StateFor(s).Notes)))
                .Concat(listeners.Length > visibleListeners.Length ? [$"已扫描最多 8192 行；发现 {listeners.Length} 个非回环监听端点，告警最多显示 256 条，其余未展示不代表正常"] : []));
        }

        foreach (var state in snapshot.Collectors.Where(c => c.IsStale && (!c.IsRunning || c.TimedOut || !string.IsNullOrEmpty(c.Error))))
            Add("collector.unavailable", state.Source, AnomalySeverity.Warning, $"{state.Source} 采集不可用或过期",
                state.TimedOut ? "采集超时，已请求取消；该任务结束前不会启动同源新任务。保留最后成功数据。" : "保留最后成功数据，未知状态不能视为正常。", "Collection:" + state.Source,
                [$"lastSuccess={state.LastSuccessfulAt:O}; attempted={state.AttemptedAt:O}; running={state.IsRunning}; {Clip(state.Error, 512)}"]);

        // Failure preserves the last established anomaly without refreshing its observation timestamp.
        foreach (var old in _active.Values.Where(a => snapshot.StateFor(a.Source) is { IsStale: true }
            || ExposureSources.All.Contains(a.Source) && !snapshot.IsSourceFresh(a.Source) || MetricUnknown(a)))
            if (!candidates.ContainsKey(old.Id)) candidates[old.Id] = old with { IsStale = true, IsMuted = settings.MuteUntil > now || settings.MutedRules.Any(r => string.Equals(r, old.Id, StringComparison.OrdinalIgnoreCase) || old.Id.StartsWith(r + ":", StringComparison.OrdinalIgnoreCase)) };
        var notifications = new List<AnomalyAlert>();
        foreach (var pair in candidates.ToArray())
        {
            var alert = pair.Value;
            if (_active.TryGetValue(pair.Key, out var old)) alert = alert with { FirstSeen = old.FirstSeen };
            if (!alert.IsStale && !alert.IsMuted && (!_active.TryGetValue(pair.Key, out old) || alert.Severity > old.Severity || old.IsMuted)) notifications.Add(alert);
            candidates[pair.Key] = alert;
        }
        _active = candidates;
        return new(candidates.Values.OrderByDescending(a => a.Severity).ThenBy(a => a.Id, StringComparer.Ordinal).ToArray(), notifications.ToArray());

        bool MetricUnknown(AnomalyAlert alert)
        {
            if (alert.Source == "Processes" && alert.ProcessId.HasValue)
            {
                var process = snapshot.Processes.FirstOrDefault(p => p.ProcessId == alert.ProcessId && (p.StartTimeUtcTicks is null || p.StartTimeUtcTicks == alert.ProcessStartTimeUtcTicks));
                return process is not null && (alert.Id.StartsWith("process.handles:", StringComparison.Ordinal) && process.HandleCount is null
                    || alert.Id.StartsWith("process.commit:", StringComparison.Ordinal) && process.CommitBytes is null
                    || alert.Id.StartsWith("process.threads:", StringComparison.Ordinal) && process.ThreadCount is null);
            }
            return alert.Id.StartsWith("system.commit:", StringComparison.Ordinal) && (snapshot.System?.CommitTotalBytes is null || snapshot.System.CommitLimitBytes is not > 0)
                || alert.Id.StartsWith("system.physical:", StringComparison.Ordinal) && snapshot.System?.PhysicalAvailableBytes is null
                || alert.Id.StartsWith("security.firewall:", StringComparison.Ordinal) && snapshot.Security?.FirewallEnabled is null
                || alert.Id.StartsWith("security.defender:", StringComparison.Ordinal) && snapshot.Security?.DefenderEnabled is null
                // Absence, unreadable capacity and a replacement volume mounted at the same letter are not recovery evidence.
                || alert.Id.StartsWith("system.disk:", StringComparison.Ordinal) && !(snapshot.Security?.Disks.Any(d => d.HasCapacity && alert.Id == "system.disk:" + Hash(d.Identity)) ?? false);
        }

        void Coverage(string source, IEnumerable<string> issues)
        {
            var values = issues.Where(s => !string.IsNullOrWhiteSpace(s)).Take(12).ToArray();
            if (values.Length > 0) Add("coverage", source, AnomalySeverity.Information, $"{source} 存在采集覆盖缺口",
                "受保护数据、权限限制或未配置的来源无法完整判断；不会自动修改审计或安全策略。", source, values);
        }
    }

    public void Reset() { _active.Clear(); _trends.Clear(); _logins.Clear(); _processTime = null; _exposureTime = null; }
    private static string LoginKey(LoginEventItem e) => $"{(IPAddress.TryParse(e.SourceAddress, out var ip) ? ip.MapToIPv6().ToString() : e.SourceAddress)}|{e.Account.ToUpperInvariant()}";
    private static bool SameAddress(string a, string b) => IPAddress.TryParse(a, out var x) && IPAddress.TryParse(b, out var y) && x.MapToIPv6().Equals(y.MapToIPv6());
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..24];
    private static string Clip(string? value, int length) => string.IsNullOrEmpty(value) ? "" : value.Length <= length ? value : value[..length];
}
