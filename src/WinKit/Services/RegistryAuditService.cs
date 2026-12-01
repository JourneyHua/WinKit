using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using WinKit.Core;

namespace WinKit.Services;

public enum RegistryCategory
{
    Startup,
    ContextMenu,
    FileAssoc,
    UninstallInfo,
    InvalidClsid,
    Policies,
    PathEnv
}

public enum RiskLevel
{
    Safe,
    Caution,
    Danger
}

public sealed class RegistryItem : ObservableObject
{
    public string Name { get; init; } = "";
    public string Detail { get; init; } = "";
    public string KeyPath { get; init; } = "";
    public HiveKind Hive { get; init; }
    public string SubKey { get; init; } = "";
    public string? ValueName { get; init; }
    public string? EntryText { get; init; }
    public RiskLevel Risk { get; init; } = RiskLevel.Caution;
    public bool IsInvalid { get; init; }
    public bool CanRemove { get; internal set; }
    public bool IsUncertain { get; internal set; }
    internal string? RemovalFingerprint { get; set; }
    internal string? RemovalSource { get; init; }
    internal string? RemovalValueName { get; init; }
    internal string? RemovalGuardSubKey { get; init; }

    public string RiskText => Risk switch
    {
        RiskLevel.Safe => "安全",
        RiskLevel.Caution => "谨慎",
        _ => "危险"
    };

    public string StatusText => IsUncertain ? "未确认" : IsInvalid ? "可疑" : "正常";
    public int StatusOrder => IsUncertain ? 1 : IsInvalid ? 0 : 2;

    /// <summary>汇总行（如右键菜单分类）没有对应的注册表键，不提供定位与复制路径。</summary>
    public bool HasRegistryPath => !string.IsNullOrWhiteSpace(SubKey);

    public string CopyablePath => HasRegistryPath ? RegPath.Of(Hive, SubKey).FullPath : "";

    /// <summary>共用同一份删除证据（指纹）的条目组：删掉其中一项后，同组其余条目必须重新扫描。</summary>
    internal (HiveKind Hive, string SubKey) RemovalGroup => (Hive, RemovalGuardSubKey ?? SubKey);
}

public sealed class RegistryAuditResult
{
    public List<RegistryItem> Items { get; init; } = new();
    public int Scanned { get; init; }
    public bool Truncated { get; init; }
    public string? Note { get; init; }
}

/// <summary>
/// 注册表体检：按分类定向扫描，不做全表遍历。
/// 只有“可证明无效”的条目（指向的文件/目录已不存在）才允许删除。
/// </summary>
public sealed class RegistryAuditService
{
    private const int MaxItems = 3000;
    private const int MaxClsidScan = 15000;
    private const string ClsidRoot = @"Software\Classes\CLSID";
    private const string Wow64ClsidRoot = @"Software\Classes\WOW6432Node\CLSID";

    private readonly ChangeJournal _journal;
    private static readonly RegistryCleanupSafety CleanupSafety = new();

    public RegistryAuditService(ChangeJournal journal) => _journal = journal;

    public RegistryAuditResult Load(RegistryCategory category)
    {
        var result = category switch
        {
            RegistryCategory.Startup => LoadStartup(),
            RegistryCategory.ContextMenu => LoadContextMenuSummary(),
            RegistryCategory.FileAssoc => LoadFileAssoc(),
            RegistryCategory.UninstallInfo => LoadUninstall(),
            RegistryCategory.InvalidClsid => LoadInvalidClsid(),
            RegistryCategory.Policies => LoadPolicies(),
            RegistryCategory.PathEnv => LoadPath(),
            _ => new RegistryAuditResult()
        };
        foreach (var group in result.Items.Where(i => i.CanRemove).GroupBy(i => i.RemovalGroup))
        {
            var fingerprint = CaptureKeyFingerprint(group.Key.Hive, group.Key.SubKey);
            foreach (var item in group)
            {
                item.RemovalFingerprint = fingerprint;
                item.CanRemove = fingerprint is not null;
                if (fingerprint is null) item.IsUncertain = true;
            }
        }
        return result;
    }

    // ---------- 1. 启动项 ----------

