using System.IO;
using Microsoft.Win32;

namespace WinKit.Services;

/// <summary>User-scoped, opt-in login launch registration. Never applied merely by starting the app.</summary>
public static class ResidentSettingsService
{
    private static readonly string RunKey = string.Join((char)92, "Software", "Microsoft", "Windows", "CurrentVersion", "Run");
    private static readonly string ApprovedKey = string.Join((char)92, "Software", "Microsoft", "Windows", "CurrentVersion", "Explorer", "StartupApproved", "Run");
    private const string ValueName = "WinKit.Resident";

    internal static string? StartupCommand(string? executable)
    {
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable) ||
            executable.Contains((char)34) || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        return string.Concat((char)34, executable, (char)34, " --resident");
    }

    /// <summary>
    /// 当前路径的登录启动是否真实生效：Run 值指向本程序，且未被任务管理器或 Windows 设置标记为禁用。
    /// 无法确认程序路径或读取失败时返回 null。
    /// </summary>
    public static bool? IsStartupActive()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var command = StartupCommand(Environment.ProcessPath);
        if (command is null) return null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
            if (key?.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string existing ||
                !string.Equals(existing, command, StringComparison.OrdinalIgnoreCase)) return false;
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: false);
            return !IsDisabledMarker(approved?.GetValue(ValueName));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>StartupApproved\Run 的首字节为奇数表示该启动项已被用户禁用（与「启动与服务」的判断一致）。</summary>
    private static bool IsDisabledMarker(object? state) => state is byte[] { Length: >= 4 } bytes && (bytes[0] & 1) == 1;

    public static bool ApplyStartup(bool enabled, out string message)
    {
        message = "";
        if (!OperatingSystem.IsWindows()) { message = "仅支持 Windows 当前用户登录启动"; return false; }
        var command = StartupCommand(Environment.ProcessPath);
        if (command is null) { message = "无法确认当前可执行文件路径"; return false; }
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
                ?? (enabled ? Registry.CurrentUser.CreateSubKey(RunKey, writable: true) : null);
            if (key is null) return !enabled;
            var existing = key.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (existing is not null && (existing is not string existingCommand ||
                !string.Equals(existingCommand, command, StringComparison.OrdinalIgnoreCase)))
            {
                message = "存在指向其他路径的 WinKit 登录启动项，请先在「启动与服务」核对并删除旧项";
                return false;
            }
            if (enabled)
            {
                // 先移除旧的「已禁用」标记再写 Run 值：否则重新勾选后 Windows 仍按禁用处理，登录时不会启动。
                using (var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true))
                {
                    if (approved is not null && IsDisabledMarker(approved.GetValue(ValueName)))
                        approved.DeleteValue(ValueName, throwOnMissingValue: false);
                }
                key.SetValue(ValueName, command, RegistryValueKind.String);
            }
            else key.DeleteValue(ValueName, throwOnMissingValue: false);
            message = enabled ? "已为当前用户启用登录后托盘监测" : "已关闭当前路径的登录启动";
            return true;
        }
        catch (Exception ex)
        {
            message = $"登录启动设置未更改：{ex.Message}";
            return false;
        }
    }
}
