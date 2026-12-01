using System.IO;
using System.Reflection;
using System.Text.Json;
using WinKit.Core;
using WinKit.Services;
using WinKit.ViewModels;

internal static class ReportUxChecks
{
    private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
    private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    internal static async Task<object> IncompleteAndNavigationAsync()
    {
        var section = new ReportSection
        {
            Title = "fixture", ModuleKey = "diskhealth", Level = "unknown", Summary = "line 1\r\nline 2\rline 3\nline 4",
            Items = [new ReportItem { Label = "SMART", Value = "未能确认", Level = "unknown" }]
        };
        var report = new HealthReport { Sections = [section] };
        Require(report.Score is null && !report.IsComplete && report.Grade == "未完成", "unknown evidence cannot become 100/A");
        Require(report.UnknownCount == 1 && report.SummaryText == "检查不完整 · 1 项未能确认", "unknown evidence must remain visible");
        Require(HealthReportService.ToMarkdown(report).Contains("暂不评分") && section.Items[0].StatusText == "", "a value that already states unknown must not duplicate the UI status");
        Require(new ReportItem { Value = "unavailable", Level = "unknown" }.StatusText == "未能确认", "other unknown values still need an explicit UI status");
        var markdown = HealthReportService.ToMarkdown(report).Replace("\r\n", "\n");
        Require(markdown.Contains("| SMART | ❔ 未能确认 |") && !markdown.Contains("未能确认 未能确认"), "unknown export wording appears only once");
        Require(markdown.Contains("> line 1\n> line 2\n> line 3\n> line 4"), "all summary lines remain inside the Markdown quote");
        using var json = JsonDocument.Parse(HealthReportService.ToJson(report));
        Require(!json.RootElement.TryGetProperty("Score", out var score) || score.ValueKind == JsonValueKind.Null, "JSON must not export a numeric score for unknown evidence");
        string? destination = null;
        var vm = new ReportViewModel(_ => { }, null, _ => report, () => new MaintenanceStatus { Known = true }, key => destination = key);
        vm.Refresh();
        while (vm.IsBusy) await Task.Delay(10);
        Require(vm.ScoreText == "—" && vm.ScoreCaption == "暂不评分" && vm.GradeText == "检查不完整", "visible report must not advertise a complete score");
        Require(vm.OpenSectionCommand.CanExecute(section), "known section destination must be actionable");
        vm.OpenSectionCommand.Execute(section);
        Require(destination == "diskhealth", "section should open its corresponding module");
        Require(!vm.OpenSectionCommand.CanExecute(new ReportSection()), "empty destination must not show as an action");
        var empty = new HealthReport();
        Require(empty.Score is null && !empty.IsComplete, "empty report is not a clean bill of health");
        return new { assertions = 12, unknownScore = vm.ScoreText, caption = vm.ScoreCaption, destination };
    }

    internal static Task<object> DiskRiskCoverageAsync()
    {
        var build = typeof(HealthReportService).GetMethod("BuildDiskSection", PrivateStatic)!;
        DiskHealthItem[] cases =
        [
            new() { Name = "hot", Temperature = 72 },
            new() { Name = "worn", Wear = 94 },
            new() { Name = "unhealthy", HealthText = "Unhealthy" },
            new() { Name = "unmatched", Temperature = 30 }
        ];
        foreach (var disk in cases)
        {
            var section = (ReportSection)build.Invoke(null, [new[] { disk }, Array.Empty<VolumeHealthItem>(), null])!;
            var report = new HealthReport { Sections = [section] };
            Require(section.Items[0].Level == disk.Level, "confirmed disk risk must not be replaced by unknown");
            Require(report.UnknownCount == 1 && !report.IsComplete && report.Score is null, "missing SMART remains incomplete even with confirmed risk");
            Require(HealthReportService.ToMarkdown(report).Contains("暂不评分"), "mixed risk and missing evidence must not export a completed grade");
            using var json = JsonDocument.Parse(HealthReportService.ToJson(report));
            Require(!json.RootElement.TryGetProperty("Score", out var score) || score.ValueKind == JsonValueKind.Null, "mixed risk cannot export a numeric score");
        }
        var confirmed = new DiskHealthItem { Name = "confirmed", PredictFailure = false, Temperature = 72 };
        var complete = (ReportSection)build.Invoke(null, [new[] { confirmed }, Array.Empty<VolumeHealthItem>(), null])!;
        Require(complete.Level == "warn" && new HealthReport { Sections = [complete] }.IsComplete, "confirmed risk alone must not invent missing evidence");
        return Task.FromResult<object>(new { assertions = 17, cases = cases.Length, realDiskReads = 0 });
    }

