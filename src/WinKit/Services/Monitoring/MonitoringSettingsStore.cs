using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WinKit.Services;

public interface IMonitoringDataProtector
{
    byte[] Protect(byte[] data);
    byte[] Unprotect(byte[] data);
}

/// <summary>Current-user DPAPI with an application purpose. No machine-wide decryptability or silent plaintext fallback.</summary>
public sealed class MonitoringUserDataProtector : IMonitoringDataProtector
{
    public byte[] Protect(byte[] data) => Transform(data, true);
    public byte[] Unprotect(byte[] data) => Transform(data, false);
    private static byte[] Transform(byte[] data, bool protect)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("监测存储需要 Windows 当前用户数据保护");
        var purpose = Encoding.UTF8.GetBytes("WinKit.Monitoring.v1");
        var input = new Blob { Size = data.Length, Data = Marshal.AllocHGlobal(data.Length) };
        var entropy = new Blob { Size = purpose.Length, Data = Marshal.AllocHGlobal(purpose.Length) };
        var output = new Blob();
        nint description = 0;
        try
        {
            Marshal.Copy(data, 0, input.Data, data.Length);
            Marshal.Copy(purpose, 0, entropy.Data, purpose.Length);
            var ok = protect ? CryptProtectData(ref input, "WinKit monitoring", ref entropy, 0, 0, 1, out output)
                : CryptUnprotectData(ref input, out description, ref entropy, 0, 0, 1, out output);
            if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error(), "监测数据保护失败");
            if (output.Size is < 0 or > 4 * 1024 * 1024) throw new CryptographicException("受保护记录大小无效");
            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            // Explicitly clear unmanaged plaintext before releasing allocations.
            if (input.Data != 0) { Marshal.Copy(new byte[input.Size], 0, input.Data, input.Size); Marshal.FreeHGlobal(input.Data); }
            if (entropy.Data != 0) Marshal.FreeHGlobal(entropy.Data);
            if (output.Data != 0) { if (!protect && output.Size > 0) Marshal.Copy(new byte[output.Size], 0, output.Data, output.Size); LocalFree(output.Data); }
            if (description != 0) LocalFree(description);
        }
    }
    [StructLayout(LayoutKind.Sequential)] private struct Blob { public int Size; public nint Data; }
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string description, ref Blob entropy, nint reserved, nint prompt, uint flags, out Blob output);
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, out nint description, ref Blob entropy, nint reserved, nint prompt, uint flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint memory);
}

/// <summary>Schema-limited JSON encrypted for the current user; bad/tampered configuration is reported, never silently applied.</summary>
public sealed class MonitoringSettingsStore
{
    private readonly string _path;
    private readonly IMonitoringDataProtector _protector;
    private readonly object _gate = new();
    public static string DefaultDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinKit", "Monitoring");
    public MonitoringSettingsStore(string? directory = null, IMonitoringDataProtector? protector = null)
    {
        _path = Path.Combine(Path.GetFullPath(directory ?? DefaultDirectory), "monitoring-settings.dat");
        _protector = protector ?? new MonitoringUserDataProtector();
    }
    public MonitoringSettings Load()
    {
        lock (_gate)
        {
            MonitoringStorageSafety.CheckPath(_path);
            if (!File.Exists(_path)) return new();
            if (new FileInfo(_path).Length > 1024 * 1024) throw new InvalidDataException("监测配置超过上限");
            var plaintext = _protector.Unprotect(File.ReadAllBytes(_path));
            try
            {
                var json = new JsonSerializerOptions { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow, MaxDepth = 16 };
                return (JsonSerializer.Deserialize<MonitoringSettings>(plaintext, json) ?? throw new InvalidDataException("监测配置为空")).Normalize();
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
    }
    public void Save(MonitoringSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
        {
            MonitoringStorageSafety.CheckPath(_path);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var plaintext = JsonSerializer.SerializeToUtf8Bytes(settings.Normalize());
            byte[] encrypted;
            try { encrypted = _protector.Protect(plaintext); } finally { CryptographicOperations.ZeroMemory(plaintext); }
            var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { stream.Write(encrypted); stream.Flush(flushToDisk: true); }
                MonitoringStorageSafety.CheckPath(_path);
                File.Move(temporary, _path, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}

internal static class MonitoringStorageSafety
{
    // Refuse redirected ancestors rather than writing/deleting outside the selected storage tree.
    internal static void CheckPath(string path)
    {
        var full = Path.GetFullPath(path);
        for (string? current = full; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("监测存储路径不能包含符号链接或重解析点");
    }
}
