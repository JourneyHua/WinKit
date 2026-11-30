using System.Text;

namespace WinKit.Services;

internal sealed class RemediationIpContext
{
    public string[] LocalAddresses { get; set; } = [];
    public string[] EstablishedPeers { get; set; } = [];
    public string[] ManagementPeers { get; set; } = [];
    public bool FirewallEnabled { get; set; }
}
internal sealed class RemediationServiceIdentity
{
    public string Name { get; set; } = "";
    public string State { get; set; } = "";
    public string PathName { get; set; } = "";
    public string StartName { get; set; } = "";
    public string ServiceType { get; set; } = "";
    public string StartMode { get; set; } = "";
    public string Executable { get; set; } = "";
    public string BinaryHash { get; set; } = "";
    public string ProcessExecutable { get; set; } = "";
    public int ServicesOnProcess { get; set; }
    public int LaunchProtected { get; set; }
    public string DisplayName { get; set; } = "";
    public int ProcessId { get; set; }
    public long StartTicks { get; set; }
    public bool AcceptStop { get; set; }
    public string[] RunningDependents { get; set; } = [];
    public string Fingerprint => RemediationSafety.Sha256(Encoding.UTF8.GetBytes(string.Join("\0", Name, PathName, StartName, ServiceType, StartMode, Executable, BinaryHash, LaunchProtected, DisplayName)));
}
internal sealed class RemediationFrpIdentity
{
    public int ProcessId { get; set; }
    public long StartTicks { get; set; }
    public string ExecutablePath { get; set; } = "";
    public string CommandLine { get; set; } = "";
    public string BinaryHash { get; set; } = "";
    public int ListenerOwner { get; set; }
    public string ListenerAddress { get; set; } = "";
    public int MatchingInstances { get; set; }
}

internal static class RemediationObservation
{
    public const string IpContextScript = "Get-Command Get-NetFirewallRule,New-NetFirewallRule,Remove-NetFirewallRule,Get-ScheduledTask,Register-ScheduledTask,Unregister-ScheduledTask -ErrorAction Stop|Out-Null;" +
        "$local=@(Get-NetIPAddress -ErrorAction Stop|ForEach-Object IPAddress);$peers=@(Get-NetTCPConnection -ErrorAction Stop|Where-Object State -eq Established|ForEach-Object RemoteAddress);" +
        "$profiles=@(Get-NetFirewallProfile -ErrorAction Stop);$management=@();foreach($v in @($env:SSH_CLIENT,$env:SSH_CONNECTION)){if($v){$management+=($v -split ' ')[0]}};" +
        "[pscustomobject]@{LocalAddresses=$local;EstablishedPeers=$peers;ManagementPeers=$management;FirewallEnabled=($profiles.Count -eq 3 -and @($profiles|Where-Object Enabled -ne $true).Count -eq 0)}|ConvertTo-Json -Compress";

