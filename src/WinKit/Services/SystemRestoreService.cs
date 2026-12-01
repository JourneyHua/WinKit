using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace WinKit.Services;

public sealed class RestorePointItem
{
    public long SequenceNumber { get; init; }
    public string Description { get; init; } = "";
    public string CreatedAt { get; init; } = "";
    public int TypeCode { get; init; }

    public string TypeText => TypeCode switch
    {
        0 => "应用安装",
        1 => "应用卸载",
        10 => "驱动安装",
        12 => "设置修改",
        13 => "已取消",
        _ => $"类型 {TypeCode}"
    };
}

public sealed class RestoreStateSnapshot
{
    public List<RestorePointItem> Points { get; init; } = new();
    public string? PointsError { get; init; }
    public bool PointsKnown => PointsError is null;
    public bool? PolicyDisabled { get; init; }
    public string? PolicyError { get; init; }
    public bool PolicyKnown => PolicyError is null;
    public bool? ConfigurationDisabled { get; init; }
    public string? ConfigurationError { get; init; }
    public bool ConfigurationKnown => ConfigurationError is null;
    public int FrequencyMinutes { get; init; } = -1;
    public string VolumeRoot { get; init; } = "系统卷";
    public bool? VolumeProtectionEnabled { get; init; }
    public string VolumeStatusReason => "公开读取接口未提供可靠的每卷保护状态，请打开系统保护设置核对";
    public string? Error
    {
        get
        {
            var text = string.Join("\n", new[] { PointsError, PolicyError, ConfigurationError }.Where(error => !string.IsNullOrWhiteSpace(error)));
            return text.Length == 0 ? null : text;
        }
    }
    public static RestoreStateSnapshot Failed(string error) => new()
    {
        PointsError = $"还原点读取失败：{error}", PolicyError = $"策略状态未知：{error}", ConfigurationError = $"全局配置未知：{error}"
    };
}

/// <summary>
/// 系统还原点管理。
///
/// 只用公开接口：创建走 <c>Checkpoint-Computer</c>、删除走 srclient 的 SRRemoveRestorePoint、
/// 列出走 WMI 的 root\default:SystemRestore、开关系统保护走 Enable/Disable-ComputerRestore。
/// 创建、删除和修改保护需要管理员权限；主程序以当前用户权限启动，相关动作按需提升。
///
/// 两个必须说清的边界（README 也写了）：
/// 1. 不能跨机器、不能只恢复单个文件；
/// 2. 策略、全局配置、还原点列表和每卷保护状态分别展示，列表为空不代表保护关闭。
/// </summary>
public sealed class SystemRestoreService
{
    [DllImport("srclient.dll", SetLastError = true)]
    private static extern int SRRemoveRestorePoint(int dwRPNum);

    private const string ListScript = """
        $ErrorActionPreference = 'Stop'
        $pts = @(); $pointsError = $null; $policyError = $null; $configError = $null
        $policyDisabled = $null; $configDisabled = $null; $frequency = -1
        try {
            $pts = @(Get-CimInstance -Namespace root/default -ClassName SystemRestore -ErrorAction Stop |
                ForEach-Object { [pscustomobject]@{
                    seq = [long]$_.SequenceNumber; desc = [string]$_.Description
                    time = if ($_.CreationTime) { ([datetime]$_.CreationTime).ToString('yyyy-MM-dd HH:mm:ss') } else { '' }
                    type = [int]$_.RestorePointType
                } })
        } catch { $pointsError = $_.Exception.Message }
        try {
            $key = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\SystemRestore'
            if (Test-Path -LiteralPath $key -ErrorAction Stop) {
                $policy = Get-ItemProperty -LiteralPath $key -ErrorAction Stop
                if ($null -ne $policy.PSObject.Properties['DisableSR']) { $policyDisabled = [int]$policy.DisableSR }
            }
        } catch { $policyError = $_.Exception.Message }
        try {
            $key = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore'
            if (Test-Path -LiteralPath $key -ErrorAction Stop) {
                $cfg = Get-ItemProperty -LiteralPath $key -ErrorAction Stop
                if ($null -ne $cfg.PSObject.Properties['DisableSR']) { $configDisabled = [int]$cfg.DisableSR }
                if ($null -ne $cfg.PSObject.Properties['SystemRestorePointCreationFrequency']) {
                    $frequency = [int]$cfg.SystemRestorePointCreationFrequency
                }
            }
        } catch { $configError = $_.Exception.Message }
        [pscustomobject]@{
            points = $pts; pointsError = $pointsError
            policyDisabled = $policyDisabled; policyError = $policyError
            configDisabled = $configDisabled; configError = $configError; frequency = $frequency
            volume = [IO.Path]::GetPathRoot([Environment]::GetFolderPath('Windows'))
        } | ConvertTo-Json -Depth 4 -Compress
        """;

