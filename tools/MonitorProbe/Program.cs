using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WinKit.Services;

internal static partial class Program
{
    private static readonly DateTimeOffset Epoch = new(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);
    private static readonly List<ProbeResult> Results = [];
    private static string Root = "";
    private static int Assertions;

    public static async Task<int> Main()
    {
        var probe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../.."));
        var artifacts = Path.Combine(probe, "artifacts");
        Root = Path.Combine(artifacts, "fixtures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        var watch = Stopwatch.StartNew();
        Console.WriteLine("MonitorProbe: source-linked monitoring code + production Exposure service/models; fake providers + in-memory test encryption only.");
        try
        {
            Run("diagnostic guidance groups rules and preserves stale evidence", DiagnosticGuidanceGroups);
            Run("settings normalization and defensive copies", SettingsNormalization);
            Run("process path cache respects birth identity, expiry and denied access", ProcessPathCache);
            await RunAsync("security queries use their independent slower cadence", SecurityCadence);
            Run("R14 disk disappearance, unknown capacity and volume identity", DiskEvidenceRecovery);
            Run("R16 event history preserves resolved time and state", HistoryEventState);
            Run("R18 decrypted schema isolation and oversized segment accounting", HistoryInnerSchema);
            await RunAsync("R17 export snapshot does not block append/clear and obeys budgets", HistorySnapshotConcurrency);
            Run("absolute/spike cause merge and notification upgrades", AbsoluteSpikeNotifications);
            Run("sustained trends require elapsed samples", SustainedTrend);
            Run("PID reuse and unavailable start identity do not inherit trends", IdentityIsolation);
            Run("duplicate snapshots do not create samples or refresh observations", DuplicateSamples);
            Run("source failure and unknown metric retain stale evidence", StaleEvidence);
            Run("exact-path whitelist, mute and unmute", WhitelistAndMute);
            Run("system commit, physical, disk, firewall and Defender rules", SystemRules);
            Run("4625 deduplication and account-specific temporal association", LoginCorrelation);
            Run("missing-record login signatures preserve distinct events", LoginFallbackIdentity);
            Run("listener and confirmed-frp facts never assert public access", ExposureFacts);
            Run("late UDP/IPv6, bounded listener selection and stable coverage", ListenerCoverage);
            Run("collection gaps remain visible and initial work is not failure", CollectionGaps);
            Run("history encryption, closed export schema and fresh aliases", HistoryPrivacy);
            Run("same-hour history segments return latest alerts before random names", HistorySegmentOrder);
            Run("malformed history envelopes preserve readable peers and skipped counts", HistoryCorruptEnvelopes);
            Run("redacted history keeps allowlisted collector logon codes only", HistoryLogonTypes);
            Run("7/30 day retention, hard capacity and scoped clear", HistoryRetentionCapacity);
            Run("history disable and protection failure have no plaintext fallback", HistoryDisableFailure);
            Run("settings atomic protected persistence rejects tampering and unknown fields", SettingsPersistence);
            await RunAsync("bounded query output handles success, overflow and cancellation", BoundedReader);
            await RunAsync("production Exposure service integrates success and partial failures", ProductionExposureIntegration);
            await RunAsync("source-specific recovery never falsely resolves encrypted history", ExposureRetentionHistory);
            await RunAsync("exposure transport failures retain stale children until recovery", ExposureTransportFailure);
            await RunAsync("exposure transport exceptions expire old rows without resolving facts", () => ExposureTransportExpiry(false));
            await RunAsync("exposure hung timeouts expire old rows without resolving facts", () => ExposureTransportExpiry(true));
            await RunAsync("manual refresh honors intervals and preserves last success", RefreshAndStale);
            await RunAsync("concurrent refreshes never overlap one collector", ConcurrentRefresh);
            await RunAsync("timeout cancels, quarantines, discards late result and recovers", TimeoutQuarantine);
            await RunAsync("waiter cancellation and shutdown never await hung native work", CancellationShutdown);
            await RunAsync("disabled service does not collect and publishes disabled state", DisabledState);
            await RunAsync("slow exposure does not block independent light captures", IndependentCadence);
            var summary = new { mode = "fake-providers; production ExposureSnapshotService + ExposureModels; no host collection", assertions = Assertions, passed = Results.Count(r => r.Passed), failed = Results.Count(r => !r.Passed), elapsedMs = watch.ElapsedMilliseconds, results = Results };
            File.WriteAllText(Path.Combine(artifacts, "latest-summary.json"), JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"RESULT {summary.passed}/{Results.Count} groups passed; {Assertions} assertions; {watch.ElapsedMilliseconds} ms");
            return summary.failed == 0 ? 0 : 1;
        }
        finally
        {
            // Only this unique fixture directory under MonitorProbe is ever removed.
            if (Root.StartsWith(artifacts + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && Directory.Exists(Root)) Directory.Delete(Root, true);
        }
    }
    private static void Check(bool condition, string message) { Assertions++; if (!condition) throw new InvalidOperationException(message); }
    private static void Run(string name, Action test) => RunAsync(name, () => { test(); return Task.CompletedTask; }).GetAwaiter().GetResult();
    private static async Task RunAsync(string name, Func<Task> test)
    {
        var watch = Stopwatch.StartNew();
        try { await test(); Results.Add(new(name, true, watch.ElapsedMilliseconds, null)); Console.WriteLine("PASS " + name); }
        catch (Exception ex) { Results.Add(new(name, false, watch.ElapsedMilliseconds, ex.ToString())); Console.WriteLine($"FAIL {name}: {ex}"); }
    }
    private static void Throws<T>(Action action) where T : Exception { Assertions++; try { action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception { Assertions++; try { await action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
    private static string DirectoryFor(string name) { var path = Path.Combine(Root, name); Directory.CreateDirectory(path); return path; }
    private static MonitoringProcessSample Process(int handles = 10, long? start = 123, int pid = 42) => new() { ProcessId = pid, Name = "worker", ExecutablePath = @"C:\Trusted\worker.exe", StartTimeUtcTicks = start, HandleCount = handles, CommitBytes = 32L << 20, ThreadCount = 8, WorkingSetBytes = 16L << 20 };
    private static MonitoringProcessBatch Batch(DateTimeOffset time, params MonitoringProcessSample[] processes) => new() { CollectedAt = time, Items = processes };
    private static MonitoringSnapshot Snapshot(DateTimeOffset time, params MonitoringProcessSample[] processes) => new()
    {
        CapturedAt = time, Processes = processes,
        Collectors = new[] { "Processes", "System", "Exposure", "Security" }.Select(s => new MonitoringCollectionState { Source = s, AttemptedAt = time, LastSuccessfulAt = time, IsStale = false, Error = "" }).ToArray()
    };
    private static MonitoringSettings TrendSettings => new() { HandleWarning = 100_000, HandleCritical = 200_000, GrowthSamples = 3, GrowthWindowSeconds = 30, SampleIntervalSeconds = 5, HandleGrowthMinimum = 50, GrowthRatio = .5, SpikeRatio = 100 };
    private static AnomalyAlert Handles(AnomalyEvaluation evaluation) => evaluation.Alerts.Single(a => a.Id.StartsWith("process.handles:", StringComparison.Ordinal));
    private static DiagnosticHistoryStore History(string name, MonitoringSettings? settings = null, IMonitoringDataProtector? protector = null) => new(DirectoryFor(name), settings ?? new(), protector ?? new TestProtector());

    private static void DiagnosticGuidanceGroups()
    {
        AnomalyAlert Alert(string id, AnomalySeverity severity, int minute, bool stale = false, bool muted = false) => new()
        {
            Id = id, Severity = severity, Title = id, Detail = "fact from collector", Source = "Processes",
            FirstSeen = Epoch, LastSeen = Epoch.AddMinutes(minute), IsStale = stale, IsMuted = muted
        };
        var groups = DiagnosticGuidance.Group(new[]
        {
            Alert("process.handles:1", AnomalySeverity.Warning, 2),
            Alert("process.handles:2", AnomalySeverity.Critical, 1, stale: true),
            Alert("process.handles:3", AnomalySeverity.Warning, 3, muted: true),
            Alert("process.threads:1", AnomalySeverity.Warning, 1),
            Alert("process.threads:2", AnomalySeverity.Warning, 5, stale: true),
            Alert("system.commit:system", AnomalySeverity.Warning, 4),
            Alert("coverage:Processes", AnomalySeverity.Information, 5)
        });
        Check(groups.Count == 3, "muted alerts and informational coverage do not enter priority groups");
        Check(groups[0].RuleId == "process.handles" && groups[0].Count == 2 && groups[0].Severity == AnomalySeverity.Critical,
            "related process warnings group by rule and retain the strongest severity");
        Check(groups[0].IsStale && groups[0].Alert?.Id == "process.handles:2" && groups[0].Reason.Contains("已过期"),
            "stale member and representative evidence stay explicit");
        Check(groups[1].RuleId == "system.commit" && groups[1].Target == "processes",
            "higher severity outranks freshness across rules");
        Check(groups[2].RuleId == "process.threads" && groups[2].IsStale && groups[2].Alert?.Id == "process.threads:1",
            "fresh evidence represents its rule while stale sibling remains surfaced");
        Check(DiagnosticGuidance.ForAlert(Alert("security.firewall:system", AnomalySeverity.Warning, 5)).Target == "windowsdefender://network",
            "security action opens the matching settings page");
    }

    private static void SettingsNormalization()
    {
        var paths = new[] { @"C:\A.exe", @"c:\a.exe" };
        var s = new MonitoringSettings { SampleIntervalSeconds = 0, ExposureIntervalSeconds = 1, CollectionTimeoutSeconds = -1, HandleWarning = 100, HandleCritical = 1, CommitUsedWarningRatio = .99, CommitUsedCriticalRatio = double.NaN, DiskAvailableWarningRatio = .005, DiskAvailableCriticalRatio = double.NaN, GrowthRatio = double.PositiveInfinity, HistoryMaxBytes = long.MaxValue, DetailRetentionDays = 90, AlertRetentionDays = 90, WhitelistedProcessPaths = paths }.Normalize();
        paths[0] = "mutated";
        Check(s.SampleIntervalSeconds == 1 && s.ExposureIntervalSeconds == 5 && s.CollectionTimeoutSeconds == 1, "bounded scheduler settings");
        Check(s.HandleCritical == 100 && s.CommitUsedWarningRatio == .99 && s.CommitUsedCriticalRatio == .99 && s.DiskAvailableCriticalRatio == .005 && s.GrowthRatio == .5, "finite and ordered thresholds including invalid critical ratios");
        Check(s.HistoryMaxBytes == 256L << 20 && s.DetailRetentionDays == 7 && s.AlertRetentionDays == 30, "maximum retention/cap");
        Check(s.WhitelistedProcessPaths.Length == 1 && s.WhitelistedProcessPaths[0] != "mutated", "defensive arrays and exact-entry dedup");
    }
    private static void AbsoluteSpikeNotifications()
    {
        var e = new AnomalyRuleEngine();
        var s = new MonitoringSettings { HandleWarning = 300, HandleCritical = 1000, HandleGrowthMinimum = 50, SpikeRatio = 1 };
        Check(e.Evaluate(Snapshot(Epoch, Process(100)), s).Alerts.Count == 0, "healthy baseline");
        var second = e.Evaluate(Snapshot(Epoch.AddSeconds(5), Process(400)), s);
        var a = Handles(second);
        Check(second.Alerts.Count == 1 && a.Detail.Contains("阈值") && a.Detail.Contains("突增"), "same cause merged");
        Check(second.Notifications.Count == 1 && a.Severity == AnomalySeverity.Warning, "one new warning");
        var repeat = e.Evaluate(Snapshot(Epoch.AddSeconds(10), Process(400)), s);
        Check(repeat.Notifications.Count == 0 && Handles(repeat).FirstSeen == a.FirstSeen, "same severity does not notify");
        var critical = e.Evaluate(Snapshot(Epoch.AddSeconds(15), Process(1200)), s);
        Check(critical.Notifications.Count == 1 && Handles(critical).Severity == AnomalySeverity.Critical, "upgrade notifies once");
    }
    private static void SustainedTrend()
    {
        var e = new AnomalyRuleEngine(); var s = TrendSettings;
        e.Evaluate(Snapshot(Epoch, Process(100)), s); e.Evaluate(Snapshot(Epoch.AddSeconds(5), Process(140)), s);
        var a = Handles(e.Evaluate(Snapshot(Epoch.AddSeconds(10), Process(190)), s));
        Check(a.Detail.Contains("持续增长") && a.Detail.Contains("不证明泄漏"), "sustained trend is evidence, not leak conclusion");
        e.Reset(); e.Evaluate(Snapshot(Epoch, Process(100)), s); e.Evaluate(Snapshot(Epoch.AddMilliseconds(1), Process(140)), s);
        Check(e.Evaluate(Snapshot(Epoch.AddMilliseconds(2), Process(190)), s).Alerts.Count == 0, "rapid refresh cannot fabricate sustained duration");
    }
    private static void IdentityIsolation()
    {
        var e = new AnomalyRuleEngine(); var s = TrendSettings;
        e.Evaluate(Snapshot(Epoch, Process(100)), s); e.Evaluate(Snapshot(Epoch.AddSeconds(5), Process(140)), s);
        Check(e.Evaluate(Snapshot(Epoch.AddSeconds(10), Process(190, start: 999)), s).Alerts.Count == 0, "PID reuse discards old trend");
        e.Reset(); foreach (var (time, count) in new[] { (0, 100), (5, 140), (10, 190) })
            Check(e.Evaluate(Snapshot(Epoch.AddSeconds(time), Process(count, start: null)), s).Alerts.Count == 0, "unknown start never claims continuity");
    }
    private static void DuplicateSamples()
    {
        var e = new AnomalyRuleEngine(); var s = TrendSettings; var frozen = Snapshot(Epoch, Process(120_000));
        var first = Handles(e.Evaluate(frozen, s));
        foreach (var i in Enumerable.Range(1, 4))
        {
            var again = e.Evaluate(frozen with { CapturedAt = Epoch.AddSeconds(i * 5) }, s);
            Check(again.Notifications.Count == 0 && Handles(again).LastSeen == first.LastSeen && !Handles(again).Detail.Contains("持续增长"), "same sample is not a new observation");
        }
    }
    private static void StaleEvidence()
    {
        var e = new AnomalyRuleEngine(); var first = Handles(e.Evaluate(Snapshot(Epoch, Process(12_000))));
        var stale = Snapshot(Epoch.AddSeconds(10), Process(12_000));
        stale = stale with { Collectors = stale.Collectors.Select(c => c.Source == "Processes" ? c with { IsStale = true, TimedOut = true } : c).ToArray() };
        var result = e.Evaluate(stale);
        Check(Handles(result).IsStale && Handles(result).LastSeen == first.LastSeen && result.Notifications.All(a => !a.Id.StartsWith("process.handles:")), "failure preserves stale last observation");
        var partial = Snapshot(Epoch.AddSeconds(15), Process() with { HandleCount = null });
        result = e.Evaluate(partial);
        Check(Handles(result).IsStale && result.Alerts.Any(a => a.Id == "coverage:Processes"), "unknown counter is not normal or zero");
        Check(e.Evaluate(Snapshot(Epoch.AddSeconds(20), Process())).Alerts.All(a => !a.Id.StartsWith("process.handles:")), "successful healthy sample resolves");
    }
    private static void WhitelistAndMute()
    {
        var p = Process(12_000); var snapshot = Snapshot(Epoch, p); var e = new AnomalyRuleEngine();
        Check(e.Evaluate(snapshot, new() { WhitelistedProcessPaths = ["worker"] }).Alerts.Count == 1, "name cannot whitelist unrelated executable");
        Check(e.Evaluate(snapshot, new() { WhitelistedProcessPaths = [p.ExecutablePath.ToUpperInvariant()] }).Alerts.Count == 0, "exact path whitelist");
        var muted = e.Evaluate(snapshot, new() { MutedRules = ["process.handles"] });
        Check(Handles(muted).IsMuted && muted.Notifications.Count == 0, "mute retains evidence");
        Check(e.Evaluate(snapshot).Notifications.Count == 1, "unmute notifies once");
        Check(e.Evaluate(snapshot, new() { MuteUntil = Epoch.AddMinutes(1) }).Notifications.Count == 0, "global snooze");
    }
    private static void SystemRules()
    {
        var snapshot = Snapshot(Epoch) with { System = new() { CollectedAt = Epoch, CommitTotalBytes = 96, CommitLimitBytes = 100, PhysicalAvailableBytes = 1 },
            Security = new() { CollectedAt = Epoch, FirewallEnabled = false, DefenderEnabled = false, Disks = [new() { Name = @"C:\", TotalBytes = 100, AvailableBytes = 1 }] } };
        var result = new AnomalyRuleEngine().Evaluate(snapshot);
        Check(result.Alerts.Count == 5 && result.Alerts.Count(a => a.Severity == AnomalySeverity.Critical) == 2, "all five independent rules");
        Check(snapshot.System.CommitAvailableBytes == 4, "system commit availability calculation");
        var unknown = snapshot with { System = new(), Security = new() };
        var missing = new AnomalyRuleEngine().Evaluate(unknown);
        Check(missing.Alerts.All(a => a.Severity == AnomalySeverity.Information) && missing.Alerts.Any(a => a.Id == "coverage:Security") && missing.Alerts.Any(a => a.Id == "coverage:System"), "unknown security and memory are coverage gaps");
    }
    private static LoginEventItem Login(long? id, int eventId, DateTimeOffset time, string account = "alice", string source = "203.0.113.24", string workstation = "host-a") => new()
        { RecordId = id, Channel = "Security", EventId = eventId, TimeCreated = time, SourceAddress = source, Account = account, LogonType = "10", Workstation = workstation };
    private static void LoginCorrelation()
    {
        var settings = new MonitoringSettings { LoginFailureCount = 3 }; var e = new AnomalyRuleEngine();
        var failures = new[] { Login(1, 4625, Epoch.AddSeconds(-20)), Login(2, 4625, Epoch.AddSeconds(-15), source: "::ffff:203.0.113.24"), Login(3, 4625, Epoch.AddSeconds(-10)) };
        var exposure = new ExposureSnapshot { CollectedAt = Epoch, LoginEvents = failures.Append(Login(4, 4624, Epoch.AddSeconds(-1), account: "bob")).ToArray() };
        var result = e.Evaluate(Snapshot(Epoch) with { Exposure = exposure }, settings);
        Check(result.Alerts.Count(a => a.Id.StartsWith("login.failures:")) == 1 && result.Alerts.All(a => !a.Id.StartsWith("login.success-after-failures:")), "canonical source and same-account requirement");
        result = e.Evaluate(Snapshot(Epoch.AddSeconds(30)) with { Exposure = new() { CollectedAt = Epoch.AddSeconds(30), LoginEvents = failures } }, settings);
        Check(result.Notifications.Count == 0 && result.Alerts.Single(a => a.Id.StartsWith("login.failures:")).Evidence.Single().Contains("count=3"), "replayed record IDs do not inflate counts");
        result = e.Evaluate(Snapshot(Epoch.AddSeconds(35)) with { Exposure = new() { CollectedAt = Epoch.AddSeconds(35), LoginEvents = [Login(5, 4624, Epoch.AddSeconds(34))] } }, settings);
        Check(result.Alerts.Single(a => a.Id.StartsWith("login.success-after-failures:")).Detail.Contains("不是入侵结论"), "temporal relation explicitly avoids causal claim");
        Check(new AnomalyRuleEngine().Evaluate(Snapshot(Epoch) with { Exposure = exposure }, settings with { WhitelistedSourceAddresses = ["::ffff:203.0.113.24"] }).Alerts.Count == 0, "canonical IP whitelist");
        var future = new ExposureSnapshot { CollectedAt = Epoch, LoginEvents = Enumerable.Range(0, 3).Select(i => Login(i + 20, 4625, Epoch.AddSeconds(10 + i))).ToArray() };
        Check(new AnomalyRuleEngine().Evaluate(Snapshot(Epoch) with { Exposure = future }, settings).Alerts.Count == 0, "future events cannot inflate current window");
    }
    private static void LoginFallbackIdentity()
    {
        var events = new[] { Login(null, 4625, Epoch.AddSeconds(-1), workstation: "a"), Login(null, 4625, Epoch.AddSeconds(-1), workstation: "b") };
        var s = new MonitoringSettings { LoginFailureCount = 2 }; var e = new AnomalyRuleEngine();
        Check(e.Evaluate(Snapshot(Epoch) with { Exposure = new() { CollectedAt = Epoch, LoginEvents = events } }, s).Alerts.Count == 1, "distinct rich signatures survive same timestamp");
        var replay = e.Evaluate(Snapshot(Epoch.AddSeconds(1)) with { Exposure = new() { CollectedAt = Epoch.AddSeconds(1), LoginEvents = [events[0], events[0], events[1]] } }, s);
        Check(replay.Alerts.Single().Evidence.Single().Contains("count=2") && replay.Notifications.Count == 0, "exact signature replay deduplicates");
    }
    private static void ExposureFacts()
    {
        var exposure = new ExposureSnapshot { CollectedAt = Epoch, Connections = [
            new() { Protocol = "TCP", LocalAddress = "0.0.0.0", LocalPort = 3389, State = "Listen" },
            new() { Protocol = "TCP", LocalAddress = "127.0.0.1", LocalPort = 7000, State = "Listen" },
            new() { Protocol = "TCP", LocalAddress = "192.0.2.5", LocalPort = 1234, State = "Established", Direction = "Unknown" } ],
            Tunnels = [new() { Name = "confirmed", Type = "tcp", Enabled = true, ConfirmedProcessConfig = true }, new() { Name = "guessed", Enabled = true }] };
        var result = new AnomalyRuleEngine().Evaluate(Snapshot(Epoch) with { Exposure = exposure });
        Check(result.Alerts.Count == 2 && result.Alerts.All(a => a.Severity == AnomalySeverity.Information), "only listener and confirmed process-config facts");
        Check(result.Alerts.Any(a => a.Detail.Contains("不代表")) && result.Alerts.Any(a => a.Detail.Contains("不证明")), "no inferred ingress or public reachability");
    }
    private static void ListenerCoverage()
    {
        var sessions = Enumerable.Range(0, 400).Select(i => new NetworkConnectionItem { Protocol = "TCP", LocalAddress = "192.0.2.5", LocalPort = 10000 + i, State = "Established" }).ToArray();
        var udp = new NetworkConnectionItem { Protocol = "UDPv6", LocalAddress = "::", LocalPort = 5353, State = "Bound", ProcessId = 70 };
        var ipv6 = new NetworkConnectionItem { Protocol = "TCPv6", LocalAddress = "2001:db8::5", LocalPort = 443, State = "Listening", ProcessId = 71 };
        var late = sessions.Concat(new[] { udp, ipv6, udp, udp with { LocalAddress = "::1" } }).ToArray();
        var result = new AnomalyRuleEngine().Evaluate(Snapshot(Epoch) with { Exposure = new() { CollectedAt = Epoch, Connections = late } });
        Check(result.Alerts.Count(a => a.Id.StartsWith("exposure.listener:")) == 2, "UDP and IPv6 beyond 256 TCP sessions are included; duplicates and loopback excluded");
        Check(result.Alerts.All(a => a.Source == ExposureSources.Network && !a.IsStale), "late listeners use the independent fresh network source");
        var listeners = Enumerable.Range(0, 400).Select(i => udp with { LocalPort = 10000 + i }).ToArray();
        var engine = new AnomalyRuleEngine();
        var seed = engine.Evaluate(Snapshot(Epoch) with { Exposure = new() { CollectedAt = Epoch, Connections = listeners.TakeLast(50).ToArray() } }).Alerts.Select(a => a.Id).ToHashSet();
        result = engine.Evaluate(Snapshot(Epoch.AddSeconds(5)) with { Exposure = new() { CollectedAt = Epoch.AddSeconds(5), Connections = listeners } });
        var visible = result.Alerts.Where(a => a.Id.StartsWith("exposure.listener:")).ToArray(); var ids = visible.Select(a => a.Id).ToHashSet();
        Check(visible.Length == 256 && seed.IsSubsetOf(ids), "display cap preserves already-established listener IDs");
        Check(result.Alerts.Single(a => a.Id == "coverage:Exposure").Evidence.Any(e => e.Contains("400") && e.Contains("256")), "listener cap reports exact observed count and display boundary");
        result = engine.Evaluate(Snapshot(Epoch.AddSeconds(10)) with { Exposure = new() { CollectedAt = Epoch.AddSeconds(10), Connections = listeners.Reverse().ToArray() } });
        Check(ids.SetEquals(result.Alerts.Where(a => a.Id.StartsWith("exposure.listener:")).Select(a => a.Id)) && result.Notifications.Count == 0, "row reordering neither falsely resolves nor renotifies displayed facts");
        result = engine.Evaluate(Snapshot(Epoch.AddSeconds(15)) with { Exposure = new() { CollectedAt = Epoch.AddSeconds(15), Connections = listeners.Select(c => c with { ProcessId = 800 }).ToArray(),
            Sources = [new() { Source = ExposureSources.Network, IsStale = true, AttemptedAt = Epoch.AddSeconds(15), LastSuccessfulAt = Epoch.AddSeconds(10), Issues = ["partial socket table"] }] } });
        var stale = result.Alerts.Where(a => a.Id.StartsWith("exposure.listener:")).ToArray();
        Check(stale.Length == 256 && ids.SetEquals(stale.Select(a => a.Id)) && stale.All(a => a.IsStale && a.LastSeen == Epoch.AddSeconds(10)), "new partial rows cannot evict, refresh or exceed 256 established stale listener facts");
        var oversized = new ExposureSnapshot { CollectedAt = Epoch.AddSeconds(20), Connections = Enumerable.Repeat(sessions[0], 8192).Append(udp).ToArray() };
        result = new AnomalyRuleEngine().Evaluate(Snapshot(Epoch.AddSeconds(20)) with { Exposure = oversized });
        Check(!oversized.StateFor(ExposureSources.Network).IsStale && oversized.StateFor(ExposureSources.Network).Notes.Count > 0 && result.Alerts.All(a => !a.Id.StartsWith("exposure.listener:")) && result.Alerts.Any(a => a.Id == "coverage:Exposure"), "rows beyond the 8192 bound remain a visible coverage gap without declaring collection failed");
    }

    private static void CollectionGaps()
    {
        var initial = Snapshot(Epoch) with { Collectors = [new() { Source = "Exposure", IsStale = true, IsRunning = true, Error = "" }] };
        Check(new AnomalyRuleEngine().Evaluate(initial).Alerts.Count == 0, "initial in-flight collection is not failure");
        var failed = initial with { Collectors = [initial.Collectors[0] with { TimedOut = true, Error = "timeout" }] };
        Check(new AnomalyRuleEngine().Evaluate(failed).Alerts.Single().Id == "collector.unavailable:Exposure", "timeout visible while abandoned work remains running");
        var partial = Snapshot(Epoch) with { Exposure = new() { CollectedAt = Epoch, Issues = ["Security event channel unavailable"] } };
        Check(new AnomalyRuleEngine().Evaluate(partial).Alerts.Single().Id == "coverage:Exposure", "permission/auditing coverage gap");
    }

    private static MonitoringSnapshot PrivateSnapshot(DateTimeOffset time, string marker = "PRIVATE_MARKER") => Snapshot(time, Process() with { Name = marker, ExecutablePath = @"C:\SECRET_PATH\tool.exe" }) with
    {
        Collectors = [new() { Source = marker, LastSuccessfulAt = time, IsStale = false }],
        Exposure = new() { CollectedAt = time, Connections = [new() { Protocol = marker, LocalAddress = marker, RemoteAddress = marker, LocalPort = 22, ProcessId = 42 }],
            LoginEvents = [new() { TimeCreated = time, EventId = 4625, Account = marker, SourceAddress = marker, LogonType = marker, Fields = new Dictionary<string,string> { ["password"] = "DO_NOT_STORE_CREDENTIAL" } }],
            Tunnels = [new() { Name = marker, Type = marker, LocalPort = 22, ConfigPath = "SECRET_CONFIG_PATH", Evidence = "DO_NOT_STORE_CREDENTIAL" }] },
        Alerts = [new() { Id = "process.handles:42:123", Severity = AnomalySeverity.Warning, Title = marker, Detail = marker, Evidence = [marker], FirstSeen = time, LastSeen = time, Source = "Processes" }]
    };
    private static void HistoryPrivacy()
    {
        var protector = new TestProtector(); var path = DirectoryFor("privacy"); var h = new DiagnosticHistoryStore(path, protector: protector); h.Append(PrivateSnapshot(Epoch));
        Check(h.ReadRecentAlerts().Single().Title == "PRIVATE_MARKER", "protected local history round-trips");
        foreach (var f in Directory.GetFiles(path, "*.jsonl"))
        {
            var text = File.ReadAllText(f); Check(!text.Contains("PRIVATE_MARKER"), "at-rest envelope never plaintext");
            foreach (var line in File.ReadLines(f)) { using var envelope = JsonDocument.Parse(line); var plain = protector.Unprotect(Convert.FromBase64String(envelope.RootElement.GetProperty("Data").GetString()!)); var record = Encoding.UTF8.GetString(plain); Check(!record.Contains("DO_NOT_STORE_CREDENTIAL") && !record.Contains("SECRET_PATH") && !record.Contains("SECRET_CONFIG_PATH"), "raw fields/config/path not persisted"); }
        }
        var one = Path.Combine(path, "one-export.jsonl"); var two = Path.Combine(path, "two-export.jsonl");
        var stats = h.ExportRedacted(one); h.ExportRedacted(two); var exported = File.ReadAllText(one);
        Check(stats.DetailRecords == 1 && stats.AlertRecords == 1 && stats.SkippedRecords == 0, "redacted record counts");
        Check(!exported.Contains("PRIVATE_MARKER") && !exported.Contains("DO_NOT_STORE") && exported.Contains("Unknown"), "all arbitrary string surfaces are denied/aliased");
        Check(exported != File.ReadAllText(two), "fresh aliases per export"); Throws<IOException>(() => h.ExportRedacted(one)); Check(File.ReadAllText(one) == exported, "no overwrite on existing export");
        var damaged = Directory.GetFiles(path, "detail-*.jsonl").Single(); using var doc = JsonDocument.Parse(File.ReadLines(damaged).First());
        var cipher = Convert.FromBase64String(doc.RootElement.GetProperty("Data").GetString()!); cipher[^1] ^= 1;
        File.WriteAllText(damaged, JsonSerializer.Serialize(new { Version = 1, Time = Epoch, Data = Convert.ToBase64String(cipher) }) + "\n");
        Check(h.ExportRedacted(Path.Combine(path, "damaged-export.jsonl")).SkippedRecords == 1, "tampered ciphertext skipped, never interpreted as plaintext");
    }
    private static void HistorySegmentOrder()
    {
        var path = DirectoryFor("history-order"); var protector = new TestProtector();
        var history = new DiagnosticHistoryStore(path, protector: protector);
        string Envelope(DateTimeOffset time, string title) => JsonSerializer.Serialize(new { Version = 1, Time = time,
            Data = Convert.ToBase64String(protector.Protect(JsonSerializer.SerializeToUtf8Bytes(new { Time = time, State = "Observed",
                Alert = new AnomalyAlert { Id = "process.handles:" + title, Title = title, Source = "Processes", FirstSeen = time, LastSeen = time } }))) });
        var older = Path.Combine(path, "alert-" + Epoch.ToString("yyyyMMddHH") + "-ffffffffffffffffffffffffffffffff.jsonl");
        var newer = Path.Combine(path, "alert-" + Epoch.ToString("yyyyMMddHH") + "-00000000000000000000000000000000.jsonl");
        File.WriteAllText(older, Envelope(Epoch, "older") + "\n");
        File.WriteAllText(newer, Envelope(Epoch.AddMinutes(1), "newer") + "\n");
        File.SetLastWriteTimeUtc(older, Epoch.UtcDateTime); File.SetLastWriteTimeUtc(newer, Epoch.AddMinutes(1).UtcDateTime);
        Check(history.ReadRecentAlerts(1).Single().Title == "newer", "latest segment wins when GUID lexical order is reversed");
        Check(history.ReadRecentAlerts(2).Select(a => a.Title).SequenceEqual(new[] { "newer", "older" }), "cross-segment recent order follows write time");
    }
    private static void HistoryCorruptEnvelopes()
    {
        var path = DirectoryFor("history-corruption"); var history = new DiagnosticHistoryStore(path, protector: new TestProtector());
        history.Append(PrivateSnapshot(Epoch));
        var alertFile = Directory.GetFiles(path, "alert-*.jsonl").Single();
        File.AppendAllLines(alertFile, new[] { "null", "{", "{\"Version\":1,\"Data\":null}", "{\"Version\":1}", "{\"Version\":1,\"Data\":\"\"}", "{\"Version\":2,\"Data\":\"AA==\"}", "{\"Version\":1,\"Data\":\"invalid-base64!\"}" });
        Check(history.ReadRecentAlerts().Single().Title == "PRIVATE_MARKER", "damaged envelopes never discard valid alert peers");
        var exported = history.ExportRedacted(Path.Combine(path, "corrupt-export.jsonl"));
        Check(exported.AlertRecords == 1 && exported.DetailRecords == 1 && exported.SkippedRecords == 7, "each malformed or unsupported envelope is counted and skipped");
    }
    private static void HistoryLogonTypes()
    {
        var path = DirectoryFor("history-logon-types"); var history = new DiagnosticHistoryStore(path, protector: new TestProtector());
        history.Append(Snapshot(Epoch) with { Exposure = new() { CollectedAt = Epoch, LoginEvents =
            [new() { TimeCreated = Epoch, EventId = 4624, LogonType = "10 · 远程交互（RDP）" }, new() { TimeCreated = Epoch, EventId = 4624, LogonType = "3 · 网络" },
             new() { TimeCreated = Epoch, EventId = 4624, LogonType = "2" }, new() { TimeCreated = Epoch, EventId = 4624, LogonType = "PRIVATE_MARKER" }] } });
        var destination = Path.Combine(path, "types-export.jsonl"); history.ExportRedacted(destination);
        using var detail = JsonDocument.Parse(File.ReadLines(destination).Skip(1).Single());
        var codes = detail.RootElement.GetProperty("logins").EnumerateArray().Select(e => e.GetProperty("logonType").GetString());
        Check(codes.SequenceEqual(new[] { "10", "3", "2", "Unknown" }), "collector descriptions become closed numeric codes while arbitrary strings stay denied");
        Check(!File.ReadAllText(destination).Contains("PRIVATE_MARKER", StringComparison.Ordinal), "login descriptions cannot leak arbitrary values into export");
    }
    private static void HistoryRetentionCapacity()
    {
        var path = DirectoryFor("retention"); var h = new DiagnosticHistoryStore(path, protector: new TestProtector());
        foreach (var days in new[] { 31, 8, 6, 0 }) h.Append(PrivateSnapshot(Epoch.AddDays(-days), "day-" + days));
        h.Prune(Epoch);
        var retained = h.ReadRecentAlerts(100); Check(retained.Any(a => a.Title == "day-8") && retained.All(a => a.Title != "day-31"), "alerts retained 30 days independently");
        Check(Directory.GetFiles(path, "detail-*.jsonl").All(f => !Path.GetFileName(f).Contains(Epoch.AddDays(-8).ToString("yyyyMMddHH"))), "detail older than 7 days removed");
        File.WriteAllText(Path.Combine(path, "unrelated.jsonl"), "keep"); h.Clear(); Check(h.GetUsage().Bytes == 0 && File.Exists(Path.Combine(path, "unrelated.jsonl")), "clear touches only owned filename schema");
        var cap = History("capacity", new() { HistoryMaxBytes = 4096 });
        for (var i = 0; i < 30; i++) cap.Append(Snapshot(Epoch.AddSeconds(i), Process(i)));
        Check(cap.GetUsage().Bytes is > 0 and <= 4096, "hard cap with recent segments retained");
        var priority = History("alert-priority", new() { HistoryMaxBytes = 8192 });
        priority.Append(PrivateSnapshot(Epoch, "priority-alert"));
        for (var i = 1; i <= 30; i++) priority.Append(Snapshot(Epoch.AddMinutes(i), Process(i)));
        Check(priority.GetUsage().Bytes <= 8192 && priority.ReadRecentAlerts().Any(a => a.Title == "priority-alert"),
            "new detail churn cannot evict older alert evidence while detail remains");
    }
    private static void HistoryDisableFailure()
    {
        var h = History("disabled-history", new() { HistoryEnabled = false }); h.Append(PrivateSnapshot(Epoch)); Check(h.GetUsage().Files == 0, "disabled history never appends");
        h.UpdateSettings(new()); h.Append(PrivateSnapshot(Epoch)); var size = h.GetUsage().Bytes; h.UpdateSettings(new() { HistoryEnabled = false }); h.Append(PrivateSnapshot(Epoch.AddSeconds(10))); Check(h.GetUsage().Bytes == size, "turning off preserves existing encrypted data");
        var failed = History("failed-history", protector: new FailingProtector()); Throws<CryptographicException>(() => failed.Append(PrivateSnapshot(Epoch))); Check(failed.GetUsage().Bytes == 0, "protection failure creates no plaintext record");
    }
    private static void SettingsPersistence()
    {
        var path = DirectoryFor("settings"); var protector = new TestProtector(); var s = new MonitoringSettingsStore(path, protector); s.Save(new() { HandleWarning = 888, HandleCritical = 999 });
        var file = Path.Combine(path, "monitoring-settings.dat"); var bytes = File.ReadAllBytes(file); Check(s.Load().HandleWarning == 888 && !Encoding.UTF8.GetString(bytes).Contains("HandleWarning"), "encrypted config round trip");
        Throws<CryptographicException>(() => new MonitoringSettingsStore(path, new FailingProtector()).Save(new())); Check(File.ReadAllBytes(file).SequenceEqual(bytes), "failed save leaves old atomic file unchanged");
        bytes[^1] ^= 1; File.WriteAllBytes(file, bytes); Throws<CryptographicException>(() => s.Load());
        File.WriteAllBytes(file, protector.Protect(Encoding.UTF8.GetBytes("{\"password\":\"not-allowed\"}"))); Throws<JsonException>(() => s.Load());
        Check(!Directory.GetFiles(path, "*.tmp").Any(), "no temporary config residue");
    }
    private static async Task BoundedReader()
    {
        Check(await MonitoringWindowsCollector.ReadBoundedAsync(new StringReader("ok"), 2, default) == "ok", "bounded text read");
        await ThrowsAsync<InvalidDataException>(() => MonitoringWindowsCollector.ReadBoundedAsync(new StringReader(new string('x', 4097)), 4096, default));
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel(); await ThrowsAsync<OperationCanceledException>(() => MonitoringWindowsCollector.ReadBoundedAsync(new StringReader("x"), 10, cancellation.Token));
    }

    private static async Task ProductionExposureIntegration()
    {
        // The production default service constructor is compiled against fake native-boundary dependencies.
        var adapter = await new MonitoringWindowsCollector().CaptureExposureAsync(default);
        Check(adapter.Connections.Count == 0 && adapter.Issues.Count == 0, "production monitor adapter delegates to actual Exposure service without host providers");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => new MonitoringWindowsCollector().CaptureExposureAsync(cancelled.Token));
        var failLogin = false;
        var exposure = new ExposureSnapshotService(
            _ => Task.FromResult(new NetworkConnectionParseResult([new() { Protocol = "TCP", LocalAddress = "0.0.0.0", LocalPort = 3389, State = "Listen" }], [])),
            _ => failLogin ? Task.FromException<(IReadOnlyList<LoginEventItem>, IReadOnlyList<string>)>(new UnauthorizedAccessException("sensitive-provider-error")) : Task.FromResult<(IReadOnlyList<LoginEventItem>, IReadOnlyList<string>)>(([], [])),
            _ => Task.FromResult<(IReadOnlyList<FrpTunnelItem>, IReadOnlyList<string>)>(([], [])), TimeSpan.FromSeconds(1));
        var now = Epoch; var collector = new FakeCollector { Exposure = exposure.CaptureAsync };
        await using var service = new MonitorService(_ => { }, collector, new() { HistoryEnabled = false, ExposureIntervalSeconds = 5 }, History("production-exposure", new() { HistoryEnabled = false }), () => now);
        await service.RefreshAsync();
        Check(service.Latest.Exposure?.Connections.Count == 1 && service.Latest.IsSourceFresh("Exposure"), "production service result is consumed as fresh monitor exposure");
        Check(service.Latest.Alerts.Any(a => a.Source == ExposureSources.Network && a.Severity == AnomalySeverity.Information), "production listener data reaches monitor rules");
        failLogin = true; now = now.AddSeconds(5); await service.RefreshAsync();
        Check(service.Latest.Exposure?.Connections.Count == 1 && service.Latest.Exposure.Issues.Count > 0 && !service.Latest.IsSourceFresh("Exposure") && service.Latest.IsSourceFresh(ExposureSources.Network) && !service.Latest.IsSourceFresh(ExposureSources.Logins), "production service retains successful network result and exposes independent login failure");
        Check(service.Latest.Alerts.Any(a => a.Id == "coverage:Exposure") && !service.Latest.Exposure!.Issues[0].Contains("sensitive-provider-error"), "partial production coverage failure stays visible without raw error details");
    }

    private static async Task ExposureRetentionHistory()
    {
        var now = Epoch; var phase = 0;
        var firstListener = new NetworkConnectionItem { Protocol = "TCP", LocalAddress = "0.0.0.0", LocalPort = 3389, State = "Listen", ProcessId = 18, ProcessStartTimeUtcTicks = 101 };
        var nextListener = firstListener with { LocalPort = 3390 };
        var firstTunnel = new FrpTunnelItem { Name = "first", ProcessId = 81, ProcessStartTimeUtcTicks = 301, Enabled = true, ConfirmedProcessConfig = true };
        var nextTunnel = new FrpTunnelItem { Name = "next", ProcessId = 82, ProcessStartTimeUtcTicks = 302, Enabled = true, ConfirmedProcessConfig = true };
        var logins = new[] { Login(101, 4625, Epoch.AddSeconds(-2)), Login(102, 4625, Epoch.AddSeconds(-1)) };
        var source = new ExposureSnapshotService(
            _ => Task.FromResult(new NetworkConnectionParseResult(phase == 0 ? [firstListener] : phase == 2 ? [nextListener] : [], phase == 1 ? ["socket output truncated"] : [])),
            _ => Task.FromResult<(IReadOnlyList<LoginEventItem>, IReadOnlyList<string>)>((phase == 0 ? logins : [], phase is 1 or 2 ? ["Security denied, RDP channel succeeded"] : [])),
            _ => Task.FromResult<(IReadOnlyList<FrpTunnelItem>, IReadOnlyList<string>)>((phase == 0 ? [firstTunnel] : phase == 1 ? [nextTunnel] : [], phase == 2 ? ["frpc ambiguous identity"] : [])),
            TimeSpan.FromSeconds(1), () => now);
        var protector = new TestProtector(); var path = DirectoryFor("exposure-retention-history");
        var settings = new MonitoringSettings { ExposureIntervalSeconds = 5, SampleIntervalSeconds = 1, LoginFailureCount = 2 };
        var history = new DiagnosticHistoryStore(path, settings, protector);
        await using var service = new MonitorService(_ => { }, new FakeCollector { Exposure = source.CaptureAsync }, settings, history, () => now);
        await service.RefreshAsync();
        var initial = service.Latest.Alerts.Where(a => ExposureSources.All.Contains(a.Source)).ToArray();
        Check(initial.Length == 3 && initial.All(a => !a.IsStale), "initial network/login/frp evidence establishes three independent alerts");
        var failedIds = initial.Where(a => a.Source != ExposureSources.Frp).Select(a => a.Id).ToHashSet();
        phase = 1; now = now.AddSeconds(5); await service.RefreshAsync();
        var partial = service.Latest;
        Check(!partial.IsSourceFresh("Exposure") && !partial.IsSourceFresh(ExposureSources.Network) && !partial.IsSourceFresh(ExposureSources.Logins) && partial.IsSourceFresh(ExposureSources.Frp), "partial completion marks only failed sources stale");
        Check(partial.Exposure!.Connections.Single() == firstListener && partial.Exposure.LoginEvents.Count == 2 && partial.Exposure.Tunnels.Single() == nextTunnel, "stale rows retained while successful peer replaces its own mapping");
        Check(failedIds.All(id => partial.Alerts.Any(a => a.Id == id && a.IsStale && a.LastSeen == Epoch)) && partial.Notifications.All(a => !failedIds.Contains(a.Id)), "partial failure cannot refresh or renotify established failed-source facts");
        Check(partial.StateFor(ExposureSources.Network)!.LastSuccessfulAt == Epoch && partial.StateFor(ExposureSources.Frp)!.LastSuccessfulAt == now && partial.StateFor("Exposure")!.LastSuccessfulAt == Epoch, "monitor exposes independent success times and conservative aggregate time");
        var events = ReadAlertEvents(path, protector);
        Check(!events.Any(e => e.GetProperty("State").GetString() == "Resolved" && failedIds.Contains(e.GetProperty("Alert").GetProperty("Id").GetString()!)), "encrypted history contains no false resolved network/login event on partial failure");
        Check(events.Any(e => e.GetProperty("State").GetString() == "Resolved" && e.GetProperty("Alert").GetProperty("Id").GetString() == initial.Single(a => a.Source == ExposureSources.Frp).Id), "fresh peer can legitimately resolve its removed old mapping");
        phase = 2; now = now.AddSeconds(5); await service.RefreshAsync();
        var recovering = service.Latest; var oldLogin = initial.Single(a => a.Source == ExposureSources.Logins);
        Check(recovering.IsSourceFresh(ExposureSources.Network) && recovering.Alerts.Any(a => a.Source == ExposureSources.Network && !a.IsStale && a.LastSeen == now) && recovering.Alerts.All(a => a.Id != initial.Single(x => x.Source == ExposureSources.Network).Id), "network recovery replaces old listener while peer login remains incomplete");
        Check(recovering.Alerts.Any(a => a.Id == oldLogin.Id && a.IsStale && a.LastSeen == Epoch) && recovering.Exposure!.Tunnels.Single() == nextTunnel && !recovering.IsSourceFresh(ExposureSources.Frp), "new frp failure retains previous peer success and original login observation");
        Check(!ReadAlertEvents(path, protector).Any(e => e.GetProperty("State").GetString() == "Resolved" && e.GetProperty("Alert").GetProperty("Id").GetString() == oldLogin.Id), "continued internal login-channel issues never resolve prior failures");
        phase = 3; now = Epoch.AddSeconds(1000); await service.RefreshAsync();
        Check(service.Latest.IsSourceFresh("Exposure") && ExposureSources.All.All(service.Latest.IsSourceFresh) && service.Latest.Exposure!.Connections.Count == 0 && service.Latest.Exposure.LoginEvents.Count == 0 && service.Latest.Exposure.Tunnels.Count == 0, "complete empty recovery clears retained rows in every source");
        Check(service.Latest.Alerts.All(a => !ExposureSources.All.Contains(a.Source)) && ReadAlertEvents(path, protector).Any(e => e.GetProperty("State").GetString() == "Resolved" && e.GetProperty("Alert").GetProperty("Id").GetString() == oldLogin.Id), "only complete recovery beyond login window records legitimate resolution");
    }
    private static IReadOnlyList<JsonElement> ReadAlertEvents(string path, TestProtector protector)
    {
        var events = new List<JsonElement>();
        foreach (var file in Directory.GetFiles(path, "alert-*.jsonl"))
            foreach (var line in File.ReadLines(file))
            {
                using var envelope = JsonDocument.Parse(line);
                using var record = JsonDocument.Parse(protector.Unprotect(Convert.FromBase64String(envelope.RootElement.GetProperty("Data").GetString()!)));
                events.Add(record.RootElement.Clone());
            }
        return events;
    }
    private static async Task ExposureTransportFailure()
    {
        var now = Epoch; var phase = 0; var partialAttempts = 0;
        var listener = new NetworkConnectionItem { Protocol = "UDP", LocalAddress = "0.0.0.0", LocalPort = 5353 };
        var pending = new TaskCompletionSource<ExposureSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new FakeCollector
        {
            Exposure = _ =>
            {
                if (phase == 3) Interlocked.Increment(ref partialAttempts);
                return phase switch
                {
                    0 => Task.FromResult(new ExposureSnapshot { CollectedAt = now, Connections = [listener] }),
                    1 => Task.FromException<ExposureSnapshot>(new UnauthorizedAccessException("private error")),
                    2 => pending.Task,
                    3 => Task.FromResult(new ExposureSnapshot { CollectedAt = now, Issues = ["unscoped partial collector"] }),
                    _ => Task.FromResult(new ExposureSnapshot { CollectedAt = now })
                };
            }
        };
        await using var service = new MonitorService(_ => { }, collector, new() { ExposureIntervalSeconds = 5, CollectionTimeoutSeconds = 1, HistoryEnabled = false }, History("exposure-transport", new() { HistoryEnabled = false }), () => now);
        await service.RefreshAsync(); var established = service.Latest.Alerts.Single(a => a.Source == ExposureSources.Network);
        phase = 1; now = now.AddSeconds(5); await service.RefreshAsync();
        Check(ExposureSources.All.All(s => !service.Latest.IsSourceFresh(s)) && !service.Latest.IsSourceFresh("Exposure"), "outer transport exception marks every retained child stale");
        Check(service.Latest.Alerts.Any(a => a.Id == established.Id && a.IsStale && a.LastSeen == established.LastSeen), "whole transport failure retains original fact without updating its observation");
        phase = 2; now = now.AddSeconds(5); await service.RefreshAsync();
        Check(ExposureSources.All.All(s => service.Latest.StateFor(s) is { IsStale: true, TimedOut: true }) && service.Latest.Exposure!.Connections.Single() == listener, "outer timeout applies to every child and retains evidence");
        pending.SetResult(new() { CollectedAt = now });
        phase = 3; now = now.AddSeconds(5);
        // SetResult queues the Task.Run unwrapping continuation: wait for the actual quarantined work to exit
        // before asserting a later capture. Repeated requests keep the same fixture clock and cannot fabricate cadence.
        for (var attempt = 0; attempt < 100 && Volatile.Read(ref partialAttempts) == 0; attempt++)
        { await service.RefreshAsync(); if (Volatile.Read(ref partialAttempts) == 0) await Task.Delay(10); }
        Check(partialAttempts == 1, "partial recovery phase actually executes after quarantined work exits");
        Check(service.Latest.Exposure!.Connections.Single() == listener && service.Latest.Alerts.Any(a => a.Id == established.Id && a.IsStale) && ExposureSources.All.All(s => !service.Latest.IsSourceFresh(s)), "unscoped partial result cannot clear last success after ignored late result");
        phase = 4; now = now.AddSeconds(5); await service.RefreshAsync();
        Check(service.Latest.IsSourceFresh("Exposure") && ExposureSources.All.All(service.Latest.IsSourceFresh) && service.Latest.Alerts.All(a => a.Id != established.Id), "complete empty transport recovery legitimately resolves retained fact");
    }

    private static async Task RefreshAndStale()
    {
        var now = Epoch; var fail = false; var f = new FakeCollector { Processes = (_, _) => fail ? Task.FromException<MonitoringProcessBatch>(new UnauthorizedAccessException("sensitive-host-error")) : Task.FromResult(Batch(now, Process(12_000))) };
        await using var service = new MonitorService(_ => { }, f, new() { HistoryEnabled = false, SampleIntervalSeconds = 1 }, History("refresh", new() { HistoryEnabled = false }), () => now);
        Check(f.ProcessCalls == 0, "constructor never collects"); await service.RefreshAsync(); Check(f.ProcessCalls == 1 && service.Latest.Processes.Single().HandleCount == 12_000, "manual collection");
        await service.RefreshAsync(); Check(f.ProcessCalls == 1 && f.ExposureCalls == 1, "refresh cannot bypass configured interval");
        now = now.AddSeconds(1); fail = true; await service.RefreshAsync(); var state = service.Latest.Collectors.Single(c => c.Source == "Processes");
        Check(state.IsStale && !state.TimedOut && state.LastSuccessfulAt == Epoch && service.Latest.Processes.Single().HandleCount == 12_000, "failure preserves last successful counters");
        Check(!state.Error.Contains("sensitive-host-error") && service.Latest.Alerts.Any(a => a.Id.StartsWith("process.handles:") && a.IsStale), "redacted exception and stale alert");
    }
    private static async Task ConcurrentRefresh()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource<MonitoringProcessBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        var f = new FakeCollector { Processes = (_, _) => { entered.TrySetResult(); return release.Task; } };
        await using var service = new MonitorService(_ => { }, f, new() { HistoryEnabled = false }, History("concurrent", new() { HistoryEnabled = false }));
        var first = service.RefreshAsync(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(2)); var second = service.RefreshAsync();
        Check(f.ProcessCalls == 1 && f.ProcessMaximumActive == 1, "one process capture even with concurrent waiters"); release.SetResult(Batch(Epoch, Process())); await Task.WhenAll(first, second);
        Check(f.ProcessCalls == 1 && service.Latest.Processes.Count == 1, "single result shared");
    }
    private static async Task TimeoutQuarantine()
    {
        var now = Epoch; var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var late = new TaskCompletionSource<MonitoringProcessBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        var f = new FakeCollector { Processes = (ct, call) => { if (call == 2) { ct.Register(() => cancelled.TrySetResult()); return late.Task; } return Task.FromResult(Batch(now, Process(call == 1 ? 12_000 : 30))); } };
        await using var service = new MonitorService(_ => { }, f, new() { SampleIntervalSeconds = 1, CollectionTimeoutSeconds = 1, HistoryEnabled = false }, History("timeout", new() { HistoryEnabled = false }), () => now);
        await service.RefreshAsync(); now = now.AddSeconds(1); await service.RefreshAsync(); await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var state = service.Latest.Collectors.Single(c => c.Source == "Processes"); Check(state.TimedOut && state.IsStale && state.IsRunning && service.Latest.Processes[0].HandleCount == 12_000, "timeout retains last success and marks quarantined running task");
        now = now.AddSeconds(100); await service.RefreshAsync(); Check(f.ProcessCalls == 2 && f.ProcessMaximumActive == 1, "ignored cancellation cannot trigger overlapping replacement");
        late.SetResult(Batch(now, Process(999_999))); await late.Task;
        Check(service.Latest.Processes[0].HandleCount == 12_000, "late value is never published");
        // Setting the fake result completes its source before the async collector wrapper exits.
        for (var attempt = 0; attempt < 20 && f.ProcessCalls < 3; attempt++) { await Task.Delay(10); await service.RefreshAsync(); }
        Check(f.ProcessCalls == 3 && service.Latest.Processes[0].HandleCount == 30 && !service.Latest.Collectors.Single(c => c.Source == "Processes").IsStale, "replacement recovers after raw task ends");
    }
    private static async Task CancellationShutdown()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var hung = new TaskCompletionSource<MonitoringProcessBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var lateCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var postShutdownCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var callbacks = 0; var stopped = 0;
        var f = new FakeCollector { Processes = async (ct, _) =>
        {
            ct.Register(() => cancelled.TrySetResult()); entered.TrySetResult();
            try { return await hung.Task; } finally { lateCompleted.TrySetResult(); }
        } };
        await using var service = new MonitorService(_ =>
        {
            Interlocked.Increment(ref callbacks); published.TrySetResult();
            if (Volatile.Read(ref stopped) != 0) postShutdownCallback.TrySetResult();
        }, f, new() { HistoryEnabled = false }, History("cancel", new() { HistoryEnabled = false }));
        try
        {
            service.Start(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(f.ProcessCalls == 1 && !hung.Task.IsCompleted, "real resident loop starts and publishes while its process capture is blocked");
            using var waiter = new CancellationTokenSource(); var refresh = service.RefreshAsync(waiter.Token); waiter.Cancel(); await ThrowsAsync<OperationCanceledException>(() => refresh);
            Check(!cancelled.Task.IsCompleted && f.ProcessCalls == 1 && !hung.Task.IsCompleted, "waiter cancellation leaves the resident collection running");
            var watch = Stopwatch.StartNew(); await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(1)); await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Check(watch.Elapsed < TimeSpan.FromSeconds(1) && !hung.Task.IsCompleted, "stop requests cancellation but never joins uncooperative work");
            Volatile.Write(ref stopped, 1); service.Dispose(); var before = Volatile.Read(ref callbacks); var lastSnapshot = service.Latest;
            hung.SetResult(Batch(Epoch, Process(999_999))); await lateCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Observe the signalled late capture completion, then allow queued continuations a bounded window.
            var observed = await Task.WhenAny(postShutdownCallback.Task, Task.Delay(200));
            Check(observed != postShutdownCallback.Task && Volatile.Read(ref callbacks) == before, "no post-stop/disposal callback after late capture completion and observation window");
            Check(ReferenceEquals(service.Latest, lastSnapshot), "late capture cannot replace the stopped service snapshot");
            Throws<ObjectDisposedException>(() => service.Start());
        }
        finally { hung.TrySetResult(Batch(Epoch, Process())); }
    }
    private static async Task DisabledState()
    {
        var f = new FakeCollector(); await using var service = new MonitorService(_ => { }, f, new() { Enabled = false, HistoryEnabled = false }, History("disabled", new() { HistoryEnabled = false }));
        await service.RefreshAsync(); Check(f.ProcessCalls == 0 && !service.Latest.IsMonitoringEnabled && !service.Settings.Enabled, "disabled construction/refresh");
        service.UpdateSettings(new() { HistoryEnabled = false, WhitelistedProcessPaths = ["keep"] }); await service.RefreshAsync(); Check(f.ProcessCalls == 1 && service.Latest.IsMonitoringEnabled, "enable starts due work");
        var external = service.Settings; external.WhitelistedProcessPaths[0] = "changed"; Check(service.Settings.WhitelistedProcessPaths[0] == "keep", "settings getter cannot mutate service whitelist");
        service.UpdateSettings(new() { Enabled = false, HistoryEnabled = false }); await service.RefreshAsync(); Check(!service.Latest.IsMonitoringEnabled && service.Latest.Alerts.Count == 0 && f.ProcessCalls == 1, "disable publishes explicit state without collection");
    }
    private static async Task IndependentCadence()
    {
        var starts = new ConcurrentQueue<long>(); var watch = Stopwatch.StartNew(); var third = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var blocked = new TaskCompletionSource<ExposureSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var f = new FakeCollector { Processes = async (ct, call) => { starts.Enqueue(watch.ElapsedMilliseconds); if (call >= 3) third.TrySetResult(); await Task.Delay(600, ct); return Batch(DateTimeOffset.UtcNow, Process()); }, Exposure = _ => blocked.Task };
        await using var service = new MonitorService(_ => { }, f, new() { SampleIntervalSeconds = 1, ExposureIntervalSeconds = 30, CollectionTimeoutSeconds = 8, HistoryEnabled = false }, History("cadence", new() { HistoryEnabled = false }));
        service.Start(); await third.Task.WaitAsync(TimeSpan.FromSeconds(10)); var times = starts.Take(3).ToArray();
        Check(times.Length == 3 && times[1] - times[0] >= 800 && times[2] - times[1] >= 800, "light captures respect the minimum interval despite 600ms duration");
        Check(f.ExposureCalls == 1 && !blocked.Task.IsCompleted && f.ProcessMaximumActive == 1 && service.Latest.Processes.Count == 1, "slow exposure neither blocks publication nor overlaps light work");
        await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(1)); blocked.SetResult(new() { CollectedAt = DateTimeOffset.UtcNow });
        Console.WriteLine("CADENCE_MS " + string.Join(",", times));
    }

    private sealed record ProbeResult(string Name, bool Passed, long DurationMs, string? Error);
    private sealed class FailingProtector : IMonitoringDataProtector
    {
        public byte[] Protect(byte[] data) => throw new CryptographicException("injected protection failure");
        public byte[] Unprotect(byte[] data) => throw new CryptographicException("injected protection failure");
    }
    // In-memory ephemeral AES key substitutes the platform protector. DPAPI and the real collectors are never called.
    private sealed class TestProtector : IMonitoringDataProtector
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        public byte[] Protect(byte[] data)
        {
            var value = new byte[28 + data.Length]; RandomNumberGenerator.Fill(value.AsSpan(0, 12)); using var aes = new AesGcm(_key, 16); aes.Encrypt(value.AsSpan(0, 12), data, value.AsSpan(28), value.AsSpan(12, 16)); return value;
        }
        public byte[] Unprotect(byte[] data)
        {
            if (data.Length < 28) throw new CryptographicException("short test envelope"); var value = new byte[data.Length - 28]; using var aes = new AesGcm(_key, 16); aes.Decrypt(data.AsSpan(0, 12), data.AsSpan(28), data.AsSpan(12, 16), value); return value;
        }
    }
    private sealed class FakeCollector : IMonitoringCollector
    {
        private int _processCalls, _exposureCalls, _securityCalls, _active, _maxActive;
        public int ProcessCalls => Volatile.Read(ref _processCalls);
        public int ExposureCalls => Volatile.Read(ref _exposureCalls);
        public int SecurityCalls => Volatile.Read(ref _securityCalls);
        public int ProcessMaximumActive => Volatile.Read(ref _maxActive);
        public Func<CancellationToken, int, Task<MonitoringProcessBatch>> Processes { get; init; } = (_, _) => Task.FromResult(Batch(DateTimeOffset.UtcNow, Process()));
        public Func<CancellationToken, Task<ExposureSnapshot>> Exposure { get; init; } = _ => Task.FromResult(new ExposureSnapshot { CollectedAt = DateTimeOffset.UtcNow });
        public async Task<MonitoringProcessBatch> CaptureProcessesAsync(CancellationToken ct)
        {
            var call = Interlocked.Increment(ref _processCalls); var active = Interlocked.Increment(ref _active);
            int seen; do { seen = Volatile.Read(ref _maxActive); if (active <= seen) break; } while (Interlocked.CompareExchange(ref _maxActive, active, seen) != seen);
            try { return await Processes(ct, call); } finally { Interlocked.Decrement(ref _active); }
        }
        public Task<MonitoringSystemSample> CaptureSystemAsync(CancellationToken ct) => Task.FromResult(new MonitoringSystemSample { CollectedAt = DateTimeOffset.UtcNow, CommitTotalBytes = 1L << 30, CommitLimitBytes = 10L << 30, PhysicalAvailableBytes = 2L << 30 });
        public Task<ExposureSnapshot> CaptureExposureAsync(CancellationToken ct) { Interlocked.Increment(ref _exposureCalls); return Exposure(ct); }
        public Task<MonitoringSecuritySample> CaptureSecurityAsync(CancellationToken ct) { Interlocked.Increment(ref _securityCalls); return Task.FromResult(new MonitoringSecuritySample { CollectedAt = DateTimeOffset.UtcNow, FirewallEnabled = true, DefenderEnabled = true }); }
    }
}