    public static string ServiceScript(string name)
    {
        var q = RemediationSafety.QuotePowerShell(name);
        return "$s=Get-CimInstance Win32_Service -Filter " + RemediationSafety.QuotePowerShell("Name='" + name + "'") + ";if(!$s){throw 'Service not found'};" +
            "$c=Get-Service -Name " + q + " -ErrorAction Stop;$exe='';if($s.PathName -match '^\"([^\"]+)\"'){$exe=$matches[1]}elseif($s.PathName -match '^(\\S+\\.exe)(?:\\s|$)'){$exe=$matches[1]};" +
            "if(!$exe -or !(Test-Path -LiteralPath $exe -PathType Leaf) -or ![IO.Path]::IsPathRooted($exe) -or $exe.StartsWith('\\') -or $exe.IndexOf(':',2) -ge 0){throw 'Executable not confirmed'};" +
            "for($part=$exe;$part;$part=[IO.Path]::GetDirectoryName($part)){if((Get-Item -LiteralPath $part -Force -ErrorAction Stop).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Reparse executable unsupported'}};" +
            "$ticks=0;$processExe='';$serviceCount=0;if($s.ProcessId -gt 0){$p=Get-CimInstance Win32_Process -Filter ('ProcessId='+$s.ProcessId);if(!$p -or !$p.ExecutablePath){throw 'Process disappeared'};$ticks=$p.CreationDate.ToUniversalTime().Ticks;$processExe=$p.ExecutablePath;$serviceCount=@(Get-CimInstance Win32_Service -Filter ('ProcessId='+$s.ProcessId)).Count};" +
            "$protection=Get-ItemProperty -LiteralPath " + RemediationSafety.QuotePowerShell(@"HKLM:\SYSTEM\CurrentControlSet\Services\" + name) + " -ErrorAction Stop;" +
            "[pscustomobject]@{Name=$s.Name;DisplayName=$s.DisplayName;LaunchProtected=[int]$protection.LaunchProtected;State=$s.State;PathName=$s.PathName;StartName=$s.StartName;ServiceType=$s.ServiceType;StartMode=$s.StartMode;Executable=$exe;BinaryHash=(Get-FileHash -LiteralPath $exe -Algorithm SHA256 -ErrorAction Stop).Hash;ProcessExecutable=$processExe;ServicesOnProcess=$serviceCount;ProcessId=[int]$s.ProcessId;StartTicks=$ticks;AcceptStop=$c.CanStop;RunningDependents=@($c.DependentServices|Where-Object Status -ne Stopped|ForEach-Object Name)}|ConvertTo-Json -Depth 4 -Compress";
    }
    public static string FrpScript(int processId, int port)
    {
        return $"$p=Get-CimInstance Win32_Process -Filter 'ProcessId={processId}';if(!$p -or $p.Name -ne 'frpc.exe' -or !$p.ExecutablePath -or !$p.CommandLine){{throw 'frpc identity unavailable'}};" +
            $"$listeners=@(Get-NetTCPConnection -State Listen -LocalPort {port} -ErrorAction Stop);if($listeners.Count -ne 1){{throw 'Ambiguous admin listener'}};$l=$listeners[0];" +
            "$same=@(Get-CimInstance Win32_Process -Filter \"Name='frpc.exe'\"|Where-Object {$_.CommandLine -ceq $p.CommandLine});" +
            "[pscustomobject]@{ProcessId=[int]$p.ProcessId;StartTicks=$p.CreationDate.ToUniversalTime().Ticks;ExecutablePath=$p.ExecutablePath;CommandLine=$p.CommandLine;BinaryHash=(Get-FileHash -LiteralPath $p.ExecutablePath -Algorithm SHA256 -ErrorAction Stop).Hash;ListenerOwner=[int]$l.OwningProcess;ListenerAddress=$l.LocalAddress;MatchingInstances=$same.Count}|ConvertTo-Json -Compress";
    }
    public static string MutateServiceScript(RemediationServiceIdentity expected, bool restart, bool recover)
    {
        var q = RemediationSafety.QuotePowerShell;
        var result = "$s=Get-CimInstance Win32_Service -Filter " + q("Name='" + expected.Name + "'") + ";" +
            $"if(!$s -or $s.PathName -cne {q(expected.PathName)} -or $s.DisplayName -cne {q(expected.DisplayName)} -or $s.StartName -cne {q(expected.StartName)} -or $s.ServiceType -cne {q(expected.ServiceType)} -or $s.StartMode -cne {q(expected.StartMode)} -or $s.State -ne {q(expected.State)} -or [int]$s.ProcessId -ne {expected.ProcessId}){{throw 'Service changed'}};" +
            $"if((Get-FileHash -LiteralPath {q(expected.Executable)} -Algorithm SHA256 -ErrorAction Stop).Hash -ne {q(expected.BinaryHash)}){{throw 'Binary changed'}};" +
            $"$c=Get-Service -Name {q(expected.Name)} -ErrorAction Stop;if(@($c.DependentServices|Where-Object Status -ne Stopped).Count -gt 0){{throw 'Running dependents'}};";
        result += "$protection=Get-ItemProperty -LiteralPath " + q(@"HKLM:\SYSTEM\CurrentControlSet\Services\" + expected.Name) + " -ErrorAction Stop;if([int]$protection.LaunchProtected -ne 0){throw 'Protected service'};";
        result += $"for($part={q(expected.Executable)};$part;$part=[IO.Path]::GetDirectoryName($part)){{if((Get-Item -LiteralPath $part -Force -ErrorAction Stop).Attributes -band [IO.FileAttributes]::ReparsePoint){{throw 'Reparse executable unsupported'}}}};";
        if (expected.ProcessId > 0)
            result += $"$p=Get-CimInstance Win32_Process -Filter 'ProcessId={expected.ProcessId}';if(!$p -or $p.CreationDate.ToUniversalTime().Ticks -ne {expected.StartTicks} -or $p.ExecutablePath -ine {q(expected.Executable)} -or @(Get-CimInstance Win32_Service -Filter 'ProcessId={expected.ProcessId}').Count -ne 1){{throw 'Process identity changed'}};";
        if (recover)
            return result + $"if($c.Status -eq 'Stopped'){{Start-Service -Name {q(expected.Name)} -ErrorAction Stop}};$c.WaitForStatus('Running',[TimeSpan]::FromSeconds(15));'OK'";
        result += $"Stop-Service -Name {q(expected.Name)} -ErrorAction Stop;$c.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(15));";
        if (restart) result += $"Start-Service -Name {q(expected.Name)} -ErrorAction Stop;$c.WaitForStatus('Running',[TimeSpan]::FromSeconds(15));";
        return result + "'OK'";
    }
}
