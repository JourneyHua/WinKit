using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WinKit.Services;

internal static partial class Program
{
    private static Task RecoveryRetention()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../..", "artifacts", "retention-fixture-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        var now = Epoch;
        var store = new RemediationRecoveryStore(root, (bytes, _) => bytes.ToArray(), () => now);
        string Id(int value) => value.ToString("x32");
        RemediationRecoveryRecord Record(int value, RemediationState state = RemediationState.Applied) => new()
        { Id = Id(value), CreatedAt = Epoch.AddMinutes(value), Kind = RemediationKind.StopService, State = state, Target = "FixtureService" };
        try
        {
            // File creation order intentionally disagrees with authenticated timestamps.
            foreach (var i in Enumerable.Range(1, 520).OrderBy(i => i % 7)) store.Save(Record(i));
            var latest = store.LoadWithDiagnostics();
            Check(latest.HasMoreRecords && latest.Records.Select(r => r.Id).SequenceEqual(Enumerable.Range(9, 512).Reverse().Select(Id)),
                "newest 512 authenticated records win regardless of enumeration order");
            Check(Directory.GetFiles(root, "*.record").Length == 520, "overflow does not discard recovery authority");
            var oldRecovered = Record(521, RemediationState.Recovered); store.Save(oldRecovered, [1, 2, 3]);
            var failed = Record(522, RemediationState.Failed); store.Save(failed, [4, 5]);
            now = now.AddDays(31);
            var recent = Record(523, RemediationState.Recovered); store.Save(recent, [6]);
            store.LoadWithDiagnostics();
            Check(!File.Exists(Path.Combine(root, Id(521) + ".record")) && !File.Exists(Path.Combine(root, Id(521) + ".backup")),
                "only completed records and associated backups expire after 30 days");
            Check(File.Exists(Path.Combine(root, Id(522) + ".record")) && File.Exists(Path.Combine(root, Id(522) + ".backup"))
                && File.Exists(Path.Combine(root, Id(1) + ".record")) && File.Exists(Path.Combine(root, Id(523) + ".backup")),
                "old failed/applied authority and recent completed records remain intact");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        return Task.CompletedTask;
    }
    private static async Task RecoveryReadIsolation()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../..", "artifacts", "recovery-fixture-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        // Unique synthetic files only: the injectable protector intentionally replaces Windows DPAPI.
        byte[] Transform(byte[] bytes, bool encrypt) => !encrypt && bytes.Length > 0 && bytes[0] == 254
            ? throw new CryptographicException("fixture corruption") : bytes.ToArray();
        var store = new RemediationRecoveryStore(root, Transform);
        string Id(int value) => value.ToString("x32");
        RemediationRecoveryRecord Record(int value) => new() { Id = Id(value), CreatedAt = Epoch.AddMinutes(value), Kind = RemediationKind.StopService,
            State = RemediationState.Applied, Target = "FixtureService", Summary = "Synthetic metadata only" };
        string PathFor(int value) => Path.Combine(root, Id(value) + ".record");
        try
        {
            store.Save(Record(1)); store.Save(Record(2));
            File.WriteAllBytes(PathFor(3), [254]);
            File.WriteAllText(PathFor(4), "null");
            File.WriteAllText(PathFor(5), JsonSerializer.Serialize(Record(1)));
            File.WriteAllText(PathFor(6), JsonSerializer.Serialize(Record(6)));
            File.WriteAllText(PathFor(7), JsonSerializer.Serialize(Record(7)).Replace("\"ServiceName\":\"\"", "\"ServiceName\":null", StringComparison.Ordinal));
            File.WriteAllText(Path.Combine(root, "invalid.record"), "{}");
            using (var oversized = new FileStream(PathFor(8), FileMode.CreateNew)) oversized.SetLength((256 * 1024) + 1);
            using var locked = new FileStream(PathFor(6), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var before = Directory.GetFiles(root).Length;
            var read = store.LoadWithDiagnostics();
            Check(read.Records.Select(r => r.Id).SequenceEqual(new[] { Id(2), Id(1) }) && read.UnreadableRecords == 7 && !read.HasMoreRecords,
                "corrupt/foreign/null/schema/locked/oversized records cannot hide valid siblings");
            Check(Directory.GetFiles(root).Length == before && read.Summary.Contains("7 条记录") && read.Summary.Contains("原文件已保留"), "failure summary is visible and source files remain untouched");
            var rig = new Rig();
            var service = new RemediationService(rig.Runner, store, rig.Files, () => false, () => Epoch);
            using var vm = new WinKit.ViewModels.SecurityActionsViewModel(_ => { }, service: service);
            await WaitForIdleAsync(vm);
            Check(vm.Recoveries.Count == 2 && vm.RecoveryReadSummary.Contains("7 条记录") && rig.Runner.Calls.Count == 0,
                "partial recovery list and error summary reach the VM without host commands");
        }
        finally
        {
            // Only this fresh synthetic directory is removed; no user store or prior probe output is touched.
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
