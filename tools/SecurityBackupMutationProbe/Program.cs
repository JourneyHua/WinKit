using System.Reflection;
using System.Windows;
using WinKit.Core;
using WinKit.Services;
using WinKit.ViewModels;

internal static class Program
{
    private static int _checks;
    private static readonly BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private sealed class Host
    {
        public bool Allowed = true, Busy;
        public readonly List<bool> Changes = [];
        public void SetBusy(bool value) { Busy = value; Changes.Add(value); }
        public bool CanWrite() => Allowed && !Busy;
    }
    private static void Check(bool condition, string text)
    { if (!condition) throw new Exception(text); _checks++; Console.WriteLine("PASS " + text); }
    private static object? Call(object owner, string name, params object[] args)
        => owner.GetType().GetMethod(name, Hidden)!.Invoke(owner, args);
    private static void Set(object owner, string name, object? value)
        => owner.GetType().GetField(name, Hidden)!.SetValue(owner, value);
    private static bool BackupBusy(BackupViewModel vm) => (bool)typeof(BackupViewModel).GetField("_isBusy", Hidden)!.GetValue(vm)!;
    private static async Task Until(Func<bool> done)
    { for (var i = 0; i < 2000 && !done(); i++) await Task.Delay(1); if (!done()) throw new TimeoutException("Fixture did not finish"); }
    private static async Task<(SecurityActionsViewModel Vm, RemediationService Service, Host Host)> Security()
    {
        var service = new RemediationService(); var host = new Host();
        var vm = new SecurityActionsViewModel(_ => { }, host.SetBusy, service);
        await Until(() => !vm.IsBusy); MutationGuard.Attach(vm, host.CanWrite);
        Call(vm, "ShowPlan", new RemediationPlan()); return (vm, service, host);
    }
    private static Task Execute(SecurityActionsViewModel vm) => (Task)Call(vm, "ExecuteAsync")!;
    private static Task Run(SecurityActionsViewModel vm, Func<CancellationToken, Task> work, bool write)
        => (Task)Call(vm, "RunAsync", work, write)!;

