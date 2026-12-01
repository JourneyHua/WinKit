using System.Diagnostics;
using System.IO;
using WinKit.Core;

namespace WinKit.Services;

public sealed class StubbornGroup
{
    public string DisplayName { get; init; } = "";
    public List<(HiveKind Hive, string SubKey)> Entries { get; init; } = new();
    public List<string> Guids { get; init; } = new();
    public string OwnerFolder { get; init; } = "";
    public List<string> Processes { get; set; } = new();
    public IReadOnlyDictionary<string, ProcessTargetIdentity> ProcessIdentities { get; internal set; }
        = new Dictionary<string, ProcessTargetIdentity>(StringComparer.OrdinalIgnoreCase);

    public int GuidCount => Guids.Count;
    public string GuidListText => string.Join("、", Guids);
    public string ProcessText => Processes.Count == 0 ? "未发现" : string.Join("、", Processes);
}

/// <summary>
/// 处理“会自我重建”的导航栏/此电脑节点（典型是 WPS 云盘）。
/// 这类软件每次运行都换一个新 GUID 重新注册，按单个 GUID 隐藏永远追不上，
/// 所以按显示名归族，一次清掉全部，并能定位正在重建它的进程。
/// </summary>
public sealed class StubbornNodeService
{
    private const string NameSpaceHklm = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace";
    private const string NameSpaceHkcu = @"Software\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace";

    private static readonly string[] PinValueNames =
    {
        "System.IsPinnedToNameSpaceTree",
        "System.IsPinnedToNamespaceTree"
    };

    private readonly ChangeJournal _journal;

    public StubbornNodeService(ChangeJournal journal) => _journal = journal;

    public List<StubbornGroup> Load()
    {
        var byName = new Dictionary<string, StubbornGroup>(StringComparer.OrdinalIgnoreCase);

        foreach (var hive in new[] { HiveKind.LocalMachine, HiveKind.CurrentUser })
        {
            foreach (var clsid in Reg.SubKeyNames(RegPath.Of(hive, @"Software\Classes\CLSID")))
            {
                if (!clsid.StartsWith('{')) continue;

                var path = RegPath.Of(hive, $@"Software\Classes\CLSID\{clsid}");
                using var key = Reg.Open(path, false);
                if (key is null) continue;

                var valueNames = key.GetValueNames();
                var hasPin = PinValueNames.Any(n =>
                    valueNames.Any(v => v.Equals(n, StringComparison.OrdinalIgnoreCase)));
                if (!hasPin) continue;

                var name = ContextMenuService.ResolveClsidName(clsid);
                if (string.IsNullOrWhiteSpace(name)) continue;

                var owner = ResolveOwnerFolder(hive, clsid);
                Add(hive, path.SubKey, clsid, name!, owner);
            }

            var nsRoot = hive == HiveKind.LocalMachine ? NameSpaceHklm : NameSpaceHkcu;
            foreach (var clsid in Reg.SubKeyNames(RegPath.Of(hive, nsRoot)))
            {
                if (!clsid.StartsWith('{')) continue;

                var nsPath = RegPath.Of(hive, $@"{nsRoot}\{clsid}");

                // 命名空间项的显示名就在自己的默认值上，CLSID 键可能根本不存在
                var name = Reg.GetString(nsPath)
                           ?? ContextMenuService.ResolveClsidName(clsid);
                if (string.IsNullOrWhiteSpace(name))
                    name = ContextMenuService.ResolveShellName(nsPath, "");
                if (string.IsNullOrWhiteSpace(name)) continue;

                var owner = ResolveOwnerFolder(hive, clsid);
                Add(hive, nsPath.SubKey, clsid, name!, owner);
            }
        }

        void Add(HiveKind hive, string subKey, string clsid, string name, string owner)
        {
            if (!byName.TryGetValue(name, out var group))
            {
                group = new StubbornGroup
                {
                    DisplayName = name,
                    Entries = new List<(HiveKind, string)>(),
                    Guids = new List<string>(),
                    OwnerFolder = owner
                };
                byName[name] = group;
            }

            group.Entries.Add((hive, subKey));
            if (!group.Guids.Contains(clsid, StringComparer.OrdinalIgnoreCase))
                group.Guids.Add(clsid);
        }

        // 只有“同一名字出现多个 GUID”才说明它在自我重建
        var result = byName.Values.Where(g => g.Guids.Count >= 2).ToList();

        // 一轮刷新只取一次进程路径；无可匹配目录时连快照也不取。
        var processes = result.Any(g => !string.IsNullOrWhiteSpace(g.OwnerFolder))
            ? ReadProcessSnapshot()
            : [];
        var labels = processes.Select(p => (p.Path, p.Label)).ToList();
        foreach (var group in result)
        {
            group.Processes = FindProcesses(group.OwnerFolder, labels);
            group.ProcessIdentities = processes.Where(p => group.Processes.Contains(p.Label, StringComparer.OrdinalIgnoreCase))
                .ToDictionary(p => p.Label, p => p.Identity, StringComparer.OrdinalIgnoreCase);
        }

        return result.OrderByDescending(g => g.GuidCount).ToList();
    }

