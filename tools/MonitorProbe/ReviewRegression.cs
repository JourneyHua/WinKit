using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WinKit.Services;

internal static partial class Program
{
    private static void ProcessPathCache()
    {
        var collector = new MonitoringWindowsCollector(); var reads = 0;
        string Read() { reads++; return "fixture-" + reads; }
        Check(collector.ReadProcessPath(42, 100, Epoch, Read) == "fixture-1"
            && collector.ReadProcessPath(42, 100, Epoch.AddSeconds(5), Read) == "fixture-1" && reads == 1,
            "repeated light samples do not re-open the image");
        Check(collector.ReadProcessPath(42, 101, Epoch.AddSeconds(10), Read) == "fixture-2", "PID reuse reads its own image");
        Check(collector.ReadProcessPath(42, null, Epoch, Read) == "" && reads == 2, "unknown birth identity never borrows or reads a path");
        Check(collector.ReadProcessPath(42, 100, Epoch.AddMinutes(5), Read) == "fixture-3", "paths expire after five minutes");
        var denied = 0;
        string Denied() { denied++; throw new UnauthorizedAccessException(); }
        Check(collector.ReadProcessPath(43, 102, Epoch, Denied) == "" && collector.ReadProcessPath(43, 102, Epoch.AddSeconds(5), Denied) == "" && denied == 1,
            "denied image access is cached without dropping the process");
    }
    private static async Task SecurityCadence()
    {
        var now = Epoch; var collector = new FakeCollector { Exposure = _ => Task.FromResult(new ExposureSnapshot { CollectedAt = now }) };
        var settings = new MonitoringSettings { SampleIntervalSeconds = 5, ExposureIntervalSeconds = 30, SecurityIntervalSeconds = 120, HistoryEnabled = false };
        await using var service = new MonitorService(_ => { }, collector, settings, History("security-cadence", settings), () => now);
        await service.RefreshAsync();
        now = now.AddSeconds(30); await service.RefreshAsync();
        Check(collector.SecurityCalls == 1 && collector.ExposureCalls == 2 && collector.ProcessCalls == 2, "exposure refresh does not relaunch security PowerShell");
        now = Epoch.AddSeconds(120); await service.RefreshAsync();
        Check(collector.SecurityCalls == 2 && service.Latest.CapturedAt >= service.Latest.Collectors.Max(c => c.LastSuccessfulAt),
            "security refresh runs at its own deadline and snapshots follow completed observations");
    }
    private static void DiskEvidenceRecovery()
    {
        var engine = new AnomalyRuleEngine();
        var disk = new MonitoringDiskSample { Name = @"D:\", VolumeId = "volume-a", TotalBytes = 1000, AvailableBytes = 1 };
        MonitoringSnapshot Frame(int seconds, params MonitoringDiskSample[] disks) => Snapshot(Epoch.AddSeconds(seconds)) with
        { Security = new() { CollectedAt = Epoch.AddSeconds(seconds), FirewallEnabled = true, DefenderEnabled = true, Disks = disks } };
        var first = engine.Evaluate(Frame(0, disk)).Alerts.Single(a => a.Id.StartsWith("system.disk:"));
        foreach (var disks in new[] { Array.Empty<MonitoringDiskSample>(), new[] { disk with { IsAvailable = false } },
            new[] { disk with { TotalBytes = 0 } }, new[] { disk with { AvailableBytes = -1 } },
            new[] { disk with { AvailableBytes = 1001 } }, new[] { disk with { VolumeId = "volume-b", AvailableBytes = 999 } } })
        {
            var result = engine.Evaluate(Frame(10, disks));
            var retained = result.Alerts.Single(a => a.Id == first.Id);
            Check(retained.IsStale && retained.LastSeen == first.LastSeen && result.Notifications.All(a => a.Id != first.Id), "missing/unknown/replaced disk cannot resolve or refresh old evidence");
        }
        var stillLow = engine.Evaluate(Frame(20, disk with { Name = @"E:\" }));
        Check(stillLow.Alerts.Single(a => a.Id == first.Id) is { IsStale: false, LastSeen: var time } && time == Epoch.AddSeconds(20), "same volume GUID at another mount point refreshes the same alert");
        Check(engine.Evaluate(Frame(30, disk with { AvailableBytes = 999 })).Alerts.All(a => a.Id != first.Id), "fresh valid healthy capacity of the same volume can resolve");
    }
    private static void HistoryEventState()
    {
        var history = History("event-state");
        history.Append(PrivateSnapshot(Epoch));
        history.Append(Snapshot(Epoch.AddMinutes(2)));
        var events = history.ReadRecentEvents().Events;
        Check(events.Count == 2 && events[0].State == "Resolved" && events[0].Time == Epoch.AddMinutes(2)
            && events[0].Alert.LastSeen == Epoch && events[1].State == "Observed" && events[1].Time == Epoch,
            "resolution time and state remain separate from last observation and sort by event time");
        Check(events[0].StateText == "已解除" && events[1].StateText == "观察到", "history rows have explicit localized event labels");
    }
    private static void HistoryInnerSchema()
    {
        var path = DirectoryFor("inner-schema"); var protector = new TestProtector();
        var history = new DiagnosticHistoryStore(path, protector: protector); history.Append(PrivateSnapshot(Epoch));
        string Envelope(JsonNode? node) => JsonSerializer.Serialize(new { Version = 1, Time = Epoch,
            Data = Convert.ToBase64String(protector.Protect(Encoding.UTF8.GetBytes(node?.ToJsonString() ?? "null"))) });
        JsonNode Inner(string file)
        {
            using var outer = JsonDocument.Parse(File.ReadLines(file).First());
            return JsonNode.Parse(protector.Unprotect(Convert.FromBase64String(outer.RootElement.GetProperty("Data").GetString()!)))!;
        }
        var alertFile = Directory.GetFiles(path, "alert-*.jsonl").Single(); var detailFile = Directory.GetFiles(path, "detail-*.jsonl").Single();
        var alert = Inner(alertFile); var detail = Inner(detailFile); var invalid = 0;
        void Add(string file, JsonNode? value) { File.AppendAllText(file, Envelope(value) + "\n"); invalid++; }
        foreach (var property in new[] { "Alert", "State", "Time" }) { var node = alert.DeepClone(); node[property] = null; Add(alertFile, node); }
        foreach (var property in new[] { "Evidence", "Source", "Title", "Id" }) { var node = alert.DeepClone(); node["Alert"]![property] = null; Add(alertFile, node); }
        { var node = alert.DeepClone(); node["Alert"]!["Severity"] = 999; Add(alertFile, node); }
        { var node = alert.DeepClone(); node["State"] = "InventedState"; Add(alertFile, node); }
        Add(alertFile, null);
        foreach (var property in new[] { "Processes", "Collectors", "Connections", "Logins", "Tunnels" })
        {
            var node = detail.DeepClone(); node[property] = null; Add(detailFile, node);
            node = detail.DeepClone(); node[property] = new JsonArray((JsonNode?)null); Add(detailFile, node);
        }
        foreach (var pair in new[] { ("Processes", "Name"), ("Collectors", "Source"), ("Connections", "LocalAddress"), ("Logins", "Account"), ("Tunnels", "Name") })
        { var node = detail.DeepClone(); node[pair.Item1]![0]![pair.Item2] = null; Add(detailFile, node); }
        foreach (var issues in new JsonNode?[] { null, new JsonArray((JsonNode?)null) })
        { var node = detail.DeepClone(); node["System"] = new JsonObject { ["Issues"] = issues }; Add(detailFile, node); }
        var oversized = Path.Combine(path, $"alert-{Epoch:yyyyMMddHH}-{Guid.NewGuid():N}.jsonl");
        using (var stream = new FileStream(oversized, FileMode.CreateNew)) stream.SetLength((1024 * 1024) + 1);
        var read = history.ReadRecentEvents();
        Check(read.Events.Count == 1 && read.SkippedRecords == 10 && read.SkippedSegments == 1, "invalid decrypted alert records and oversized segment preserve valid peers");
        var export = history.ExportRedacted(Path.Combine(path, "validated.jsonl"));
        Check(export.AlertRecords == 1 && export.DetailRecords == 1 && export.SkippedRecords == invalid && export.SkippedSegments == 1,
            "invalid decrypted arrays/elements/strings are counted individually; oversized segments counted separately");
    }
    private static async Task HistorySnapshotConcurrency()
    {
        var path = DirectoryFor("snapshot-concurrency"); var protector = new GatedHistoryProtector();
        var history = new DiagnosticHistoryStore(path, protector: protector); history.Append(PrivateSnapshot(Epoch));
        var destination = Path.Combine(path, "snapshot.jsonl");
        var exportTask = Task.Run(() => history.ExportRedacted(destination));
        await protector.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            await Task.Run(() => history.Append(PrivateSnapshot(Epoch.AddMinutes(2)))).WaitAsync(TimeSpan.FromSeconds(2));
            Check(history.GetUsage().Files > 0, "append completes while export decryption is paused");
            await Task.Run(history.Clear).WaitAsync(TimeSpan.FromSeconds(2));
            Check(history.GetUsage().Files == 0, "clear completes while export owns snapshot read handles");
        }
        finally { protector.Release.Set(); }
        var exported = await exportTask.WaitAsync(TimeSpan.FromSeconds(3));
        Check(exported.DetailRecords == 1 && exported.AlertRecords == 1 && exported.SkippedRecords == 0, "captured file identities/prefix lengths survive append and clear without including later samples");
        history.Append(PrivateSnapshot(Epoch));
        var limited = history.ExportRedacted(Path.Combine(path, "record-budget.jsonl"), limits: new() { Records = 1 });
        Check(limited.LimitReached && limited.DetailRecords + limited.AlertRecords == 1, "record budget returns explicit partial export");
        var bytesLimited = history.ExportRedacted(Path.Combine(path, "input-budget.jsonl"), limits: new() { InputBytes = 1 });
        Check(bytesLimited.LimitReached && bytesLimited.SkippedSegments == 2 && bytesLimited.AlertRecords + bytesLimited.DetailRecords == 0, "input budget does not read oversized total snapshot");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        var cancelledPath = Path.Combine(path, "cancelled.jsonl");
        Throws<OperationCanceledException>(() => history.ExportRedacted(cancelledPath, cancelled.Token));
        Check(!File.Exists(cancelledPath), "pre-cancelled export creates no destination");
        var activeProtector = new GatedHistoryProtector(); var activePath = DirectoryFor("cancel-active-export");
        var activeHistory = new DiagnosticHistoryStore(activePath, protector: activeProtector); activeHistory.Append(PrivateSnapshot(Epoch));
        using var activeCancellation = new CancellationTokenSource(); var activeDestination = Path.Combine(activePath, "cancelled.jsonl");
        var activeTask = Task.Run(() => activeHistory.ExportRedacted(activeDestination, activeCancellation.Token));
        await activeProtector.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3)); activeCancellation.Cancel(); activeProtector.Release.Set();
        await ThrowsAsync<OperationCanceledException>(async () => await activeTask);
        Check(!File.Exists(activeDestination), "cancelled in-flight export removes its own partial destination");
        var slow = new GatedHistoryProtector(); var timedPath = DirectoryFor("duration-budget");
        var timed = new DiagnosticHistoryStore(timedPath, protector: slow); timed.Append(PrivateSnapshot(Epoch));
        var timedTask = Task.Run(() => timed.ExportRedacted(Path.Combine(timedPath, "duration.jsonl"), limits: new() { Duration = TimeSpan.FromMilliseconds(100) }));
        await slow.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(150); slow.Release.Set();
        Check((await timedTask).LimitReached, "elapsed-time budget is enforced after decryption returns");
    }
    private static async Task ExposureTransportExpiry(bool timeout)
    {
        var now = Epoch; var fail = false;
        var listener = new NetworkConnectionItem { Protocol = "UDP", LocalAddress = "0.0.0.0", LocalPort = 5353 };
        var pending = new TaskCompletionSource<ExposureSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var collector = new FakeCollector
        {
            Exposure = _ => !fail ? Task.FromResult(new ExposureSnapshot { CollectedAt = now, Connections = [listener] })
                : timeout ? pending.Task : Task.FromException<ExposureSnapshot>(new UnauthorizedAccessException("fixture failure"))
        };
        var protector = new TestProtector(); var path = DirectoryFor("exposure-expiry-" + timeout);
        var settings = new MonitoringSettings { ExposureIntervalSeconds = 5, CollectionTimeoutSeconds = 1 };
        await using var service = new MonitorService(_ => { }, collector, settings, new DiagnosticHistoryStore(path, settings, protector), () => now);
        try
        {
            await service.RefreshAsync();
            var established = service.Latest.Alerts.Single(a => a.Source == ExposureSources.Network);
            fail = true; now = Epoch.AddSeconds(5); await service.RefreshAsync();
            Check(service.Latest.Exposure!.Connections.Single() == listener && !service.Latest.IsSourceFresh(ExposureSources.Network),
                $"{(timeout ? "timeout" : "exception")} retains the last listener within two hours");
            now = Epoch.AddHours(2).AddSeconds(1); await service.RefreshAsync();
            Check(service.Latest.Exposure!.Connections.Count == 0 && ExposureSources.All.All(s => service.Latest.StateFor(s) is { IsStale: true, LastSuccessfulAt: var last } && last == Epoch),
                $"{(timeout ? "timeout" : "exception")} clears expired evidence while retaining original source success times");
            Check(service.Latest.Alerts.Any(a => a.Id == established.Id && a.IsStale && a.LastSeen == Epoch)
                && service.Latest.Notifications.All(a => a.Id != established.Id), "expired rows neither refresh nor renotify the established stale fact");
            Check(!ReadAlertEvents(path, protector).Any(e => e.GetProperty("State").GetString() == "Resolved"
                && e.GetProperty("Alert").GetProperty("Id").GetString() == established.Id), "evidence expiry is not recorded as anomaly recovery");
        }
        finally { pending.TrySetResult(new() { CollectedAt = now }); }
    }
    private sealed class GatedHistoryProtector : IMonitoringDataProtector
    {
        private readonly TestProtector _inner = new(); private int _first = 1;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public byte[] Protect(byte[] data) => _inner.Protect(data);
        public byte[] Unprotect(byte[] data)
        {
            if (Interlocked.Exchange(ref _first, 0) == 1)
            { Entered.TrySetResult(); if (!Release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Fixture release was not signaled"); }
            return _inner.Unprotect(data);
        }
    }
}