    public RestoreStateSnapshot Load() => LoadCore(Run);

    // 各来源独立返回；DisableSR 是策略/配置线索，绝不能当成某一卷的实际开启状态。
    internal static RestoreStateSnapshot LoadCore(Func<string, TimeSpan, (int Code, string Output, string? Error)> run)
    {
        try
        {
            var (code, output, err) = run(ListScript, TimeSpan.FromSeconds(40));
            if (code != 0 || !string.IsNullOrWhiteSpace(err) || string.IsNullOrWhiteSpace(output))
                return RestoreStateSnapshot.Failed(!string.IsNullOrWhiteSpace(err) ? err.Trim() : $"PowerShell 返回 {code} 或无输出");
            using var doc = JsonDocument.Parse(output);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return RestoreStateSnapshot.Failed("读取结果不是 JSON 对象");
            string? ReadError(string name) => root.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Null
                ? null : field.ValueKind == JsonValueKind.String ? field.GetString() : $"缺少或无效的 {name}";
            var pointsError = ReadError("pointsError");
            var policyError = ReadError("policyError");
            var configError = ReadError("configError");
            bool? ReadDisabled(string name, ref string? error)
            {
                if (root.TryGetProperty(name, out var field))
                {
                    if (field.ValueKind == JsonValueKind.Null) return null; // 明确未配置，与读取失败不同。
                    if (field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var value) && value is 0 or 1) return value == 1;
                }
                error = $"{name} 缺少或无效";
                return null;
            }
            var policy = ReadDisabled("policyDisabled", ref policyError);
            var setting = ReadDisabled("configDisabled", ref configError);
            var frequency = -1;
            if (!root.TryGetProperty("frequency", out var frequencyField) || frequencyField.ValueKind != JsonValueKind.Number || !frequencyField.TryGetInt32(out frequency) || frequency < -1)
                configError = "创建频率缺少或无效";
            var points = new List<RestorePointItem>();
            if (!root.TryGetProperty("points", out var list) || list.ValueKind != JsonValueKind.Array)
                pointsError ??= "还原点列表缺少或无效";
            else if (pointsError is null)
            {
                foreach (var point in list.EnumerateArray())
                {
                    if (point.ValueKind != JsonValueKind.Object ||
                        !point.TryGetProperty("seq", out var seq) || seq.ValueKind != JsonValueKind.Number || !seq.TryGetInt64(out var sequence) || sequence <= 0 ||
                        !point.TryGetProperty("desc", out var desc) || desc.ValueKind != JsonValueKind.String ||
                        !point.TryGetProperty("time", out var time) || time.ValueKind != JsonValueKind.String ||
                        !point.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.Number || !type.TryGetInt32(out var typeCode))
                    {
                        pointsError = "还原点列表内容不完整，未应用列表";
                        points.Clear();
                        break;
                    }
                    points.Add(new RestorePointItem { SequenceNumber = sequence, Description = desc.GetString() ?? "",
                        CreatedAt = time.GetString() ?? "", TypeCode = typeCode });
                }
            }
            return new RestoreStateSnapshot
            {
                Points = points.OrderByDescending(point => point.SequenceNumber).ToList(), PointsError = pointsError,
                PolicyDisabled = policy, PolicyError = policyError, ConfigurationDisabled = setting,
                ConfigurationError = configError, FrequencyMinutes = frequency,
                VolumeRoot = root.TryGetProperty("volume", out var volume) && volume.ValueKind == JsonValueKind.String ? volume.GetString() ?? "系统卷" : "系统卷"
            };
        }
        catch (Exception ex) { return RestoreStateSnapshot.Failed(ex.Message); }
    }

    /// <summary>
    /// 创建还原点。系统默认 24 小时内只允许创建一个（除非注册表
    /// SystemRestorePointCreationFrequency 改小），这一限制在 Windows 侧，程序不绕过。
    /// </summary>
    public (bool Ok, string Message) Create(string description)
    {
        var desc = string.IsNullOrWhiteSpace(description) ? "WinKit 手动创建" : description.Trim();
        // PowerShell 把 ' 与 ‘ ’ ‚ ‛ 都当作单引号，单引号字符串里这几种字符都要成对写。
        var safe = desc.Replace("'", "''").Replace("\u2018", "\u2018\u2018").Replace("\u2019", "\u2019\u2019")
            .Replace("\u201A", "\u201A\u201A").Replace("\u201B", "\u201B\u201B");

        // 用 $$""" 而不是 $"""：脚本里有 PowerShell 变量 $_，单个 $ 会被 C# 当成插值起点；
        // 两个 $ 之后插值必须写 {{…}}，脚本里的 { } $ 全部原样保留。
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            try {
                Checkpoint-Computer -Description '{{safe}}' -RestorePointType 'MODIFY_SETTINGS' -WarningAction Stop
                'OK'
            } catch {
                'ERR ' + $_.Exception.Message
            }
            """;

        var (_, output, err) = Run(script, TimeSpan.FromSeconds(180));
        var text = (output ?? "").Trim();

        if (text.StartsWith("OK", StringComparison.Ordinal))
            return (true, $"已创建还原点：{desc}");

        var detail = text.StartsWith("ERR ", StringComparison.Ordinal) ? text[4..] : (string.IsNullOrWhiteSpace(text) ? err : text);
        return (false, string.IsNullOrWhiteSpace(detail) ? "创建还原点失败（没有返回信息）" : detail.Trim());
    }

    /// <summary>删除还原点。用 srclient 的 SRRemoveRestorePoint，返回 0 才算成功。</summary>
    public (bool Ok, string Message) Delete(RestorePointItem point)
    {
        try
        {
            var rc = SRRemoveRestorePoint((int)point.SequenceNumber);
            return rc == 0
                ? (true, $"已删除还原点 #{point.SequenceNumber}")
                : (false, $"删除还原点失败（SRRemoveRestorePoint 返回 {rc}）");
        }
        catch (Exception ex)
        {
            return (false, $"删除还原点异常：{ex.Message}");
        }
    }

    /// <summary>开关系统保护。关闭会把该驱动器上的还原点一并清掉，所以调用方必须先确认。</summary>
    public (bool Ok, string Message) SetProtection(bool enable)
    {
        var drive = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? "C:\\";
        var cmdlet = enable ? "Enable-ComputerRestore" : "Disable-ComputerRestore";

        var script = $$"""
            $ErrorActionPreference = 'Stop'
            try {
                {{cmdlet}} -Drive '{{drive}}'
                'OK'
            } catch {
                'ERR ' + $_.Exception.Message
            }
            """;

        var (_, output, err) = Run(script, TimeSpan.FromSeconds(120));
        var text = (output ?? "").Trim();

        if (text.StartsWith("OK", StringComparison.Ordinal))
            return (true, enable ? $"已开启系统保护：{drive}" : $"已关闭系统保护：{drive}");

        var detail = text.StartsWith("ERR ", StringComparison.Ordinal) ? text[4..] : (string.IsNullOrWhiteSpace(text) ? err : text);
        return (false, string.IsNullOrWhiteSpace(detail) ? $"{cmdlet} 执行失败（没有返回信息）" : detail.Trim());
    }

    /// <summary>
    /// 恢复到指定还原点。系统会立即重启，所以调用方必须已经拿到用户确认。
    /// </summary>
    public (bool Ok, string Message) RestoreTo(RestorePointItem point)
    {
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            try {
                Restore-Computer -RestorePoint {{point.SequenceNumber}} -Confirm:$false
                'OK'
            } catch {
                'ERR ' + $_.Exception.Message
            }
            """;

        var (_, output, err) = Run(script, TimeSpan.FromSeconds(120));
        var text = (output ?? "").Trim();

        if (text.StartsWith("OK", StringComparison.Ordinal))
            return (true, "已发起系统还原，机器即将重启");

        var detail = text.StartsWith("ERR ", StringComparison.Ordinal) ? text[4..] : (string.IsNullOrWhiteSpace(text) ? err : text);
        return (false, string.IsNullOrWhiteSpace(detail) ? "发起系统还原失败（没有返回信息）" : detail.Trim());
    }

    /// <summary>
    /// 跑一段 PowerShell。走 -Command 而不是临时脚本文件：这类系统操作脚本很短，
    /// 落盘反而多一个「脚本被杀软拦下」的失败面。
    /// </summary>
    private static (int Code, string Output, string? Error) Run(string script, TimeSpan timeout)
    {
        // Windows PowerShell 5.1 写重定向输出默认用 OEM 代码页（中文系统为 936），而这里按 UTF-8 解码；
        // 先切成无 BOM 的 UTF-8，还原点说明和系统错误信息里的中文才不会乱码。
        var utf8Script = "try { [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false) } catch { }\n" + script;
        var escaped = utf8Script.Replace("\"", "\\\"");
        var args = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{escaped}\"";

        try
        {
            return AppManagerService
                .RunProcessAsync("powershell.exe", args, timeout)
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception ex)
        {
            return (-1, "", ex.Message);
        }
    }
}
