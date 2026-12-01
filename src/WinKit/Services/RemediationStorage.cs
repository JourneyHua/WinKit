using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace WinKit.Services;

public interface IRemediationRecoveryStore
{
    IReadOnlyList<RemediationRecoveryRecord> Load();
    RemediationRecoveryRead LoadWithDiagnostics() => new(Load());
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
    private readonly Func<byte[], bool, byte[]> _protect;
    private readonly Func<DateTimeOffset> _utcNow;
    internal static readonly TimeSpan CompletedRetention = TimeSpan.FromDays(30);
    public RemediationRecoveryStore(string? directory = null) : this(directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinKit", "Remediation"), Protect) { }
    internal RemediationRecoveryStore(string directory, Func<byte[], bool, byte[]> protect, Func<DateTimeOffset>? utcNow = null)
    { _directory = directory; _protect = protect; _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow); }
    public IReadOnlyList<RemediationRecoveryRecord> Load() => LoadWithDiagnostics().Records;
    public RemediationRecoveryRead LoadWithDiagnostics()
    {
        if (!Directory.Exists(_directory)) return new([]);
        RemediationFileAccess.ValidatePath(_directory);
        var result = new List<RemediationRecoveryRecord>();
        var failed = 0;
        var readableCount = 0;
        // Enumeration failures remain visible as a whole-store error; individual files never hide their readable peers.
        // GUID filenames have no chronological meaning: authenticate each record before selecting the newest.
        var paths = Directory.EnumerateFiles(_directory, "*.record");
        foreach (var path in paths)
        {
            byte[]? plaintext = null;
            try
            {
                var id = Path.GetFileNameWithoutExtension(path); RemediationSafety.ValidId(id);
                plaintext = _protect(new RemediationFileAccess().Read(path, 256 * 1024), false);
                var record = JsonSerializer.Deserialize<RemediationRecoveryRecord>(plaintext);
                if (record is null || record.Id != id || !Enum.IsDefined(record.Kind) || !Enum.IsDefined(record.State)
                    || record.CreatedAt == default || record.Target is null || record.Summary is null
                    || record.Evidence is null || record.Evidence.Any(e => e is null) || record.OtherTunnelStates is null
                    || record.OtherTunnelStates.Any(p => p.Value is null)
                    || new[] { record.ServiceName, record.OriginalServiceState, record.ServiceFingerprint, record.ExpectedServiceState,
                        record.ConfigPath, record.OriginalHash, record.ChangedHash, record.TunnelName, record.FrpcPath, record.FrpcHash }.Any(s => s is null)) throw new InvalidDataException("恢复记录结构或身份不一致");
                // Pending, applied, failed and unreadable records keep their recovery authority without an age limit.
                // Old records lacking completion metadata start their retention window at the last persisted update.
                var completed = record.CompletedAt ?? new DateTimeOffset(File.GetLastWriteTimeUtc(path));
                if (record.State == RemediationState.Recovered && _utcNow() - completed > CompletedRetention)
                {
                    var backup = RemediationFileAccess.ValidatePath(Path.Combine(_directory, id + ".backup"));
                    if (File.Exists(backup)) File.Delete(backup);
                    File.Delete(RemediationFileAccess.ValidatePath(path));
                    continue;
                }
                readableCount++;
                result.Add(record);
                if (result.Count > 512)
                {
                    var oldest = result.OrderBy(r => r.CreatedAt).ThenByDescending(r => r.Id, StringComparer.Ordinal).First();
                    result.Remove(oldest);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException or CryptographicException or System.ComponentModel.Win32Exception) { failed++; }
            finally { if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext); }
        }
        return new(result.OrderByDescending(r => r.CreatedAt).ThenBy(r => r.Id, StringComparer.Ordinal).ToArray(), failed, readableCount > 512);
    }
    public void Save(RemediationRecoveryRecord record, byte[]? originalConfig = null)
    {
        RemediationSafety.ValidId(record.Id); RemediationFileAccess.ValidatePath(_directory);
        Directory.CreateDirectory(_directory); RemediationFileAccess.ValidatePath(_directory);
        if (originalConfig is not null)
        {
            var backup = Path.Combine(_directory, record.Id + ".backup");
            if (File.Exists(backup)) throw new InvalidDataException("恢复备份已存在，拒绝覆盖");
            AtomicWrite(backup, _protect(originalConfig, true));
        }
        if (record.State == RemediationState.Recovered) record.CompletedAt ??= _utcNow();
        AtomicWrite(Path.Combine(_directory, record.Id + ".record"), _protect(JsonSerializer.SerializeToUtf8Bytes(record), true));
    }
    public byte[] ReadOriginalConfig(string id) => _protect(new RemediationFileAccess().Read(Path.Combine(_directory, RemediationSafety.ValidId(id) + ".backup"), 3 * 1024 * 1024), false);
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
        finally { for (var i = 0; i < bytes.Length; i++) Marshal.WriteByte(input.Data, i, 0); Marshal.FreeHGlobal(input.Data); if (output.Data != 0) { if (!encrypt) for (var i = 0; i < output.Size; i++) Marshal.WriteByte(output.Data, i, 0); LocalFree(output.Data); } }
    }
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string description, nint entropy, nint reserved, nint prompt, uint flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, nint description, nint entropy, nint reserved, nint prompt, uint flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint memory);
}
