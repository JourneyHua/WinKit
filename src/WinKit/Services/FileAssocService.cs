using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using WinKit.Core;

namespace WinKit.Services;

public sealed class FileAssocItem
{
    public string Extension { get; init; } = "";
    public string ProgId { get; init; } = "";
    public string FriendlyName { get; init; } = "";
    public string Command { get; init; } = "";
    public string IconPath { get; init; } = "";
    public string SourcePath { get; init; } = "";
    public HiveKind Hive { get; init; }
    public HiveKind DefinitionHive { get; init; }
    public bool IsUserChoice { get; init; }
    public bool IsSystemDefault { get; init; }
    public string SourceText => IsUserChoice ? "用户指定" : Hive == HiveKind.CurrentUser ? "当前用户" : "系统默认";

    public string DisplayText => string.IsNullOrWhiteSpace(FriendlyName) ? ProgId : FriendlyName;

    private string? _searchBlob;

    // 属性都是 init，生成后不变；筛选每次按键都会遍历全部扩展名，缓存避免重复拼接与转小写
    public string SearchBlob =>
        _searchBlob ??= $"{Extension} {ProgId} {FriendlyName} {Command}".ToLowerInvariant();
}

/// <summary>
/// 默认打开方式管理。
/// 读：.ext → UserChoice（用户指定）→ 各类 Classes 根下的 ProgID → 打开命令。
/// 写：只做两件安全的事 —— ① 用系统官方 UI 打开（推荐，Windows 8+ 有 UserChoice 哈希保护，直接写注册表会被系统判定篡改并重置）；
/// ② 清理失效的 ProgID（指向的 exe 已不存在），带快照可撤销。
/// </summary>
public sealed class FileAssocService
{
    private const string UserChoiceRoot =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts";

    private const string ClassesRoot = @"Software\Classes";

    private readonly ChangeJournal _journal;

    public FileAssocService(ChangeJournal journal) => _journal = journal;

