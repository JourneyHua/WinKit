using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace WinKit.Services;

/// <summary>Read-only, bounded local collection. No audits are enabled, no firewall settings changed.</summary>
public sealed class MonitoringWindowsCollector : IMonitoringCollector
{
    private readonly ExposureSnapshotService _exposure = new();
    private readonly object _pathCacheGate = new();
    private readonly Dictionary<(int Pid, long Start), (string Path, DateTimeOffset ReadAt)> _pathCache = new();

    public Task<MonitoringProcessBatch> CaptureProcessesAsync(CancellationToken cancellationToken) => Task.Run(() =>
    {
        var items = new List<MonitoringProcessSample>();
        var missing = 0;
        var now = DateTimeOffset.UtcNow;
        var identities = new HashSet<(int Pid, long Start)>();
        var processes = Process.GetProcesses();
        try
        {
            foreach (var process in processes.Take(8192))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    static T? Read<T>(Func<T> getter) where T : struct { try { return getter(); } catch { return null; } }
                    // Avoid repeatedly loading image descriptions and file version resources every five seconds.
                    var handles = Read(() => process.HandleCount);
                    var commit = Read(() => process.PrivateMemorySize64);
                    var threads = Read(() => process.Threads.Count);
                    var start = Read(() => process.StartTime.ToUniversalTime().Ticks);
                    string name;
                    try { name = process.ProcessName; } catch { continue; }
                    var path = ReadProcessPath(process.Id, start, now, () => process.MainModule?.FileName ?? "");
                    if (start is > 0) identities.Add((process.Id, start.Value));
                    if (handles is null || commit is null || threads is null) missing++;
                    items.Add(new MonitoringProcessSample { ProcessId = process.Id, Name = name, ExecutablePath = path,
                        StartTimeUtcTicks = start, HandleCount = handles, CommitBytes = commit, ThreadCount = threads, WorkingSetBytes = Read(() => process.WorkingSet64) });
                }
                catch (InvalidOperationException) { missing++; }
                catch (Win32Exception) { missing++; }
            }
        }
        finally { foreach (var process in processes) process.Dispose(); }
        lock (_pathCacheGate)
            foreach (var key in _pathCache.Keys.Where(key => !identities.Contains(key)).ToArray()) _pathCache.Remove(key);
        return new MonitoringProcessBatch { CollectedAt = DateTimeOffset.UtcNow, Items = items.ToArray(),
            Issues = (missing > 0 ? new[] { $"{missing} 个进程的部分信息不可用（权限限制或已退出）" } : Array.Empty<string>())
                .Concat(processes.Length > 8192 ? ["进程数量超过8192，快照已截断"] : []).ToArray() };
    }, cancellationToken);

    // Both successful and denied reads are cached. Unknown start identities never borrow a path from another PID instance.
    internal string ReadProcessPath(int pid, long? start, DateTimeOffset now, Func<string> read)
    {
        if (start is not > 0) return "";
        var key = (pid, start.Value);
        lock (_pathCacheGate)
        {
            if (_pathCache.TryGetValue(key, out var cached) && now >= cached.ReadAt && now - cached.ReadAt < TimeSpan.FromMinutes(5)) return cached.Path;
            string path;
            try { path = read(); } catch { path = ""; }
            _pathCache[key] = (path, now);
            while (_pathCache.Count > 8192) _pathCache.Remove(_pathCache.MinBy(pair => pair.Value.ReadAt).Key);
            return path;
        }
    }

    public Task<MonitoringSystemSample> CaptureSystemAsync(CancellationToken cancellationToken) => Task.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var data = new PerformanceInformation { Size = (uint)Marshal.SizeOf<PerformanceInformation>() };
        if (!GetPerformanceInfo(ref data, data.Size)) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取系统提交信息");
        static long Bytes(nuint pages, nuint size) => checked((long)pages * (long)size);
        return new MonitoringSystemSample { CollectedAt = DateTimeOffset.UtcNow, CommitTotalBytes = Bytes(data.CommitTotal, data.PageSize),
            CommitLimitBytes = Bytes(data.CommitLimit, data.PageSize), PhysicalTotalBytes = Bytes(data.PhysicalTotal, data.PageSize),
            PhysicalAvailableBytes = Bytes(data.PhysicalAvailable, data.PageSize) };
    }, cancellationToken);

    public Task<ExposureSnapshot> CaptureExposureAsync(CancellationToken cancellationToken) => _exposure.CaptureAsync(cancellationToken);

    public async Task<MonitoringSecuritySample> CaptureSecurityAsync(CancellationToken cancellationToken)
    {
        const string script = "$ErrorActionPreference='Stop';$f=$null;$d=$null;$i=@();try{$p=@(Get-NetFirewallProfile -ErrorAction Stop);if($p.Count -eq 0){throw 'NoProfiles'};$f=(@($p|Where-Object{-not $_.Enabled}).Count -eq 0)}catch{$i+='防火墙状态无法读取（权限或组件不可用）'};try{$m=Get-MpComputerStatus -ErrorAction Stop;$d=[bool]$m.RealTimeProtectionEnabled}catch{$i+='Defender状态无法读取（权限或组件不可用）'};[pscustomobject]@{firewall=$f;defender=$d;issues=$i}|ConvertTo-Json -Compress -Depth 3";
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe"),
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("-NoLogo"); start.ArgumentList.Add("-NoProfile"); start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes("[Console]::OutputEncoding=[Text.UTF8Encoding]::new();" + script)));
        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new InvalidOperationException("安全状态查询子进程未启动");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var registration = deadline.Token.Register(() => { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { } });
        async Task<string> ReadOutputAsync(TextReader reader, int maximum)
        {
            try { return await ReadBoundedAsync(reader, maximum, deadline.Token).ConfigureAwait(false); }
            catch { deadline.Cancel(); throw; } // Oversize/broken output also cancels and terminates only our query child.
        }
        var outputTask = ReadOutputAsync(process.StandardOutput, 32 * 1024);
        var errorTask = ReadOutputAsync(process.StandardError, 4096);
        var exitTask = process.WaitForExitAsync(deadline.Token);
        // WhenAll observes every output task on failure/cancellation; no detached reader exception is left behind.
        await Task.WhenAll(outputTask, errorTask, exitTask).ConfigureAwait(false);
        var output = await outputTask.ConfigureAwait(false);
        if (process.ExitCode != 0) throw new InvalidOperationException($"安全状态查询失败，退出码 {process.ExitCode}");
        using var json = JsonDocument.Parse(output);
        var root = json.RootElement;
        static bool? Boolean(JsonElement root, string name) => root.TryGetProperty(name, out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False ? p.GetBoolean() : null;
        var issues = new List<string>();
        if (root.TryGetProperty("issues", out var i) && i.ValueKind == JsonValueKind.Array)
            issues.AddRange(i.EnumerateArray().Select(v => v.GetString() ?? "").Take(16));
        var disks = await Task.Run(() =>
        {
            var values = new List<MonitoringDiskSample>();
            foreach (var drive in DriveInfo.GetDrives().Take(64))
            {
                deadline.Token.ThrowIfCancellationRequested();
                var identity = new StringBuilder(64);
                var volumeId = GetVolumeNameForVolumeMountPoint(drive.Name, identity, identity.Capacity) ? identity.ToString() : "";
                try
                {
                    if (drive.DriveType != DriveType.Fixed) continue;
                    if (!drive.IsReady || volumeId.Length == 0) throw new IOException("卷状态或身份未知");
                    values.Add(new() { Name = drive.Name, VolumeId = volumeId, TotalBytes = drive.TotalSize, AvailableBytes = drive.AvailableFreeSpace });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    values.Add(new() { Name = drive.Name, VolumeId = volumeId, IsAvailable = false });
                    issues.Add($"卷 {drive.Name} 身份或余量不可读取；旧告警保留为过期");
                }
            }
            return values.ToArray();
        }, deadline.Token).ConfigureAwait(false);
        return new MonitoringSecuritySample { CollectedAt = DateTimeOffset.UtcNow, FirewallEnabled = Boolean(root, "firewall"),
            DefenderEnabled = Boolean(root, "defender"), Disks = disks, Issues = issues.ToArray() };
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string volumeMountPoint, StringBuilder volumeName, int bufferLength);

    internal static async Task<string> ReadBoundedAsync(TextReader reader, int maximum, CancellationToken cancellationToken)
    {
        var result = new StringBuilder();
        var buffer = new char[2048];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (result.Length + read > maximum) throw new InvalidDataException("采集输出超过允许上限");
            result.Append(buffer, 0, read);
        }
        return result.ToString();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInformation
    {
        public uint Size;
        public nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }
    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPerformanceInfo(ref PerformanceInformation information, uint size);
}
