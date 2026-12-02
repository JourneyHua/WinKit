using System.Reflection;
using WinKit.Core;
using WinKit.Services;
using WinKit.ViewModels;

namespace IntegrationProbe;

/// <summary>Only constructs modules and exercises denial paths; no production mutation or scan is invoked.</summary>
internal static class BusyUxFixture
{
    private const BindingFlags HiddenInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    public static void Verify(MainViewModel vm, Action<bool, string> check)
    {
        foreach (var item in vm.NavItems) item.WarmedUp = true;
        var cases = new List<GuardCase>();
        Add("menu", "DeleteCommand RenameCommand UninstallCommand ToggleBlockCommand");
        Add("nav", "PinCommand UnpinCommand ApplyOrderCommand PurgeStubbornCommand StopRebuilderCommand");
        Add("apps", "UpgradeAppCommand UpgradeAllCommand UninstallAppCommand CleanResidualRegistryCommand InstallRuntimeCommand InstallAllMissingRuntimesCommand InstallToolCommand InstallSelectedToolsCommand");
        Add("drivers", "InstallWindowsUpdateCommand InstallAllWindowsUpdatesCommand InstallLocalInfCommand RestoreFromBackupCommand ScanHardwareCommand UninstallDriverCommand");
        Add("startup", "DeleteStartupCommand ToggleServiceRunCommand ChangeServiceStartTypeCommand ToggleTaskCommand RunTaskNowCommand");
        Add("clean", "CleanSelectedCommand EmptyRecycleBinCommand RunDismCleanCommand RecycleLargeFileCommand");
        Add("tweaks", "KillPortProcessCommand FlushDnsCommand ResetWinsockCommand ResetTcpIpCommand EditHostsCommand");
        Add("filelock", "UnlockCommand DeleteCommand");
        Add("wupdate", "Pause7Command Pause14Command Pause35Command ResumeCommand CleanCacheCommand RestartServiceCommand");
        Add("network", "FlushDnsCommand ResetWinsockCommand ResetTcpCommand OpenHostsCommand");
        Add("duplicates", "DeleteGroupDuplicatesCommand DeleteFileCommand");
        Add("assoc", "CleanInvalidCommand");
        Add("report", "RegisterTaskCommand DeleteTaskCommand RunTaskNowCommand");
        Add("restore", "CreateCommand DeleteCommand RestoreToCommand");
        Add("processes", "KillCommand KillTreeCommand");
        Add("env", "AddCommand EditCommand DeleteCommand ApplyPathCommand");
        Add("devtools", "RegisterTargetCommand RemoveTargetCommand RegisterPathCommand ExecuteCommand RestoreCommand");
        Add("registry", "RemoveCommand RemoveAllCommand");
        Add("backup", "DeleteBackupCommand RollbackSessionCommand ConfirmRestoreCommand");
        Add("securityactions", "ExecuteCommand ElevateCommand");
        var apps = (AppManagerViewModel)vm.NavItems.Single(item => item.Key == "apps").ViewModel;
        AddOwner("apps.npm", apps.Npm, "InstallCommand UpdatePackageCommand UninstallPackageCommand");
        AddOwner("apps.uninstall", apps.UninstallCenter, "RunMatchedCommand RunCandidateCommand CleanSelectedCommand RecycleTargetCommand");
        var nav = (NavPaneViewModel)vm.NavItems.Single(item => item.Key == "nav").ViewModel;
        AddOwner("nav.taskbar", nav.Taskbar, "UnpinCommand CollapseMissingCommand DeleteMissingRecordsCommand");
        var thisPc = (ThisPcViewModel)vm.NavItems.Single(item => item.Key == "thispc").ViewModel;
        check(MutationGuard.CanWrite(thisPc), "Callback-only This PC module receives a live host mutation policy");
        check(cases.Count == 86, "Explicit mutation inventory covers all 86 commands across 23 owners including nested modules");

        foreach (var item in cases)
        {
            item.Command.AddGuard(() => { item.SentinelCalls++; return false; });
            item.Command.CanExecute(null);
            check(item.SentinelCalls == 1, item.Name + " reaches fixture sentinel while host is idle");
        }

        var selected = vm.SelectedNav;
        var status = (Action<string>)typeof(MainViewModel).GetMethod("SetStatusFor", HiddenInstance)!.Invoke(vm, ["network"])!;
        var busy = (Action<bool>)typeof(MainViewModel).GetMethod("SetBusyFor", HiddenInstance)!.Invoke(vm, ["securityactions"])!;
        busy(true);
        try
        {
            check(vm.IsGlobalBusy && vm.IsNavigationEnabled, "A module write holds global busy while navigation remains enabled");
            VerifyDenied("global busy");
            check(!MutationGuard.CanWrite(thisPc), "Callback-only This PC is denied during another module write");
            VerifyImmediateCallbacks(vm, check);
            foreach (var key in new[] { "network", "menu", "processes", "env", "devtools", "backup" })
            {
                vm.SelectedNav = vm.NavItems.Single(item => item.Key == key);
                check(vm.SelectedNav.Key == key && vm.IsMainContentEnabled, key + " page remains interactive during another module write");
            }
            var network = (NetworkViewModel)vm.NavItems.Single(item => item.Key == "network").ViewModel;
            var networkAdapters = network.Adapters.ToArray();
            network.Adapters.Clear();
            check(network.RefreshCommand.CanExecute(null) && !network.CopyDnsCommand.CanExecute(null), "Network read refresh remains usable while empty DNS cannot be copied during another module write");
            network.Adapters.Add(new() { IsUp = true, DnsText = "192.0.2.53" });
            check(network.CopyDnsCommand.CanExecute(null), "Usable DNS remains copyable during another module write");
            network.Adapters.Clear();
            foreach (var adapter in networkAdapters) network.Adapters.Add(adapter);
            var menu = (ContextMenuViewModel)vm.NavItems.Single(item => item.Key == "menu").ViewModel;
            check(menu.RefreshCommand.CanExecute(null), "Menu read refresh remains usable during another module write");
            var environment = (EnvironmentViewModel)vm.NavItems.Single(item => item.Key == "env").ViewModel;
            environment.SearchText = "busy-fixture-filter";
            check(environment.SearchText == "busy-fixture-filter", "Environment filter stays editable while another module writes");
            environment.SearchText = "";
            vm.SelectedNav = vm.NavItems.Single(item => item.Key == "overview");
            var foreground = vm.StatusText;
            status("network background fixture finished");
            check(vm.StatusText == foreground, "Background module completion does not overwrite foreground status");
            typeof(MainViewModel).GetMethod("OnJournalChanged", HiddenInstance)!.Invoke(vm, ["security journal background fixture finished"]);
            check(vm.StatusText == foreground && vm.FeedbackMessage == "security journal background fixture finished", "Background journal completion preserves foreground status while retaining global feedback");
            vm.SelectedNav = vm.NavItems.Single(item => item.Key == "securityactions");
            check(vm.StatusText == "security journal background fixture finished", "Returning to journal owner restores its latest operation status");
            vm.SelectedNav = vm.NavItems.Single(item => item.Key == "network");
            check(vm.StatusText == "network background fixture finished", "Returning to a module restores its own latest background status");
            var closed = 0;
            void OnClose() => closed++;
            vm.CloseRequested += OnClose;
            try
            {
                vm.RequestCloseWhenIdle();
                check(vm.IsClosePending && closed == 0, "Busy close is deferred without interrupting the task");
                var committed = typeof(AppUpdateViewModel).GetField("_isRestartCommitted", HiddenInstance)!;
                var operation = typeof(AppUpdateViewModel).GetField("_operation", HiddenInstance)!;
                using var restartOperation = new CancellationTokenSource();
                committed.SetValue(vm.Updater, true);
                operation.SetValue(vm.Updater, restartOperation);
                var commitNotifications = 0;
                void OnUpdateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
                {
                    if (args.PropertyName == nameof(AppUpdateViewModel.IsRestartCommitted)) commitNotifications++;
                }
                vm.Updater.PropertyChanged += OnUpdateChanged;
                try
                {
                    vm.CancelCloseCommand.Execute(null);
                    check(!vm.IsClosePending && closed == 0, "User can cancel deferred close while a task is still busy");
                    check(!vm.Updater.IsRestartCommitted && restartOperation.IsCancellationRequested, "Cancelling deferred close cancels a committed update and permits a fresh retry");
                    check(commitNotifications > 0, "Cancelling committed update notifies the window restart state binding");
                }
                finally
                {
                    vm.Updater.PropertyChanged -= OnUpdateChanged;
                    operation.SetValue(vm.Updater, null);
                    committed.SetValue(vm.Updater, false);
                }
            }
            finally { vm.CloseRequested -= OnClose; }
        }
        finally { busy(false); }
        VerifyRestored("global completion");

        var preparing = typeof(AppUpdateViewModel).GetField("_isPreparing", HiddenInstance)!;
        var notify = typeof(AppUpdateViewModel).GetMethod("NotifyState", HiddenInstance)!;
        var beforePrepare = vm.SelectedNav;
        preparing.SetValue(vm.Updater, true);
        notify.Invoke(vm.Updater, null);
        try
        {
            check(!vm.IsNavigationEnabled && !vm.IsMainContentEnabled, "Update restart preparation keeps its stronger navigation and content freeze");
            VerifyDenied("update preparation");
            VerifyImmediateCallbacks(vm, check);
            vm.SelectedNav = vm.NavItems.First(item => item != beforePrepare);
            check(ReferenceEquals(vm.SelectedNav, beforePrepare), "Update preparation rejects direct navigation setter changes");
        }
        finally
        {
            preparing.SetValue(vm.Updater, false);
            notify.Invoke(vm.Updater, null);
        }
        VerifyRestored("update cancellation");
        check(vm.IsNavigationEnabled && vm.IsMainContentEnabled && MutationGuard.CanWrite(thisPc), "Update cancellation restores navigation, content and immediate setter policies");
        vm.SelectedNav = selected;
        vm.DismissFeedbackCommand.Execute(null);
        check(!vm.HasFeedback, "Completed background feedback can be dismissed before returning to normal browsing");

        void Add(string key, string names) => AddOwner(key, vm.NavItems.Single(item => item.Key == key).ViewModel, names);
        void AddOwner(string key, object owner, string names)
        {
            var configured = (IReadOnlyList<RelayCommand>)typeof(MainViewModel).GetMethod("SystemMutationCommands", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [owner])!;
            var expected = names.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(name => new GuardCase(key + "." + name, (RelayCommand)owner.GetType().GetProperty(name)!.GetValue(owner)!)).ToArray();
            check(configured.Count == expected.Length && expected.All(item => configured.Contains(item.Command)), key + " has the exact expected mutation command registration");
            check(MutationGuard.CanWrite(owner), key + " owner has an idle policy before publication");
            cases.AddRange(expected);
        }
        void VerifyDenied(string phase)
        {
            foreach (var item in cases)
            {
                var before = item.SentinelCalls;
                var enabled = item.Command.CanExecute(null);
                item.Command.Execute(null);
                check(!enabled && item.SentinelCalls == before, item.Name + " blocks CanExecute and direct Execute during " + phase);
            }
        }
        void VerifyRestored(string phase)
        {
            foreach (var item in cases)
            {
                var before = item.SentinelCalls;
                item.Command.CanExecute(null);
                check(item.SentinelCalls == before + 1, item.Name + " restores host permission after " + phase);
            }
        }
    }

