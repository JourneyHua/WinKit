using System.Globalization;
using System.Reflection;
using WinKit.Services;
using WinKit.ViewModels;

// Fixture-only: do not invoke Refresh, ProcessService.Load/Kill, or host commands.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var checks = 0;
void Check(bool condition, string message)
{
    checks++;
    if (!condition) throw new InvalidOperationException($"Check {checks}: {message}");
}
void Contains(string value, string expected, string message)
    => Check(value.Contains(expected, StringComparison.Ordinal), message + $"; actual={value}");

var time = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
MonitoringProcessSample Sample(int pid = 42, long? start = 100, int? handles = 40,
    long? commit = 1024, int? threads = 3, long? workingSet = 2048)
    => new() { ProcessId = pid, Name = "fixture", StartTimeUtcTicks = start,
        HandleCount = handles, CommitBytes = commit, ThreadCount = threads, WorkingSetBytes = workingSet };
MonitoringSnapshot Snapshot(MonitoringProcessSample sample, DateTimeOffset at, bool stale = false)
    => new() { CapturedAt = at, Processes = [sample], Collectors = [new() {
        Source = "Processes", LastSuccessfulAt = at, AttemptedAt = at, IsStale = stale,
        Error = stale ? "fixture timeout" : "" }] };
MonitoringSnapshot Evaluate(AnomalyRuleEngine engine, MonitoringSnapshot snapshot, MonitoringSettings? settings = null)
    => snapshot with { Alerts = engine.Evaluate(snapshot, settings).Alerts };
ProcessItem Row(int pid = 42, long? start = 100) => new() {
    Pid = pid, Name = "fixture", StartTimeUtcTicks = start, WorkingSetBytes = 777,
    ThreadCount = 2, HandleCount = 12, CommitBytes = 345 };
void Apply(ProcessItem row, MonitoringSnapshot? snapshot)
    => ProcessManagerViewModel.ApplyMonitoringAnnotations([row], snapshot);

var summary = ProcessService.Summarize([
    new() { WorkingSetBytes = 1024, WorkingSetReadable = true },
    new() { WorkingSetBytes = 0, WorkingSetReadable = true },
    new() { WorkingSetBytes = 10_000_000, WorkingSetReadable = false },
    new() { WorkingSetBytes = -1024, WorkingSetReadable = true }]);
Contains(summary, "可读工作集合计 1 KB", "summary excludes unreadable and invalid values");
Contains(summary, "工作集可读 2/4", "summary includes coverage, readable zero is counted");
Contains(summary, "50", "coverage percentage");
var unknownSummary = ProcessService.Summarize([new() { WorkingSetBytes = 1234, WorkingSetReadable = false }]);
Contains(unknownSummary, "内存合计未知", "all unreadable is unknown");
Check(!unknownSummary.Contains("0 B", StringComparison.Ordinal), "unknown total is not zero");
Contains(unknownSummary, "0/1", "unknown total coverage");
Check(ProcessService.Summarize([]) == "没有进程", "empty summary preserved");
Console.WriteLine("PASS readable working-set totals and coverage");

var settings = new MonitoringSettings {
    HandleWarning = 1337, HandleCritical = 7331,
    CommitWarningBytes = 4L << 20, CommitCriticalBytes = 6L << 20,
    ThreadWarning = 123, ThreadCritical = 456 };
var thresholdSample = Sample(handles: 8000, commit: 8L << 20, threads: 500);
var thresholdSnapshot = Evaluate(new(), Snapshot(thresholdSample, time), settings);
Check(thresholdSnapshot.Alerts.Count(a => a.ProcessId == 42) == 3, "production rules create three configured alerts");
var row = Row();
Apply(row, thresholdSnapshot);
Check(row.HasMonitoringAlert && row.HasCriticalMonitoringAlert, "configured critical alerts annotate row");
Contains(row.MonitoringText, "配置阈值 1337", "handle threshold comes from engine configuration");
Contains(row.MonitoringText, "配置阈值 4194304", "commit threshold comes from engine configuration");
Contains(row.MonitoringText, "配置阈值 123", "thread threshold comes from engine configuration");
Contains(row.MonitoringDetailText, "PID=42; start=100", "tooltip contains exact identity");
Contains(row.MonitoringDetailText, "句柄=8000", "tooltip contains production rule evidence");
Check(!row.IsMonitoringStale, "fresh alert is current");
Check(row.WorkingSetBytes == 777 && row.HandleCount == 12, "annotations never overwrite enumerated row metrics");
Console.WriteLine("PASS real configured thresholds and evidence");

