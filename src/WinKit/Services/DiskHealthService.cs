using System.IO;
using System.Text.Json;

namespace WinKit.Services;

public sealed class DiskHealthItem
{
    public string Name { get; init; } = "";
    public string MediaType { get; init; } = "";
    public string HealthText { get; init; } = "";
    public long Size { get; init; }
    public string SizeText => ThisPcService.FormatSize(Size);
    public string Serial { get; init; } = "";
    public string DeviceIdentity { get; init; } = "";

    public int? Temperature { get; init; }
    public int? Wear { get; init; }
    public long? PowerOnHours { get; init; }
    public long? ReadErrors { get; init; }
    public long? WriteErrors { get; init; }
    public bool? PredictFailure { get; init; }

    public string TemperatureText => Temperature is > 0 ? $"{Temperature} °C" : "—";
    public string WearText => Wear is >= 0 and <= 100 ? $"{Wear}%" : "—";
    public string HoursText => PowerOnHours is > 0 ? $"{PowerOnHours} 小时" : "—";
    public string ErrorText => ReadErrors is null && WriteErrors is null
        ? "—"
        : $"{ReadErrors?.ToString() ?? "—"} / {WriteErrors?.ToString() ?? "—"}";

    /// <summary>
    /// 合并列：磨损 / 温度 / 通电 / 读写错误原先占 4 列共 360px，
    /// 把磁盘型号列挤到 97px（1200 窗口）甚至 20px（1000 窗口）。
    /// </summary>
    public string HealthDetail
    {
        get
        {
            var parts = new List<string>();

            if (Wear is >= 0 and <= 100) parts.Add($"磨损 {Wear}%");
            if (Temperature is > 0) parts.Add($"{Temperature} °C");
            if (PowerOnHours is > 0) parts.Add($"{PowerOnHours} 小时");
            if (ReadErrors is not null || WriteErrors is not null)
                parts.Add($"错误 {ErrorText}");

            return parts.Count == 0 ? "—" : string.Join(" · ", parts);
        }
    }

    /// <summary>只有明确证据才提示风险；未匹配到 SMART 不能显示为正常。</summary>
    public string Level
    {
        get
        {
            if (PredictFailure == true) return "bad";
            if (Wear is >= 90 and <= 100) return "bad";
            if (HealthText == "2" || HealthText.Equals("Unhealthy", StringComparison.OrdinalIgnoreCase) || HealthText == "不正常") return "bad";
            if (Wear is >= 80 and <= 100 || Temperature is >= 70) return "warn";
            if (HealthText == "1" || HealthText.Equals("Warning", StringComparison.OrdinalIgnoreCase) || HealthText == "警告") return "warn";
            return PredictFailure == false ? "ok" : "unknown";
        }
    }

    public string LevelText => Level switch
    {
        "bad" => "异常",
        "warn" => "注意",
        "ok" => "未见预警",
        _ => "未知"
    };

    public string SmartText => PredictFailure is null ? "未知 / 不可用" : PredictFailure.Value ? "预测将故障" : "未预测故障";
    public string EvidenceText => PredictFailure is null
        ? "未获得可唯一归属到此磁盘的 SMART 预测状态，不能据此判断健康；可刷新重试或使用厂商工具核实。"
        : "SMART 预测状态已按设备身份匹配；未预测故障不代表磁盘没有其他问题。";
}

public sealed class VolumeHealthItem
{
    public string Name { get; init; } = "";
    public string Label { get; init; } = "";
    public long Total { get; init; }
    public long Free { get; init; }
    public int UsedPercent => Total <= 0 ? 0 : (int)Math.Round((Total - Free) * 100.0 / Total);
    public string UsageText => $"{ThisPcService.FormatSize(Total - Free)} / {ThisPcService.FormatSize(Total)}（已用 {UsedPercent}%）";
    public string Level => UsedPercent >= 95 ? "bad" : UsedPercent >= 85 ? "warn" : "ok";
}

/// <summary>
/// 磁盘健康：SMART 预测失败位、SSD 磨损度、温度、通电时长、读写错误、各卷占用。
/// 数据源全部需要管理员权限（WinKit 本身以管理员运行）；拿不到时如实显示“不可用”，不猜。
/// </summary>
public sealed class DiskHealthService
{
    // Windows PowerShell 5.1 写重定向输出默认用 OEM 代码页（中文系统为 936），而 RunProcessAsync 按 UTF-8 解码；脚本先切成无 BOM 的 UTF-8。
    private const string Script = """
        try { [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false) } catch { }
        $ErrorActionPreference = 'SilentlyContinue'
        $devices = @(Get-CimInstance -ClassName Win32_DiskDrive | ForEach-Object {
            [pscustomobject]@{ serial = [string]$_.SerialNumber; pnp = [string]$_.PNPDeviceID }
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
        $smart = @(Get-CimInstance -Namespace root/wmi -ClassName MSStorageDriver_FailurePredictStatus |
            ForEach-Object { [pscustomobject]@{ instance = [string]$_.InstanceName; predict = if ($null -ne $_.PredictFailure) { [bool]$_.PredictFailure } else { $null } } })
        [pscustomobject]@{ disks = $disks; devices = $devices; smart = $smart } | ConvertTo-Json -Depth 5 -Compress
        """;

    public (List<DiskHealthItem> Disks, List<VolumeHealthItem> Volumes, string? Error) Load()
    {
        var disks = new List<DiskHealthItem>();
        var volumes = new List<VolumeHealthItem>();
        string? error = null;

        // 卷占用不需要管理员，先取，保证至少有一部分信息
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
            if (!drive.IsReady) continue;

            try
            {
                volumes.Add(new VolumeHealthItem
                {
                    Name = drive.Name.TrimEnd('\\'),
                    Label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? "本地磁盘" : drive.VolumeLabel,
                    Total = drive.TotalSize,
                    Free = drive.AvailableFreeSpace
                });
            }
            catch (Exception)
            {
                // 单个卷读不到就跳过
            }
        }

