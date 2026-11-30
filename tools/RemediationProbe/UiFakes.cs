// Probe-only UI surface: no WPF project/framework, dispatcher, dialog or host process is started.
namespace System.Windows
{
    public enum MessageBoxButton { OKCancel }
    public enum MessageBoxImage { Warning, Information }
    public enum MessageBoxResult { None, OK, Cancel }
    public static class MessageBox
    {
        public static MessageBoxResult Result = MessageBoxResult.Cancel;
        public static MessageBoxResult DefaultResult;
        public static int Calls;
        public static MessageBoxResult Show(string text, string caption, MessageBoxButton button, MessageBoxImage image, MessageBoxResult defaultResult)
        {
            Calls++; DefaultResult = defaultResult;
            return Result;
        }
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
}
