// Actual VM and guard sources are linked. All external boundaries below are deterministic fakes.
// No WPF window, registry, administrator launcher, process runner or recovery engine is used.
namespace System.Windows
{
    public enum MessageBoxButton { OKCancel }
    public enum MessageBoxImage { Warning, Information }
    public enum MessageBoxResult { OK, Cancel }
    public static class MessageBox
    {
        public static Func<MessageBoxResult> Response = () => MessageBoxResult.Cancel;
        public static int Calls;
        public static MessageBoxResult Show(object? owner, string text, string title, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult)
        { Calls++; if (defaultResult != MessageBoxResult.Cancel) throw new Exception("Unsafe default confirmation"); return Response(); }
        public static MessageBoxResult Show(string text, string title, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult) => Show(null, text, title, buttons, image, defaultResult);
        public static MessageBoxResult Show(string text, string title, MessageBoxButton buttons, MessageBoxImage image) => Show(null, text, title, buttons, image, MessageBoxResult.Cancel);
    }
    public sealed class Application
    {
        public static Application? Current => null;
        public FakeDispatcher Dispatcher => new();
        public object? MainWindow => null;
    }
    public sealed class FakeDispatcher
    {
        public bool CheckAccess() => true;
        public void BeginInvoke(Action action) => action();
    }
}
namespace System.Windows.Input
{
    public static class CommandManager
    {
        public static event EventHandler? RequerySuggested;
        public static void InvalidateRequerySuggested() => RequerySuggested?.Invoke(null, EventArgs.Empty);
    }
}
namespace WinKit.ViewModels
{
    public interface IModule { void Refresh(); }
    public interface IModuleActivation : IModule { void OnActivated(); void OnDeactivated(); }
}
namespace WinKit.Core
{
    public sealed record BackupListing(IReadOnlyList<FileInfo> Files, IReadOnlyList<string> Errors);
    public sealed record BackupPreview(string Title, string TargetsText, string ContentHash, bool RequiresElevation);
    public sealed record JournalRestoreResult(bool Succeeded, string Message);
    public sealed class OperationSnapshot
    {
        public string Title { get; set; } = "fixture";
        public int KeyCount { get; set; }
        public List<object> Files { get; set; } = [];
        public List<object> Keys { get; set; } = [];
    }
    public sealed class ChangeJournal
    {
        public bool IsOperationActive { get; set; }
        public bool CanUndo { get; set; } = true;
        public int SessionCount => 1;
        public string StorageDirectory { get; init; } = "";
        public event Action<string>? Changed;
        public void RaiseChanged() => Changed?.Invoke("fixture journal changed");
        public event Action? OperationStateChanged { add { } remove { } }
        public int RestoreCalls, RollbackCalls, PreviewCalls, ListCalls;
        public Action? RestoreWork, RollbackWork;
        public BackupListing ListBackupsWithStatus() { ListCalls++; return new([], []); }
        public BackupPreview PreviewBackup(string path) { PreviewCalls++; return new("fixture", "fixture only", "fixture-hash", false); }
        public void RestoreBackup(string path, string hash)
        { if (hash != "fixture-hash") throw new Exception("Preview hash was not preserved"); RestoreCalls++; RestoreWork?.Invoke(); }
        public JournalRestoreResult RollbackSessionResult() { RollbackCalls++; RollbackWork?.Invoke(); return new(true, "fixture rolled back"); }
    }
    public static class Native
    {
        public static Func<string?> AdminCheck = () => null;
        public static string? RequireAdmin(string description) => AdminCheck();
        public static bool OpenPath(string path) => throw new InvalidOperationException("Launching is forbidden in this fixture.");
    }
}
namespace WinKit.Services
{
    public sealed class RemediationPlan
    {
        public bool CanExecute { get; init; } = true;
        public bool IsRecovery { get; init; }
        public string PreviewText => "fixture preview";
    }
    public sealed class RemediationRecoveryRecord { public bool CanRecover => true; }
    public sealed record RemediationResult(string Message, string? RecordId = null);
    public sealed record RemediationRecoveryRead(IReadOnlyList<RemediationRecoveryRecord> Records) { public string Summary => "fixture records"; }
    public sealed class RemediationService
    {
        public bool IsAdministrator => false;
        public int ExecuteCalls;
        public Func<Task>? ExecuteWork;
        public RemediationRecoveryRead LoadRecoveryReport() => new([]);
        public Task<RemediationPlan> PreviewIpBlockAsync(string ip, TimeSpan duration, string[] sources, CancellationToken ct) => Task.FromResult(new RemediationPlan());
        public Task<RemediationPlan> PreviewServiceAsync(string name, bool restart, CancellationToken ct) => Task.FromResult(new RemediationPlan());
        public Task<RemediationPlan> PreviewFrpAsync(string path, int pid, string tunnel, CancellationToken ct) => Task.FromResult(new RemediationPlan());
        public Task<RemediationPlan> PreviewRecoveryAsync(RemediationRecoveryRecord record, CancellationToken ct) => Task.FromResult(new RemediationPlan { IsRecovery = true });
        public async Task<RemediationResult> ExecuteAsync(RemediationPlan plan, bool confirmed, CancellationToken ct)
        { if (!confirmed) throw new Exception("No confirmation"); ExecuteCalls++; if (ExecuteWork is not null) await ExecuteWork(); return new("fixture complete"); }
        public Task<RemediationResult> ExecuteRecoveryAsync(RemediationPlan plan, bool confirmed, CancellationToken ct) => ExecuteAsync(plan, confirmed, ct);
    }
    public static class ThisPcService { public static string FormatSize(long value) => value.ToString(); }
}