        try
        {
            var escaped = Script.Replace("\"", "\\\"");
            var args = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{escaped}\"";
            var (code, output, err) = AppManagerService
                .RunProcessAsync("powershell.exe", args, TimeSpan.FromSeconds(40))
                .GetAwaiter()
                .GetResult();

            if (string.IsNullOrWhiteSpace(output))
            {
                error = string.IsNullOrWhiteSpace(err)
                    ? "读取磁盘健康失败（PowerShell 无输出）"
                    : err.Trim();
                return (disks, volumes, error);
            }

            if (code != 0)
                error = string.IsNullOrWhiteSpace(err) ? $"读取磁盘健康未完成（退出码 {code}）" : err.Trim();
            disks.AddRange(ParseDisks(output));
            if (disks.Count == 0) error ??= "未能读取物理磁盘健康信息；请刷新重试，必要时使用厂商工具核实。";
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        return (disks, volumes, error);
    }

    // 解析与身份匹配可脱离真实硬件进行回归；绝不按数组位置或设备编号猜测。
    internal static List<DiskHealthItem> ParseDisks(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("disks", out var disks) || disks.ValueKind != JsonValueKind.Array) return [];
        var diskRows = disks.EnumerateArray().Where(d => d.ValueKind == JsonValueKind.Object).ToList();
        var devices = root.TryGetProperty("devices", out var deviceArray) && deviceArray.ValueKind == JsonValueKind.Array
            ? deviceArray.EnumerateArray().Where(d => d.ValueKind == JsonValueKind.Object).ToList() : [];
        var smart = root.TryGetProperty("smart", out var smartArray) && smartArray.ValueKind == JsonValueKind.Array
            ? smartArray.EnumerateArray().Where(d => d.ValueKind == JsonValueKind.Object).ToList() : [];
        var result = new List<DiskHealthItem>();
        foreach (var disk in diskRows)
        {
            var serial = ReadString(disk, "serial").Trim();
            var identity = "";
            bool? predict = null;
            // PhysicalDisk 与 Win32_DiskDrive 必须具有唯一且相同的非空序列号。
            var candidates = devices.Where(d => SameIdentity(ReadString(d, "serial"), serial)).ToList();
            if (serial.Length > 0 && candidates.Count == 1 &&
                diskRows.Count(d => SameIdentity(ReadString(d, "serial"), serial)) == 1)
            {
                var pnp = ReadString(candidates[0], "pnp").Trim();
                if (pnp.Length > 0 && devices.Count(d => SameIdentity(ReadString(d, "pnp"), pnp)) == 1)
                {
                    identity = pnp;
                    var matches = smart.Where(d => SameIdentity(SmartDeviceIdentity(ReadString(d, "instance")), pnp)).ToList();
                    // 重复、矛盾或格式不明的记录均保持未知，不自行挑选一条。
                    if (matches.Count == 1 && matches[0].TryGetProperty("predict", out var value) &&
                        value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        predict = value.GetBoolean();
                }
            }
            var name = ReadString(disk, "name");
            result.Add(new DiskHealthItem
            {
                Name = string.IsNullOrWhiteSpace(name) ? "未命名磁盘" : name,
                MediaType = ReadString(disk, "media"),
                HealthText = ReadString(disk, "health"),
                Size = ReadLong(disk, "size") ?? 0,
                Serial = serial,
                DeviceIdentity = identity,
                Temperature = ReadInt(disk, "temp"),
                Wear = ReadInt(disk, "wear"),
                PowerOnHours = ReadLong(disk, "hours"),
                ReadErrors = ReadLong(disk, "readErr"),
                WriteErrors = ReadLong(disk, "writeErr"),
                PredictFailure = predict
            });
        }
        return result;
    }

    private static bool SameIdentity(string a, string b) => !string.IsNullOrWhiteSpace(a) &&
        !string.IsNullOrWhiteSpace(b) && a.Trim().Equals(b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string SmartDeviceIdentity(string instance)
    {
        // WMI 在完整 PNPDeviceID 后附加实例后缀“_0”；仅移除此末尾数字后缀。
        var value = instance.Trim();
        var suffix = value.LastIndexOf('_');
        return suffix > 0 && value[(suffix + 1)..].Length > 0 && value[(suffix + 1)..].All(char.IsAsciiDigit)
            ? value[..suffix] : value;
    }

    private static string ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static int? ReadInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind != JsonValueKind.Number) return null;
        return value.TryGetInt32(out var v) ? v : null;
    }

    private static long? ReadLong(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind != JsonValueKind.Number) return null;
        return value.TryGetInt64(out var v) ? v : null;
    }

    public static string Summarize(IReadOnlyList<DiskHealthItem> disks, IReadOnlyList<VolumeHealthItem> volumes)
    {
        var bad = disks.Count(d => d.Level == "bad");
        var warn = disks.Count(d => d.Level == "warn");
        var unknown = disks.Count(d => d.PredictFailure is null);
        var full = volumes.Count(v => v.Level is "bad" or "warn");

        var parts = new List<string>();

        parts.Add(disks.Count == 0 ? "未能读取 SMART 信息" : $"{disks.Count} 块物理磁盘");
        if (bad > 0) parts.Add($"{bad} 块异常");
        if (warn > 0) parts.Add($"{warn} 块需注意");
        if (unknown > 0) parts.Add($"{unknown} 块 SMART 未知（不能确认健康）");
        if (full > 0) parts.Add($"{full} 个卷空间紧张");

        return string.Join(" · ", parts);
    }
}
