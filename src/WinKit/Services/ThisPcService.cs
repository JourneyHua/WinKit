using System.IO;
using System.Text.Json;
using WinKit.Core;

namespace WinKit.Services;

public sealed class ThisPcItem : ObservableObject
{
    private bool _isVisible = true;

    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public string Detail { get; init; } = "";
    public bool IsSystem { get; init; } = true;
    public bool CanToggle { get; init; } = true;
    public string Note { get; init; } = "";

    /// <summary>该项实际读写的注册表键（完整路径），供「复制注册表路径」使用。</summary>
    public string SourcePath { get; init; } = "";

    /// <summary>切换时要写 HKLM，需要管理员权限。</summary>
    public bool NeedsAdmin { get; init; }

    public bool IsVisible
    {
        get => _isVisible;
        set
        {
            if (value == _isVisible) return;
            _isVisible = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusText));
            VisibilityRequested?.Invoke(this, value);
        }
    }

    public Action<ThisPcItem, bool>? VisibilityRequested { get; set; }

    public string StatusText => IsVisible ? "显示中" : "已隐藏";
}

public sealed class ThisPcService
{
    private const string FolderDescriptions = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\FolderDescriptions";
    private const string NameSpaceHklm = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace";
    private const string NameSpaceHkcu = @"Software\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace";
    private const string PoliciesExplorer = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";

    private readonly ChangeJournal _journal;

    public ThisPcService(ChangeJournal journal) => _journal = journal;

    // 此电脑里的用户文件夹由 NameSpace 下的委托节点（Node）显示，节点指向 FolderDescriptions 里的“本地”已知文件夹（FolderId）。
    // 两处任一隐藏即不显示：节点的 HiddenByDefault=1（新版 Windows 11 默认如此）、目标文件夹的 ThisPCPolicy=Hide（Windows 10 起）。
    // 旧式委托节点（LegacyNode）指向旧 FOLDERID，Windows 用其 ThisPCPolicy=Hide 常驻隐藏，只从节点列表排除，不另给开关。
    private static readonly (string Title, string FolderId, string Node, string? LegacyNode)[] UserFolders =
    {
        ("3D 对象", "{31C0DD25-9439-4F12-BF41-7FF4EDA38722}", "{0DB7E03F-FC29-4DC6-9020-FF41B59E513A}", null),
        ("桌面", "{B4BFCC3A-DB2C-424C-B029-7FE99A87C641}", "{B4BFCC3A-DB2C-424C-B029-7FE99A87C641}", null),
        ("下载", "{7d83ee9b-2244-4e70-b1f5-5393042af1e4}", "{088e3905-0323-4b02-9826-5d99428e115f}", "{374DE290-123F-4565-9164-39C4925E467B}"),
        ("文档", "{f42ee2d3-909f-4907-8871-4c22fc0bf756}", "{d3162b92-9365-467a-956b-92703aca08af}", "{A8CDFF1C-4878-43be-B5FD-F8091C1C60D0}"),
        ("图片", "{0ddd015d-b06c-45d5-8c4c-f59713854639}", "{24ad3ad4-a569-4530-98e1-ab02f9417aa8}", "{3ADD1653-EB32-4cb0-BBD7-DFA0ABB5ACCA}"),
        ("音乐", "{a0c69a99-21c8-4671-8703-7934162fcf1d}", "{3dfdf296-dbec-4fb4-81d1-6a3438bcf4de}", "{1CF1260C-4DD0-4ebb-811F-33C572699FDE}"),
        ("视频", "{35286a68-3c57-41a1-bbb1-0eae73d76c95}", "{f86fa3ab-70d2-4fc7-9c99-fcbf05467f3a}", "{A0953C92-50DC-43bf-BE83-3742FED03C9C}")
    };

