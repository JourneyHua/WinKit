using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using WinKit.Core;
using WinKit.Services;
using WinKit.ViewModels;

internal static class CollectorChecks
{
    internal static int RunChild(string[] arguments)
    {
        if (arguments.Length != 3) return 2;
        File.WriteAllText(arguments[2], Environment.ProcessId.ToString());
        switch (arguments[1])
        {
            case "success": Console.Write("{\"Value\":42}"); return 0;
            case "malformed": Console.Write("not-json"); return 0;
            case "failure": Console.Error.Write("fixture failure"); return 7;
            case "overflow": Console.Write(new string('x', ReportCollectionWorker.MaxOutputCharacters + 4096)); Console.Out.Flush(); break;
            case "hang": break;
            default: return 2;
        }
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }

    internal static Task<object> PortAndLauncherAsync()
    {
        var checks = 0;
        void Check(bool value, string why) { checks++; Require(value, why); }
        var pid = Environment.ProcessId + 10000;
        var identity = new ProcessTargetIdentity(pid, 1234, @"C:\Fixture\app.exe");
        var raw = $"TCP 127.0.0.1:1234 0.0.0.0:0 LISTENING {pid}\nUDP [::]:5353 *:* {pid + 1}\nTCP 0.0.0.0:80 0.0.0.0:0 LISTENING {Environment.ProcessId}";
        var rows = SystemTweakService.ParseNetstatOutput(raw, new Dictionary<int, (string, ProcessTargetIdentity)>
        {
            [pid] = ("fixture", identity),
            [Environment.ProcessId] = ("self", new(Environment.ProcessId, 1234))
        });
        Check(rows.Count == 3, "TCP/UDP fixture rows retained");
        var known = rows.Single(p => p.Pid == pid);
        Check(known.Identity == identity && known.CanKill, "scan-time PID/start/path flows into port identity");
        Check(!rows.Single(p => p.Pid == pid + 1).CanKill, "new/unidentified process cannot borrow scan identity");
        Check(!rows.Single(p => p.Pid == Environment.ProcessId).CanKill, "port page rejects WinKit itself");
        var mismatched = SystemTweakService.ParseNetstatOutput(raw, new Dictionary<int, (string, ProcessTargetIdentity)> { [pid] = ("wrong", identity with { ProcessId = pid + 1 }) });
        Check(!mismatched.Single(p => p.Pid == pid).CanKill, "mismatched snapshot map is rejected");
        var statuses = new List<string>();
        var mode = 0;
        var launches = new List<(string File, string Args)>();
        var vm = new SystemTweakViewModel(new ChangeJournal(), statuses.Add, null, (file, args) =>
        {
            launches.Add((file, args));
            if (mode == 2) throw new InvalidOperationException("fixture denied");
            return mode == 1;
        });
        foreach (var hosts in new[] { true, false })
        {
            var shortcut = new AdminPanelShortcut { Title = "fixture", FileName = "fixture.exe", Arguments = "/fixture", CommandLabel = "fixture" };
            var command = hosts ? vm.EditHostsCommand : vm.OpenShortcutCommand;
            mode = 0; statuses.Clear(); command.Execute(hosts ? null : shortcut);
            Check(vm.HasError && !statuses.Any(s => s.StartsWith("已")), "launcher false must never claim success");
            mode = 1; statuses.Clear(); command.Execute(hosts ? null : shortcut);
            Check(!vm.HasError && statuses.Single().StartsWith("已"), "accepted launch clears stale error and reports success");
            mode = 2; statuses.Clear(); command.Execute(hosts ? null : shortcut);
            Check(vm.ErrorText.Contains("fixture denied") && !statuses.Any(s => s.StartsWith("已")), "thrown launcher failure remains explicit");
        }
        Check(launches[0].File == Path.Combine(Environment.SystemDirectory, "notepad.exe") && launches[0].Args.Contains("drivers") && launches[0].Args.EndsWith("hosts\""), "hosts arguments identify system file");
        Check(launches[3] == ("fixture.exe", "/fixture"), "shortcut passes exact file and arguments");
        return Task.FromResult<object>(new { assertions = checks, processActions = 0, actualLaunches = 0 });
    }

