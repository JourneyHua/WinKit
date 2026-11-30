using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows.Threading;
using WinKit.Core;
using WinKit.Services;
using WinKit.ViewModels;

namespace IntegrationProbe;

/// <summary>Controlled boundary checks: only fixture files and injected delegates are used.</summary>
internal static class SystemResultUxFixture
{
    public static void Verify(Action<bool, string> check, string fixtureRoot)
    {
        var root = Path.Combine(fixtureRoot, "system-result-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        VerifyCache(check, root);
        VerifyTaskBackup(check, root);
        VerifyRestoreRead(check);
        VerifyRestoreViewModel(check);
        VerifyStartupCoverage(check);
        VerifyWriteGuards(check, root);
    }

    private static void VerifyCache(Action<bool, string> check, string root)
    {
        var calls = new List<string>();
        var enumerated = false;
        IEnumerable<FileInfo> Files() { enumerated = true; return []; }
        var result = Clean(() => "", verb => { calls.Add(verb); return (true, ""); }, _ => true, Files);
        check(result.Error?.Contains("原状态") == true && !enumerated && calls.Count == 0,
            "Unknown update-service state rejects cache deletion without touching services");

        result = Clean(() => "RUNNING", verb => { calls.Add(verb); return (false, "fixture stop denied"); }, _ => true, Files);
        check(result.Error?.Contains("fixture stop denied") == true && !enumerated && calls.SequenceEqual(["stop"]),
            "Stop failure is visible and prevents cache enumeration and deletion");

        calls.Clear();
        var serviceState = "RUNNING";
        result = Clean(() => serviceState, verb => { calls.Add(verb); serviceState = verb == "stop" ? "STOP_PENDING" : "RUNNING"; return (true, ""); },
            expected => expected == "RUNNING", Files);
        check(!enumerated && result.Error?.Contains("未能确认") == true && calls.SequenceEqual(["stop", "start"]),
            "Unconfirmed service stop skips cache deletion and restores only the originally running service");

        calls.Clear();
        var stoppedFile = Path.Combine(root, "stopped-cache.bin");
        File.WriteAllBytes(stoppedFile, new byte[7]);
        result = Clean(() => "STOPPED", verb => { calls.Add(verb); return (true, ""); }, _ => true, () => [new FileInfo(stoppedFile)]);
        check(result.Error is null && result.Freed == 7 && result.Count == 1 && !File.Exists(stoppedFile) && calls.Count == 0,
            "Cache cleanup preserves an originally stopped service and counts only deleted fixture files");

        var deletable = Path.Combine(root, "deletable-cache.bin");
        var locked = Path.Combine(root, "locked-cache.bin");
        File.WriteAllBytes(deletable, new byte[11]);
        File.WriteAllBytes(locked, new byte[13]);
        serviceState = "RUNNING";
        calls.Clear();
        using (var handle = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            result = Clean(() => serviceState, verb =>
            {
                calls.Add(verb);
                if (verb == "stop") { serviceState = "STOPPED"; return (true, ""); }
                return (false, "fixture restart denied");
            }, _ => true, () => [new FileInfo(deletable), new FileInfo(locked)]);
        }
        check(result.Freed == 11 && result.Count == 1 && File.Exists(locked)
            && result.Error?.Contains("1 个缓存文件未删除") == true && result.Error.Contains("fixture restart denied")
            && calls.SequenceEqual(["stop", "start"]),
            "Partial cache deletion reports both the locked file and original-service restoration failure");

        serviceState = "RUNNING";
        calls.Clear();
        result = Clean(() => serviceState, verb => { calls.Add(verb); serviceState = verb == "stop" ? "STOPPED" : "RUNNING"; return (true, ""); },
            _ => true, () => throw new IOException("fixture enumeration failed"));
        check(result.Error?.Contains("fixture enumeration failed") == true && serviceState == "RUNNING"
            && calls.SequenceEqual(["stop", "start"]), "Enumeration failure still restores the original service and remains visible");

        serviceState = "RUNNING";
        calls.Clear();
        result = Clean(() => serviceState, verb => { calls.Add(verb); serviceState = verb == "stop" ? "STOPPED" : "RUNNING"; return (true, ""); },
            _ => true, () => [], message => { if (message.StartsWith("恢复")) throw new IOException("fixture progress failed"); });
        check(serviceState == "RUNNING" && calls.SequenceEqual(["stop", "start"])
            && result.Error?.Contains("fixture progress failed") == true, "A failed progress callback cannot skip service restoration");

        var unknown = new WindowsUpdateState();
        check(unknown.UpdateCacheText.Contains("未知") && unknown.PausedText.Contains("未知")
            && !unknown.CacheSizeKnown && !unknown.ServiceStateKnown && !unknown.PauseStateKnown,
            "Uncollected Windows Update state is shown as unknown rather than zero or unpaused");
    }

    private static (long Freed, int Count, string? Error) Clean(Func<string> query,
        Func<string, (bool Ok, string Message)> change, Func<string, bool> wait,
        Func<IEnumerable<FileInfo>> files, Action<string>? progress = null)
        => ((long, int, string?))typeof(WindowsUpdateService).GetMethod("CleanCacheCore", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [query, change, wait, files, progress])!;

    private static void VerifyTaskBackup(Action<bool, string> check, string root)
    {
        var task = new ScheduledTaskItem { TaskPath = @"\Fixture\", TaskName = "SafeTask", IsEnabled = true };
        var journal = new ChangeJournal(Path.Combine(root, "task-backups"));
        var manager = new StartupServiceManager(journal);
        var changed = 0;
        Task<(int, string, string?)> Change() { changed++; return Task.FromResult((0, "", (string?)null)); }
        var result = ChangeTask(manager, task, false, null, Change);
        check(!result.Success && result.Message.Contains("撤销备份") && changed == 0 && task.IsEnabled,
            "Missing task definition refuses the change before invoking schtasks");

        result = ChangeTask(manager, task, false, Path.Combine(root, "missing-task.xml"), Change);
        check(!result.Success && result.Message.Contains("任务未更改") && changed == 0 && task.IsEnabled,
            "An unreadable task definition cannot result in an unbacked task change");

        var definition = Path.Combine(root, "task.xml");
        File.WriteAllText(definition, "<NotATask />");
        result = ChangeTask(manager, task, false, definition, Change);
        check(!result.Success && changed == 0 && !journal.CanUndo, "An invalid task definition is rejected before backup and mutation");

        const string xml = """<Task xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task"><Settings><Enabled>true</Enabled></Settings></Task>""";
        File.WriteAllText(definition, xml);
        using (var locked = new FileStream(definition, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            result = ChangeTask(manager, task, false, definition, Change);
        check(!result.Success && changed == 0 && task.IsEnabled, "A locked task definition refuses the task change");

        var blockedBackup = Path.Combine(root, "backup-blocked-by-file");
        File.WriteAllText(blockedBackup, "fixture");
        result = ChangeTask(new StartupServiceManager(new ChangeJournal(blockedBackup)), task, false, definition, Change);
        check(!result.Success && result.Message.Contains("安全保存可用备份") && changed == 0 && task.IsEnabled,
            "Failure to persist a task backup refuses the command and retains the task's state");

        var persistedBeforeChange = false;
        result = ChangeTask(manager, task, false, definition, () =>
        {
            changed++;
            var snapshot = JsonSerializer.Deserialize<OperationSnapshot>(File.ReadAllText(Directory.GetFiles(journal.StorageDirectory, "*.json").Single()))!;
            var saved = snapshot.Files.Single();
            persistedBeforeChange = saved.Existed && saved.Path == definition
                && System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(saved.Base64Data!)) == xml;
            File.WriteAllText(definition, "<Task />"); // Only the fixture file; also verifies the capture handle was released.
            return Task.FromResult((0, "", (string?)null));
        });
        check(result.Success && persistedBeforeChange && changed == 1 && !task.IsEnabled && journal.CanUndo
            && result.Message.Contains("已保存撤销备份"), "A usable exact task backup is durably present before the injected mutation runs");
    }

    private static (bool Success, string Message) ChangeTask(StartupServiceManager manager, ScheduledTaskItem task,
        bool enabled, string? file, Func<Task<(int Code, string Output, string? Error)>> change)
    {
        var operation = (Task<(bool Success, string Message)>)typeof(StartupServiceManager)
            .GetMethod("SetTaskEnabledCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(manager, [task, enabled, file, change])!;
        Wait(operation);
        return operation.GetAwaiter().GetResult();
    }

    private static void VerifyRestoreRead(Action<bool, string> check)
    {
        const string valid = """{"points":[],"disabled":0,"frequency":-1}""";
        var scriptChecked = false;
        var result = ReadRestore((script, _) =>
        {
            scriptChecked = script.Contains("$ErrorActionPreference = 'Stop'") && !script.Contains("SilentlyContinue")
                && script.Contains("exit 1") && script.Contains("PSObject.Properties['DisableSR']");
            return (0, valid, null);
        });
        check(scriptChecked && result.Error is null && result.ProtectionEnabled && result.Points.Count == 0,
            "Restore reader uses fail-closed queries and accepts a confirmed empty list with explicit protection state");
        result = ReadRestore((_, _) => (1, valid, "fixture CIM denied"));
        check(result.Error?.Contains("fixture CIM denied") == true && !result.ProtectionEnabled,
            "A failed restore query cannot be mistaken for success merely because stdout contains JSON");
        result = ReadRestore((_, _) => (0, valid, "fixture configuration failed"));
        check(result.Error?.Contains("fixture configuration failed") == true, "Restore stderr is retained instead of hidden behind normal-looking output");
        foreach (var invalid in new[] { "{}", """{"points":[],"frequency":-1}""", """{"points":[],"disabled":2,"frequency":-1}""", """{"points":[{}],"disabled":0,"frequency":-1}""" })
        {
            result = ReadRestore((_, _) => (0, invalid, null));
            check(!string.IsNullOrEmpty(result.Error) && !result.ProtectionEnabled && result.Points.Count == 0,
                "Incomplete restore JSON retains unknown state: " + invalid);
        }
        result = ReadRestore((_, _) => throw new IOException("fixture runner failed"));
        check(result.Error?.Contains("fixture runner failed") == true, "Restore execution exceptions become visible read errors");
    }

    private static (List<RestorePointItem> Points, bool ProtectionEnabled, int FrequencyMinutes, string? Error) ReadRestore(
        Func<string, TimeSpan, (int Code, string Output, string? Error)> run)
        => ((List<RestorePointItem>, bool, int, string?))typeof(SystemRestoreService)
            .GetMethod("LoadCore", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [run])!;

    private static void VerifyRestoreViewModel(Action<bool, string> check)
    {
        var point = new RestorePointItem { SequenceNumber = 7, Description = "fixture", CreatedAt = "2026-01-01", TypeCode = 12 };
        (List<RestorePointItem> Points, bool ProtectionEnabled, int FrequencyMinutes, string? Error) next = ([], false, -1, "fixture read failed");
        var status = "";
        Func<(List<RestorePointItem>, bool, int, string?)> load = () => next;
        var vm = (SystemRestoreViewModel)Activator.CreateInstance(typeof(SystemRestoreViewModel), BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null, args: [new Action<string>(text => status = text), null, load], culture: null)!;
        check(!vm.ProtectionStateKnown && vm.ProtectionText.Contains("未知") && !vm.ShowEmptyState
            && !vm.CreateCommand.CanExecute(null) && !vm.EnableProtectionCommand.CanExecute(null),
            "Restore initial state is unknown and cannot authorize a system change");
        Refresh(vm, false);
        check(vm.ErrorText.Contains("fixture read failed") && !vm.ProtectionStateKnown && !vm.PointsStateKnown
            && !vm.ShowEmptyState && !vm.ProtectionText.Contains("未开启") && !vm.DisableProtectionCommand.CanExecute(null),
            "Restore read failure stays distinct from disabled protection and a confirmed empty list");

        next = ([point], true, 0, null);
        Refresh(vm, false);
        check(vm.ProtectionStateKnown && vm.PointsStateKnown && vm.CreateCommand.CanExecute(null)
            && vm.DisableProtectionCommand.CanExecute(null) && !vm.EnableProtectionCommand.CanExecute(null)
            && vm.DeleteCommand.CanExecute(point) && vm.RestoreToCommand.CanExecute(point),
            "Restore commands are authorized only by a known current protection state and current point list");
        vm.SetError("fixture create failure");
        Refresh(vm, true);
        check(vm.ErrorText == "fixture create failure" && status == vm.ErrorText, "A successful follow-up refresh preserves the preceding restore operation failure");
        next = ([], false, -1, "fixture refresh failure");
        Refresh(vm, true);
        check(vm.ErrorText.Contains("fixture create failure") && vm.ErrorText.Contains("fixture refresh failure")
            && vm.Points.Count == 1 && ReferenceEquals(vm.Points[0], point) && vm.SummaryText.Contains("上次读取")
            && !vm.CreateCommand.CanExecute(null) && !vm.DeleteCommand.CanExecute(point) && !vm.RestoreToCommand.CanExecute(point),
            "A failed follow-up refresh preserves both errors and marks retained points stale and ineligible");
        next = ([], false, -1, null);
        Refresh(vm, false);
        check(!vm.HasError && vm.ProtectionStateKnown && vm.PointsStateKnown && vm.ShowEmptyState
            && vm.EnableProtectionCommand.CanExecute(null) && !vm.CreateCommand.CanExecute(null),
            "Explicit successful refresh clears prior errors and enables only actions supported by confirmed disabled protection");
    }

    private static void Refresh(SystemRestoreViewModel vm, bool preserveError)
        => Wait((Task)typeof(SystemRestoreViewModel).GetMethod("RefreshAsync", BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null, types: [typeof(bool)], modifiers: null)!.Invoke(vm, [preserveError])!);

    private static void VerifyStartupCoverage(Action<bool, string> check)
    {
        var errors = new List<string>();
        List<string> Read(Func<IEnumerable<string>> read, bool missingIsNormal = false)
            => (List<string>)typeof(StartupServiceManager).GetMethod("ReadStartupSource", BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(typeof(string)).Invoke(null, ["fixture Run source", read, errors, missingIsNormal])!;
        var values = Read(() => []);
        check(values.Count == 0 && errors.Count == 0, "A normally missing registry source does not fabricate a coverage failure");
        values = Read(() => throw new DirectoryNotFoundException("fixture absent folder"), true);
        check(values.Count == 0 && errors.Count == 0, "A normally missing startup folder is not counted as unreadable");
        values = Read(() => throw new UnauthorizedAccessException("fixture source denied"));
        check(values.Count == 0 && errors.Single().Contains("fixture source denied"), "Denied startup sources retain explicit coverage evidence");
        errors.Clear();
        IEnumerable<string> Partial() { yield return "fixture readable entry"; throw new IOException("fixture enumeration failed"); }
        values = Read(Partial);
        check(values.SequenceEqual(["fixture readable entry"]) && errors.Single().Contains("fixture enumeration failed"),
            "Partial startup-source failure retains readable entries and the unreadable coverage evidence");
        var report = new HealthReport { Sections = [new ReportSection { Title = "启动", Items =
            [new ReportItem { Label = "启动来源覆盖", Value = "部分来源未能读取", Detail = string.Join("；", errors), Level = "unknown" }] }] };
        check(report.UnknownCount == 1 && !report.IsComplete && report.Score is null && report.Grade == "未完成"
            && report.SummaryText.Contains("未能确认"), "Startup source coverage errors keep the report incomplete instead of yielding a healthy grade");
    }

    private static void VerifyWriteGuards(Action<bool, string> check, string root)
    {
        var busyCalls = new List<bool>();
        var journal = new ChangeJournal(Path.Combine(root, "guard-backups"));
        object[] owners = [new WindowsUpdateViewModel(journal, _ => { }, busyCalls.Add), new SystemRestoreViewModel(_ => { }, busyCalls.Add)];
        foreach (var owner in owners)
        {
            MutationGuard.Attach(owner, () => false);
            var called = false;
            var blocked = false;
            var method = owner.GetType().GetMethod("RunGlobalWriteAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.MakeGenericMethod(typeof(int));
            var task = (Task<int>)method.Invoke(owner, [new Func<Task<int>>(() => { called = true; return Task.FromResult(1); })])!;
            try { Wait(task); }
            catch (InvalidOperationException ex) { blocked = ex.Message.Contains("其他系统操作"); }
            check(blocked && !called && busyCalls.Count == 0, owner.GetType().Name + " rechecks the write guard before the busy scope or action after confirmation");
            if (owner is WindowsUpdateViewModel)
            {
                blocked = false;
                try { owner.GetType().GetMethod("RunGlobalWrite", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(owner, [new Action(() => called = true)]); }
                catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { blocked = true; }
                check(blocked && !called && busyCalls.Count == 0, "Synchronous update writes also recheck the guard before acquiring the busy scope");
            }
        }
    }

    private static void Wait(Task task)
    {
        var timer = Stopwatch.StartNew();
        while (!task.IsCompleted && timer.Elapsed < TimeSpan.FromSeconds(8))
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.SystemIdle, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }
        if (!task.IsCompleted) throw new TimeoutException("System result UX fixture did not finish within eight seconds");
        task.GetAwaiter().GetResult();
    }
}