    public List<ThisPcItem> LoadFolders()
    {
        var list = new List<ThisPcItem>();

        foreach (var folder in UserFolders)
        {
            // 节点没注册（如 Windows 11 已去掉的 3D 对象）时此电脑本来就不会显示，不给无效开关
            var nodePath = RegPath.Hklm($@"{NameSpaceHklm}\{folder.Node}");
            if (!Reg.Exists(nodePath)) continue;

            var policy = Reg.GetString(RegPath.Hklm($@"{FolderDescriptions}\{folder.FolderId}\PropertyBag"), "ThisPCPolicy");
            var policyHidden = string.Equals(policy, "Hide", StringComparison.OrdinalIgnoreCase);
            var flagHidden = (Reg.GetInt(nodePath, "HiddenByDefault") ?? 0) == 1;

            list.Add(new ThisPcItem
            {
                Id = "folder:" + folder.FolderId,
                Title = folder.Title,
                Subtitle = "",
                Detail = nodePath.FullPath,
                SourcePath = nodePath.FullPath,
                IsVisible = !policyHidden && !flagHidden,
                CanToggle = true,
                NeedsAdmin = true,
                Note = policyHidden ? "通过 ThisPCPolicy=Hide 隐藏"
                    : flagHidden ? "Windows 默认隐藏（HiddenByDefault=1）"
                    : ""
            });
        }

        return list;
    }

    public void SetFolderVisible(string folderId, bool visible)
    {
        var index = Array.FindIndex(UserFolders, f => string.Equals(f.FolderId, folderId, StringComparison.OrdinalIgnoreCase));
        if (index < 0) throw new ArgumentException($"未知的用户文件夹：{folderId}", nameof(folderId));
        var folder = UserFolders[index];

        var policyKey = $@"{FolderDescriptions}\{folder.FolderId}\PropertyBag";
        var nodeKey = $@"{NameSpaceHklm}\{folder.Node}";
        var nodePath = RegPath.Hklm(nodeKey);

        // 两处写成同一状态：Windows 10 只认 ThisPCPolicy，新版 Windows 11 还看节点上的 HiddenByDefault（只改已有的值）
        _journal.Record($"{(visible ? "显示" : "隐藏")}此电脑文件夹：{folder.Title}", new[]
        {
            (HiveKind.LocalMachine, policyKey),
            (HiveKind.LocalMachine, nodeKey)
        }, () =>
        {
            Reg.SetString(RegPath.Hklm(policyKey), "ThisPCPolicy", visible ? "Show" : "Hide");
            if (Reg.HasValue(nodePath, "HiddenByDefault")) Reg.SetInt(nodePath, "HiddenByDefault", visible ? 0 : 1);
        });
        Native.NotifyAssociationsChanged();
    }

