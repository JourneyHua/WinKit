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
        var hostBusy = false;
        var preparing = false;
        var busyEvents = new List<bool>();
        var status = "";
        var vm = new DuplicateViewModel(text => status = text, value => { hostBusy = value; busyEvents.Add(value); });
        var group = new DuplicateGroup { Hash = "fixture-only", Size = 1, Files = [] };
        vm.Groups.Add(group);
        var begin = typeof(DuplicateViewModel).GetMethod("TryBeginCleanup", Hidden)!;
        MutationGuard.Attach(vm, () => !hostBusy && !preparing);
        check(MutationGuard.CanWrite(vm), "Duplicate confirmation can start while host permission is available");

        // Simulate permission changing while the confirmation dialog was open.
        hostBusy = true;
        check(!(bool)begin.Invoke(vm, null)! && hostBusy && busyEvents.Count == 0,
            "Duplicate post-confirmation gate neither acquires nor releases another operation's busy state");
        check(!vm.IsBusy && vm.Groups.Count == 1 && ReferenceEquals(vm.Groups[0], group)
            && vm.ErrorText.Contains("未执行清理") && status == vm.ErrorText,
            "Duplicate refusal preserves scan results and explicitly states cleanup was not executed");

        hostBusy = false;
        preparing = true;
        check(!(bool)begin.Invoke(vm, null)! && !hostBusy && busyEvents.Count == 0,
            "Duplicate post-confirmation gate also rejects update preparation");

        preparing = false;
        check((bool)begin.Invoke(vm, null)! && hostBusy && busyEvents.SequenceEqual([true]),
            "Duplicate rechecks permission before acquiring its own busy state");
        check(!(bool)begin.Invoke(vm, null)! && hostBusy && busyEvents.SequenceEqual([true]),
            "Duplicate repeated acquisition cannot clear or overwrite an existing busy owner");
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