    private static string ResolveOwnerFolder(HiveKind hive, string clsid)
    {
        foreach (var server in new[] { "DefaultIcon", "InprocServer32", "LocalServer32" })
        {
            var raw = Reg.GetString(RegPath.Of(hive, $@"Software\Classes\CLSID\{clsid}\{server}"));
            if (string.IsNullOrWhiteSpace(raw)) continue;

            var path = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
            if (path.Contains(',')) path = path.Split(',')[0].Trim(); // "dll,57"

            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir)) return dir!;
            }
            catch (Exception)
            {
                // 忽略非法路径
            }
        }

        return "";
    }

    private static List<(string Path, string Label, ProcessTargetIdentity Identity)> ReadProcessSnapshot()
    {
        var result = new List<(string, string, ProcessTargetIdentity)>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                var identity = ProcessTargetIdentity.Capture(process);
                if (identity.IsKnown && !string.IsNullOrWhiteSpace(identity.ExecutablePath))
                    result.Add((identity.ExecutablePath, $"{process.ProcessName}.exe ({process.Id})", identity));
            }
            catch (Exception)
            {
                // 受保护进程读不到路径，跳过。
            }
            finally { process.Dispose(); }
        }
        return result;
    }

    private static List<string> FindProcesses(string folder, IReadOnlyList<(string Path, string Label)> processes)
    {
        if (string.IsNullOrWhiteSpace(folder)) return [];
        var root = folder.TrimEnd('\\') + "\\";
        // 目录边界避免 C:\App 误命中 C:\AppOther；后台服务排在主程序前。
        return processes.Where(p => p.Path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Label).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(n => n.Contains("cloudsvr", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(n => n.Contains("svr", StringComparison.OrdinalIgnoreCase))
            .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }


    /// <summary>只结束本次查询快照中选中的实例，不解析显示标签中的 PID。</summary>
    public (bool Ok, string Message) StopProcess(StubbornGroup group, string label)
    {
        if (!group.Processes.Contains(label, StringComparer.OrdinalIgnoreCase)
            || !group.ProcessIdentities.TryGetValue(label, out var identity)
            || string.IsNullOrWhiteSpace(group.OwnerFolder)
            || !identity.ExecutablePath.StartsWith(group.OwnerFolder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
            return (false, "无法确认该进程的查询身份，请刷新查询后重试");
        return ProcessService.TerminateProcess(identity);
    }

    /// <summary>把这个名字下所有 GUID 的注册项一次清掉。</summary>
    public void Purge(StubbornGroup group)
    {
        if (group.Entries.Count == 0) return;

        _journal.Record($"彻底清理顽固节点：{group.DisplayName}（{group.GuidCount} 个 GUID）",
            group.Entries.ToArray(),
            () =>
            {
                foreach (var (hive, subKey) in group.Entries)
                    Reg.DeleteTreeOrThrow(RegPath.Of(hive, subKey));
            });

        Native.NotifyAssociationsChanged();
    }

    /// <summary>只结束扫描时已记录的实例；执行时不扩展到同目录中新出现的进程。</summary>
    public int StopProcesses(StubbornGroup group)
        => group.Processes.Distinct(StringComparer.OrdinalIgnoreCase).Count(label => StopProcess(group, label).Ok);
}
