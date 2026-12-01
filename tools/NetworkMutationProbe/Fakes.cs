// Deliberately no WPF, process launcher, network stack, or registry dependency.
namespace System.Windows
{
    public sealed class Application
    {
        public static Application? Current { get; set; }
        public object? MainWindow { get; set; }
    }
    public enum MessageBoxButton { OKCancel }
    public enum MessageBoxImage { Warning }
    public enum MessageBoxResult { OK, Cancel }
    public static class MessageBox
    {
        public static int Calls;
        public static Func<MessageBoxResult> Confirm = () => MessageBoxResult.OK;
        public static MessageBoxResult Show(object owner, string message, string title, MessageBoxButton buttons,
            MessageBoxImage image, MessageBoxResult defaultResult) => Show(message, title, buttons, image, defaultResult);
        public static MessageBoxResult Show(string message, string title, MessageBoxButton buttons,
            MessageBoxImage image, MessageBoxResult defaultResult)
        {
            Calls++;
            if (defaultResult != MessageBoxResult.Cancel) throw new Exception("Unsafe confirmation default");
            return Confirm();
        }
    }
    public static class Clipboard { public static string Text = ""; public static void SetText(string text) => Text = text; }
}
namespace System.Windows.Input
{
    public static class CommandManager
    {
        public static event EventHandler? RequerySuggested;
        public static void InvalidateRequerySuggested() => RequerySuggested?.Invoke(null, EventArgs.Empty);
    }
}
namespace WinKit.Core
{
    public static class Native
    {
        public static readonly List<string> Opened = [];
        // Mirrors the product contract (Core/Native.cs OpenPath returns whether the shell accepted the target).
        public static string? LastArguments;
        public static bool OpenResult = true;
        public static bool OpenPath(string path, string? arguments = null) { Opened.Add(path); LastArguments = arguments; return OpenResult; }
    }
}
namespace WinKit.ViewModels { public interface IModule { void Refresh(); } }
namespace WinKit.Services
{
    public sealed class NetworkAdapterInfo
    {
        public bool IsUp { get; init; }
        public string Name { get; init; } = "fixture";
        public string GatewayText { get; init; } = "";
        public string DnsText { get; init; } = "fixture DNS";
    }
    public sealed class PingResult { public int Received { get; init; } = 1; }
    public sealed class TcpResult { public bool Ok { get; init; } = true; }
    public sealed class DnsResult { public bool Ok { get; init; } = true; public long ElapsedMs { get; init; } }
    public sealed class WifiInfo { public string State { get; init; } = ""; }
    public sealed class ProxyInfo { }
    public sealed class NetworkDiagnosticService
    {
        public static int RepairCalls;
        public static int ReadCalls;
        public static Func<List<NetworkAdapterInfo>> ReadAdapters = () => [new() { IsUp = true }];
        public static Func<string, string[], Task<(bool, string)>> Repair = (_, _) => throw new Exception("Unexpected repair");
        public List<NetworkAdapterInfo> LoadAdapters() { Interlocked.Increment(ref ReadCalls); return ReadAdapters(); }
        public WifiInfo LoadWifi() => new();
        public ProxyInfo LoadProxy() => new();
        public Task<List<PingResult>> PingAsync(IEnumerable<(string Label, string Host)> targets) => Task.FromResult<List<PingResult>>([new()]);
        public Task<List<TcpResult>> TcpCheckAsync(IEnumerable<(string Label, string Host, int Port)> targets) => Task.FromResult<List<TcpResult>>([new()]);
        public Task<List<DnsResult>> DnsBenchmarkAsync(IEnumerable<string> domains) => Task.FromResult<List<DnsResult>>([new()]);
        public Task<(bool, string)> RunAsync(string fileName, params string[] args)
        {
            RepairCalls++;
            return Repair(fileName, args);
        }
    }
}