    internal static async Task<object> ReportCoverageAsync()
    {
        var checks = 0;
        void Check(bool value, string why) { checks++; Require(value, why); }
        var groups = Enumerable.Range(0, 10).Select(i => new EventLogGroup { Category = "其它", Provider = "fixture" + i, Count = 100 - i }).ToList();
        groups.Add(new EventLogGroup { Category = "蓝屏 / 意外关机", Provider = "bugcheck", Count = 1 });
        groups.Add(new EventLogGroup { Category = "更新失败", Provider = "windowsupdate", Count = 1 });
        var section = HealthReportService.BuildEventSection(new(groups, null, 2, 0, EventLogService.DefaultMaxPerLog));
        var scored = HealthReportService.AssembleReport([section]);
        Check(section.Items.Count == 11 && !section.Items.Any(i => i.Value.Contains("bugcheck")), "display is bounded separately from all assessed groups");
        Check(section.Level == "bad" && scored.BadCount == 1 && scored.WarnCount == 1, "11th/12th groups affect severity and counts");
        Check(scored.Score == 89 && scored.Grade == "B", "all groups contribute exact deductions");
        Check(section.Items.Last().Detail.Contains("1 项异常、1 项注意"), "hidden risk totals remain visible");
        var capped = HealthReportService.AssembleReport([HealthReportService.BuildEventSection(new(groups, null, 2, 1, EventLogService.DefaultMaxPerLog))]);
        Check(capped.Score == 86 && capped.WarnCount == 2, "read-limit warning is counted exactly once");
        var empty = HealthReportService.AssembleReport([HealthReportService.BuildEventSection(new([], null, 2, 0, EventLogService.DefaultMaxPerLog))]);
        Check(empty.IsComplete && empty.Score == 100, "successful empty logs are assessed, not missing data");
        var unread = HealthReportService.AssembleReport([HealthReportService.BuildEventSection(new([], null, 0, 0, EventLogService.DefaultMaxPerLog))]);
        Check(!unread.IsComplete && unread.Score is null, "unread logs cannot score 100");
        var missing = new HealthReport { Sections = [new ReportSection()] };
        Check(!missing.IsComplete && missing.UnknownCount == 1 && missing.Score is null, "empty section cannot claim complete coverage");
        var calls = new List<string>();
        var partial = await HealthReportService.BuildAsync(null, default, (source, budget, token) =>
        {
            calls.Add(source);
            Check(budget == TimeSpan.FromSeconds(8), "each source has its own explicit budget");
            if (source == "report-disks") throw new TimeoutException("fixture disk timeout");
            return Task.FromResult(new ReportSection { Title = source, ModuleKey = source, Items = [new ReportItem { Level = "ok" }] });
        });
        Check(calls.Count == 5 && partial.Sections.Count == 5 && partial.Sections[1].Level == "unknown", "one timeout preserves other sources and continues");
        Check(partial.UnknownCount == 1 && partial.Score is null && partial.Grade == "未完成", "partial report suppresses score and grade");
        Check(HealthReportService.ToMarkdown(partial).Contains("暂不评分"), "partial Markdown is honest");
        using (var json = JsonDocument.Parse(HealthReportService.ToJson(partial)))
            Check(!json.RootElement.TryGetProperty("Score", out var value) || value.ValueKind == JsonValueKind.Null, "partial JSON cannot export full score");
        var pending = new List<(string Source, TaskCompletionSource<ReportSection> Completion)>();
        var parallel = HealthReportService.BuildAsync(null, default, (source, _, _) =>
        {
            var completion = new TaskCompletionSource<ReportSection>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending.Add((source, completion));
            return completion.Task;
        });
        Check(pending.Count == 5 && !parallel.IsCompleted, "all five sources start before any finishes");
        foreach (var (source, completion) in pending.AsEnumerable().Reverse())
            completion.SetResult(new ReportSection { ModuleKey = source, Items = [new ReportItem { Level = "ok" }] });
        var ordered = await parallel;
        Check(ordered.Sections.Select(s => s.ModuleKey).SequenceEqual(pending.Select(p => p.Source)), "completion order cannot reorder report sections");
        using var cancel = new CancellationTokenSource();
        var sourceEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledCalls = 0;
        var cancelledCompletions = 0;
        var cancelledBuild = HealthReportService.BuildAsync(null, cancel.Token, async (_, _, token) =>
        {
            if (Interlocked.Increment(ref cancelledCalls) == 5) sourceEntered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); return new ReportSection(); }
            finally { Interlocked.Increment(ref cancelledCompletions); }
        });
        await sourceEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancel.Cancel();
        try
        {
            await cancelledBuild.WaitAsync(TimeSpan.FromSeconds(10));
            throw new InvalidOperationException("cancellation not propagated");
        }
        catch (OperationCanceledException) { Check(cancelledCalls == 5 && cancelledCompletions == 5, "cancel reaches all parallel sources and waits for completion"); }
        return new { assertions = checks, sources = calls, partial.UnknownCount, score = partial.Score, realCollectors = 0 };
    }

    internal static Task<object> OfflineSearchAsync()
    {
        var searcher = new OfflineSearcherFixture();
        var result = WindowsUpdateService.SearchInstalledOffline(searcher);
        Require(ReferenceEquals(result, searcher.Result), "offline result retained");
        Require(searcher.Calls.SequenceEqual(new[] { "set:false", "get:false", "search:IsInstalled=1 and IsHidden=0" }), "Online=false must be accepted before Search");
        var refusing = new OfflineSearcherFixture { RejectOffline = true };
        try { WindowsUpdateService.SearchInstalledOffline(refusing); throw new InvalidOperationException("online search was allowed"); }
        catch (InvalidOperationException ex) { Require(ex.Message.Contains("离线模式"), "refused offline mode is explicit"); }
        Require(!refusing.Calls.Any(c => c.StartsWith("search:")), "rejected offline mode must never search");
        return Task.FromResult<object>(new { assertions = 4, comSessions = 0, networkRequests = 0, calls = searcher.Calls });
    }

    internal static async Task<object> WorkerLifecycleAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "winkit_collectors_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var checks = 0;
        void Check(bool value, string why) { checks++; Require(value, why); }
        var fixtureProcesses = 0;
        try
        {
            foreach (var mode in new[] { "success", "malformed", "failure", "hang", "cancel", "overflow" })
            {
                var pidPath = Path.Combine(root, mode + ".pid");
                ProcessStartInfo Create()
                {
                    var start = ReportCollectionWorker.CreateStartInfo("overview");
                    // Keep the system-dotnet/assembly prefix, replacing only the internal arguments.
                    start.ArgumentList.RemoveAt(start.ArgumentList.Count - 1);
                    start.ArgumentList.RemoveAt(start.ArgumentList.Count - 1);
                    start.ArgumentList.Add("--collector-fixture");
                    start.ArgumentList.Add(mode == "cancel" ? "hang" : mode);
                    start.ArgumentList.Add(pidPath);
                    return start;
                }
                using var cancellation = new CancellationTokenSource();
                var clock = Stopwatch.StartNew();
                var task = ReportCollectionWorker.ReadAsync<FixtureReply>("overview", TimeSpan.FromSeconds(mode == "hang" ? 1 : 6), cancellation.Token, Create);
                if (mode == "cancel")
                {
                    while (!File.Exists(pidPath) && clock.Elapsed < TimeSpan.FromSeconds(4)) await Task.Delay(20);
                    cancellation.Cancel();
                }
                Exception? failure = null;
                try { var reply = await task; Check(mode == "success" && reply.Value == 42, "valid JSON survives worker boundary"); }
                catch (Exception ex) { failure = ex; }
                if (mode == "hang") Check(failure is TimeoutException && failure.Message.Contains("已退出"), "timed-out worker confirms exit");
                else if (mode == "cancel") Check(failure is OperationCanceledException, "cancellation is propagated after worker cleanup");
                else if (mode == "malformed") Check(failure is JsonException, "malformed worker JSON is rejected");
                else if (mode == "failure") Check(failure is InvalidOperationException && failure.Message.Contains("fixture failure"), "nonzero worker exit includes bounded error");
                else if (mode == "overflow") Check(failure is InvalidDataException, "oversized worker output is rejected");
                Check(clock.Elapsed < TimeSpan.FromSeconds(7), "fixture source does not outlive budget plus cleanup");
                Check(File.Exists(pidPath), "fixture process recorded its identity");
                var pid = int.Parse(File.ReadAllText(pidPath));
                fixtureProcesses++;
                try { using var owned = Process.GetProcessById(pid); Check(owned.HasExited, "owned worker must have exited before return"); }
                catch (ArgumentException) { Check(true, "owned worker has exited"); }
            }
            var starts = 0;
            using var preCancelled = new CancellationTokenSource(); preCancelled.Cancel();
            try { await ReportCollectionWorker.ReadAsync<FixtureReply>("overview", TimeSpan.FromSeconds(1), preCancelled.Token, () => { starts++; return new(); }); }
            catch (OperationCanceledException) { Check(starts == 0, "pre-cancelled source never starts a process"); }
            try { await ReportCollectionWorker.ReadAsync<FixtureReply>("arbitrary-command", TimeSpan.FromSeconds(1), default, () => { starts++; return new(); }); }
            catch (ArgumentException) { Check(starts == 0, "unapproved source never starts a process"); }
            Check(await ReportCollectionWorker.RunAsync([ReportCollectionWorker.Switch, "overview", "extra"]) == 2, "invalid internal invocation does not collect anything");
            return new { assertions = checks, fixtureProcesses, actualSystemCollections = 0, confirmedExited = fixtureProcesses };
        }
        finally
        {
            try
            {
                var full = Path.GetFullPath(root);
                Require(full.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) && Path.GetFileName(full).StartsWith("winkit_collectors_"), "fixture cleanup scope");
                Directory.Delete(full, true);
            }
            catch (Exception ex) { Console.Error.WriteLine($"WARN fixture cleanup failed {root}: {ex.Message}"); }
        }
    }

    private sealed record FixtureReply(int Value);
    private static void Require(bool condition, string why) { if (!condition) throw new InvalidOperationException(why); }
}

public sealed class OfflineSearcherFixture
{
    private bool _online = true;
    public bool RejectOffline { get; init; }
    public List<string> Calls { get; } = [];
    public object Result { get; } = new();
    public bool Online
    {
        get { Calls.Add("get:" + _online.ToString().ToLowerInvariant()); return _online; }
        set { Calls.Add("set:" + value.ToString().ToLowerInvariant()); if (!RejectOffline) _online = value; }
    }
    public object Search(string criteria) { Calls.Add("search:" + criteria); if (_online) throw new InvalidOperationException("fixture attempted online search"); return Result; }
}