var recycled = Row(start: 200);
Apply(recycled, thresholdSnapshot);
Check(!recycled.HasMonitoringAlert, "same PID with different startup identity cannot inherit alert");
Contains(recycled.MonitoringText, "尚无监测样本", "recycled row has explicit missing sample");
var unknownIdentity = Row(start: null);
Apply(unknownIdentity, thresholdSnapshot);
Check(!unknownIdentity.HasMonitoringAlert, "unknown startup identity cannot inherit alert");
Contains(unknownIdentity.MonitoringText, "启动身份未知", "unknown startup identity is explicit");
var zeroIdentity = Row(start: 0);
Apply(zeroIdentity, thresholdSnapshot);
Check(!zeroIdentity.HasMonitoringAlert, "nonpositive startup identity is also rejected");
var wrongSource = thresholdSnapshot with { Alerts = thresholdSnapshot.Alerts.Select(a => a with { Source = "Exposure" }).ToArray() };
Apply(row, wrongSource);
Check(!row.HasMonitoringAlert, "matching identity alone does not bypass source validation");
var unknownAlertIdentity = thresholdSnapshot with { Alerts = thresholdSnapshot.Alerts.Select(a => a with { ProcessStartTimeUtcTicks = null }).ToArray() };
Apply(row, unknownAlertIdentity);
Check(!row.HasMonitoringAlert, "PID-only alert is never attached to a known row");
Console.WriteLine("PASS PID reuse, missing startup identity, and alert source guards");

var trendSettings = new MonitoringSettings { HandleWarning = 1_000_000, HandleCritical = 2_000_000,
    GrowthSamples = 3, HandleGrowthMinimum = 100, GrowthRatio = .5, SpikeRatio = 10 };
var trendEngine = new AnomalyRuleEngine();
Evaluate(trendEngine, Snapshot(Sample(handles: 100), time), trendSettings);
Evaluate(trendEngine, Snapshot(Sample(handles: 200), time.AddSeconds(5)), trendSettings);
var trend = Evaluate(trendEngine, Snapshot(Sample(handles: 300), time.AddSeconds(10)), trendSettings);
Apply(row, trend);
Contains(row.MonitoringText, "连续 3 次采样持续增长 200", "sustained growth below absolute threshold appears inline");
Contains(row.MonitoringDetailText, "100,200,300", "trend evidence is preserved");
Contains(row.MonitoringText, "不证明泄漏", "trend does not claim a memory leak");
Check(!row.MonitoringText.Contains("达到配置阈值", StringComparison.Ordinal), "trend is not replaced by a hardcoded threshold");
Console.WriteLine("PASS production sustained-growth rule below absolute threshold");

var missing = Evaluate(trendEngine, Snapshot(Sample(handles: null), time.AddSeconds(15)), trendSettings);
Check(missing.Alerts.Any(a => a.ProcessId == 42 && a.IsStale), "production engine preserves alert after metric becomes unknown");
Apply(row, missing);
Check(row.HasMonitoringAlert && row.IsMonitoringStale, "unknown metric preserves established alert as stale");
Contains(row.MonitoringText, "过期告警", "stale alert is explicit");
Contains(row.MonitoringDetailText, "保留的过期告警", "tooltip labels retained evidence");
var staleSnapshot = trend with { Collectors = [new() { Source = "Processes", LastSuccessfulAt = time,
    IsStale = true, Error = "fixture timeout" }] };