    private static async Task<int> Main()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "WinKit-SecurityBackup-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        try
        {
            Check(MutationGuard.CanWrite(new object()), "Unattached independent owner is permitted");
            await SecurityChecks(); await BackupChecks(root);
            Console.WriteLine($"PASS: {_checks} source-linked security/backup checks; real registry, process, UAC and recovery operations: 0.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally
        {
            // Only the unique, absolute fixture directory created above may be removed.
            if (Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)
                && Path.GetFileName(root).StartsWith("WinKit-SecurityBackup-", StringComparison.Ordinal)) Directory.Delete(root, true);
        }
    }
    private static async Task SecurityChecks()
    {
        var (vm, service, host) = await Security();
        host.Allowed = false; var dialogs = MessageBox.Calls;
        await Execute(vm);
        Check(MessageBox.Calls == dialogs && service.ExecuteCalls == 0 && host.Changes.Count == 0, "Security blocked entry never confirms or acquires global busy");
        var reads = 0;
        await Run(vm, _ => { reads++; return Task.CompletedTask; }, false);
        Check(reads == 1 && !vm.IsBusy && host.Changes.Count == 0, "Security read work remains available while host forbids writes");
        await Run(vm, _ => { service.ExecuteCalls++; return Task.CompletedTask; }, true);
        Check(service.ExecuteCalls == 0 && !vm.IsBusy, "Security direct write runner rechecks host policy");
        host.Allowed = true;
        MessageBox.Response = () => { host.Busy = true; return MessageBoxResult.OK; };
        await Execute(vm);
        Check(service.ExecuteCalls == 0 && host.Changes.Count == 0, "Security host busy acquired during confirmation refuses execution");
        host.Busy = false; MessageBox.Response = () => { vm.SourceIp = "changed"; return MessageBoxResult.OK; };
        await Execute(vm);
        Check(service.ExecuteCalls == 0 && !vm.IsBusy, "Security invalidated plan during confirmation cannot execute stale target");
        Call(vm, "ShowPlan", new RemediationPlan()); MessageBox.Response = () => MessageBoxResult.Cancel;
        await Execute(vm);
        Check(service.ExecuteCalls == 0 && host.Changes.Count == 0, "Security cancellation leaves global state untouched");
        MessageBox.Response = () => MessageBoxResult.OK;
        service.ExecuteWork = () => { Check(host.Busy && vm.IsBusy, "Security owns local and global busy before service action"); return Task.CompletedTask; };
        await Execute(vm);
        Check(service.ExecuteCalls == 1 && !host.Busy && !vm.IsBusy && host.Changes.SequenceEqual(new[] { true, false }), "Security successful execution releases busy exactly once");
        foreach (var cancel in new[] { false, true })
        {
            host.Changes.Clear();
            await Run(vm, _ => throw (cancel ? new OperationCanceledException() : new IOException("fixture")), true);
            Check(!host.Busy && !vm.IsBusy && host.Changes.SequenceEqual(new[] { true, false }), cancel ? "Security cancellation releases global busy" : "Security service failure releases global busy");
        }
        host.Changes.Clear(); host.Allowed = true;
        var flip = 0; MutationGuard.Attach(vm, () => ++flip == 1);
        Call(vm, "ShowPlan", new RemediationPlan()); dialogs = MessageBox.Calls;
        await Execute(vm);
        Check(MessageBox.Calls == dialogs + 1 && host.Changes.Count == 0 && service.ExecuteCalls == 1, "Security rechecks policy after modal independently of initial command admission");
        vm.Dispose();

        var elevated = await Security();
        var requests = 0;
        elevated.Vm.ElevationRequested += () => requests++;
        var beforeDialogs = MessageBox.Calls;
        Call(elevated.Vm, "RequestElevation");
        Check(requests == 1 && MessageBox.Calls == beforeDialogs && elevated.Host.Changes.Count == 0, "Elevation delegates once to the unified window entry without its own modal or launcher");
        elevated.Host.Busy = true;
        Call(elevated.Vm, "RequestElevation");
        Check(requests == 1, "Elevation refuses host busy before raising the shared request");
        elevated.Vm.Dispose();
    }
    private static async Task BackupChecks(string root)
    {
        var host = new Host(); var journal = new ChangeJournal { StorageDirectory = root };
        var vm = new BackupViewModel(journal, _ => { }, host.SetBusy, () => host.Busy);
        MutationGuard.Attach(vm, host.CanWrite);
        var path = Path.Combine(root, "fixture.json"); File.WriteAllText(path, "{}");
        var row = new BackupRow { FilePath = path, Title = "fixture", IsAvailable = true }; vm.Backups.Add(row);
        void Preview(bool admin = false) { Set(vm, "_previewRow", row); Set(vm, "_preview", new BackupPreview("fixture", "fixture", "fixture-hash", admin)); }
        host.Busy = true;
        Check(vm.RefreshCommand.CanExecute(null) && vm.ViewDetailCommand.CanExecute(row) && vm.RestoreCommand.CanExecute(row), "Backup read and preview commands remain available during unrelated host busy");
        Check(!vm.DeleteBackupCommand.CanExecute(row) && !vm.RollbackSessionCommand.CanExecute(null), "Backup write commands are unavailable during unrelated host busy");
        vm.ViewDetailCommand.Execute(row); await Until(() => !BackupBusy(vm));
        Check(journal.PreviewCalls == 1 && vm.HasPreview && !vm.ConfirmRestoreCommand.CanExecute(null), "Backup preview actually loads while write confirmation remains disabled");
        vm.RefreshCommand.Execute(null); await Until(() => !BackupBusy(vm));
        Check(journal.ListCalls == 1 && host.Changes.Count == 0, "Backup refresh does not acquire global write busy");
        host.Busy = false; Preview();
        MessageBox.Response = () => { host.Busy = true; return MessageBoxResult.OK; };
        vm.DeleteBackupCommand.Execute(row);
        Check(File.Exists(path) && host.Changes.Count == 0, "Backup delete rechecks host state after confirmation and preserves file");
        host.Busy = false; vm.RollbackSessionCommand.Execute(null);
        Check(journal.RollbackCalls == 0 && host.Changes.Count == 0, "Backup rollback rechecks host state after confirmation");
        host.Busy = false; Preview(true);
        Native.AdminCheck = () => { host.Allowed = false; return null; };
        vm.ConfirmRestoreCommand.Execute(null);
        Check(journal.RestoreCalls == 0 && host.Changes.Count == 0, "Backup restore rechecks write policy after administrator preflight");
        host.Allowed = true; Native.AdminCheck = () => null; Preview();
        journal.RestoreWork = () => Check(host.Busy && BackupBusy(vm), "Backup owns local/global busy before restore engine");
        vm.ConfirmRestoreCommand.Execute(null); await Until(() => !BackupBusy(vm));
        Check(journal.RestoreCalls == 1 && !host.Busy && host.Changes.SequenceEqual(new[] { true, false }) && !vm.HasPreview, "Backup restore preserves preview hash and releases busy");
        host.Changes.Clear(); Preview(); journal.RestoreWork = () => throw new IOException("fixture restore failure");
        vm.ConfirmRestoreCommand.Execute(null); await Until(() => !BackupBusy(vm));
        Check(vm.HasError && vm.HasPreview && !host.Busy && host.Changes.SequenceEqual(new[] { true, false }), "Backup failed restore retains preview and releases busy");
        host.Changes.Clear(); journal.RollbackWork = () => Check(host.Busy && BackupBusy(vm), "Backup owns local/global busy before rollback engine");
        MessageBox.Response = () => MessageBoxResult.OK;
        vm.RollbackSessionCommand.Execute(null); await Until(() => !BackupBusy(vm));
        Check(journal.RollbackCalls == 1 && !host.Busy && host.Changes.SequenceEqual(new[] { true, false }), "Backup rollback success releases busy");
        host.Changes.Clear(); journal.RollbackWork = () => throw new OperationCanceledException("fixture canceled");
        vm.RollbackSessionCommand.Execute(null); await Until(() => !BackupBusy(vm));
        Check(vm.HasError && !host.Busy && host.Changes.SequenceEqual(new[] { true, false }), "Backup rollback failure releases busy");
        host.Changes.Clear(); MessageBox.Response = () => MessageBoxResult.Cancel;
        vm.DeleteBackupCommand.Execute(row);
        Check(File.Exists(path) && host.Changes.Count == 0, "Backup canceled delete keeps fixture file and does not acquire busy");
        MessageBox.Response = () => MessageBoxResult.OK;
        vm.Backups.Add(row); // The fake refresh above emptied the list; re-add so the removal is observable.
        vm.DeleteBackupCommand.Execute(row);
        Check(!File.Exists(path) && !vm.Backups.Contains(row) && !host.Busy && !BackupBusy(vm) && host.Changes.SequenceEqual(new[] { true, false }), "Backup deletes only fixture file inside complete global busy lifecycle");
        vm.OnDeactivated();
        var previousLists = journal.ListCalls;
        journal.RaiseChanged();
        Check(journal.ListCalls == previousLists, "Backup hidden journal changes defer listing I/O");
        vm.OnActivated(); await Until(() => !BackupBusy(vm));
        Check(journal.ListCalls == previousLists + 1, "Backup activation reads deferred metadata once");
        Check(!vm.ViewDetailCommand.CanExecute(new BackupRow { FilePath = path, IsAvailable = false }), "Backup cached unavailable rows disable preview without filesystem polling");
        journal.IsOperationActive = true;
        Check(!vm.RefreshCommand.CanExecute(null) && !vm.RollbackSessionCommand.CanExecute(null), "Backup still blocks conflicting reads and writes during journal operation");
    }
}
