using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows.Threading;
using WinKit.Core;
using WinKit.Services;
using WinKit.Services.Development;
using WinKit.ViewModels;

namespace IntegrationProbe;

/// <summary>Uses immutable inputs, blocked callbacks and fake command results; never mutates live Windows state.</summary>
internal static class WorkflowUxFixture
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    public static void Verify(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "WinKit-WorkflowFixture-" + Guid.NewGuid().ToString("N"));
        VerifyAssociationTargets(root, check);
        VerifyUserScopeAndDeniedToggles(root, check);
        VerifyAppElevation(check);
        VerifyInventoryRefresh(root, check);
        check(!Directory.Exists(root), "Workflow fixture creates no live registry, configuration, snapshot or process changes");
    }

    private static FileAssocItem Association(string extension, string command = "\"C:\\fixture\\missing.exe\" \"%1\"",
        HiveKind hive = HiveKind.CurrentUser, bool userChoice = false, bool systemDefault = false) => new()
    {
        Extension = extension, ProgId = "Fixture" + extension, Command = command,
        Hive = hive, IsUserChoice = userChoice, IsSystemDefault = systemDefault
    };

    private static void VerifyAssociationTargets(string root, Action<bool, string> check)
    {
        var journal = new ChangeJournal(Path.Combine(root, "snapshots"));
        var messages = new List<string>();
        var vm = new FileAssocViewModel(journal, messages.Add);
        vm.All.AddRange([Association(".visible"), Association(".hidden")]);
        vm.SearchText = ".visible";
        var snapshot = FileAssocService.GetInvalidTargets(vm.Items, _ => true);
        check(snapshot.Count == 1 && snapshot[0].Extension == ".visible", "Association cleanup takes targets only from the current filtered list");
        vm.SearchText = "fixture-no-match";
        check(vm.Items.Count == 0 && snapshot.Count == 1 && snapshot[0].Extension == ".visible", "Confirmation targets remain stable when the displayed filter later changes");
        var immutable = false;
        try { ((IList<FileAssocItem>)snapshot).Clear(); }
        catch (NotSupportedException) { immutable = true; }
        check(immutable && snapshot.Count == 1, "Association confirmation snapshot rejects later list mutation");
        vm.CleanInvalidCommand.Execute(null);
        check(messages.LastOrDefault()?.Contains("当前筛选结果中没有") == true && journal.SessionCount == 0,
            "Empty filtered cleanup returns feedback without confirmation, journal entry or full-list fallback");
        var service = new FileAssocService(journal);
        check(service.CleanInvalid(Array.Empty<FileAssocItem>()) == 0 && journal.SessionCount == 0,
            "Service also treats an empty confirmed snapshot as zero work");
        var candidates = new[]
        {
            Association(".valid"), Association(".VALID"), Association(".machine", hive: HiveKind.LocalMachine),
            Association(".choice", userChoice: true), Association(".system", systemDefault: true),
            Association(@".bad\path"), Association(".blank", ""), Association(".unknown", "unknown.exe"),
            Association(".present", "present.exe")
        };
        var eligible = FileAssocService.GetInvalidTargets(candidates, path => path switch
        { "unknown.exe" => null, "present.exe" => false, _ => true });
        check(eligible.Count == 1 && eligible[0].Extension == ".valid",
            "Cleanup excludes system scope, UserChoice, malformed, present and unknown targets and deduplicates extensions");
        check(FileAssocService.GetInvalidTargets([Association(".bare", "fixture-command.exe")]).Count == 0,
            "A bare executable name is unknown rather than proof of a missing program");
        check(FileAssocService.GetInvalidTargets([Association(".network", "\"" + @"\\fixture.invalid\share\missing.exe" + "\" \"%1\"")]).Count == 0,
            "Unavailable network paths are not eligible for association cleanup");
        if (Environment.ProcessPath is { } executable)
            check(FileAssocService.GetInvalidTargets([Association(".exists", "\"" + executable + "\" \"%1\"")]).Count == 0,
                "An existing executable is never a missing-program cleanup target");
    }

    private static void VerifyUserScopeAndDeniedToggles(string root, Action<bool, string> check)
    {
        var journal = new ChangeJournal(Path.Combine(root, "toggle-snapshots"));
        var elevation = typeof(StartupServiceViewModel).GetMethod("RequiresStartupElevation", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool NeedsAdmin(HiveKind hive, bool folder) => (bool)elevation.Invoke(null, [new StartupEntryItem { Hive = hive, IsStartupFolder = folder }])!;
        check(!NeedsAdmin(HiveKind.CurrentUser, false) && !NeedsAdmin(HiveKind.CurrentUser, true),
            "Current-user startup registry entries and startup folders do not require elevation");
        check(NeedsAdmin(HiveKind.LocalMachine, false) && NeedsAdmin(HiveKind.LocalMachine, true),
            "Machine startup registry entries and common startup folders retain elevation checks");
        var startupBusy = new List<bool>();
        var startup = new StartupServiceViewModel(journal, _ => { }, startupBusy.Add);
        MutationGuard.Attach(startup, () => false);
        var item = new StartupEntryItem { Name = "fixture", Hive = HiveKind.CurrentUser };
        item.ToggleRequested = typeof(StartupServiceViewModel).GetMethod("OnStartupToggled", Hidden)!.CreateDelegate<Action<StartupEntryItem, bool>>(startup);
        item.IsEnabled = false;
        check(item.IsEnabled && item.ToggleRequested is not null, "Blocked startup toggle rolls back the bound state and restores its callback");
        item.IsEnabled = false;
        startup.DeleteStartupCommand.Execute(item);
        check(item.IsEnabled && startupBusy.Count == 0 && journal.SessionCount == 0,
            "Repeated blocked startup changes cannot enter a system write or confirmation path");
        var trayBusy = new List<bool>();
        var tray = new TaskbarViewModel(journal, _ => { }, trayBusy.Add);
        MutationGuard.Attach(tray, () => false);
        var icon = new TrayIconItem { KeyName = "fixture-never-write", IsMissing = null };
        icon.ToggleRequested = typeof(TaskbarViewModel).GetMethod("OnTrayToggleRequested", Hidden)!.CreateDelegate<Action<TrayIconItem, bool>>(tray);
        icon.IsPromoted = true;
        check(!icon.IsPromoted && icon.ToggleRequested is not null, "Blocked tray toggle restores the old visibility and its callback");
        icon.IsPromoted = true;
        tray.UnpinCommand.Execute(new TaskbarPinnedItem { Name = "fixture" });
        check(!icon.IsPromoted && trayBusy.Count == 0 && journal.SessionCount == 0,
            "Blocked taskbar callbacks never invoke the mutation busy lease or journal");
        MutationGuard.Attach(tray, () => true);
        typeof(TaskbarViewModel).GetProperty(nameof(TaskbarViewModel.IsLoading))!.SetValue(tray, true);
        icon.IsPromoted = true;
        check(!icon.IsPromoted && trayBusy.Count == 0, "Tray toggles also roll back while their own collection is loading");
    }

    private static void VerifyAppElevation(Action<bool, string> check)
    {
        var elevation = typeof(AppManagerViewModel).GetMethod("RequiresUninstallElevation", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool NeedsAdmin(InstalledAppItem app) => (bool)elevation.Invoke(null, [app])!;
        check(!NeedsAdmin(new() { Kind = AppSourceKind.Desktop, Hive = HiveKind.CurrentUser })
            && NeedsAdmin(new() { Kind = AppSourceKind.Desktop, Hive = HiveKind.LocalMachine }),
            "Desktop uninstallation requires elevation only for a machine registration");
        check(!NeedsAdmin(new() { Kind = AppSourceKind.Store, Hive = HiveKind.LocalMachine }),
            "Current-user Remove-AppxPackage does not inherit a machine registration elevation requirement");
        check(!NeedsAdmin(new() { Kind = AppSourceKind.Scoop, ScoopIsGlobal = false })
            && NeedsAdmin(new() { Kind = AppSourceKind.Scoop, ScoopIsGlobal = true }),
            "Scoop uninstallation distinguishes a user package from an explicitly global package");
        var residualElevation = typeof(AppManagerViewModel).GetMethod("RequiresResidualElevation", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool NeedsResidualAdmin(AppResidualReport report) => (bool)residualElevation.Invoke(null, [report])!;
        check(!NeedsResidualAdmin(new() { RegistryResiduals = [(HiveKind.CurrentUser, "fixture-user", "fixture")] }),
            "A residual report containing only current-user keys needs no elevation");
        var mixed = new AppResidualReport { RegistryResiduals = [(HiveKind.CurrentUser, "fixture-user", "fixture"), (HiveKind.LocalMachine, "fixture-machine", "fixture")] };
        check(NeedsResidualAdmin(mixed) && mixed.RegistryResiduals.Count == 2,
            "A mixed user and machine residual report keeps one elevation gate for the complete confirmed report");
    }

    private static void VerifyInventoryRefresh(string root, Action<bool, string> check)
    {
        var definition = DevelopmentCatalog.GetAll().First(tool => tool.Commands.Length > 0);
        var old = new DetectedTool(definition, ToolPresence.Installed, "fixture-old-version", @"C:\fixture\old.exe", "npm", "previous successful inventory");
        var pathOutput = JsonSerializer.Serialize(new[] { new { Id = definition.Id, Path = @"C:\fixture\updated.exe" } });
        var success = new FakeRunner((_, index, _) => new(0, index switch
        {
            1 => "WINKIT_READY",
            2 => pathOutput,
            3 => "fixture-refreshed-version",
            _ => throw new InvalidOperationException("Unexpected automatic metadata command")
        }));
        using (var vm = CreateEnvironment(root, success, old))
        {
            Wait(RefreshAfterMutation(vm, EnvironmentTarget.Local));
            var current = vm.Tools.Single(tool => tool.Definition.Id == definition.Id);
            check(success.Commands.Count == 3 && current.Executable == @"C:\fixture\updated.exe" && current.Version == "fixture-refreshed-version"
                && current.VersionEvidence.Contains("可执行路径"),
                "Local environment mutation automatically reruns connection and path detection then confirms the discovered executable version");
            check(current.SourceManager.Length == 0 && current.RegisteredSource.Length == 0 && current.PackageVersion.Length == 0
                && current.SourceEvidence.Length > 0 && vm.SummaryText.Contains("已自动刷新本机发现结果并补全版本与来源") && vm.SummaryText.Contains("深度检测"),
                "Automatic enrichment keeps source explicitly unconfirmed without manager registration while independently verifying the executable version");
            check(GetField(vm, "_plan") is null && GetField(vm, "_inventory") is ToolInventory,
                "Successful automatic refresh replaces stale inventory and invalidates the old execution plan");
        }
        var failed = new FakeRunner((_, _, _) => throw new IOException("fixture path read denied"));
        using (var vm = CreateEnvironment(root, failed, old))
        {
            Wait(RefreshAfterMutation(vm, EnvironmentTarget.Local));
            check(vm.Tools.Count == 1 && ReferenceEquals(vm.Tools[0], old) && vm.HasError && vm.SummaryText.Contains("保留上次检测结果"),
                "Failed post-mutation refresh preserves the last inventory and reports the failure");
            check(GetField(vm, "_inventory") is null && GetField(vm, "_plan") is null,
                "A retained stale list cannot be reused for a new mutation plan");
        }
        var unknown = new FakeRunner((_, index, _) => new(0, index == 1 ? "WINKIT_READY" : "incomplete-json"));
        using (var vm = CreateEnvironment(root, unknown, old))
        {
            Wait(RefreshAfterMutation(vm, EnvironmentTarget.Local));
            check(vm.Tools.Count == 1 && ReferenceEquals(vm.Tools[0], old) && vm.HasError && !vm.SummaryText.Contains("已自动刷新"),
                "Incomplete path output preserves known previous data instead of replacing it with an all-unknown list");
        }
        var unreachable = new FakeRunner((_, _, _) => new(1, StandardError: "fixture unavailable"));
        using (var vm = CreateEnvironment(root, unreachable, old))
        {
            Wait(RefreshAfterMutation(vm, EnvironmentTarget.Local));
            check(ReferenceEquals(vm.Tools[0], old) && vm.HasError && GetField(vm, "_inventory") is null,
                "An unverified local channel preserves previous inventory without retaining write eligibility");
        }
        var cancelled = new FakeRunner((_, _, ct) => { ct.ThrowIfCancellationRequested(); return new(0); });
        using (var vm = CreateEnvironment(root, cancelled, old))
        {
            Wait(RefreshAfterMutation(vm, EnvironmentTarget.Local, new CancellationToken(true)));
            check(ReferenceEquals(vm.Tools[0], old) && vm.SummaryText.Contains("已取消") && GetField(vm, "_plan") is null,
                "Cancellation after an environment mutation retains the previous list and invalidates its plan");
        }
        var remote = new EnvironmentTarget("fixture-remote", "Fixture remote", EnvironmentTargetKind.Ssh, EnvironmentChannel.Ssh, EnvironmentPlatform.Posix, "fixture.invalid");
        var noConnect = new FakeRunner((_, _, _) => throw new InvalidOperationException("Unexpected remote connection"));
        using (var vm = CreateEnvironment(root, noConnect, old, remote))
        {
            Wait(RefreshAfterMutation(vm, remote));
            check(noConnect.Commands.Count == 0 && ReferenceEquals(vm.Tools[0], old) && vm.SummaryText.Contains("未自动重连"),
                "Remote mutation keeps the previous list and requires explicit verification without reconnecting");
        }
        using (var vm = CreateEnvironment(root, noConnect, old))
        {
            MutationGuard.Attach(vm, () => false);
            var writes = 0;
            Func<CancellationToken, Task> action = _ => { writes++; return Task.CompletedTask; };
            Wait((Task)typeof(EnvironmentManagerViewModel).GetMethod("RunAsync", Hidden)!.Invoke(vm, [action, true])!);
            check(writes == 0 && !vm.IsWorking && noConnect.Commands.Count == 0,
                "Environment mutation runner rejects host-busy writes before claiming its own busy state");
        }
    }

    private static EnvironmentManagerViewModel CreateEnvironment(string root, FakeRunner runner, DetectedTool old, EnvironmentTarget? target = null)
    {
        var vm = new EnvironmentManagerViewModel(_ => { }, null, runner,
            new EnvironmentTargetRegistry(Path.Combine(root, "targets.json")), new DevelopmentPathRegistry(Path.Combine(root, "paths.json")), Path.Combine(root, "config"));
        target ??= EnvironmentTarget.Local;
        if (target.Id != EnvironmentTarget.Local.Id) vm.Targets.Add(target);
        vm.SelectedTarget = target;
        vm.Tools.Add(old); vm.SelectedTool = old;
        SetField(vm, "_inventory", new ToolInventory(target, [old], new Dictionary<string, string>(), DateTimeOffset.Now, "previous inventory"));
        SetField(vm, "_plan", new ToolManagementPlan(Guid.NewGuid(), DateTimeOffset.Now, target, old, ToolAction.Update, ToolScope.User, "", "npm", [], "fixture", ""));
        return vm;
    }

    private static Task RefreshAfterMutation(EnvironmentManagerViewModel vm, EnvironmentTarget target, CancellationToken ct = default)
        => (Task)typeof(EnvironmentManagerViewModel).GetMethod("RefreshAfterMutationAsync", Hidden)!.Invoke(vm, [target, "fixture operation completed", ct])!;
    private static object? GetField(object owner, string name) => owner.GetType().GetField(name, Hidden)!.GetValue(owner);
    private static void SetField(object owner, string name, object value) => owner.GetType().GetField(name, Hidden)!.SetValue(owner, value);
    private static void Wait(Task task)
    {
        var timer = Stopwatch.StartNew();
        while (!task.IsCompleted && timer.Elapsed < TimeSpan.FromSeconds(10))
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Yield();
        }
        if (!task.IsCompleted) throw new TimeoutException("Workflow fixture continuation did not complete");
        task.GetAwaiter().GetResult();
    }

    private sealed class FakeRunner(Func<EnvironmentCommand, int, CancellationToken, EnvironmentCommandResult> result) : IEnvironmentCommandRunner
    {
        public List<EnvironmentCommand> Commands { get; } = [];
        public Task<EnvironmentCommandResult> RunAsync(EnvironmentCommand command, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            return Task.FromResult(result(command, Commands.Count, cancellationToken));
        }
    }
}
