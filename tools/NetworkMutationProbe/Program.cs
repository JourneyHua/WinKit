using System.Reflection;
using System.Windows;
using WinKit.Core;
using WinKit.Services;
using WinKit.ViewModels;

// No WinKit assembly is loaded: only the real VM/Core sources plus Fakes.cs compile here.
internal static class Program
{
    private static int _passed;
    private static void Check(bool condition, string description)
    {
        if (!condition) throw new Exception(description);
        _passed++;
        Console.WriteLine("PASS " + description);
    }

    private static Task Invoke(NetworkViewModel vm, string method, params object[] args)
    {
        var value = typeof(NetworkViewModel).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(vm, args);
        return value as Task ?? Task.CompletedTask;
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(1, timeout.Token);
    }

    private static async Task Main()
    {
        var allowed = false;
        var busy = new List<bool>();
        var statuses = new List<string>();
        var vm = new NetworkViewModel(statuses.Add, busy.Add, () => allowed);
        Check(!vm.FlushDnsCommand.CanExecute(null) && !vm.ResetWinsockCommand.CanExecute(null)
            && !vm.ResetTcpCommand.CanExecute(null), "Global write guard disables all three repair commands");
        vm.FlushDnsCommand.Execute(null);
        vm.ResetWinsockCommand.Execute(null);
        vm.ResetTcpCommand.Execute(null);
        await Invoke(vm, "ResetWinsock");
        await Invoke(vm, "ResetTcp");
        await Invoke(vm, "RunRepairAsync", "fixture", "forbidden.exe", Array.Empty<string>());
        Check(MessageBox.Calls == 0 && NetworkDiagnosticService.RepairCalls == 0 && busy.Count == 0,
            "Direct handlers and commands reject busy repairs before confirmation or service entry");
        Check(vm.RefreshCommand.CanExecute(null) && vm.CopyDnsCommand.CanExecute(null)
            && vm.OpenHostsCommand.CanExecute(null) && vm.OpenNetworkSettingsCommand.CanExecute(null),
            "Read refresh, copy and open actions remain eligible during global write busy");

        // MessageBox runs a nested message loop in production: authorization may change while it is open.
        allowed = true;
        MessageBox.Confirm = () => { allowed = false; return MessageBoxResult.OK; };
        vm.ResetWinsockCommand.Execute(null);
        Check(MessageBox.Calls == 1 && NetworkDiagnosticService.RepairCalls == 0 && busy.Count == 0,
            "Repair rechecks guard after confirmation before entering any write");
        allowed = true;
        MessageBox.Confirm = () => MessageBoxResult.Cancel;
        vm.ResetTcpCommand.Execute(null);
        Check(NetworkDiagnosticService.RepairCalls == 0 && busy.Count == 0 && !vm.IsBusy,
            "Cancelled confirmation never acquires local or global busy");

        MessageBox.Confirm = () => MessageBoxResult.OK;
        foreach (var (command, expectedFile, expectedArgs) in new[]
        {
            (vm.FlushDnsCommand, "ipconfig.exe", "/flushdns"),
            (vm.ResetWinsockCommand, "netsh.exe", "winsock reset"),
            (vm.ResetTcpCommand, "netsh.exe", "int ip reset")
        })
        {
            busy.Clear();
            var pending = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
            NetworkDiagnosticService.Repair = (file, args) =>
            {
                Check(vm.IsBusy && busy.SequenceEqual([true]), "Global busy is acquired synchronously before repair service/await");
                Check(file == expectedFile && string.Join(" ", args) == expectedArgs, "Original repair executable and argument vector are preserved");
                return pending.Task;
            };
            var beforeCalls = NetworkDiagnosticService.RepairCalls;
            command.Execute(null);
            Check(vm.IsBusy && busy.SequenceEqual([true]), "In-flight repair holds local and global busy");
            vm.FlushDnsCommand.Execute(null);
            await Invoke(vm, "ResetWinsock");
            Check(NetworkDiagnosticService.RepairCalls == beforeCalls + 1, "Duplicate repair is rejected while the first is pending");
            pending.SetResult((true, "fixture complete"));
            await WaitUntil(() => !vm.IsBusy);
            Check(busy.SequenceEqual([true, false]) && !vm.HasError && command.CanExecute(null),
                "Successful repair releases global busy exactly once and restores command eligibility");
        }

        busy.Clear();
        NetworkDiagnosticService.Repair = (_, _) => Task.FromResult((false, "fixture repair denied"));
        await Invoke(vm, "RunRepairAsync", "fixture", "fake.exe", Array.Empty<string>());
        Check(!vm.IsBusy && busy.SequenceEqual([true, false]) && vm.ErrorText == "fixture repair denied",
            "Failed repair retains error and releases both busy states");
        busy.Clear();
        NetworkDiagnosticService.Repair = (_, _) => throw new IOException("fixture runner threw");
        await Invoke(vm, "RunRepairAsync", "fixture", "fake.exe", Array.Empty<string>());
        Check(!vm.IsBusy && busy.SequenceEqual([true, false]) && vm.ErrorText == "fixture runner threw",
            "Synchronous runner exception releases both busy states");
        busy.Clear();
        NetworkDiagnosticService.Repair = (_, _) => Task.FromException<(bool, string)>(new IOException("fixture async threw"));
        await Invoke(vm, "RunRepairAsync", "fixture", "fake.exe", Array.Empty<string>());
        Check(!vm.IsBusy && busy.SequenceEqual([true, false]) && vm.ErrorText == "fixture async threw",
            "Awaited runner exception releases both busy states");

        allowed = false;
        busy.Clear();
        var adapters = new TaskCompletionSource<List<NetworkAdapterInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        NetworkDiagnosticService.ReadAdapters = () => adapters.Task.GetAwaiter().GetResult();
        var refresh = Invoke(vm, "RefreshAsync");
        await WaitUntil(() => NetworkDiagnosticService.ReadCalls == 1);
        Check(vm.IsBusy && busy.Count == 0 && !vm.RefreshCommand.CanExecute(null),
            "Read diagnostics only acquire page-local busy even while global mutation is forbidden");
        vm.Refresh();
        Check(NetworkDiagnosticService.ReadCalls == 1, "Duplicate read diagnostics do not start another collector");
        adapters.SetResult([new() { IsUp = true }]);
        await refresh;
        Check(!vm.IsBusy && busy.Count == 0 && vm.Adapters.Count == 1 && vm.RefreshCommand.CanExecute(null),
            "Read completion never releases another task's global busy");
        NetworkDiagnosticService.ReadAdapters = () => throw new IOException("fixture read denied");
        await Invoke(vm, "RefreshAsync");
        Check(!vm.IsBusy && busy.Count == 0 && statuses.Last().Contains("fixture read denied"),
            "Read failure also leaves global busy untouched");
        Console.WriteLine($"NetworkMutationProbe: {_passed} checks passed; real network/registry/process calls: 0.");
    }
}
