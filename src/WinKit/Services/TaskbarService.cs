using System.IO;
using System.Runtime.InteropServices;
using System.Reflection;
using WinKit.Core;

namespace WinKit.Services;

public sealed class TaskbarPinnedItem : ObservableObject
{
    public string Name { get; init; } = "";
    public string ShortcutPath { get; init; } = "";
    public string TargetPath { get; init; } = "";

    /// <summary>null = 无法判定（CLSID 链接，如「文件资源管理器」没有目标路径）。</summary>
    public bool? IsTargetMissing { get; init; }

    /// <summary>CLSID 链接（不是指向某个 exe），系统内置入口。</summary>
    public bool IsShellItem { get; init; }

    public bool IsMissing => IsTargetMissing == true;

    public string TargetText => IsShellItem
        ? "系统内置位置（由 CLSID 打开，无目标路径）"
        : string.IsNullOrWhiteSpace(TargetPath) ? "无法解析目标路径" : TargetPath;

    public string StatusText => IsTargetMissing switch
    {
        true => "目标已失效",
        null => IsShellItem ? "系统内置" : "无法解析",
        _ => "正常"
    };
}

public sealed class TrayIconItem : ObservableObject
{
    private bool _isPromoted;

    /// <summary>注册表子键名（哈希），无法还原成人可读的稳定 ID。</summary>
    public string KeyName { get; init; } = "";

    public string Tooltip { get; init; } = "";

    /// <summary>注册表里的原始值，可能是 KnownFolder GUID 前缀形式。</summary>
    public string RawPath { get; init; } = "";

    /// <summary>解析 GUID 之后的真实路径。</summary>
    public string ResolvedPath { get; init; } = "";

    public bool? IsMissing { get; init; }

    /// <summary>原本是否有 IsPromoted 值（false = 用户从未管过这一条）。</summary>
    public bool HasExplicitValue { get; init; }

    public bool IsMissingFile => IsMissing == true;

    public bool IsPromoted
    {
        get => _isPromoted;
        set
        {
            if (value == _isPromoted) return;
            _isPromoted = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(VisibilityText));
            ToggleRequested?.Invoke(this, value);
        }
    }

    public Action<TrayIconItem, bool>? ToggleRequested { get; set; }

    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Tooltip)) return Tooltip;
            var name = System.IO.Path.GetFileNameWithoutExtension(ResolvedPath);
            return string.IsNullOrWhiteSpace(name) ? KeyName : name;
        }
    }

    public string StatusText => IsMissing switch
    {
        true => "目标已失效",
        null => "无法解析",
        _ => IsPromoted ? "已显示" : "已折叠"
    };

    public string VisibilityText => IsPromoted ? "显示在托盘" : "收进折叠区";
}

/// <summary>
/// 任务栏固定项与通知区域（托盘）图标管理。
///
/// 三条实测结论决定了这里的做法：
/// 1. Win11 没有「固定到任务栏」的公开入口（开始菜单 / AppsFolder 上下文菜单里只有 Pin to Start），
///    所以只能「列出 / 取消固定 / 清理失效」，做不了顺序调整。
/// 2. 取消固定用临时 verb（unpinfromtaskbar），必须按**名字**匹配而不是索引——本机索引 13
///    是因为装了火绒/PowerRename/ToDesk 等一堆第三方右键项，换台机器就漂。
/// 3. 托盘记录里 37 条是 KnownFolder GUID 前缀路径，不先解析会把它们全误判成僵尸。
/// </summary>
public sealed class TaskbarService
{
    private const string NotifyIconKey = @"Control Panel\NotifyIconSettings";

    /// <summary>任务栏固定项存放目录。</summary>
    public static string PinnedFolder { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");

    private readonly ChangeJournal _journal;

    public TaskbarService(ChangeJournal journal) => _journal = journal;

    // ---------- 固定项 ----------

    public List<TaskbarPinnedItem> LoadPinned()
    {
        var list = new List<TaskbarPinnedItem>();

        if (!Directory.Exists(PinnedFolder)) return list;

        IEnumerable<string> links;
        try
        {
            links = Directory.EnumerateFiles(PinnedFolder, "*.lnk", SearchOption.TopDirectoryOnly);
        }
        catch (Exception)
        {
            return list;
        }

        foreach (var link in links)
        {
            var target = Shortcuts.ResolveLinkTarget(link);

            list.Add(new TaskbarPinnedItem
            {
                Name = System.IO.Path.GetFileNameWithoutExtension(link),
                ShortcutPath = link,
                TargetPath = target,
                IsShellItem = IsClsidTarget(target) || (string.IsNullOrWhiteSpace(target) && IsClsidLink(link)),
                IsTargetMissing = Shortcuts.IsTargetMissing(target)
            });
        }

        return list
            .OrderBy(i => i.IsMissing ? 1 : 0)
            .ThenBy(i => i.Name, StringComparer.CurrentCulture)
            .ToList();
    }

    internal static bool IsClsidTarget(string? target)
    {
        var value = target?.Trim() ?? "";
        if (value.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)) value = value[6..];
        return value.StartsWith("::", StringComparison.Ordinal) && Guid.TryParse(value[2..], out _);
    }