    internal static Task<object> MaintenanceBackupAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "winkit_report_ux_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const string xml = "<Task xmlns='http://schemas.microsoft.com/windows/2004/02/mit/task'><Triggers><CalendarTrigger><StartBoundary>2027-01-06T14:37:00</StartBoundary></CalendarTrigger></Triggers><Settings><Enabled>true</Enabled></Settings></Task>";
            var method = typeof(MaintenanceService).GetMethod("BackupThenDisable", PrivateStatic)!;
            var backup = Path.Combine(root, "backup");
            var writes = 0;
            var savedBeforeDisable = false;
            var result = ((bool Ok, string Message))method.Invoke(null, [(Func<string>)(() => xml), backup, (Action)(() =>
            {
                writes++;
                var files = Directory.GetFiles(backup, "*.xml");
                savedBeforeDisable = files.Length == 1 && File.ReadAllText(files[0]).Contains("2027-01-06T14:37:00");
            })])!;
            Require(result.Ok && writes == 1 && savedBeforeDisable, "task definition must be durably backed up before disable");
            Require(result.Message.Contains("原时间安排已保留"), "disable feedback must promise preservation, not deletion");
            var invalid = ((bool Ok, string Message))method.Invoke(null, [(Func<string>)(() => "<invalid/>"), backup, (Action)(() => writes++)])!;
            Require(!invalid.Ok && writes == 1, "invalid task XML must not disable anything");
            var blocked = Path.Combine(root, "not-a-directory");
            File.WriteAllText(blocked, "fixture");
            var failed = ((bool Ok, string Message))method.Invoke(null, [(Func<string>)(() => xml), blocked, (Action)(() => writes++)])!;
            Require(!failed.Ok && writes == 1 && failed.Message.Contains("未更改"), "failed backup must leave scheduling untouched");
            for (var i = 0; i < 7; i++)
            {
                var retained = ((bool Ok, string Message))method.Invoke(null, [(Func<string>)(() => xml), backup, (Action)(() => writes++)])!;
                Require(retained.Ok, "repeated disable keeps backing up successfully");
            }
            Require(Directory.GetFiles(backup, "*.xml").Length == 5, "task backups retain only the five most recent definitions");
            Require(Directory.GetFiles(backup, "*.xml").All(file => File.ReadAllText(file).Contains("2027-01-06T14:37:00")),
                "retention preserves the custom schedule in every retained backup");
            return Task.FromResult<object>(new { assertions = 13, savedBeforeDisable, disableCalls = writes, retainedBackups = 5, realTaskChanges = 0 });
        }
        finally
        {
            try
            {
                var full = Path.GetFullPath(root);
                Require(full.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) && Path.GetFileName(full).StartsWith("winkit_report_ux_"), "fixture cleanup boundary");
                Directory.Delete(full, recursive: true);
            }
            catch (Exception ex) { Console.Error.WriteLine($"WARN fixture cleanup failed {root}: {ex.Message}"); }
        }
    }

    internal static async Task<object> MutationGateAsync()
    {
        var transitions = new List<bool>();
        var vm = new ReportViewModel(_ => { }, transitions.Add, _ => new HealthReport(), () => new MaintenanceStatus { Known = true });
        MutationGuard.Attach(vm, () => false);
        var calls = 0;
        var method = typeof(ReportViewModel).GetMethod("RunTaskActionAsync", PrivateInstance)!;
        var run = (Task<bool>)method.Invoke(vm, ["fixture", (Func<(bool Ok, string Message)>)(() => { calls++; return (true, "done"); })])!;
        Require(!await run && calls == 0 && transitions.Count == 0, "execution must recheck gate even if command was previously enabled");
        MutationGuard.Attach(vm, () => true);
        run = (Task<bool>)method.Invoke(vm, ["fixture", (Func<(bool Ok, string Message)>)(() => { calls++; return (true, "done"); })])!;
        Require(await run && calls == 1 && transitions.SequenceEqual(new[] { true, false }), "accepted mutation must balance global busy around actual write");
        return new { assertions = 2, calls, transitions, realTaskChanges = 0 };
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
