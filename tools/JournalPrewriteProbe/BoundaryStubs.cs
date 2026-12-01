// Entire registry boundary is in memory. This project never links the OS Registry.cs.
using Microsoft.Win32;
namespace WinKit.Core;
public enum HiveKind { CurrentUser, LocalMachine }
public enum RegViewKind { Default, X64, X86 }
public readonly record struct RegPath(HiveKind Hive, string SubKey, RegViewKind View = RegViewKind.Default)
{
    public string DisplayPath => $"{Hive}\\{SubKey} ({View})";
    public static RegPath Of(HiveKind hive, string subKey) => new(hive, subKey);
}
public static class Reg
{
    public enum OpenStatus { Ok, NotFound, Denied }
    internal sealed record Value(RegistryValueKind Kind, object Data);
    internal static readonly Dictionary<RegPath, Dictionary<string, Value>> Nodes = [];
    public static int Writes, RestoreCreates, ChildEnumerations;
    public static void Reset()
    {
        Nodes.Clear(); Writes = 0; RestoreCreates = 0; ChildEnumerations = 0;
    }
    public static void ExternalSet(RegPath path, string value)
    {
        if (!Nodes.TryGetValue(path, out var values)) Nodes[path] = values = new(StringComparer.OrdinalIgnoreCase);
        values["Command"] = new(RegistryValueKind.String, value);
    }
    public static string? Read(RegPath path) => Nodes.TryGetValue(path, out var values)
        && values.TryGetValue("Command", out var value) ? value.Data.ToString() : null;
    public static (MemoryKey? Key, OpenStatus Status) TryOpen(RegPath path, bool writable)
    {
        if (writable) throw new InvalidOperationException("Snapshot reads must remain readonly.");
        return Nodes.ContainsKey(path) ? (new MemoryKey(path), OpenStatus.Ok) : (null, OpenStatus.NotFound);
    }
    public static MemoryKey Create(RegPath path)
    {
        RestoreCreates++; Writes++;
        if (!Nodes.ContainsKey(path)) Nodes[path] = new(StringComparer.OrdinalIgnoreCase);
        return new(path);
    }
    public static bool DeleteTree(RegPath path)
    {
        Writes++;
        foreach (var key in Nodes.Keys.Where(k => k.Hive == path.Hive && k.View == path.View
            && (k.SubKey == path.SubKey || k.SubKey.StartsWith(path.SubKey + "\\", StringComparison.OrdinalIgnoreCase))).ToArray())
            Nodes.Remove(key);
        return true;
    }
    public sealed class MemoryKey(RegPath path) : IDisposable
    {
        private Dictionary<string, Value> Values => Nodes[path];
        public string[] GetValueNames() => Values.Keys.ToArray();
        public RegistryValueKind GetValueKind(string name) => Values[name].Kind;
        public object? GetValue(string name, object? fallback, RegistryValueOptions options)
            => Values.TryGetValue(name, out var value) ? value.Data : fallback;
        public string[] GetSubKeyNames()
        {
            ChildEnumerations++;
            return Nodes.Keys
                .Where(k => k.Hive == path.Hive && k.View == path.View && k.SubKey.StartsWith(path.SubKey + "\\", StringComparison.OrdinalIgnoreCase))
                .Select(k => k.SubKey[(path.SubKey.Length + 1)..].Split('\\')[0]).Distinct().ToArray();
        }
        public void SetValue(string name, object value, RegistryValueKind kind) { Writes++; Values[name] = new(kind, value); }
        public void DeleteValue(string name, bool throwOnMissingValue) { Writes++; Values.Remove(name); }
        public void DeleteSubKeyTree(string name, bool throwOnMissingSubKey) => DeleteTree(path with { SubKey = path.SubKey + "\\" + name });
        public void Dispose() { }
    }
}