    // WScript 对命名空间快捷方式返回空目标。仅在 Shell 明确给出 CLSID 时认定系统入口，解析失败仍为未知。
    private static bool IsClsidLink(string shortcutPath)
    {
        var owned = new List<object>();
        object? Property(object instance, string name, params object[] args)
        {
            var value = instance.GetType().InvokeMember(name,
                BindingFlags.GetProperty | BindingFlags.InvokeMethod, null, instance, args);
            if (value is not null && Marshal.IsComObject(value)) owned.Add(value);
            return value;
        }
        try
        {
            var type = Type.GetTypeFromProgID("Shell.Application");
            if (type is null || Activator.CreateInstance(type) is not { } shell) return false;
            owned.Add(shell);
            var folder = Property(shell, "NameSpace", Path.GetDirectoryName(shortcutPath)!);
            var item = folder is null ? null : Property(folder, "ParseName", Path.GetFileName(shortcutPath));
            var link = item is null ? null : Property(item, "GetLink");
            var target = link is null ? null : Property(link, "Target");
            return target is not null && IsClsidTarget(Property(target, "Path") as string);
        }
        catch (Exception) { return false; }
        finally
        {
            for (var i = owned.Count - 1; i >= 0; i--)
                try { Marshal.FinalReleaseComObject(owned[i]); } catch (Exception) { }
        }
    }

    /// <summary>
    /// 取消固定。成功与否以 .lnk 是否真的消失为准，不看返回值。
    ///
    /// 系统移除固定项文件是异步的，必须等一会儿；但「每 100ms 查一次、最多 1.5 秒」
    /// 的轮询既慢又白等——快的时候几十毫秒就没了，却总要睡满。这里改成挂
    /// <see cref="FileSystemWatcher"/> 等删除事件：事件到就立刻返回，超时才放弃。
    /// </summary>
    public void Unpin(TaskbarPinnedItem item)
    {
        if (!File.Exists(item.ShortcutPath))
            throw new FileNotFoundException($"固定项快捷方式不存在：{item.ShortcutPath}");

        var fileName = System.IO.Path.GetFileName(item.ShortcutPath);
        using var removed = new ManualResetEventSlim(false);

        // 监听要在调 verb 之前挂好，否则文件删得比事件订阅快就永远等不到通知
        using var watcher = new FileSystemWatcher(PinnedFolder, "*.lnk")
        {
            NotifyFilter = NotifyFilters.FileName,
            EnableRaisingEvents = true
        };

        watcher.Deleted += (_, e) =>
        {
            if (string.Equals(e.Name, fileName, StringComparison.OrdinalIgnoreCase)) removed.Set();
        };
        watcher.Renamed += (_, e) =>
        {
            // 有的系统实现是「改名为临时名再删」，所以改名也要算
            if (string.Equals(e.OldName, fileName, StringComparison.OrdinalIgnoreCase)) removed.Set();
        };

        Exception? last = null;

        foreach (var verb in new[] { "unpinfromtaskbar", "taskbarunpin" })
        {
            try
            {
                RunVerb(item.ShortcutPath, verb);
            }
            catch (Exception ex)
            {
                last = ex;
                continue;
            }

            // 2 秒是保险值，不是期望值：事件正常几十毫秒就到。
            // 事件也可能被漏掉（同名文件被重建、监听缓冲溢出），所以超时后再复查一次磁盘。
            if (removed.Wait(2000) || !File.Exists(item.ShortcutPath)) return;
        }

        throw new InvalidOperationException(
            $"取消固定失败：系统没有移除该固定项。\n{item.ShortcutPath}" +
            (last is null ? "" : $"\n（最后一次错误：{last.Message}）"));
    }

    // ---------- 托盘图标 ----------

