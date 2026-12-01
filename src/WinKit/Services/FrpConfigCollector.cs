using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WinKit.Services;

internal sealed class FrpConfigCollector
{
    private const int MaximumConfigBytes = 256 * 1024;
    private const int MaximumProcesses = 16;

    internal async Task<(IReadOnlyList<FrpTunnelItem> Items, IReadOnlyList<string> Issues, IReadOnlyList<string> Notes)> CaptureAsync(CancellationToken cancellationToken)
    {
        // Name enumeration needs no process access; skip the PowerShell/CIM query when no frpc.exe is running.
        if (!AnyFrpcProcess()) return ([], [], []);
        // The fixed read-only query is not logged. Command lines stay private and are never returned as evidence.
        const string script = "[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false); $ErrorActionPreference='Stop'; "
            + "@(Get-CimInstance Win32_Process -Filter \"Name='frpc.exe'\" | Select-Object -First 17 | ForEach-Object { "
            + "[pscustomobject]@{Pid=[int]$_.ProcessId; Path=[string]$_.ExecutablePath; Command=[string]$_.CommandLine; "
            + "StartTicks=if ($_.CreationDate) {$_.CreationDate.ToUniversalTime().Ticks} else {0}} }) | ConvertTo-Json -Compress -Depth 3";
        var powershell = ExposureCommandRunner.SystemExecutable(Path.Combine("WindowsPowerShell", "v1.0", "powershell.exe"));
        var query = await ExposureCommandRunner.RunAsync(powershell,
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))],
            512 * 1024, TimeSpan.FromSeconds(6), cancellationToken).ConfigureAwait(false);
        if (query.ExitCode != 0) return ([], [$"frpc 进程命令行查询失败（退出码 {query.ExitCode}）；没有据此推断不存在隧道"], []);
        if (string.IsNullOrWhiteSpace(query.Output)) return ([], [], []);
        using var document = JsonDocument.Parse(query.Output, new JsonDocumentOptions { MaxDepth = 8 });
        var records = document.RootElement.ValueKind == JsonValueKind.Array
            ? document.RootElement.EnumerateArray().ToArray() : [document.RootElement];
        var tunnels = new List<FrpTunnelItem>();
        var issues = new List<string>();
        var notes = new List<string>();
        if (records.Length > MaximumProcesses) notes.Add("frpc 进程最多检查 16 个，余下实例未采集");
        foreach (var record in records.Take(MaximumProcesses))
        {
            cancellationToken.ThrowIfCancellationRequested();
            int pid = 0;
            try
            {
                pid = record.GetProperty("Pid").GetInt32();
                var executablePath = record.GetProperty("Path").GetString() ?? "";
                var commandLine = record.GetProperty("Command").GetString() ?? "";
                var cimStartTicks = record.GetProperty("StartTicks").GetInt64();
                if (!FrpProcessEvidence.TryGetExplicitConfigPath(commandLine, executablePath, out var configPath))
                { issues.Add($"frpc PID {pid} 未获得唯一、显式、本地绝对 .ini/.toml 配置路径（或有不支持的启动参数），未猜测映射"); continue; }
                using var process = Process.GetProcessById(pid);
                _ = process.SafeHandle;
                var startTicks = process.StartTime.ToUniversalTime().Ticks;
                var actualPath = process.MainModule?.FileName ?? "";
                // CIM creation time is microsecond precision. Match that precision, then use the held process handle.
                if (cimStartTicks <= 0 || startTicks / 10 != cimStartTicks / 10
                    || !actualPath.Equals(executablePath, StringComparison.OrdinalIgnoreCase) || process.HasExited)
                { issues.Add($"frpc PID {pid} 的进程身份在采样期间变化，未确认配置"); continue; }
                var bytes = await ReadLocalConfigAsync(configPath, cancellationToken).ConfigureAwait(false);
                var fingerprint = Convert.ToHexString(SHA256.HashData(bytes));
                var text = new UTF8Encoding(false, true).GetString(bytes);
                var parsed = FrpConfigParser.Parse(configPath, text);
                foreach (var issue in parsed.Issues)
                {
                    var target = issue.Contains("映射上限", StringComparison.Ordinal) ? notes : issues;
                    target.Add($"frpc PID {pid}：{issue}");
                }
                if (parsed.Entries.Count == 0) continue;
                var recheckBytes = await ReadLocalConfigAsync(configPath, cancellationToken).ConfigureAwait(false);
                var recheckFingerprint = Convert.ToHexString(SHA256.HashData(recheckBytes));
                if (!fingerprint.Equals(recheckFingerprint, StringComparison.Ordinal)
                    || process.HasExited || process.StartTime.ToUniversalTime().Ticks != startTicks)
                { issues.Add($"frpc PID {pid} 的配置或进程在读取期间变化，未确认映射"); continue; }
                foreach (var entry in parsed.Entries)
                {
                    if (tunnels.Count >= 128) { notes.Add("frpc 映射总数达到 128 条上限，余下映射未采集"); break; }
                    tunnels.Add(new FrpTunnelItem
                    {
                        Name = entry.Name, Type = entry.Type, LocalAddress = entry.LocalAddress,
                        LocalPort = entry.LocalPort, RemotePort = entry.RemotePort, Enabled = entry.Enabled,
                        ConfigPath = configPath, ConfigFingerprint = fingerprint,
                        Format = Path.GetExtension(configPath).TrimStart('.').ToLowerInvariant(),
                        FrpcPath = executablePath, ProcessId = pid, ProcessStartTimeUtcTicks = startTicks,
                        ConfirmedProcessConfig = true,
                        Evidence = "frpc 活进程身份、显式 -c/--config 本地路径、两次磁盘 SHA-256 指纹匹配；仅确认当前磁盘配置关联，未确认已加载内容、服务器接受、运行状态或公网可达",
                        RuntimeStatus = "磁盘配置候选；未验证已加载、服务器接受或公网可达"
                    });
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (UnauthorizedAccessException)
            {
                notes.Add($"frpc PID {pid} 的配置权限不足，未读取不代表没有映射");
            }
            catch (Exception exception)
            {
                issues.Add($"frpc PID {pid} 的配置关联不可确认：{ExposureCommandRunner.DescribeFailure(exception)}");
            }
        }
        return (tunnels.ToArray(), issues.Distinct(StringComparer.Ordinal).ToArray(), notes.Distinct(StringComparer.Ordinal).ToArray());
    }

    private static bool AnyFrpcProcess()
    {
        Process[] processes;
        try { processes = Process.GetProcessesByName("frpc"); }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) { return true; }
        foreach (var process in processes) process.Dispose();
        return processes.Length > 0;
    }

    private static async Task<byte[]> ReadLocalConfigAsync(string path, CancellationToken cancellationToken)
    {
        if (!FrpProcessEvidence.IsLocalAbsoluteFile(path)) throw new InvalidDataException("仅允许本地绝对路径");
        var root = Path.GetPathRoot(path) ?? throw new InvalidDataException("路径缺少根目录");
        var drive = new DriveInfo(root);
        if (drive.DriveType is not DriveType.Fixed and not DriveType.Removable) throw new InvalidDataException("仅允许本地磁盘配置");
        // Reject reparse points, including ancestor junctions, to avoid a nominally local path resolving to a remote target.
        var component = path;
        while (component.Length >= root.Length)
        {
            if ((File.GetAttributes(component) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("重解析路径不在自动读取范围");
            var parent = Path.GetDirectoryName(component);
            if (parent is null || parent.Equals(component, StringComparison.Ordinal)) break;
            component = parent;
        }
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length is <= 0 or > MaximumConfigBytes) throw new InvalidDataException("配置为空或超过字节上限");
        var result = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(result, cancellationToken).ConfigureAwait(false);
        var extra = new byte[1];
        if (await stream.ReadAsync(extra, cancellationToken).ConfigureAwait(false) != 0) throw new InvalidDataException("读取期间配置增长");
        return result;
    }
}
