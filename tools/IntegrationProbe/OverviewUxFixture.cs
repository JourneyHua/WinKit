using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using WinKit.Services;
using WinKit.ViewModels;
using WinKit.Views;

namespace IntegrationProbe;

/// <summary>Read-only acceptance checks; every collector and overview load is a controlled fake.</summary>
internal static class OverviewUxFixture
{
    public static void Verify(Action<bool, string> check)
    {
        using (var diagnostics = new DiagnosticsViewModel(_ => { }, persist: false))
        {
            diagnostics.LowProfileCommand.Execute(null);
            var feedback = diagnostics.Message;
            diagnostics.SetError("fixture foreground error");
            var time = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
            var frame = new MonitoringSnapshot { CapturedAt = time, HistoryIssue = "fixture background history issue", Collectors =
                [new() { Source = "Fixture", LastSuccessfulAt = time }, new() { Source = "Unseen" },
                 new() { Source = ExposureSources.Network, IsStale = false, LastSuccessfulAt = time }],
                Exposure = new() { CollectedAt = time, Sources = [new() { Source = ExposureSources.Network, IsStale = false, LastSuccessfulAt = time, Notes = ["fixture coverage limit"] }] } };
            typeof(DiagnosticsViewModel).GetMethod("ApplySnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(diagnostics, [frame]);
            check(diagnostics.Message == feedback && diagnostics.ErrorText == "fixture foreground error" && diagnostics.SnapshotMessage == frame.HistoryIssue,
                "Diagnostics background snapshots preserve foreground success/error feedback independently");
            check(diagnostics.CollectionStates.Single(c => c.Source == "Fixture").LastSuccessfulText == time.ToLocalTime().ToString("HH:mm:ss")
                && diagnostics.CollectionStates.Single(c => c.Source == "Unseen").LastSuccessfulText == "尚无",
                "Diagnostics success times use local display and explicit missing state");
            check(diagnostics.NetworkStatus.Contains("采集成功") && !diagnostics.NetworkStatus.Contains("完整")
                && diagnostics.ExposureIssues.Contains("fixture coverage limit"), "Diagnostics successful source wording retains coverage limitations without claiming completeness");
            diagnostics.SaveSettingsCommand.Execute(null);
            check(!diagnostics.HasError && diagnostics.Message.Contains("监测设置已应用"), "Diagnostics next foreground success clears its preceding operation error");
        }
        using var rig = new MonitoringRig();
        var pending = NewCompletion<List<OverviewCard>>();
        var staticCalls = 0;
        using var vm = CreateOverview(rig.Diagnostics, token =>
        {
            staticCalls++;
            return pending.Task.WaitAsync(token);
        });
        vm.Refresh();
        check(staticCalls == 1 && rig.Collector.Calls == 0, "Overview entry loads static information without duplicating resident diagnostics collection");
        check(vm.IsLoading && !vm.RefreshCommand.CanExecute(null), "Overview entry shows loading and disables refresh while the static source is pending");
        pending.SetResult(Cards("initial"));
        PumpUntil(() => !vm.IsLoading);
        check(vm.RefreshCommand.CanExecute(null) && vm.SummaryText.Contains("系统信息已刷新"), "Overview entry completion restores refresh and shows completion feedback");

        pending = NewCompletion<List<OverviewCard>>();
        var refresh = vm.RefreshAsync();
        var joined = vm.RefreshAsync();
        PumpUntil(() => rig.Collector.Calls == 4);
        check(ReferenceEquals(refresh, joined) && staticCalls == 2, "Repeated homepage refresh joins one dual source request");
        var diagnosticRefresh = rig.Diagnostics.RefreshAsync();
        check(ReferenceEquals(diagnosticRefresh, rig.Diagnostics.RefreshAsync()), "Diagnostics exposes one awaitable in-flight refresh");
        pending.SetResult(Cards("dual"));
        PumpOnce();
        check(!refresh.IsCompleted && vm.IsLoading && !vm.RefreshCommand.CanExecute(null), "Homepage refresh waits for diagnostics after the static source completes");
        rig.Collector.Release();
        Wait(refresh);
        check(diagnosticRefresh.IsCompletedSuccessfully && ReferenceEquals(rig.Diagnostics.Snapshot, rig.Monitor.Latest), "Awaited diagnostics refresh has already applied the latest snapshot");
        check(!vm.IsLoading && !vm.RefreshHasError && vm.RefreshCommand.CanExecute(null)
            && vm.SummaryText.Contains("系统信息已刷新") && vm.SummaryText.Contains("监测已刷新"), "Dual source completion shows success and restores the refresh button");

        rig.NextCollection();
        pending = NewCompletion<List<OverviewCard>>();
        refresh = vm.RefreshAsync();
        PumpUntil(() => rig.Collector.Calls == 4);
        rig.Collector.Release();
        PumpUntil(() => !rig.Diagnostics.IsRefreshing);
        check(!refresh.IsCompleted && vm.IsLoading && !vm.RefreshCommand.CanExecute(null), "Homepage refresh also waits when diagnostics finishes before static information");
        pending.SetResult(Cards("retained"));
        Wait(refresh);
        var retained = vm.Cards[0];

        pending = NewCompletion<List<OverviewCard>>();
        pending.SetException(new IOException("fixture static read denied"));
        Wait(vm.RefreshAsync());
        check(vm.RefreshHasError && ReferenceEquals(retained, vm.Cards[0]) && vm.SummaryText.Contains("静态信息未更新"), "Static read failure retains existing cards and shows an incomplete result");

        pending = NewCompletion<List<OverviewCard>>();
        pending.SetResult([retained, new OverviewCard { Title = "采集状态", Items = [new OverviewItem
        { Label = "静态概览", Value = "显示上次成功数据（已过期）", Detail = "fixture timeout", Level = "warn" }] }]);
        vm.Refresh();
        PumpUntil(() => !vm.IsLoading);
        check(vm.RefreshHasError && vm.SummaryText.Contains("过期") && !vm.SummaryText.Contains("系统信息已刷新"), "Bounded static fallback is visibly stale rather than reported as a successful refresh");

        rig.NextCollection(failProcesses: true);
        pending = NewCompletion<List<OverviewCard>>();
        pending.SetResult(Cards("partial"));
        refresh = vm.RefreshAsync();
        PumpUntil(() => rig.Collector.Calls == 4);
        rig.Collector.Release();
        Wait(refresh);
        check(vm.RefreshHasError && rig.Diagnostics.Snapshot.Collectors.Any(state => state.Source == "Processes" && state.IsStale)
            && vm.SummaryText.Contains("部分监测来源未能更新"), "Partial diagnostics failure is surfaced after the applied snapshot completes");

        rig.NextCollection();
        var residentRefresh = rig.Monitor.RefreshAsync();
        PumpUntil(() => rig.Collector.Calls == 4 && rig.Diagnostics.Snapshot.Collectors.Any(state => state.IsRunning));
        check(!vm.IsLoading && vm.RefreshCommand.CanExecute(null) && vm.RefreshText == "刷新", "Resident periodic collection leaves homepage refresh available");
        vm.Refresh();
        check(rig.Collector.Calls == 4, "Reentering the homepage during resident collection does not request another diagnostics run");
        var foregroundRefresh = vm.RefreshAsync();
        check(vm.IsLoading && !vm.RefreshCommand.CanExecute(null), "A foreground refresh joins resident collection and displays its own bounded wait");
        rig.Collector.Release();
        Wait(Task.WhenAll(residentRefresh, foregroundRefresh));
        PumpUntil(() => !vm.IsLoading);
        check(vm.RefreshCommand.CanExecute(null) && rig.Collector.Calls == 4, "Joined resident collection completes once and restores homepage refresh eligibility");

        VerifyQuarantinedCollectors(check);

        VerifyView(vm, check);
        using var disabled = new MonitoringRig(enabled: false);
        using var disabledOverview = CreateOverview(disabled.Diagnostics, _ => Task.FromResult(Cards("disabled")));
        Wait(disabledOverview.RefreshAsync());
        check(!disabledOverview.RefreshHasError && disabled.Collector.Calls == 0
            && disabledOverview.SummaryText.Contains("持续监测已关闭"), "Refreshing respects disabled monitoring and explains that no new diagnostics were collected");
    }

    private static void VerifyQuarantinedCollectors(Action<bool, string> check)
    {
        using var rig = new MonitoringRig(timeoutSeconds: 1, ignoreCancellation: true);
        var staticCalls = 0;
        using var vm = CreateOverview(rig.Diagnostics, _ =>
        {
            staticCalls++;
            return Task.FromResult(Cards("quarantined"));
        });
        try
        {
            var refresh = vm.RefreshAsync();
            PumpUntil(() => rig.Collector.Calls == 4);
            check(vm.IsLoading && !vm.RefreshCommand.CanExecute(null), "Foreground refresh shows loading while its bounded collector request is pending");
            Wait(refresh);
            check(rig.Diagnostics.Snapshot.Collectors.Any(state => state.TimedOut && state.IsRunning && state.IsStale)
                && vm.RefreshHasError && vm.SummaryText.Contains("部分监测来源未能更新"), "Timed out native work remains quarantined with running and stale evidence after the bounded request returns");
            check(!vm.IsLoading && vm.RefreshCommand.CanExecute(null) && vm.RefreshText == "刷新", "Quarantined native work cannot leave homepage refresh permanently disabled");
            Wait(vm.RefreshAsync());
            check(staticCalls == 2 && rig.Collector.Calls == 4 && !vm.IsLoading && vm.RefreshCommand.CanExecute(null)
                && vm.RefreshHasError, "Refreshing while native work is quarantined reloads static data without duplicate collectors or a false success");
        }
        finally { rig.Collector.Release(); }
    }

    private static void VerifyView(OverviewViewModel vm, Action<bool, string> check)
    {
        var view = new OverviewView { DataContext = vm };
        view.Measure(new Size(920, 620));
        view.Arrange(new Rect(0, 0, 920, 620));
        view.UpdateLayout();
        PumpOnce();
        var descendants = Descendants(view).ToArray();
        check(descendants.OfType<Button>().Any(button => ReferenceEquals(button.Command, vm.RefreshCommand)
                && Equals(button.Content, vm.RefreshText))
            && descendants.OfType<TextBlock>().Any(block => block.Text == vm.SummaryText),
            "Compiled homepage binds the refresh button and visible completion feedback");
        view.DataContext = null;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static OverviewViewModel CreateOverview(DiagnosticsViewModel diagnostics, Func<CancellationToken, Task<List<OverviewCard>>> load)
        => (OverviewViewModel)Activator.CreateInstance(typeof(OverviewViewModel), BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null, args: [new Action<string>(_ => { }), diagnostics, load], culture: null)!;

    private static List<OverviewCard> Cards(string value) => [new OverviewCard { Title = "内存", Items = [new OverviewItem { Label = "内存", Value = value }] }];
    private static TaskCompletionSource<T> NewCompletion<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void SetField(object instance, string name, object value)
        => instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);

    private static void Wait(Task task)
    {
        PumpUntil(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
    }
    private static void PumpUntil(Func<bool> predicate)
    {
        var timer = Stopwatch.StartNew();
        while (!predicate() && timer.Elapsed < TimeSpan.FromSeconds(4)) PumpOnce();
        if (!predicate()) throw new TimeoutException("Overview UX fixture did not finish within four seconds");
    }
    private static void PumpOnce()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.SystemIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private sealed class MonitoringRig : IDisposable
    {
        public FakeCollector Collector { get; } = new();
        public DiagnosticsViewModel Diagnostics { get; }
        public MonitorService Monitor { get; }
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public MonitoringRig(bool enabled = true, int timeoutSeconds = 8, bool ignoreCancellation = false)
        {
            var directory = Path.Combine(Path.GetTempPath(), "WinKit.OverviewFixture", Guid.NewGuid().ToString("N"));
            var settings = new MonitoringSettings { Enabled = enabled, HistoryEnabled = false, CollectionTimeoutSeconds = timeoutSeconds };
            Collector.IgnoreCancellation = ignoreCancellation;
            Diagnostics = new DiagnosticsViewModel(_ => { }, storageDirectory: directory);
            var onSnapshot = typeof(DiagnosticsViewModel).GetMethod("OnSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Monitor = new MonitorService(snapshot => onSnapshot.Invoke(Diagnostics, [snapshot]), Collector, settings,
                new DiagnosticHistoryStore(Path.Combine(directory, "History"), settings), () => _now);
            SetField(Diagnostics, "_monitor", Monitor);
            SetField(Diagnostics, "_initialization", Task.CompletedTask);
            SetField(Diagnostics, "_settings", settings);
        }
        public void NextCollection(bool failProcesses = false)
        {
            _now = _now.AddHours(2);
            Collector.Reset(failProcesses);
        }
        public void Dispose() => Diagnostics.Dispose();
    }

    private sealed class FakeCollector : IMonitoringCollector
    {
        private TaskCompletionSource<bool> _release = NewCompletion<bool>();
        private int _calls;
        private bool _failProcesses;
        public int Calls => Volatile.Read(ref _calls);
        public bool IgnoreCancellation { get; set; }
        public void Release() => _release.TrySetResult(true);
        public void Reset(bool failProcesses)
        {
            _release = NewCompletion<bool>();
            _calls = 0;
            _failProcesses = failProcesses;
        }
        private async Task EnterAsync(CancellationToken token)
        {
            Interlocked.Increment(ref _calls);
            if (IgnoreCancellation) await _release.Task;
            else await _release.Task.WaitAsync(token);
        }
        public async Task<MonitoringProcessBatch> CaptureProcessesAsync(CancellationToken token)
        {
            await EnterAsync(token);
            if (_failProcesses) throw new IOException("fixture process read denied");
            return new() { CollectedAt = DateTimeOffset.UtcNow };
        }
        public async Task<MonitoringSystemSample> CaptureSystemAsync(CancellationToken token)
        {
            await EnterAsync(token);
            return new() { CollectedAt = DateTimeOffset.UtcNow, CommitTotalBytes = 1000, CommitLimitBytes = 100000,
                PhysicalTotalBytes = 100000, PhysicalAvailableBytes = 90000 };
        }
        public async Task<ExposureSnapshot> CaptureExposureAsync(CancellationToken token)
        {
            await EnterAsync(token);
            return new() { CollectedAt = DateTimeOffset.UtcNow };
        }
        public async Task<MonitoringSecuritySample> CaptureSecurityAsync(CancellationToken token)
        {
            await EnterAsync(token);
            return new() { CollectedAt = DateTimeOffset.UtcNow, FirewallEnabled = true, DefenderEnabled = true };
        }
    }
}
