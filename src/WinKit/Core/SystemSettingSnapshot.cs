using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace WinKit.Core;

/// <summary>可持久化的系统设置逆操作；只允许固定的本机任务和服务设置，不保存任意命令。</summary>
public sealed class SystemSettingSnapshot
{
    private static readonly Encoding OemEncoding = CreateOemEncoding();
    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

    private static Encoding CreateOemEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding((int)GetOEMCP());
    }

    public string Kind { get; set; } = "";
    public string Target { get; set; } = "";
    public string Value { get; set; } = "";

    [JsonIgnore]
    public bool RequiresAdmin => Kind == "ServiceStartType";

    [JsonIgnore]
    public string DisplayText => Kind switch
    {
        "ScheduledTaskEnabled" => $"计划任务 {Target}：{(Value == "true" ? "启用" : "禁用")}",
        "ServiceStartType" => $"服务 {Target} 启动类型：{Value switch { "boot" => "引导", "system" => "系统", "auto" => "自动", "delayed-auto" => "自动（延迟启动）", "demand" => "手动", "disabled" => "禁用", _ => "未知" }}",
        _ => "未知系统设置"
    };

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Target) || Target.Length > 512 || Target.Any(char.IsControl))
            throw new InvalidDataException("系统设置目标无效。");
        switch (Kind)
        {
            case "ScheduledTaskEnabled":
                if (!Target.StartsWith('\\') || Target.EndsWith('\\') || Target.Contains("\\\\", StringComparison.Ordinal)
                    || Target.Split('\\').Skip(1).Any(p => p is "." or ".." || p.IndexOfAny(['"', '/', ':', '*', '?', '<', '>', '|']) >= 0)
                    || Value is not ("true" or "false"))
                    throw new InvalidDataException("计划任务设置无效。");
                break;
            case "ServiceStartType":
                if (Target.Length > 256 || Target.IndexOfAny(['\\', '/', '"']) >= 0
                    || Value is not ("boot" or "system" or "auto" or "delayed-auto" or "demand" or "disabled"))
                    throw new InvalidDataException("服务启动类型设置无效。");
                break;
            default:
                throw new InvalidDataException("不支持的系统设置种类。");
        }
    }

    public SystemSettingSnapshot CaptureCurrent()
    {
        Validate();
        var current = new SystemSettingSnapshot { Kind = Kind, Target = Target };
        if (Kind == "ServiceStartType")
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var service = root.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{Target}")
                ?? throw new InvalidOperationException($"服务已不存在：{Target}");
            if (service.GetValue("Start", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not int start)
                throw new InvalidDataException($"无法读取服务启动类型：{Target}");
            current.Value = start switch
            {
                0 => "boot", 1 => "system",
                2 => service.GetValue("DelayedAutoStart") is int delayed && delayed != 0 ? "delayed-auto" : "auto",
                3 => "demand", 4 => "disabled",
                _ => throw new InvalidDataException($"服务启动类型不受支持：{Target}")
            };
        }
        else
        {
            object? scheduler = null, folder = null, task = null;
            try
            {
                var type = Type.GetTypeFromProgID("Schedule.Service")
                    ?? throw new InvalidOperationException("任务计划程序不可用。");
                scheduler = Activator.CreateInstance(type)
                    ?? throw new InvalidOperationException("无法连接任务计划程序。");
                ((dynamic)scheduler).Connect();
                var split = Target.LastIndexOf('\\');
                folder = ((dynamic)scheduler).GetFolder(split == 0 ? @"\" : Target[..split]);
                task = ((dynamic)folder).GetTask(Target[(split + 1)..]);
                current.Value = (bool)((dynamic)task).Enabled ? "true" : "false";
            }
            finally
            {
                Release(task);
                Release(folder);
                Release(scheduler);
            }
        }
        current.Validate();
        return current;
    }

    public void Restore()
    {
        Validate();
        var info = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, Kind == "ServiceStartType" ? "sc.exe" : "schtasks.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.StandardOutputEncoding = OemEncoding;
        info.StandardErrorEncoding = OemEncoding;
        var args = Kind == "ServiceStartType"
            ? new[] { "config", Target, "start=", Value }
            : new[] { "/Change", "/TN", Target, Value == "true" ? "/ENABLE" : "/DISABLE" };
        foreach (var argument in args) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("无法启动系统设置命令。");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(15000))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"系统设置命令超时，请重新读取确认：{Target}");
        }
        var stdout = output.GetAwaiter().GetResult().Trim();
        var stderr = error.GetAwaiter().GetResult().Trim();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"系统设置失败（{process.ExitCode}）：{(stderr.Length > 0 ? stderr : stdout)}");
        if (CaptureCurrent().Value != Value)
            throw new InvalidOperationException($"命令已提交，但系统设置未达到预期：{Target}");
    }

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value);
    }
}