    public List<TrayIconItem> LoadTrayIcons()
    {
        var list = new List<TrayIconItem>();
        var root = RegPath.Hkcu(NotifyIconKey);

        foreach (var keyName in Reg.SubKeyNames(root))
        {
            var path = RegPath.Hkcu($@"{NotifyIconKey}\{keyName}");

            var raw = Reg.GetString(path, "ExecutablePath") ?? "";
            var tooltip = Reg.GetString(path, "InitialTooltip") ?? "";

            if (string.IsNullOrWhiteSpace(raw) && string.IsNullOrWhiteSpace(tooltip)) continue;

            var resolved = Shortcuts.ResolveKnownFolderPath(Shortcuts.Expand(raw));
            var promoted = Reg.GetInt(path, "IsPromoted");

            list.Add(new TrayIconItem
            {
                KeyName = keyName,
                Tooltip = tooltip.Trim(),
                RawPath = raw,
                ResolvedPath = resolved,
                IsMissing = Shortcuts.IsTargetMissing(resolved),
                HasExplicitValue = promoted is not null,
                IsPromoted = promoted == 1
            });
        }

        return list
            .OrderBy(i => i.IsMissingFile ? 1 : 0)
            .ThenBy(i => i.DisplayName, StringComparer.CurrentCulture)
            .ToList();
    }

    public void SetPromoted(TrayIconItem item, bool promoted)
    {
        var subKey = $@"{NotifyIconKey}\{item.KeyName}";
        var path = RegPath.Hkcu(subKey);

        var title = $"{(promoted ? "固定显示" : "折叠")}托盘图标：{item.DisplayName}";

        _journal.Record(title, new[] { (HiveKind.CurrentUser, subKey) },
            () => Reg.SetInt(path, "IsPromoted", promoted ? 1 : 0));

        item.IsPromoted = promoted;
        BroadcastTraySettings();
    }

    /// <summary>
    /// 把指向已不存在文件的记录折叠起来（写 IsPromoted=0），不删注册表记录。
    /// 删记录不可逆，而且系统可能在同一位置重新登记。
    /// </summary>
    public int CollapseMissing(IEnumerable<TrayIconItem> items)
    {
        var targets = items.Where(i => i.IsMissingFile && i.IsPromoted).ToList();
        if (targets.Count == 0) return 0;

        var tracked = targets.Select(i => (HiveKind.CurrentUser, $@"{NotifyIconKey}\{i.KeyName}")).ToList();

        _journal.Record($"折叠 {targets.Count} 条失效托盘图标记录", tracked, () =>
        {
            foreach (var item in targets)
                Reg.SetInt(RegPath.Hkcu($@"{NotifyIconKey}\{item.KeyName}"), "IsPromoted", 0);
        });

        // 已统一记入上面的快照；同步界面状态时摘掉勾选回调，避免逐条再写一次或被忙碌守卫回滚。
        foreach (var item in targets)
        {
            var handler = item.ToggleRequested;
            item.ToggleRequested = null;
            try { item.IsPromoted = false; }
            finally { item.ToggleRequested = handler; }
        }

        BroadcastTraySettings();
        return targets.Count;
    }

    /// <summary>彻底删掉失效的记录（整键删，带注册表快照，可撤销）。</summary>
    public int DeleteMissingRecords(IEnumerable<TrayIconItem> items)
    {
        var targets = items.Where(i => i.IsMissingFile).ToList();
        if (targets.Count == 0) return 0;

        var tracked = targets.Select(i => (HiveKind.CurrentUser, $@"{NotifyIconKey}\{i.KeyName}")).ToList();

        _journal.Record($"删除 {targets.Count} 条失效托盘图标记录", tracked, () =>
        {
            foreach (var item in targets)
                Reg.DeleteTree(RegPath.Hkcu($@"{NotifyIconKey}\{item.KeyName}"));
        });

        BroadcastTraySettings();
        return targets.Count;
    }

    // ---------- 通知 ----------

    /// <summary>通知资源管理器托盘设置变了。失败不影响已写入的值。</summary>
    public static void BroadcastTraySettings()
    {
        try
        {
            Native.SendMessageTimeout(new IntPtr(0xffff), 0x001A, IntPtr.Zero,
                "TraySettings", 0x0002, 3000, out _);
        }
        catch (Exception)
        {
            // 广播失败时值仍然已经写进注册表，下次登录生效
        }
    }

    // ---------- Shell verb ----------

    private static void RunVerb(string path, string verb) => Native.RunShellVerb(path, verb);
}