Apply(row, staleSnapshot);
Check(row.HasMonitoringAlert && row.IsMonitoringStale, "collector staleness marks matched alert stale");
Apply(row, staleSnapshot with { Alerts = [] });
Contains(row.MonitoringText, "无法判断当前异常", "stale source without alert is not healthy");
var incomplete = Snapshot(Sample(handles: null, commit: null, threads: null, workingSet: null), time);
Apply(row, incomplete);
Contains(row.MonitoringText, "指标不全", "null counters are not healthy");
Apply(row, Snapshot(Sample(handles: -1), time));
Contains(row.MonitoringText, "指标不全", "invalid counters are unknown");
Apply(row, null);
Contains(row.MonitoringText, "尚未采集", "no snapshot is unknown");
Apply(row, Snapshot(Sample(), time) with { Collectors = [] });
Contains(row.MonitoringText, "监测尚未采集", "missing collector has never-collected status");
Check(row.IsMonitoringStale, "missing collector cannot be treated as fresh");
Apply(row, Snapshot(Sample(), time) with { Processes = [] });
Contains(row.MonitoringText, "尚无监测样本", "absence of exact sample remains unknown");
Apply(row, thresholdSnapshot with { IsMonitoringEnabled = false });
Contains(row.MonitoringText, "已关闭", "disabled monitoring is explicit");
Check(!row.HasMonitoringAlert, "disabled monitor does not publish previous current alert");
Apply(row, Snapshot(Sample(), time));
Contains(row.MonitoringText, "本次未见规则告警", "complete fresh sample only reports rule result");
Contains(row.MonitoringDetailText, "不代表进程健康", "no alerts is not a health claim");
Console.WriteLine("PASS unknown counters, retained stale evidence, disabled and fresh states");

var busyCalls = 0;
var vm = new ProcessManagerViewModel(_ => { }, _ => busyCalls++, () => thresholdSnapshot);
var all = (List<ProcessItem>)typeof(ProcessManagerViewModel).GetField("_all", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
var live = Row();
all.Add(live);
vm.Items.Add(live);
vm.SelectedItem = live;
var notified = new HashSet<string?>();
live.PropertyChanged += (_, e) => notified.Add(e.PropertyName);
vm.ApplySnapshot(thresholdSnapshot);
Check(ReferenceEquals(vm.Items[0], live) && ReferenceEquals(vm.SelectedItem, live), "live update preserves collection row and selection");
Check(live.HasMonitoringAlert && notified.Contains(nameof(ProcessItem.HasMonitoringAlert)), "live alert changes raise binding notifications");
Check(notified.Contains(nameof(ProcessItem.MonitoringText)) && notified.Contains(nameof(ProcessItem.MonitoringDetailText))
    && notified.Contains(nameof(ProcessItem.HasCriticalMonitoringAlert)) && notified.Contains(nameof(ProcessItem.IsMonitoringStale)), "all monitoring bindings receive notifications");
Contains(vm.MonitoringSummaryText, "按 PID 与启动时间关联", "summary documents strict association");
notified.Clear();
vm.ApplySnapshot(thresholdSnapshot);
Check(notified.Count == 0, "identical snapshot does not cause redundant binding updates");
vm.Filter = "does-not-match-fixture";
Check(vm.Items.Count == 0 && vm.SelectedItem is null && vm.EmptyStateText.Contains("筛选"), "filter no-match state hides selection and distinguishes available data");
vm.ApplySnapshot(Snapshot(Sample(), time.AddSeconds(20)));
Check(!live.HasMonitoringAlert, "snapshot still updates a filtered-out existing row");
vm.Filter = "";
Check(vm.Items.Count == 1 && ReferenceEquals(vm.Items[0], live), "filter restoration retains annotated row");
Check(vm.SelectedItem is null && live.WorkingSetBytes == 777, "filter restoration preserves row metrics without silently selecting a formerly hidden target");
Check(busyCalls == 0 && !vm.IsBusy, "monitoring annotations never enter mutation busy flow");
Console.WriteLine("PASS public ApplySnapshot bindings, filtered rows and preserved selection/metrics");
WinKit.Core.MutationGuard.Attach(vm, () => false);
var killMethod = typeof(ProcessManagerViewModel).GetMethod("KillAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
foreach (var wholeTree in new[] { false, true })
{
    var blockedKill = (Task)killMethod.Invoke(vm, new object?[] { live, wholeTree })!;
    blockedKill.GetAwaiter().GetResult();
    Check(blockedKill.IsCompletedSuccessfully && !vm.IsBusy && busyCalls == 0,
        "blocked process command returns before dialog, host access or mutation busy");
}
Console.WriteLine("PASS guarded single/tree commands return before confirmation or host access");
checks += ProcessSafetyChecks.Run();
Console.WriteLine($"ProcessProbe: PASS {checks} fixture checks; no host enumeration or termination.");