    private static void VerifyImmediateCallbacks(MainViewModel vm, Action<bool, string> check)
    {
        var nav = (NavPaneViewModel)vm.NavItems.Single(item => item.Key == "nav").ViewModel;
        var pinned = new PinnedFolderItem { Clsid = "fixture-not-a-registry-target" };
        pinned.ToggleRequested = Callback<PinnedFolderItem>(nav, "OnPinnedFolderToggled");
        pinned.IsVisible = false;
        check(pinned.IsVisible && pinned.ToggleRequested is not null, "Blocked pinned-folder setter restores checked state and callback");
        var toggle = new NavToggleItem { Id = "fixture-not-a-registry-target" };
        toggle.ToggleRequested = Callback<NavToggleItem>(nav, "OnToggleChanged");
        toggle.IsOn = true;
        check(!toggle.IsOn && toggle.ToggleRequested is not null, "Blocked navigation toggle restores checked state and callback");
        var tweaks = (SystemTweakViewModel)vm.NavItems.Single(item => item.Key == "tweaks").ViewModel;
        var tweak = new TweakSwitchItem { Id = "fixture-not-a-registry-target" };
        tweak.ToggleRequested = Callback<TweakSwitchItem>(tweaks, "OnTweakToggled");
        tweak.IsOn = true;
        check(!tweak.IsOn && tweak.ToggleRequested is not null, "Blocked system tweak restores checked state and callback");
        var thisPc = (ThisPcViewModel)vm.NavItems.Single(item => item.Key == "thispc").ViewModel;
        foreach (var method in new[] { "OnFolderToggled", "OnNodeToggled", "OnDriveToggled" })
        {
            var item = new ThisPcItem { Id = "fixture-not-a-registry-target" };
            item.VisibilityRequested = Callback<ThisPcItem>(thisPc, method);
            item.IsVisible = false;
            check(item.IsVisible && item.VisibilityRequested is not null, "Blocked This PC " + method + " restores checked state and callback");
        }
        var menu = (ContextMenuViewModel)vm.NavItems.Single(item => item.Key == "menu").ViewModel;
        var classic = menu.UseClassicMenuByDefault;
        menu.UseClassicMenuByDefault = !classic;
        check(menu.UseClassicMenuByDefault == classic, "Blocked classic-menu immediate property preserves its actual state");
    }

    private static Action<T, bool> Callback<T>(object owner, string name) =>
        (Action<T, bool>)owner.GetType().GetMethod(name, HiddenInstance)!.CreateDelegate(typeof(Action<T, bool>), owner);

    private sealed class GuardCase(string name, RelayCommand command)
    {
        public string Name { get; } = name;
        public RelayCommand Command { get; } = command;
        public int SentinelCalls { get; set; }
    }
}
