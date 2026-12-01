using System.Text.Json;

namespace WinKit.Services;

/// <summary>两页共用一次存储采集；并发读取合并，成功快照短暂复用，失败可立即重试。</summary>
internal sealed class SmartQueryService
{
    internal static SmartQueryService Shared { get; } = new();
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(15);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<Task<(int ExitCode, string StdOut, string? StdErr)>> _run;
    private (int ExitCode, string StdOut, string? StdErr)? _cached;
    private DateTime _cachedAt;

    internal SmartQueryService(Func<Task<(int ExitCode, string StdOut, string? StdErr)>>? run = null)
        => _run = run ?? QueryAsync;

    internal async Task<(int ExitCode, string StdOut, string? StdErr)> ReadAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_cached is { } cached && DateTime.UtcNow - _cachedAt < CacheLifetime) return cached;
            var result = await _run().ConfigureAwait(false);
            if (result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.StdOut) && string.IsNullOrWhiteSpace(result.StdErr))
            {
                try
                {
                    using var document = JsonDocument.Parse(result.StdOut);
                    if (document.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        _cached = result;
                        _cachedAt = DateTime.UtcNow;
                    }
                }
                catch (JsonException) { } // 解析失败不缓存，下次刷新可以重试。
            }
            return result;
        }
        finally { _gate.Release(); }
    }

    private static Task<(int ExitCode, string StdOut, string? StdErr)> QueryAsync()
    {
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(Script));
        return AppManagerService.RunProcessAsync("powershell.exe",
            $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}", TimeSpan.FromSeconds(40));
    }

    // Windows PowerShell 的重定向输出必须显式使用 UTF-8；预测位缺失保持 null。
    private const string Script = """
        try { [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false) } catch { }
        $ErrorActionPreference = 'SilentlyContinue'
        $devices = @(Get-CimInstance -ClassName Win32_DiskDrive | ForEach-Object {
            [pscustomobject]@{ index = [int]$_.Index; model = [string]$_.Model; serial = [string]$_.SerialNumber; pnp = [string]$_.PNPDeviceID }
        })
        $disks = @(Get-PhysicalDisk | ForEach-Object {
            $r = $_ | Get-StorageReliabilityCounter
            [pscustomobject]@{
                name = [string]$_.FriendlyName
                media = [string]$_.MediaType
                health = [string]$_.HealthStatus
                size = [long]$_.Size
                serial = [string]$_.SerialNumber
                temp = if ($r -and $null -ne $r.Temperature) { [int]$r.Temperature } else { $null }
                wear = if ($r -and $null -ne $r.Wear) { [int]$r.Wear } else { $null }
                hours = if ($r -and $null -ne $r.PowerOnHours) { [long]$r.PowerOnHours } else { $null }
                readErr = if ($r -and $null -ne $r.ReadErrorsTotal) { [long]$r.ReadErrorsTotal } else { $null }
                writeErr = if ($r -and $null -ne $r.WriteErrorsTotal) { [long]$r.WriteErrorsTotal } else { $null }
            }
        })
        $smart = @(Get-CimInstance -Namespace root/wmi -ClassName MSStorageDriver_FailurePredictStatus | ForEach-Object {
            [pscustomobject]@{ instance = [string]$_.InstanceName; predict = if ($null -ne $_.PredictFailure) { [bool]$_.PredictFailure } else { $null } }
        })
        $data = @(Get-CimInstance -Namespace root/wmi -ClassName MSStorageDriver_FailurePredictData | ForEach-Object {
            $bytes = $_.VendorSpecific
            [pscustomobject]@{ inst = [string]$_.InstanceName; bytes = $(if ($null -eq $bytes) { '' } else { [Convert]::ToBase64String($bytes) }) }
        })
        $thresholds = @(Get-CimInstance -Namespace root/wmi -ClassName MSStorageDriver_FailurePredictThresholds | ForEach-Object {
            $bytes = $_.VendorSpecific
            [pscustomobject]@{ inst = [string]$_.InstanceName; bytes = $(if ($null -eq $bytes) { '' } else { [Convert]::ToBase64String($bytes) }) }
        })
        [pscustomobject]@{ disks = $disks; devices = $devices; smart = $smart; data = $data; thresholds = $thresholds } | ConvertTo-Json -Depth 6 -Compress
        """;

    internal static string? MatchInstance(string pnp, IEnumerable<string> instances)
    {
        if (string.IsNullOrWhiteSpace(pnp)) return null;
        var id = pnp.Trim();
        string? match = null;
        foreach (var instance in instances)
        {
            var candidate = instance.Trim();
            // 只接受完整 PNP 标识或 WMI 附加的 _数字；不按普通前缀或数组顺序猜测。
            var same = candidate.Equals(id, StringComparison.OrdinalIgnoreCase);
            if (!same && candidate.StartsWith(id + "_", StringComparison.OrdinalIgnoreCase))
            {
                var suffix = candidate.AsSpan(id.Length + 1);
                same = suffix.Length > 0;
                foreach (var c in suffix)
                    if (c is < '0' or > '9') { same = false; break; }
            }
            if (!same) continue;
            if (match is not null) return null; // 重复或矛盾候选保持未知。
            match = instance;
        }
        return match;
    }
}
