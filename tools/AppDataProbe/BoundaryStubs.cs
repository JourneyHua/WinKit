// Source-linked production services exercise real parsing and cache logic.
// These fail-closed external boundaries are never used for system changes.
using WinKit.Core;

namespace WinKit.Core
{
    public sealed class ChangeJournal
    {
        public void Record(string description, IEnumerable<(HiveKind Hive, string SubKey)> tracked, Action change,
            IEnumerable<string>? trackedFiles = null, Action? validateBeforeWrite = null)
            => throw new InvalidOperationException("Registry mutation is forbidden in AppDataProbe.");
    }
    public static class SnapshotEngine
    {
        public sealed record FixtureSnapshot(bool Existed);
        public static FixtureSnapshot Capture(HiveKind hive, string subKey, int budget)
            => throw new InvalidOperationException("Registry snapshot reads are forbidden in AppDataProbe.");
        public static void Validate(object snapshot)
            => throw new InvalidOperationException("Registry snapshot validation is forbidden in AppDataProbe.");
    }
    public static class Native
    {
        public static string ResolveIndirectString(string value) => value.StartsWith('@') ? "" : value;
        public static void NotifyAssociationsChanged() => throw new InvalidOperationException("Shell mutation is forbidden.");
        public static bool OpenPath(string value, string? arguments = null) => throw new InvalidOperationException("Launching is forbidden.");
    }
    public static class Shortcuts
    {
        public static string ResolveLinkTarget(string value) => throw new InvalidOperationException("Shortcut COM access is forbidden.");
        public static string Expand(string value) => Environment.ExpandEnvironmentVariables(value);
    }
}
namespace WinKit.Services
{
    public static class ContextMenuService
    {
        public static bool IsBlocked(string clsid) => throw new InvalidOperationException("Registry inspection is forbidden.");
        public static string? ExtractExecutable(string? command)
        {
            if (string.IsNullOrWhiteSpace(command)) return null;
            var text = command.Trim();
            if (text.StartsWith('"'))
            {
                var end = text.IndexOf('"', 1);
                return end > 0 ? text[1..end] : null;
            }
            var comma = text.IndexOf(',');
            return comma >= 0 ? text[..comma] : text;
        }
    }
    public static class ThisPcService
    {
        public static string FormatSize(long bytes) => bytes.ToString();
    }
}