    public List<FileAssocItem> Load()
    {
        var list = new List<FileAssocItem>();

        // Include UserChoice-only extensions as well as Classes registrations.
        var extSet = new SortedSet<string>(Reg.SubKeyNames(RegPath.Hkcu(UserChoiceRoot)).Where(ext => ext.StartsWith('.')), StringComparer.OrdinalIgnoreCase);

        foreach (var hive in new[] { HiveKind.CurrentUser, HiveKind.LocalMachine })
        {
            foreach (var ext in Reg.SubKeyNames(RegPath.Of(hive, ClassesRoot)))
            {
                if (!ext.StartsWith('.')) continue;
                extSet.Add(ext);
            }
        }

        foreach (var ext in extSet)
        {
            var (progId, isUserChoice, hive) = ResolveProgId(ext);
            if (string.IsNullOrWhiteSpace(progId)) continue;

            // UserChoice selects a ProgID; its definition independently follows Classes user/machine precedence.
            var (friendly, _) = ReadDefinition(progId, "", "");
            var (command, definitionHive) = ReadDefinition(progId, @"shell\open\command", "");
            var (icon, _) = ReadDefinition(progId, "DefaultIcon", "");

            // 有些系统应用把友好名放在 Application 子键下
            if (string.IsNullOrWhiteSpace(friendly))
                (friendly, _) = ReadDefinition(progId, "Application", "ApplicationName");

            list.Add(new FileAssocItem
            {
                Extension = ext,
                ProgId = progId,
                FriendlyName = ContextMenuService.CleanDisplayName(friendly),
                Command = command,
                IconPath = icon,
                Hive = hive,
                SourcePath = isUserChoice
                    ? RegPath.Hkcu($@"{UserChoiceRoot}\{ext}\UserChoice").FullPath
                    : RegPath.Of(hive, $@"{ClassesRoot}\{ext}").FullPath,
                DefinitionHive = definitionHive,
                IsUserChoice = isUserChoice,
                IsSystemDefault = hive == HiveKind.LocalMachine
            });
        }

        return list.OrderBy(i => i.Extension, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static (string Value, HiveKind Hive) ReadDefinition(string progId, string suffix, string valueName)
    {
        var path = $@"{ClassesRoot}\{progId}" + (suffix.Length == 0 ? "" : "\\" + suffix);
        foreach (var hive in new[] { HiveKind.CurrentUser, HiveKind.LocalMachine })
        {
            var (key, status) = Reg.TryOpen(RegPath.Of(hive, path), false);
            using var handle = key;
            // An unreadable user override must not be presented as a machine fallback.
            if (status == Reg.OpenStatus.Denied) return ("", hive);
            if (handle?.GetValue(valueName) is string value) return (value, hive);
        }
        return ("", HiveKind.CurrentUser);
    }

    private static (string ProgId, bool IsUserChoice, HiveKind Hive) ResolveProgId(string ext)
    {
        // 1. 用户在设置里指定过 → UserChoice
        var choicePath = RegPath.Hkcu($@"{UserChoiceRoot}\{ext}\UserChoice");
        var choice = Reg.GetString(choicePath, "ProgId");
        if (!string.IsNullOrWhiteSpace(choice))
            return (choice!, true, HiveKind.CurrentUser);

        // 2. Classes 默认值。OpenWithProgids 只是候选程序清单，不能据此推断默认程序。
        foreach (var hive in new[] { HiveKind.CurrentUser, HiveKind.LocalMachine })
        {
            var value = Reg.GetString(RegPath.Of(hive, $@"{ClassesRoot}\{ext}"));
            if (!string.IsNullOrWhiteSpace(value)) return (value!, false, hive);
        }

        return ("", false, HiveKind.CurrentUser);
    }

    /// <summary>打开系统默认应用设置；Windows 不支持用扩展名作为 registeredAppUser 定位。</summary>
    public static (bool Ok, string Message) OpenDefaultAppsSettings(string? extension = null)
    {
        try
        {
            return Native.OpenPath("ms-settings:defaultapps")
                ? (true, string.IsNullOrWhiteSpace(extension) ? "已打开系统默认应用设置" : $"已打开系统默认应用设置，请搜索「{extension}」选择默认程序")
                : (false, "无法打开系统默认应用设置，请在 Windows 设置中手动打开“默认应用”。");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>只登记扩展名关联，不创建探针文件，也不执行所选程序。</summary>
    public static (bool Ok, string Message) ShowOpenWith(string extension, IntPtr owner = default)
    {
        try
        {
            if (!extension.StartsWith('.')) extension = "." + extension;
            if (extension.Length < 2 || extension.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return (false, "扩展名无效，无法选择打开方式。");
            var info = new OpenAsInfo
            {
                File = "WinKit" + extension,
                // OAIF_ALLOW_REGISTRATION | OAIF_REGISTER_EXT；不带 OAIF_EXEC。
                Flags = 0x00000001 | 0x00000020
            };
            var result = SHOpenWithDialog(owner, ref info);
            if (result == unchecked((int)0x800704C7)) return (true, "已取消选择打开方式");
            return result >= 0
                ? (true, "打开方式选择已完成")
                : (false, $"无法打开对话框（错误码 0x{result:X8}）");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// 清理失效的程序关联：ProgID 的打开命令指向的文件已不存在。
    /// 只删「当前用户」下指向该 ProgID 的登记，不动 HKLM，且带快照。
    /// </summary>
    public static IReadOnlyList<FileAssocItem> GetInvalidTargets(IEnumerable<FileAssocItem> visibleItems, Func<string, bool?>? isMissing = null)
    {
        isMissing ??= IsExecutableMissing;
        return Array.AsReadOnly(visibleItems
            .Where(item => item.Hive == HiveKind.CurrentUser && !item.IsUserChoice && !item.IsSystemDefault
                && item.Extension.StartsWith('.') && item.Extension.IndexOfAny(['\\', '/']) < 0
                && !string.IsNullOrWhiteSpace(item.ProgId) && !string.IsNullOrWhiteSpace(item.Command)
                && isMissing(ContextMenuService.ExtractExecutable(item.Command)) == true)
            .DistinctBy(item => item.Extension, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static bool? IsExecutableMissing(string executable)
    {
        try
        {
            var path = Environment.ExpandEnvironmentVariables(executable);
            // 裸命令、网络位置和不可访问路径都不能证明文件已不存在。
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || path.Contains('%')) return null;
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root) || new DriveInfo(root).DriveType == DriveType.Network) return null;
            try { _ = File.GetAttributes(path); return false; }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    public int CleanInvalid(IReadOnlyList<FileAssocItem> confirmedTargets, Action<string>? progress = null)
    {
        // 空快照绝不回退到重新枚举全量。写入前只允许缩小已确认范围。
        var targets = GetInvalidTargets(confirmedTargets).Where(IsStillInvalid).ToArray();
        if (targets.Length == 0)
        {
            progress?.Invoke("当前确认范围内没有可清理的失效关联");
            return 0;
        }
        var removed = 0;
        var tracked = targets.Select(item => (HiveKind.CurrentUser, $@"{ClassesRoot}\{item.Extension}")).ToList();
        _journal.Record("清理失效的默认打开方式", tracked, () =>
        {
            foreach (var item in targets)
            {
                if (!IsStillInvalid(item)) continue;
                using var key = Registry.CurrentUser.OpenSubKey($@"{ClassesRoot}\{item.Extension}", writable: true);
                if (key?.GetValue("") is not string current || !string.Equals(current, item.ProgId, StringComparison.Ordinal)) continue;
                key.DeleteValue("", throwOnMissingValue: true);
                removed++;
            }
        });
        progress?.Invoke($"已清理 {removed} 个失效关联");
        return removed;
    }

    private static bool IsStillInvalid(FileAssocItem item)
    {
        var (choiceKey, choiceStatus) = Reg.TryOpen(RegPath.Hkcu($@"{UserChoiceRoot}\{item.Extension}\UserChoice"), false);
        using var choiceHandle = choiceKey;
        if (choiceStatus == Reg.OpenStatus.Denied) return false;
        var (extensionKey, extensionStatus) = Reg.TryOpen(RegPath.Hkcu($@"{ClassesRoot}\{item.Extension}"), false);
        using var extensionHandle = extensionKey;
        if (extensionStatus != Reg.OpenStatus.Ok) return false;
        try
        {
            var choice = choiceHandle?.GetValue("ProgId");
            if (choice is not null && (choice is not string choiceId || !string.IsNullOrWhiteSpace(choiceId))) return false;
            var (command, definitionHive) = ReadDefinition(item.ProgId, @"shell\open\command", "");
            return extensionHandle?.GetValue("") is string current && string.Equals(current, item.ProgId, StringComparison.Ordinal)
                && definitionHive == item.DefinitionHive && string.Equals(command, item.Command, StringComparison.Ordinal)
                && IsExecutableMissing(ContextMenuService.ExtractExecutable(command)) == true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenAsInfo
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string File;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Class;
        public uint Flags;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHOpenWithDialog(IntPtr hwndParent, ref OpenAsInfo info);
}
