using System.IO;
using System.Reflection;
using WinKit.Core;
using WinKit.Services;
using WinKit.ViewModels;

namespace IntegrationProbe;

/// <summary>Exercises only production acquisition gates and injected delegates; never opens a dialog or invokes cleanup.</summary>
internal static class CleanupMutationGuardFixture
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    public static void Verify(Action<bool, string> check, string fixtureRoot)
    {
        VerifyDuplicate(check);
        VerifyRegistry(check, Path.Combine(fixtureRoot, "cleanup-guard-unused"));
    }

    private static void VerifyDuplicate(Action<bool, string> check)
    {
        // Only these GUID-scoped files are written; keep them as evidence, never recycle or delete them.
        var root = Path.Combine(Path.GetTempPath(), "WinKit.CleanupGuard." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        byte[] content = [3, 1, 4, 1, 5, 9];
        var keepPath = Path.Combine(root, "keep.bin");
        var duplicatePath = Path.Combine(root, "duplicate.bin");
        File.WriteAllBytes(keepPath, content);
        File.WriteAllBytes(duplicatePath, content);
        var keep = new DuplicateFile { FullPath = keepPath, Size = content.Length };
        var duplicate = new DuplicateFile { FullPath = duplicatePath, Size = content.Length };
        var group = new DuplicateGroup
        {
            Hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)),
            Size = content.Length,
            Files = [keep, duplicate],
            IsExpanded = true
        };
        var hostBusy = false;
        var preparing = false;
        var busyEvents = new List<bool>();
        var status = "";
        var vm = new DuplicateViewModel(text => status = text, value => { hostBusy = value; busyEvents.Add(value); });
        vm.Groups.Add(group);
        MutationGuard.Attach(vm, () => !hostBusy && !preparing);
        var summary = vm.SummaryText;
        var windowCount = System.Windows.Application.Current?.Windows.Count ?? 0;
        var reason = DuplicateFinderService.AutomaticRecycleUnavailableReason;
        // Automatic recycling is closed; verify the service and UI contract together.
        var refused = DuplicateFinderService.MoveToRecycleBin([duplicatePath], keepPath, group.Size, group.Hash);
        check(!DuplicateFinderService.CanAutomaticallyRecycle && !refused.Ok && refused.MovedPaths.Count == 0
            && refused.Failures.Count == 1 && refused.Failures[0].Contains(reason, StringComparison.Ordinal)
            && !vm.DeleteGroupDuplicatesCommand.CanExecute(group) && !vm.DeleteFileCommand.CanExecute(duplicate)
            && vm.RecycleSafetyText == reason && File.ReadAllBytes(keepPath).SequenceEqual(content)
            && File.ReadAllBytes(duplicatePath).SequenceEqual(content),
            "Duplicate service refuses recycling and both UI commands stay disabled with files preserved");

        var entries = new (string Name, object?[] Arguments)[]
        {
            ("DeleteFilesAsync", [group, new[] { duplicate }, keepPath]),
            ("DeleteGroupDuplicatesAsync", [group]),
            ("DeleteFileAsync", [duplicate])
        };
        foreach (var state in new[] { "available", "host busy", "update preparing" })
        {
            hostBusy = state == "host busy";
            preparing = state == "update preparing";
            check(!vm.DeleteGroupDuplicatesCommand.CanExecute(group) && !vm.DeleteFileCommand.CanExecute(duplicate),
                $"Duplicate recycle commands stay disabled while {state}");
            status = "";
            vm.DeleteGroupDuplicatesCommand.Execute(group);
            vm.DeleteFileCommand.Execute(duplicate);
            check(status.Length == 0 && busyEvents.Count == 0,
                $"Disabled duplicate commands do not start an operation while {state}");

            foreach (var entry in entries)
            {
                status = "";
                var method = typeof(DuplicateViewModel).GetMethod(entry.Name, Hidden)
                    ?? throw new MissingMethodException(typeof(DuplicateViewModel).FullName, entry.Name);
                var task = (Task)method.Invoke(vm, entry.Arguments)!;
                var label = $"Duplicate {entry.Name} while {state}";
                check(task.IsCompletedSuccessfully && vm.ErrorText == reason && status == reason,
                    label + " immediately refuses with visible error and status, without a dialog");
                check(hostBusy == (state == "host busy") && preparing == (state == "update preparing")
                    && busyEvents.Count == 0 && !vm.IsBusy,
                    label + " never acquires or releases host busy state");
                check(vm.Groups.Count == 1 && ReferenceEquals(vm.Groups[0], group) && group.IsExpanded
                    && group.Files.Count == 2 && ReferenceEquals(group.Files[0], keep)
                    && ReferenceEquals(group.Files[1], duplicate) && vm.SummaryText == summary,
                    label + " preserves the scan result and both file entries");
                check(File.Exists(keepPath) && File.Exists(duplicatePath)
                    && File.ReadAllBytes(keepPath).SequenceEqual(content)
                    && File.ReadAllBytes(duplicatePath).SequenceEqual(content)
                    && (System.Windows.Application.Current?.Windows.Count ?? 0) == windowCount,
                    label + " preserves both real files and the open window count");
            }
        }
    }

    private static void VerifyRegistry(Action<bool, string> check, string journalPath)
    {
        foreach (var generic in new[] { false, true })
        {
            var hostBusy = false;
            var preparing = false;
            var busyEvents = new List<bool>();
            var calls = 0;
            var vm = new RegistryAuditViewModel(new ChangeJournal(journalPath), _ => { },
                value => { hostBusy = value; busyEvents.Add(value); });
            MutationGuard.Attach(vm, () => !hostBusy && !preparing);
            var helper = typeof(RegistryAuditViewModel).GetMethods(Hidden)
                .Single(method => method.Name == "RunGlobalWriteAsync" && method.IsGenericMethodDefinition == generic);
            if (generic) helper = helper.MakeGenericMethod(typeof(int));
            var label = generic ? "Registry value helper" : "Registry void helper";
            check(MutationGuard.CanWrite(vm), label + " starts with permission before confirmation");

            hostBusy = true;
            var denied = Failure(Invoke(false));
            check(denied is InvalidOperationException && denied.Message.Contains("未执行清理")
                && calls == 0 && hostBusy && busyEvents.Count == 0,
                label + " rejects lost permission without calling the action or releasing another busy owner");

            hostBusy = false;
            preparing = true;
            check(Failure(Invoke(false)) is InvalidOperationException && calls == 0 && busyEvents.Count == 0,
                label + " rejects update preparation before any mutation delegate");

            preparing = false;
            var success = Invoke(false);
            success.GetAwaiter().GetResult();
            check(calls == 1 && !hostBusy && busyEvents.SequenceEqual([true, false])
                && (!generic || ((Task<int>)success).Result == 37),
                label + " acquires once, preserves the result and releases once after an allowed action");

            busyEvents.Clear();
            check(Failure(Invoke(true)) is IOException && calls == 2 && !hostBusy
                && busyEvents.SequenceEqual([true, false]),
                label + " releases only its own acquisition when the injected action fails");

            Task Invoke(bool fail)
            {
                object action = generic ? new Func<Task<int>>(() =>
                {
                    calls++;
                    if (fail) throw new IOException("fixture action failed");
                    return Task.FromResult(37);
                }) : new Func<Task>(() =>
                {
                    calls++;
                    if (fail) throw new IOException("fixture action failed");
                    return Task.CompletedTask;
                });
                return (Task)helper.Invoke(vm, [action])!;
            }
        }
        check(!Directory.Exists(journalPath), "Cleanup gate fixture creates no journal backup and performs no cleanup");
    }

    private static Exception? Failure(Task task)
    {
        try { task.GetAwaiter().GetResult(); return null; }
        catch (Exception ex) { return ex; }
    }
}
