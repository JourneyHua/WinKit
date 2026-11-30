// Compile-only dependencies: fixture probes never enumerate or terminate host processes,
// open Explorer, use the clipboard, or instantiate a view.
namespace WinKit.ViewModels
{
    public interface IModule { void Refresh(); }
}

namespace WinKit.Core
{
    public static class Native
    {
        public static bool RevealInExplorer(string path)
            => throw new InvalidOperationException("Host actions are forbidden in ProcessProbe.");
    }
}

namespace WinKit.Services
{
    public static class ThisPcService
    {
        public static string FormatSize(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double value = bytes;
            var unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }
            return $"{value:0.#} {units[unit]}";
        }
    }
}
