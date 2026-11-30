using System.IO;
using Microsoft.Win32;

namespace WinKit.Services;

/// <summary>User-scoped, opt-in login launch registration. Never applied merely by starting the app.</summary>
public static class ResidentSettingsService
{
    private static readonly string RunKey = string.Join((char)92, "Software", "Microsoft", "Windows", "CurrentVersion", "Run");
    private const string ValueName = "WinKit.Resident";

    internal static string? StartupCommand(string? executable)
    {
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable) ||
            executable.Contains((char)34) || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        return string.Concat((char)34, executable, (char)34, " --resident");
    }

    public static bool ApplyStartup(bool enabled) => ApplyStartup(enabled, out _);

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
            if (enabled) key.SetValue(ValueName, command, RegistryValueKind.String);
            else key.DeleteValue(ValueName, throwOnMissingValue: false);
            message = enabled ? "已为当前用户启用登录后托盘监测" : "已关闭当前路径的登录启动";
            return true;
        }
        catch (Exception ex)
        {
            message = $"登录启动设置未更改：{ex.GetType().Name}";
            return false;
        }
    }
}
