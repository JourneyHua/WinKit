using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace WinKit.Services;

public static class RemediationSafety
{
    public const string RuleGroup = "WinKit.ManualRemediation";
    public static string RuleName(string id) => "WinKit.ManualBlock." + ValidId(id);
    public static string TaskName(string id) => "WinKit.ManualExpiry." + ValidId(id);
    public static string ValidId(string id) => Regex.IsMatch(id, "^[a-f0-9]{32}$", RegexOptions.CultureInvariant) ? id : throw new ArgumentException("无效恢复标识");
    // PowerShell also treats ‘ ’ ‚ ‛ as single quotes; each of them must be doubled inside a single-quoted string.
    public static string QuotePowerShell(string value) => "'" + value.Replace("'", "''").Replace("\u2018", "\u2018\u2018").Replace("\u2019", "\u2019\u2019").Replace("\u201A", "\u201A\u201A").Replace("\u201B", "\u201B\u201B") + "'";
    public static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    public static string EncodedPowerShell(string script) => Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
    public static string PowerShellPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
    public static RemediationCommand PowerShell(string operation, string script) => new(operation, PowerShellPath,
        ["-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", EncodedPowerShell("$ErrorActionPreference='Stop';$ProgressPreference='SilentlyContinue';[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false);" + script)], TimeSpan.FromSeconds(40));