    private RegistryAuditResult LoadStartup()
    {
        var items = new List<RegistryItem>();
        var scanned = 0;

        var locations = new (HiveKind Hive, string Path, string Label)[]
        {
            (HiveKind.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", "当前用户 Run"),
            (HiveKind.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\RunOnce", "当前用户 RunOnce"),
            (HiveKind.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "所有用户 Run"),
            (HiveKind.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", "所有用户 RunOnce"),
            (HiveKind.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", "32 位 Run"),
            (HiveKind.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce", "32 位 RunOnce")
        };

        foreach (var (hive, path, label) in locations)
        {
            var regPath = RegPath.Of(hive, path);
            using var key = Reg.Open(regPath, false);
            if (key is null) continue;

            foreach (var name in key.GetValueNames())
            {
                scanned++;
                if (string.IsNullOrWhiteSpace(name)) continue;
                var value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                var command = value as string ?? "";
                var check = CleanupSafety.InspectCommand(command);
                var missing = check.State == CleanupPathState.Missing;

                items.Add(new RegistryItem
                {
                    Name = name,
                    Detail = value is null or string
                        ? string.IsNullOrWhiteSpace(command) ? "（启动值为空）" : command
                        : $"（非文本启动值：{NonTextValueKind(value)}）",
                    KeyPath = $"{label} · {regPath.FullPath}",
                    Hive = hive,
                    SubKey = path,
                    ValueName = name,
                    RemovalSource = command,
                    RemovalValueName = name,
                    IsUncertain = check.State == CleanupPathState.Unknown,
                    Risk = RiskLevel.Caution,
                    IsInvalid = missing,
                    CanRemove = missing
                });
            }
        }

        // Winlogon 外壳项：只读展示
        foreach (var valueName in new[] { "Shell", "Userinit" })
        {
            var path = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";
            var raw = Reg.GetString(RegPath.Hklm(path), valueName);
            if (string.IsNullOrWhiteSpace(raw)) continue;
            items.Add(new RegistryItem
            {
                Name = $"Winlogon {valueName}",
                Detail = raw,
                KeyPath = "登录外壳 · HKEY_LOCAL_MACHINE\\" + path,
                Hive = HiveKind.LocalMachine,
                SubKey = path,
                ValueName = valueName,
                Risk = RiskLevel.Danger,
                IsInvalid = false,
                CanRemove = false
            });
        }

        return new RegistryAuditResult { Items = items, Scanned = scanned };
    }

    private static string NonTextValueKind(object value) => value switch
    {
        byte[] => "二进制数据",
        int => "32 位数值",
        long => "64 位数值",
        string[] => "多行文本",
        _ => "未知类型"
    };

    // ---------- 2. 右键菜单（汇总，指向专用模块） ----------

    private RegistryAuditResult LoadContextMenuSummary()
    {
        var service = new ContextMenuService(_journal);
        var items = new List<RegistryItem>();
        var scanned = 0;

        foreach (var domain in MenuDomain.All)
        {
            List<MenuEntry> entries;
            try
            {
                entries = service.Load(domain.Kind);
            }
            catch (Exception)
            {
                continue;
            }

            scanned += entries.Count;
            items.Add(new RegistryItem
            {
                Name = domain.Title,
                Detail = $"{entries.Count} 项（第三方 {entries.Count(e => !e.IsSystem)}）· 请到「右键菜单」页管理",
                KeyPath = domain.Description,
                Risk = RiskLevel.Safe,
                IsInvalid = false,
                CanRemove = false
            });
        }

        return new RegistryAuditResult
        {
            Items = items,
            Scanned = scanned,
            Note = "这里只做汇总。禁用/删除请到「右键菜单」页，那里有域筛选和快照撤销。"
        };
    }

    // ---------- 3. 文件关联 ----------

    private RegistryAuditResult LoadFileAssoc()
    {
        var items = new List<RegistryItem>();
        var scanned = 0;
        var truncated = false;

        foreach (var hive in new[] { HiveKind.CurrentUser, HiveKind.LocalMachine })
        {
            var classesRoot = RegPath.Of(hive, @"Software\Classes");
            foreach (var ext in Reg.SubKeyNames(classesRoot))
            {
                if (!ext.StartsWith('.')) continue;

                if (scanned == MaxItems) { truncated = true; break; }
                scanned++;

                var progId = Reg.GetString(RegPath.Of(hive, $@"Software\Classes\{ext}")) ?? "";
                if (string.IsNullOrWhiteSpace(progId)) continue;

                var commandPath = $@"Software\Classes\{progId}\shell\open\command";
                var command = Reg.GetString(RegPath.Of(hive, commandPath))
                              ?? Reg.GetString(RegPath.Hklm(commandPath))
                              ?? "";

                if (string.IsNullOrWhiteSpace(command)) continue;

                var check = CleanupSafety.InspectCommand(command);
                var exe = check.Path;
                var missing = check.State == CleanupPathState.Missing;

                items.Add(new RegistryItem
                {
                    Name = ext,
                    Detail = $"{progId} → {(string.IsNullOrEmpty(exe) ? command : exe)}",
                    KeyPath = RegPath.Of(hive, $@"Software\Classes\{ext}").FullPath,
                    Hive = hive,
                    SubKey = $@"Software\Classes\{ext}",
                    ValueName = null,
                    Risk = RiskLevel.Caution,
                    IsUncertain = check.State == CleanupPathState.Unknown,
                    IsInvalid = missing,
                    CanRemove = false // 删关联风险高，只报告
                });
            }
            if (truncated) break;
        }

        return new RegistryAuditResult { Items = items, Scanned = scanned, Truncated = truncated };
    }

    // ---------- 4. 卸载信息 ----------

    private RegistryAuditResult LoadUninstall()
    {
        var service = new UninstallService();
        var entries = service.LoadAll();
        var items = new List<RegistryItem>();

        foreach (var entry in entries)
        {
            var (hive, subKey) = ContextMenuService.ParseHivePath(entry.RegistryPath);
            var command = Reg.GetString(RegPath.Of(hive, subKey), "UninstallString", expand: false);
            var check = CleanupSafety.InspectCommand(command);
            var locationMissing = CleanupSafety.InspectDirectory(entry.InstallLocation).State == CleanupPathState.Missing;
            var invalid = check.State == CleanupPathState.Missing;

            items.Add(new RegistryItem
            {
                Name = entry.DisplayText,
                Detail = locationMissing
                    ? $"安装目录已不存在：{entry.InstallLocation}"
                    : entry.UninstallString,
                KeyPath = entry.RegistryPath,
                Hive = hive,
                SubKey = subKey,
                ValueName = null,
                Risk = RiskLevel.Caution,
                RemovalSource = command,
                RemovalValueName = "UninstallString",
                IsUncertain = check.State == CleanupPathState.Unknown,
                IsInvalid = invalid,
                CanRemove = invalid
            });
        }

        return new RegistryAuditResult { Items = items, Scanned = entries.Count };
    }

    // ---------- 5. 失效残留（CLSID 指向的模块不存在） ----------

    private RegistryAuditResult LoadInvalidClsid()
    {
        var items = new List<RegistryItem>();
        var scanned = 0;
        var truncated = false;

        // 64 位与 32 位（WOW6432Node）登记各自计入扫描上限，32 位登记不挤占原有覆盖范围。
        foreach (var (root, wow64) in new[] { (ClsidRoot, false), (Wow64ClsidRoot, true) })
        {
            var viewScanned = 0;
            var viewTruncated = false;
            foreach (var hive in new[] { HiveKind.LocalMachine, HiveKind.CurrentUser })
            {
                foreach (var clsid in Reg.SubKeyNames(RegPath.Of(hive, root)))
                {
                    if (viewScanned == MaxClsidScan) { viewTruncated = true; break; }
                    viewScanned++;

                    foreach (var server in new[] { "InprocServer32", "LocalServer32" })
                    {
                        var path = $@"{root}\{clsid}\{server}";
                        var module = Reg.GetString(RegPath.Of(hive, path), "", expand: false);
                        if (string.IsNullOrWhiteSpace(module)) continue;

                        var check = InspectClsidServer(module, isModule: server == "InprocServer32", wow64);
                        if (check.State == CleanupPathState.Exists) continue;
                        var clsidPath = $@"{root}\{clsid}";
                        var canRemove = check.State == CleanupPathState.Missing && CanRemoveClsidServers(hive, clsidPath);
                        var serverText = wow64 ? "32 位 " + server : server;

                        var name = ContextMenuService.ResolveClsidName(clsid);
                        items.Add(new RegistryItem
                        {
                            Name = string.IsNullOrWhiteSpace(name) ? clsid : $"{name}（{clsid}）",
                            Detail = check.State == CleanupPathState.Missing
                                ? $"{serverText} 目标不存在：{check.Path}（{(canRemove ? "全部服务器已确认失效，仅清理此服务器登记" : "存在其他服务器、激活元数据或未确认信息，仅展示")}）"
                                : $"{serverText} 目标状态未确认：{check.Path}（仅展示）",
                            KeyPath = RegPath.Of(hive, path).FullPath,
                            Hive = hive,
                            SubKey = path,
                            ValueName = null,
                            RemovalSource = module,
                            RemovalValueName = "",
                            RemovalGuardSubKey = clsidPath,
                            Risk = RiskLevel.Caution,
                            IsInvalid = check.State == CleanupPathState.Missing,
                            IsUncertain = !canRemove,
                            CanRemove = canRemove
                        });
                    }
                }
                if (viewTruncated) break;
            }
            scanned += viewScanned;
            truncated |= viewTruncated;
        }

        return new RegistryAuditResult { Items = items, Scanned = scanned, Truncated = truncated };
    }

    private static bool IsWow64Clsid(string subKey) =>
        subKey.StartsWith(Wow64ClsidRoot + "\\", StringComparison.OrdinalIgnoreCase);

    // 32 位登记由 32 位进程解析：System32 重定向到 SysWOW64，%ProgramFiles% 等变量取 x86 目录。
    // 两种解释任一存在都不算失效，两种都确认缺失才能作为删除证据；扫描与删除前复核共用此判断。
    private static CleanupPathCheck InspectClsidServer(string? command, bool isModule, bool wow64)
    {
        var native = CleanupSafety.InspectCommand(command, isModule);
        if (!wow64 || native.State == CleanupPathState.Exists || string.IsNullOrWhiteSpace(command)) return native;
        var redirected = CleanupSafety.InspectCommand(To32BitView(command), isModule);
        if (redirected.State == CleanupPathState.Exists) return redirected;
        // 系统目录对 32 位进程另有重定向例外，指向那里的 32 位登记只展示，不作为删除证据。
        return native.State == CleanupPathState.Missing && redirected.State == CleanupPathState.Missing
               && !IsUnderWindowsDirectory(native.Path) && !IsUnderWindowsDirectory(redirected.Path)
            ? redirected
            : new(CleanupPathState.Unknown, redirected.Path.Length != 0 ? redirected.Path : native.Path);
    }

    private static bool IsUnderWindowsDirectory(string path)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (windows.Length == 0) return true;
        try
        {
            return Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(windows) + "\\", StringComparison.OrdinalIgnoreCase);
        }
        catch { return true; }
    }

    private static string To32BitView(string command)
    {
        var text = command
            .Replace("%ProgramFiles%", "%ProgramFiles(x86)%", StringComparison.OrdinalIgnoreCase)
            .Replace("%CommonProgramFiles%", "%CommonProgramFiles(x86)%", StringComparison.OrdinalIgnoreCase);
        text = Environment.ExpandEnvironmentVariables(text);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var systemX86 = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        if (windows.Length == 0 || systemX86.Length == 0) return text;
        // 先把 System32 映射到 SysWOW64，再把 32 位进程专用的 Sysnative 映射回 System32，避免二次映射。
        return text
            .Replace(Path.Combine(windows, "System32") + "\\", systemX86 + "\\", StringComparison.OrdinalIgnoreCase)
            .Replace(Path.Combine(windows, "Sysnative") + "\\", Path.Combine(windows, "System32") + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private static bool CanRemoveClsidServers(HiveKind hive, string path)
    {
        try
        {
            var (key, status) = Reg.TryOpen(RegPath.Of(hive, path), false);
            using var root = key;
            if (status != Reg.OpenStatus.Ok || root is null || root.GetValueNames().Any(n => n.Length != 0)) return false;
            var servers = root.GetSubKeyNames();
            if (servers.Length == 0 || servers.Any(s => !s.Equals("InprocServer32", StringComparison.OrdinalIgnoreCase)
                && !s.Equals("LocalServer32", StringComparison.OrdinalIgnoreCase))) return false;
            // Treat AppID, TreatAs, TypeLib, shell metadata and unreadable siblings conservatively.
            foreach (var server in servers)
            {
                var (child, childStatus) = Reg.TryOpen(RegPath.Of(hive, path + "\\" + server), false);
                using var handle = child;
                if (childStatus != Reg.OpenStatus.Ok || handle is null || handle.GetSubKeyNames().Length != 0
                    || handle.GetValueNames().Any(n => n.Length != 0 && !n.Equals("ThreadingModel", StringComparison.OrdinalIgnoreCase))) return false;
                if (handle.GetValue("", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string command
                    || InspectClsidServer(command, server.Equals("InprocServer32", StringComparison.OrdinalIgnoreCase), IsWow64Clsid(path)).State != CleanupPathState.Missing) return false;
            }
            return true;
        }
        catch { return false; }
    }

    // ---------- 6. 策略与限制 ----------

    private RegistryAuditResult LoadPolicies()
    {
        var items = new List<RegistryItem>();
        var scanned = 0;
        var work = 0;
        var truncated = false;
        bool TakeBudget()
        {
            if (work >= MaxItems) { truncated = true; return false; }
            work++;
            return true;
        }

        foreach (var hive in new[] { HiveKind.CurrentUser, HiveKind.LocalMachine })
        {
            var root = hive == HiveKind.CurrentUser
                ? @"Software\Microsoft\Windows\CurrentVersion\Policies"
                : @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies";

            Walk(hive, root, 0);
            if (truncated) break;

            void Walk(HiveKind h, string path, int depth)
            {
                if (depth > 2 || truncated || !TakeBudget()) return;
                var regPath = RegPath.Of(h, path);
                using var key = Reg.Open(regPath, false);
                if (key is null) return;

                foreach (var name in key.GetValueNames())
                {
                    if (!TakeBudget()) return;
                    scanned++;
                    var value = key.GetValue(name);
                    items.Add(new RegistryItem
                    {
                        Name = name,
                        Detail = $"{value}",
                        KeyPath = regPath.FullPath,
                        Hive = h,
                        SubKey = path,
                        ValueName = name,
                        Risk = RiskLevel.Caution,
                        IsInvalid = false,
                        CanRemove = false
                    });
                }

                if (depth == 2) return;
                foreach (var child in key.GetSubKeyNames())
                {
                    if (truncated) break;
                    Walk(h, path + "\\" + child, depth + 1);
                }
            }
        }

        return new RegistryAuditResult
        {
            Items = items,
            Scanned = scanned,
            Truncated = truncated,
            Note = (truncated ? $"达到 {MaxItems} 个键/值的全局扫描预算，结果不完整。" : "")
                + "策略项多为安全软件或其他工具写入，本工具只展示不代删，避免破坏已有配置。"
        };
    }

    // ---------- 7. 环境变量 / PATH ----------

    private RegistryAuditResult LoadPath()
    {
        var items = new List<RegistryItem>();
        var scanned = 0;

        var targets = new (HiveKind Hive, string Path, string Label)[]
        {
            (HiveKind.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment", "系统 PATH"),
            (HiveKind.CurrentUser, @"Environment", "用户 PATH")
        };

        foreach (var (hive, path, label) in targets)
        {
            var raw = Reg.GetString(RegPath.Of(hive, path), "Path",
                expand: false) ?? "";
            if (string.IsNullOrWhiteSpace(raw)) continue;

            foreach (var segment in raw.Split(';'))
            {
                var entry = segment.Trim();
                if (string.IsNullOrWhiteSpace(entry)) continue;

                scanned++;
                var check = CleanupSafety.InspectDirectory(entry);
                var expanded = check.Path;
                var missing = check.State == CleanupPathState.Missing;

                items.Add(new RegistryItem
                {
                    Name = entry,
                    Detail = missing ? "目录不存在" : expanded,
                    KeyPath = $"{label} · {RegPath.Of(hive, path).FullPath}",
                    Hive = hive,
                    SubKey = path,
                    ValueName = "Path",
                    EntryText = entry,
                    RemovalSource = raw,
                    RemovalValueName = "Path",
                    IsUncertain = check.State == CleanupPathState.Unknown,
                    Risk = RiskLevel.Safe,
                    IsInvalid = missing,
                    CanRemove = missing
                });
            }
        }

        return new RegistryAuditResult
        {
            Items = items,
            Scanned = scanned,
            Note = "删除只会从 PATH 里移掉这一条，不会删除目录本身。"
        };
    }

    // ---------- 删除 ----------

    public void Remove(RegistryItem item)
    {
        EnsureStillRemovable(item);

        _journal.Record($"清理注册表项：{item.Name}", new[] { (item.Hive, item.SubKey) },
            () => ApplyRemove(item), validateBeforeWrite: () => EnsureStillRemovable(item));

        NotifyRemoved([item]);
    }

    public int RemoveBatch(IReadOnlyList<RegistryItem> items, string categoryTitle)
    {
        var removable = items.Where(i => i.CanRemove).ToList();
        if (removable.Count == 0) return 0;

        foreach (var item in removable) EnsureStillRemovable(item);
        var tracked = removable.Select(i => (i.Hive, i.SubKey)).Distinct().ToArray();
        _journal.Record($"批量清理{categoryTitle}（{removable.Count} 项）", tracked, () =>
        {
            foreach (var item in removable) ApplyRemove(item);
        }, validateBeforeWrite: () =>
        {
            // Validate the complete batch before its first write, outside mutation-failure rollback.
            foreach (var item in removable) EnsureStillRemovable(item);
        });

        NotifyRemoved(removable);
        return removable.Count;
    }

    // PATH 改动需广播环境变化，之后启动的程序才会读到新值；其余分类只影响外壳登记。
    private static void NotifyRemoved(IReadOnlyList<RegistryItem> removed)
    {
        if (removed.Any(IsPathEntry)) EnvironmentService.BroadcastChange();
        if (removed.Any(i => !IsPathEntry(i))) Native.NotifyAssociationsChanged();
    }

    private static bool IsPathEntry(RegistryItem item) => item.EntryText is not null && item.ValueName is not null;

    /// <summary>PATH 条目：删除会去掉 PATH 中与它相同的每一段；返回这样的段数（至少 1）。</summary>
    internal static int CountPathSegments(RegistryItem item) => item.EntryText is null || item.RemovalSource is null
        ? 1
        : Math.Max(1, item.RemovalSource.Split(';').Count(s => IsSamePathSegment(s, item.EntryText)));

    /// <summary>PATH 条目删除后若不剩任何段，整条 PATH 值会被删除。</summary>
    internal static bool RemovesWholePathValue(RegistryItem item) => item.EntryText is not null && item.RemovalSource is not null
        && string.Join(";", item.RemovalSource.Split(';').Where(s => !IsSamePathSegment(s, item.EntryText))).Length == 0;

    private static bool IsSamePathSegment(string segment, string entry) =>
        segment.Trim().Equals(entry, StringComparison.OrdinalIgnoreCase);

    private static string? CaptureKeyFingerprint(HiveKind hive, string subKey)
    {
        try
        {
            var snapshot = SnapshotEngine.Capture(hive, subKey, budget: 256);
            if (!snapshot.Existed) return null;
            SnapshotEngine.Validate(snapshot);
            return JsonSerializer.Serialize(snapshot);
        }
        catch { return null; }
    }

    private static void EnsureStillRemovable(RegistryItem item)
    {
        if (!item.CanRemove || item.RemovalSource is null || item.RemovalValueName is null)
            throw new InvalidOperationException("没有可确认的失效证据，已停止清理。请重新扫描后再试。");
        if (item.RemovalGuardSubKey is not null && !CanRemoveClsidServers(item.Hive, item.RemovalGuardSubKey))
            throw new InvalidOperationException("CLSID 服务器或激活登记已变化，已停止清理。请重新扫描后再试。");
        var current = Reg.GetString(RegPath.Of(item.Hive, item.SubKey), item.RemovalValueName, expand: false);
        var state = item.EntryText is not null
            ? CleanupSafety.InspectDirectory(item.EntryText).State
            : InspectClsidServer(current, isModule: item.SubKey.EndsWith("\\InprocServer32", StringComparison.OrdinalIgnoreCase), IsWow64Clsid(item.SubKey)).State;
        if (!string.Equals(item.RemovalSource, current, StringComparison.Ordinal)
            || !RegistryCleanupSafety.EvidenceStillMatches(item.RemovalFingerprint, CaptureKeyFingerprint(item.Hive, item.RemovalGuardSubKey ?? item.SubKey), state))
            throw new InvalidOperationException("扫描后登记或文件状态已变化，已停止清理。请重新扫描后再试。");
    }

    private static void ApplyRemove(RegistryItem item)
    {
        if (item.EntryText is not null && item.ValueName is not null)
        {
            // PATH：重写整条值，去掉这一段
            var regPath = RegPath.Of(item.Hive, item.SubKey);
            var raw = Reg.GetString(regPath, item.ValueName, expand: false) ?? "";
            var kept = raw.Split(';')
                .Where(s => !IsSamePathSegment(s, item.EntryText));
            var next = string.Join(";", kept);

            using var key = Reg.Open(regPath, true) ?? throw new IOException("无法写入 PATH，已停止清理。");
            var kind = key.GetValueKind(item.ValueName);
            if (next.Length == 0) key.DeleteValue(item.ValueName, true);
            else key.SetValue(item.ValueName, next, kind);
            return;
        }

        if (item.ValueName is null)
        {
            Reg.DeleteTreeOrThrow(RegPath.Of(item.Hive, item.SubKey));
        }
        else
        {
            using var key = Reg.Open(RegPath.Of(item.Hive, item.SubKey), true)
                ?? throw new IOException("无法写入注册表，已停止清理。");
            key.DeleteValue(item.ValueName, true);
        }
    }
}