    private static readonly Dictionary<string, string> KnownNodeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["{21EC2020-3AEA-1069-A2DD-08002B30309D}"] = "控制面板",
        ["{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}"] = "网络",
        ["{59031a47-3f72-44a7-89c5-5595fe6b30ee}"] = "用户文件夹",
        ["{D20EA4E1-3957-11d2-A40B-0C5020524153}"] = "管理工具",
        ["{26EE0668-A00A-44D7-9371-BEB064C98683}"] = "控制面板",
        ["{645FF040-5081-101B-9F08-00AA002F954E}"] = "回收站",
        ["{031E4825-7B94-4dc3-B131-E946B44C8DD5}"] = "库",
        ["{B4BFCC3A-DB2C-424C-B029-7FE99A87C641}"] = "桌面",
        ["{374DE290-123F-4565-9164-39C4925E467B}"] = "下载",
        ["{FDD39AD0-238F-46AF-ADB4-6C85480369C7}"] = "文档",
        ["{33E28130-4E1E-4676-835A-98395C3BC3BB}"] = "图片",
        ["{4BD8D571-6D19-48D3-BE97-422220080E43}"] = "音乐",
        ["{18989B1D-99B5-455B-841C-AB7C74E4DDFC}"] = "视频",
        ["{088e3905-0323-4b02-9826-5d99428e115f}"] = "下载",
        ["{1CF1260C-4DD0-4ebb-811F-33C572699FDE}"] = "音乐",
        ["{24ad3ad4-a569-4530-98e1-ab02f9417aa8}"] = "图片",
        ["{3ADD1653-EB32-4cb0-BBD7-DFA0ABB5ACCA}"] = "图片",
        ["{3dfdf296-dbec-4fb4-81d1-6a3438bcf4de}"] = "音乐",
        ["{A0953C92-50DC-43bf-BE83-3742FED03C9C}"] = "视频",
        ["{A8CDFF1C-4878-43be-B5FD-F8091C1C60D0}"] = "文档",
        ["{d3162b92-9365-467a-956b-92703aca08af}"] = "文档",
        ["{f86fa3ab-70d2-4fc7-9c99-fcbf05467f3a}"] = "视频",
        ["{A8A4D9C4-2C3B-4C7E-A6BF-4D5B4A4A6A61}"] = "设备与打印机",
        ["{BB06C0E4-D293-4f75-8A90-CB05B6477EEE}"] = "系统信息"
    };

    // 用户文件夹的委托节点（含旧式节点）由上面的用户文件夹开关统一管理
    private static readonly HashSet<string> ManagedFolderNodes = new(
        UserFolders.SelectMany(f => f.LegacyNode is null ? new[] { f.Node } : new[] { f.Node, f.LegacyNode }),
        StringComparer.OrdinalIgnoreCase);

    public List<ThisPcItem> LoadNodes() => LoadNodes(LoadNodeBackups().Select(b => (b.Clsid, b.Hive)));

    internal List<ThisPcItem> LoadNodes(IEnumerable<(string Clsid, HiveKind Hive)> backups)
    {
        var list = new List<ThisPcItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var hive in new[] { HiveKind.LocalMachine, HiveKind.CurrentUser })
        {
            var root = hive == HiveKind.LocalMachine ? NameSpaceHklm : NameSpaceHkcu;
            foreach (var clsid in Reg.SubKeyNames(RegPath.Of(hive, root)))
            {
                // DelegateFolders 是内部容器，不是用户可感知的节点
                if (!clsid.StartsWith('{')) continue;

                if (!seen.Add(clsid)) continue;

                // 用户文件夹节点由上面的用户文件夹开关管理，不在这里重复出现，避免两套开关互相打架
                if (ManagedFolderNodes.Contains(clsid)) continue;

                var display = ResolveNodeName(clsid);

                // HiddenByDefault=1 的节点虽然注册着，但资源管理器默认不显示
                var hiddenByDefault = (Reg.GetInt(RegPath.Of(hive, $@"{root}\{clsid}"), "HiddenByDefault") ?? 0) == 1;
                list.Add(BuildNode(clsid, display, hive, !hiddenByDefault));
            }
        }

        // 之前被 WinKit 隐藏（键已删除）的节点也要列出来，否则用户永远没法在界面里恢复；
        // 旧版本删过的用户文件夹节点同样只剩这里能原样恢复，恢复后自动回到用户文件夹列表
        foreach (var backup in backups)
        {
            if (!seen.Add(backup.Clsid)) continue;

            var display = ResolveNodeName(backup.Clsid);

            list.Add(BuildNode(backup.Clsid, display, backup.Hive, false, hidden: true));
        }

        return list.OrderBy(i => i.IsSystem ? 1 : 0)
            .ThenBy(i => i.Title, StringComparer.CurrentCulture)
            .ToList();
    }

    private static string ResolveNodeName(string clsid)
    {
        if (KnownNodeNames.TryGetValue(clsid, out var known)) return known;
        return ContextMenuService.ResolveClsidName(clsid) ?? clsid;
    }

    // 网盘等第三方命名空间常把通用外壳宿主（shell32.dll / windows.storage.dll）登记为模块，
    // 所以模块在 Windows 目录下也不能据此判成系统节点。导航栏节点（NavPinnedService）共用这条规则。
    private static readonly HashSet<string> GenericShellHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "shell32.dll", "windows.storage.dll"
    };

    internal static bool IsWindowsComponentModule(string? module)
    {
        if (string.IsNullOrWhiteSpace(module)) return false;
        try
        {
            var path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(module.Trim().Trim('"')));
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd(Path.DirectorySeparatorChar);
            return windows.Length > 0 && path.StartsWith(windows + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && !GenericShellHosts.Contains(Path.GetFileName(path));
        }
        catch (Exception) { return false; }
    }

    private ThisPcItem BuildNode(string clsid, string name, HiveKind hive, bool visible, bool hidden = false)
    {
        var module = ContextMenuService.ResolveClsidModule(clsid) ?? "";
        var isSystem = KnownNodeNames.ContainsKey(clsid) || IsWindowsComponentModule(module);
        var root = hive == HiveKind.LocalMachine ? NameSpaceHklm : NameSpaceHkcu;

        return new ThisPcItem
        {
            Id = "node:" + clsid,
            Title = name,
            Subtitle = isSystem ? "系统节点" : "第三方命名空间",
            Detail = clsid,
            SourcePath = RegPath.Of(hive, $@"{root}\{clsid}").FullPath,
            NeedsAdmin = hive == HiveKind.LocalMachine,
            IsVisible = visible,
            IsSystem = isSystem,
            CanToggle = true,
            Note = hidden
                ? "已被 WinKit 隐藏，勾选可原样恢复（含原默认值与 HiddenByDefault）"
                : isSystem ? "" : "由第三方软件注册，隐藏会删除其注册表项（可撤销）"
        };
    }

    public void SetNodeVisible(string clsid, bool visible)
    {
        var hklmKey = $@"{NameSpaceHklm}\{clsid}";
        var hkcuKey = $@"{NameSpaceHkcu}\{clsid}";
        var registeredKeys = new (HiveKind Hive, string SubKey)[]
        {
            (HiveKind.LocalMachine, hklmKey),
            (HiveKind.CurrentUser, hkcuKey)
        }.Where(key => Reg.Exists(RegPath.Of(key.Hive, key.SubKey))).ToArray();

        if (visible)
        {
            var hklmPath2 = RegPath.Hklm(hklmKey);
            var hkcuPath2 = RegPath.Hkcu(hkcuKey);
            var keyStillExists = Reg.HasValue(hklmPath2, "HiddenByDefault") || Reg.HasValue(hkcuPath2, "HiddenByDefault");

            if (keyStillExists)
            {
                // 隐藏时只是把 HiddenByDefault 置 1，键和原默认值都还在，清掉标志即可原样恢复
                _journal.Record($"恢复此电脑节点：{clsid}", registeredKeys, () =>
                {
                    if (Reg.HasValue(hklmPath2, "HiddenByDefault")) Reg.SetInt(hklmPath2, "HiddenByDefault", 0);
                    if (Reg.HasValue(hkcuPath2, "HiddenByDefault")) Reg.SetInt(hkcuPath2, "HiddenByDefault", 0);
                });

                Native.NotifyAssociationsChanged();
                return;
            }

            var backup = ReadNodeBackup(clsid);
            // 恢复会删掉备份文件，所以备份文件也进快照：撤销这次恢复时文件随键一起回来，节点仍留在列表里可再次恢复
            var restoreKeys = backup is null
                ? registeredKeys.Length > 0 ? registeredKeys : new[] { (HiveKind.CurrentUser, hkcuKey) }
                : backup.Keys.Where(key => key.Existed)
                    .Select(key => (key.Hive == "HKLM" ? HiveKind.LocalMachine : HiveKind.CurrentUser, key.SubKey)).ToArray();
            _journal.Record($"恢复此电脑节点：{clsid}", restoreKeys, () =>
            {
                if (backup is not null)
                {
                    // 用隐藏前抓到的完整快照还原，保留原默认值（CLSID_xxx 名称引用）与 HiddenByDefault
                    foreach (var key in backup.Keys.Where(key => key.Existed)) SnapshotEngine.Restore(key);
                    DeleteNodeBackup(clsid);
                    return;
                }

                // 没有备份时（例如用户手动删过键）退回最小重建
                var hive = Reg.Exists(RegPath.Hklm(hklmKey)) ? HiveKind.LocalMachine : HiveKind.CurrentUser;
                var target = hive == HiveKind.LocalMachine ? hklmKey : hkcuKey;
                Reg.SetString(RegPath.Of(hive, target), "", clsid);
            }, backup is null ? null : new[] { NodeBackupFile(clsid) });
        }
        else
        {
            // 有 HiddenByDefault 的系统节点优先改值，不删键，恢复时零损失
            var hklmPath = RegPath.Hklm(hklmKey);
            var hkcuPath = RegPath.Hkcu(hkcuKey);
            var hasHiddenFlag = Reg.HasValue(hklmPath, "HiddenByDefault") || Reg.HasValue(hkcuPath, "HiddenByDefault");

            if (hasHiddenFlag)
            {
                _journal.Record($"隐藏此电脑节点：{clsid}", registeredKeys, () =>
                {
                    if (Reg.HasValue(hklmPath, "HiddenByDefault")) Reg.SetInt(hklmPath, "HiddenByDefault", 1);
                    if (Reg.HasValue(hkcuPath, "HiddenByDefault")) Reg.SetInt(hkcuPath, "HiddenByDefault", 1);
                });
            }
            else
            {
                // 第三方节点没有 HiddenByDefault，只能删键；删前把整键内容存到 WinKit 自己的备份目录
                var backup = new NodeBackup
                {
                    Clsid = clsid,
                    Hive = Reg.Exists(hklmPath) ? HiveKind.LocalMachine : HiveKind.CurrentUser,
                    Keys = registeredKeys.Select(key => SnapshotEngine.Capture(key.Hive, key.SubKey)).ToList()
                };

                // 备份文件也进快照：撤销隐藏时键回来、备份文件随之删除，列表不会多出一份过期备份。
                // 备份写失败或删键失败都抛出，由快照自动回滚，不留下“键已删、却没有备份可恢复”的状态
                _journal.Record($"隐藏此电脑节点：{clsid}", registeredKeys, () =>
                {
                    WriteNodeBackup(backup);
                    foreach (var key in registeredKeys) Reg.DeleteTreeOrThrow(RegPath.Of(key.Hive, key.SubKey));
                }, new[] { NodeBackupFile(clsid) });
            }
        }

        Native.NotifyAssociationsChanged();
    }

    private sealed class NodeBackup
    {
        public string Clsid { get; set; } = "";
        public HiveKind Hive { get; set; }
        public List<SnapshotKey> Keys { get; set; } = new();
    }

    private static string NodeBackupDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinKit", "NodeBackups");

    private static string NodeBackupFile(string clsid)
        => Path.Combine(NodeBackupDirectory, clsid.Trim('{', '}') + ".json");

    private static void WriteNodeBackup(NodeBackup backup)
    {
        try
        {
            Directory.CreateDirectory(NodeBackupDirectory);
            File.WriteAllText(NodeBackupFile(backup.Clsid), JsonSerializer.Serialize(backup));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 没有备份就删键，节点会从列表里消失、界面里再也恢复不了，所以直接放弃这次隐藏
            throw new IOException($"无法保存节点备份，未隐藏该节点：{ex.Message}", ex);
        }
    }

    private static NodeBackup? ReadNodeBackup(string clsid)
    {
        try
        {
            var file = NodeBackupFile(clsid);
            if (!File.Exists(file)) return null;
            return JsonSerializer.Deserialize<NodeBackup>(File.ReadAllText(file));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void DeleteNodeBackup(string clsid)
    {
        try
        {
            var file = NodeBackupFile(clsid);
            if (File.Exists(file)) File.Delete(file);
        }
        catch (Exception)
        {
            // 忽略
        }
    }

    private static IEnumerable<NodeBackup> LoadNodeBackups()
    {
        if (!Directory.Exists(NodeBackupDirectory)) yield break;

        foreach (var file in Directory.GetFiles(NodeBackupDirectory, "*.json"))
        {
            NodeBackup? backup = null;
            try
            {
                backup = JsonSerializer.Deserialize<NodeBackup>(File.ReadAllText(file));
            }
            catch (Exception)
            {
                // 损坏的备份跳过
            }

            if (backup is not null && !string.IsNullOrWhiteSpace(backup.Clsid)) yield return backup;
        }
    }

    public List<ThisPcItem> LoadDrives()
    {
        var list = new List<ThisPcItem>();

        // 按位合并机器和用户的隐藏策略；由机器策略隐藏的盘只展示，不提供用户级开关。
        var machinePolicy = RegPath.Hklm(PoliciesExplorer);
        var machineNoDrives = Reg.GetInt(machinePolicy, "NoDrives") ?? 0;
        var userPolicy = RegPath.Hkcu(PoliciesExplorer);
        var userNoDrives = Reg.GetInt(userPolicy, "NoDrives") ?? 0;
        var noDrives = machineNoDrives | userNoDrives;

        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.Name.Length < 2) continue;
            var letter = drive.Name[0];
            if (letter < 'A' || letter > 'Z') continue;
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Network or DriveType.CDRom)) continue;

            var bit = 1 << (letter - 'A');
            var hidden = (noDrives & bit) != 0;

            var label = "";
            var capacity = "";
            try
            {
                if (drive.IsReady)
                {
                    label = drive.VolumeLabel;
                    capacity = $"{FormatSize(drive.TotalSize)}，可用 {FormatSize(drive.AvailableFreeSpace)}";
                }
            }
            catch (Exception)
            {
                // 读不到卷信息时保持空白
            }

            list.Add(new ThisPcItem
            {
                Id = "drive:" + letter,
                Title = $"{letter}: {(string.IsNullOrWhiteSpace(label) ? TypeText(drive.DriveType) : label)}",
                Subtitle = capacity,
                Detail = $"NoDrives 位：0x{bit:X}",
                SourcePath = ((machineNoDrives & bit) != 0 ? machinePolicy : userPolicy).FullPath,
                IsVisible = !hidden,
                CanToggle = (machineNoDrives & bit) == 0,
                Note = (machineNoDrives & bit) != 0 ? "由系统策略控制（HKLM NoDrives），这里不能修改"
                    : hidden ? "已通过 NoDrives 隐藏" : ""
            });
        }

        return list;
    }

    public void SetDriveVisible(char letter, bool visible)
    {
        if (letter < 'A' || letter > 'Z') throw new ArgumentOutOfRangeException(nameof(letter));
        var bit = 1 << (letter - 'A');
        if (((Reg.GetInt(RegPath.Hklm(PoliciesExplorer), "NoDrives") ?? 0) & bit) != 0)
            throw new InvalidOperationException("该盘符由系统策略（HKLM NoDrives）隐藏，这里不能修改。");

        var current = Reg.GetInt(RegPath.Hkcu(PoliciesExplorer), "NoDrives") ?? 0;
        var next = visible ? current & ~bit : current | bit;

        _journal.Record($"{(visible ? "显示" : "隐藏")}驱动器 {letter}:", new[] { (HiveKind.CurrentUser, PoliciesExplorer) },
            () =>
            {
                if (next == 0) Reg.DeleteValue(RegPath.Hkcu(PoliciesExplorer), "NoDrives");
                else Reg.SetInt(RegPath.Hkcu(PoliciesExplorer), "NoDrives", next);
            });

        Native.NotifyAssociationsChanged();
    }

    private static string TypeText(DriveType type) => type switch
    {
        DriveType.Fixed => "本地磁盘",
        DriveType.Removable => "可移动磁盘",
        DriveType.Network => "网络驱动器",
        DriveType.CDRom => "光驱",
        _ => "驱动器"
    };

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
