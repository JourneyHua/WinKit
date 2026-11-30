using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WinKit.Services;

public interface IRemediationRecoveryStore
{
    IReadOnlyList<RemediationRecoveryRecord> Load();
    void Save(RemediationRecoveryRecord record, byte[]? originalConfig = null);
    byte[] ReadOriginalConfig(string id);
}

public interface IRemediationFileAccess
{
    byte[] Read(string path, int maxBytes = 2 * 1024 * 1024);
    void WriteIfHash(string path, string expectedHash, byte[] content);
}

/// <summary>Refuses remote, alternate-stream and reparse paths. Writes compare the hash while holding an exclusive writer handle.</summary>
public sealed class RemediationFileAccess : IRemediationFileAccess
{
    public static string ValidatePath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\", StringComparison.Ordinal) || path.IndexOf(':', 2) >= 0)
            throw new InvalidDataException("仅支持明确的本机绝对路径，不能是网络路径或备用数据流");
        var full = Path.GetFullPath(path);
        for (var part = full; !string.IsNullOrEmpty(part); part = Path.GetDirectoryName(part))
            if ((File.Exists(part) || Directory.Exists(part)) && (File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("不支持符号链接或联接路径");
        return full;
    }
    public byte[] Read(string path, int maxBytes = 2 * 1024 * 1024)
    {
        path = ValidatePath(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > maxBytes) throw new InvalidDataException("文件过大，不能安全预览");
        var bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        return bytes;
    }
    public void WriteIfHash(string path, string expectedHash, byte[] content)
    {
        path = ValidatePath(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        if (file.Length > 2 * 1024 * 1024) throw new InvalidDataException("配置过大");
        var current = new byte[checked((int)file.Length)]; file.ReadExactly(current);
        if (RemediationSafety.Sha256(current) != expectedHash) throw new InvalidDataException("配置已被其他程序修改；拒绝覆盖");
        file.Position = 0; file.Write(content); file.SetLength(content.Length); file.Flush(flushToDisk: true);
    }
}

/// <summary>User-bound DPAPI protects both recovery authority and config credentials. No plaintext backup or config is logged.</summary>
public sealed class RemediationRecoveryStore : IRemediationRecoveryStore
{
    private readonly string _directory;
    public RemediationRecoveryStore(string? directory = null) => _directory = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinKit", "Remediation");
    public IReadOnlyList<RemediationRecoveryRecord> Load()
    {
        if (!Directory.Exists(_directory)) return [];
        RemediationFileAccess.ValidatePath(_directory);
        var result = new List<RemediationRecoveryRecord>();
        foreach (var path in Directory.EnumerateFiles(_directory, "*.record").OrderByDescending(File.GetLastWriteTimeUtc).Take(512))
        {
            var id = Path.GetFileNameWithoutExtension(path); RemediationSafety.ValidId(id);
            var bytes = new RemediationFileAccess().Read(path, 256 * 1024);
            var record = JsonSerializer.Deserialize<RemediationRecoveryRecord>(Protect(bytes, false)) ?? throw new InvalidDataException("恢复记录损坏");
            if (record.Id != id) throw new InvalidDataException("恢复记录身份不一致");
            result.Add(record);
        }
        return result.OrderByDescending(r => r.CreatedAt).ToArray();
    }
    public void Save(RemediationRecoveryRecord record, byte[]? originalConfig = null)
    {
        RemediationSafety.ValidId(record.Id); RemediationFileAccess.ValidatePath(_directory);
        Directory.CreateDirectory(_directory); RemediationFileAccess.ValidatePath(_directory);
        if (originalConfig is not null)
        {
            var backup = Path.Combine(_directory, record.Id + ".backup");
            if (File.Exists(backup)) throw new InvalidDataException("恢复备份已存在，拒绝覆盖");
            AtomicWrite(backup, Protect(originalConfig, true));
        }
        AtomicWrite(Path.Combine(_directory, record.Id + ".record"), Protect(JsonSerializer.SerializeToUtf8Bytes(record), true));
    }
    public byte[] ReadOriginalConfig(string id) => Protect(new RemediationFileAccess().Read(Path.Combine(_directory, RemediationSafety.ValidId(id) + ".backup"), 3 * 1024 * 1024), false);
    private static void AtomicWrite(string path, byte[] bytes)
    {
        RemediationFileAccess.ValidatePath(path);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { file.Write(bytes); file.Flush(true); } File.Move(temp, path, true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    [StructLayout(LayoutKind.Sequential)] private struct Blob { public int Size; public nint Data; }
    private static byte[] Protect(byte[] bytes, bool encrypt)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("恢复存储需要Windows DPAPI");
        var input = new Blob { Size = bytes.Length, Data = Marshal.AllocHGlobal(bytes.Length) }; Blob output = default;
        try
        {
            Marshal.Copy(bytes, 0, input.Data, bytes.Length);
            var ok = encrypt ? CryptProtectData(ref input, "WinKit remediation", 0, 0, 0, 1, out output) : CryptUnprotectData(ref input, 0, 0, 0, 0, 1, out output);
            if (!ok) throw new CryptographicException("恢复记录加密或验证失败，请使用创建记录的Windows账户");
            var result = new byte[output.Size]; Marshal.Copy(output.Data, result, 0, result.Length); return result;
        }
        finally { for (var i = 0; i < bytes.Length; i++) Marshal.WriteByte(input.Data, i, 0); Marshal.FreeHGlobal(input.Data); if (output.Data != 0) LocalFree(output.Data); }
    }
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string description, nint entropy, nint reserved, nint prompt, uint flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, nint description, nint entropy, nint reserved, nint prompt, uint flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint memory);
}