    public static IPAddress? ParseSourceIp(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 64 || value.Contains('%') || value.Contains('/') || value.Any(char.IsWhiteSpace)) return null;
        if (!value.Contains(':') && !Regex.IsMatch(value, @"\A(?:0|[1-9][0-9]{0,2})(?:\.(?:0|[1-9][0-9]{0,2})){3}\z")) return null;
        if (!IPAddress.TryParse(value, out var ip)) return null;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        // Reject deprecated IPv4-compatible IPv6 and reserved IPv6 ranges; accept global/ULA unicast only.
        if (ip.AddressFamily == AddressFamily.InterNetworkV6 && (ip.GetAddressBytes()[0] & 0xe0) != 0x20 && (ip.GetAddressBytes()[0] & 0xfe) != 0xfc) return null;
        var bytes = ip.GetAddressBytes();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.None)
            || ip.IsIPv6Multicast || ip.IsIPv6LinkLocal || (ip.AddressFamily == AddressFamily.InterNetwork && (bytes[0] == 0 || bytes[0] >= 224 || (bytes[0] == 169 && bytes[1] == 254)))) return null;
        return ip;
    }
    public static string? IpProtectionReason(string ip, IEnumerable<string> localAddresses, IEnumerable<string> peers, IEnumerable<string> managementAddresses)
    {
        var parsed = ParseSourceIp(ip);
        if (parsed is null) return "拒绝回环、未指定、广播、多播、链路本地或非单一IP地址";
        bool Same(string value) => IPAddress.TryParse(value.Split('%')[0], out var other) && parsed.Equals(other.IsIPv4MappedToIPv6 ? other.MapToIPv4() : other);
        if (localAddresses.Any(Same)) return "来源是本机接口地址，禁止封禁";
        if (managementAddresses.Any(Same)) return "来源在用户登记的管理来源保护名单中";
        if (peers.Any(Same)) return "来源正与本机保持已建立连接，按潜在管理会话保护；先通过其他路径核实连接";
        return null;
    }
    public static bool IsSafeServiceName(string value) => Regex.IsMatch(value, @"\A[A-Za-z0-9_.-]{1,160}\z", RegexOptions.CultureInvariant);
    public static bool IsProtectedService(string name, string executable)
    {
        string[] critical = ["RpcSs", "DcomLaunch", "RpcEptMapper", "EventLog", "Schedule", "MpsSvc", "BFE", "WinRM", "TermService", "SessionEnv", "UmRdpService", "sshd", "Dhcp", "Dnscache", "NlaSvc", "nsi", "Winmgmt", "LanmanWorkstation", "LanmanServer", "SamSs", "LSM", "ProfSvc", "Power", "PlugPlay", "WinDefend", "WdNisSvc", "SecurityHealthService"];
        return critical.Contains(name, StringComparer.OrdinalIgnoreCase) || Regex.IsMatch(name + " " + executable, "svchost|frpc|frps|deepseek|workbuddy|remote|openssh|winrm|tailscale|zerotier|teamviewer|anydesk|rustdesk|screenconnect|splashtop|vnc|meshagent|defend|antivir|antimal|security|endpoint|crowdstrike|sentinel|sophos|eset|kaspersky|mcafee|symantec|norton|avast|avgsvc|bitdefender|trendmicro|carbonblack|cylance|forti|cisco|wireguard|openvpn|netlogon|firewall|vpn", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
    public static void ValidateDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.FromMinutes(1) || duration > TimeSpan.FromHours(24)) throw new ArgumentOutOfRangeException(nameof(duration), "临时封禁必须为1分钟至24小时");
    }
    public static string OwnershipMarker(string id, string ip) => "WinKit:" + ValidId(id) + ":" + (ParseSourceIp(ip)?.ToString() ?? throw new ArgumentException("无效IP"));
    private static string OwnedRuleCheck(string id, string ip)
    {
        var marker = QuotePowerShell(OwnershipMarker(id, ip));
        return $"$r=Get-NetFirewallRule -PolicyStore PersistentStore -Name {QuotePowerShell(RuleName(id))} -ErrorAction SilentlyContinue;" +
            $"if($r){{$af=@($r|Get-NetFirewallAddressFilter);if(@($r).Count -ne 1 -or $r.Group -ne '{RuleGroup}' -or $r.Description -ne {marker} -or $r.Direction -ne 'Inbound' -or $r.Action -ne 'Block' -or @($af.RemoteAddress).Count -ne 1 -or $af.RemoteAddress -ne {QuotePowerShell(ip)}){{throw 'Ownership mismatch'}}}};";
    }
    private static string OwnedTaskCheck(string id, string ip, string? encoded = null)
    {
        var marker = QuotePowerShell(OwnershipMarker(id, ip));
        return $"$task=Get-ScheduledTask -TaskName {QuotePowerShell(TaskName(id))} -TaskPath '\\' -ErrorAction SilentlyContinue;" +
            $"if($task){{if(@($task).Count -ne 1 -or $task.Description -ne {marker} -or @($task.Actions).Count -ne 1 -or $task.Actions.Execute -ne {QuotePowerShell(PowerShellPath)} -or $task.Principal.UserId -notin @('SYSTEM','S-1-5-18')){{throw 'Task ownership mismatch'}}" +
            (encoded is null ? "" : $";if($task.Actions.Arguments -ne '-NoLogo -NoProfile -NonInteractive -EncodedCommand {encoded}'){{throw 'Task changed'}}") + "};";
    }
    // The SYSTEM task runs fixed encoded text; it never reads a user-writable script or recovery file.
    public static string ExpiryScript(string id, string ip, DateTimeOffset expiresAt) =>
        "$ErrorActionPreference='Stop';" +
        $"if([DateTimeOffset]::UtcNow -lt [DateTimeOffset]::Parse('{expiresAt.ToUniversalTime():O}',[Globalization.CultureInfo]::InvariantCulture)){{exit 1}};" +
        OwnedTaskCheck(id, ip) + OwnedRuleCheck(id, ip) + "if($r){$r|Remove-NetFirewallRule -ErrorAction Stop};" +
        $"if(Get-NetFirewallRule -PolicyStore PersistentStore -Name {QuotePowerShell(RuleName(id))} -ErrorAction SilentlyContinue){{throw 'Rule remains'}};" +
        $"if($task){{Unregister-ScheduledTask -TaskName {QuotePowerShell(TaskName(id))} -TaskPath '\\' -Confirm:$false -ErrorAction Stop}}";
    public static string InspectOwnRuleScript(string id, string ip, DateTimeOffset expiresAt) =>
        OwnedTaskCheck(id, ip, EncodedPowerShell(ExpiryScript(id, ip, expiresAt))) + OwnedRuleCheck(id, ip) + "'OK'";
    public static string RemoveOwnRuleScript(string id, string ip, DateTimeOffset expiresAt) =>
        OwnedTaskCheck(id, ip, EncodedPowerShell(ExpiryScript(id, ip, expiresAt))) + OwnedRuleCheck(id, ip) + "if($r){$r|Remove-NetFirewallRule -ErrorAction Stop};" +
        $"if(Get-NetFirewallRule -PolicyStore PersistentStore -Name {QuotePowerShell(RuleName(id))} -ErrorAction SilentlyContinue){{throw 'Rule remains'}};" +
        $"if($task){{Unregister-ScheduledTask -TaskName {QuotePowerShell(TaskName(id))} -TaskPath '\\' -Confirm:$false -ErrorAction Stop}};'OK'";
    public static string AddTemporaryBlockScript(string id, string ip, DateTimeOffset expiresAt, IEnumerable<string>? managementSources = null)
    {
        var parsed = ParseSourceIp(ip) ?? throw new ArgumentException("无效来源IP");
        if (parsed.ToString() != ip) throw new ArgumentException("IP必须规范化");
        var management = (managementSources ?? []).Select(value => ParseSourceIp(value)?.ToString() ?? throw new ArgumentException("无效管理IP")).ToArray();
        var rule = QuotePowerShell(RuleName(id)); var task = QuotePowerShell(TaskName(id));
        var encoded = EncodedPowerShell(ExpiryScript(id, ip, expiresAt)); var marker = QuotePowerShell(OwnershipMarker(id, ip));
        return $"if([DateTimeOffset]::UtcNow -ge [DateTimeOffset]::Parse('{expiresAt:O}',[Globalization.CultureInfo]::InvariantCulture)){{throw 'Expired'}};" +
            $"if((Get-NetFirewallRule -Name {rule} -ErrorAction SilentlyContinue) -or (Get-ScheduledTask -TaskName {task} -TaskPath '\\' -ErrorAction SilentlyContinue)){{throw 'Rule/task conflict'}};" +
            "$profiles=@(Get-NetFirewallProfile -ErrorAction Stop);if($profiles.Count -ne 3 -or @($profiles|Where-Object Enabled -ne $true).Count -gt 0){throw 'Firewall disabled'};" +
            $"$management=@({string.Join(",", management.Select(QuotePowerShell))});foreach($v in @($env:SSH_CLIENT,$env:SSH_CONNECTION)){{if($v){{$management+=($v -split ' ')[0]}}}};" +
            "$locals=@(Get-NetIPAddress -ErrorAction Stop|ForEach-Object IPAddress);$peers=@(Get-NetTCPConnection -State Established -ErrorAction Stop|ForEach-Object RemoteAddress);" +
            $"$target=[Net.IPAddress]::Parse({QuotePowerShell(ip)});foreach($v in @($locals)+@($peers)+@($management)){{if(([Net.IPAddress]::Parse($v.Split('%')[0])).MapToIPv6().Equals($target.MapToIPv6())){{throw 'Local or established peer protected'}}}};" +
            $"$a=New-ScheduledTaskAction -Execute {QuotePowerShell(PowerShellPath)} -Argument '-NoLogo -NoProfile -NonInteractive -EncodedCommand {encoded}';" +
            $"$t=New-ScheduledTaskTrigger -Once -At ([DateTimeOffset]::Parse('{expiresAt.AddSeconds(5):O}',[Globalization.CultureInfo]::InvariantCulture).LocalDateTime);$boot=New-ScheduledTaskTrigger -AtStartup;" +
            "$s=New-ScheduledTaskSettingsSet -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Minutes 2) -RestartCount 48 -RestartInterval (New-TimeSpan -Minutes 5) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries;" +
            $"Register-ScheduledTask -TaskName {task} -TaskPath '\\' -Action $a -Trigger @($t,$boot) -Settings $s -User 'SYSTEM' -RunLevel Highest -Description {marker} | Out-Null;" +
            OwnedTaskCheck(id, ip, encoded) + "if(!$task -or !$task.Settings.StartWhenAvailable -or $task.Principal.RunLevel -ne 'Highest'){throw 'Expiry task verification failed'};" +
            $"New-NetFirewallRule -PolicyStore PersistentStore -Name {rule} -DisplayName {rule} -Group '{RuleGroup}' -Direction Inbound -Action Block -RemoteAddress {QuotePowerShell(ip)} -Profile Any -Enabled True -Description {marker} | Out-Null;" +
            OwnedRuleCheck(id, ip) +
            $"$active=Get-NetFirewallRule -PolicyStore ActiveStore -Name {rule} -ErrorAction Stop;if(!$r -or !$active -or $active.Enabled -ne 'True' -or $active.Action -ne 'Block'){{throw 'Firewall active policy verification failed'}};'OK'";
    }
    public static IReadOnlyList<string> SplitWindowsCommandLine(string commandLine)
    {
        var result = new List<string>(); var word = new StringBuilder(); var quoted = false; var started = false;
        for (var i = 0; i < commandLine.Length; i++)
        {
            var c = commandLine[i];
            if (char.IsWhiteSpace(c) && !quoted) { if (started) { result.Add(word.ToString()); word.Clear(); started = false; } continue; }
            started = true;
            if (c == '\\')
            {
                var start = i; while (i < commandLine.Length && commandLine[i] == '\\') i++;
                var count = i - start;
                if (i < commandLine.Length && commandLine[i] == '"') { word.Append('\\', count / 2); if (count % 2 == 1) word.Append('"'); else quoted = !quoted; }
                else { word.Append('\\', count); i--; }
            }
            else if (c == '"') quoted = !quoted;
            else word.Append(c);
        }
        if (quoted) return [];
        if (started) result.Add(word.ToString());
        return result;
    }
    public static bool MatchesFrpCommandLine(string commandLine, string configPath)
    {
        var args = SplitWindowsCommandLine(commandLine); var configs = new List<string>();
        for (var i = 1; i < args.Count; i++)
        {
            if ((args[i] is "-c" or "--config") && i + 1 < args.Count) configs.Add(args[++i]);
            else if (args[i].StartsWith("--config=", StringComparison.Ordinal)) configs.Add(args[i][9..]);
            else return false;
        }
        return configs.Count == 1 && Path.IsPathFullyQualified(configs[0]) && string.Equals(Path.GetFullPath(configs[0]), Path.GetFullPath(configPath), StringComparison.OrdinalIgnoreCase);
    }
    public static IReadOnlyDictionary<string, string> ParseFrpStatus(string output)
    {
        // frpc 0.61.1 prints "Proxy Status...", then one six-column table per type.
        // The table has no Type column; only the section heading identifies TCP/UDP.
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (output.Any(c => char.IsControl(c) && c is not ('\r' or '\n')))
            throw new InvalidDataException("不支持：frpc状态包含控制字符");
        // rodaine/table v1.2.0 pads every column (including Error) with at least two spaces.
        // Preserve padding so a partial "name running" line cannot masquerade as a complete row.
        var lines = output.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
        if (lines.Length == 0 || lines[0] != "Proxy Status...")
            throw new InvalidDataException("不支持：frpc status未返回已确认的官方格式");
        var sections = new HashSet<string>(StringComparer.Ordinal);
        string? section = null;
        int[]? widths = null;
        var rows = 0;
        foreach (var line in lines.Skip(1))
        {
            if (line is "TCP" or "UDP")
            {
                if (section is not null && (widths is null || rows == 0) || !sections.Add(line))
                    throw new InvalidDataException("不支持：frpc状态表重复或不完整");
                section = line; widths = null; rows = 0; continue;
            }
            if (Regex.IsMatch(line, @"\AName {2,}Status {2,}LocalAddr {2,}Plugin {2,}RemoteAddr {2,}Error {2,}\z"))
            {
                if (section is null || widths is not null)
                    throw new InvalidDataException("不支持：frpc状态表头不匹配");
                var starts = new[] { "Name", "Status", "LocalAddr", "Plugin", "RemoteAddr", "Error" }.Select(header => line.IndexOf(header, StringComparison.Ordinal)).Append(line.Length).ToArray();
                widths = starts.Zip(starts.Skip(1), (start, end) => end - start).ToArray(); continue;
            }
            // Go's formatter measures Unicode code points, rather than UTF-16 code units.
            var characters = line.EnumerateRunes().Select(rune => rune.ToString()).ToArray();
            if (section is null || widths is null || characters.Length != widths.Sum())
                throw new InvalidDataException("不支持：frpc状态行不完整或列布局不匹配");
            var values = new string[widths.Length]; var offset = 0;
            for (var column = 0; column < widths.Length; column++)
            {
                var cell = string.Concat(characters.Skip(offset).Take(widths[column])); offset += widths[column];
                if (!cell.EndsWith("  ", StringComparison.Ordinal)) throw new InvalidDataException("不支持：frpc状态列缺失或未对齐");
                values[column] = cell.TrimEnd(' ');
            }
            if (!Regex.IsMatch(values[0], @"\A[A-Za-z0-9_.-]{1,128}\z") || values[1] != "running" || values[5].Length != 0)
                throw new InvalidDataException("不支持：存在未知类型、未运行隧道或未确认的frpc状态输出");
            if (!result.TryAdd(values[0], values[1])) throw new InvalidDataException("frp状态包含重复隧道名");
            rows++;
        }
        if (section is not null && (widths is null || rows == 0))
            throw new InvalidDataException("不支持：frpc状态表不完整");
        return result;
    }
    public static bool StatusContainsTunnel(string output, string name) => ParseFrpStatus(output).ContainsKey(name);
}
