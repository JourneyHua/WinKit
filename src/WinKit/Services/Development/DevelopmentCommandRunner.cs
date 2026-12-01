using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace WinKit.Services.Development;

public sealed class DevelopmentCommandRunner : IEnvironmentCommandRunner
{
    public const int OutputLimit = 256 * 1024;
    public async Task<EnvironmentCommandResult> RunAsync(EnvironmentCommand command, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return new(-1, Cancelled: true);
        var start = new ProcessStartInfo(command.Executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8 };
        foreach (var argument in command.Arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) return new(-1, StartError: "进程未启动");
            var output = DrainAsync(process.StandardOutput);
            var error = DrainAsync(process.StandardError);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(command.Timeout);
            var timedOut = false;
            var cancelled = false;
            try { await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                cancelled = cancellationToken.IsCancellationRequested;
                timedOut = !cancelled;
                try { process.Kill(entireProcessTree: true); } catch { }
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            }
            // Streams are drained even after the cap; a noisy command cannot deadlock the child.
            (string Text, bool Truncated) stdout = ("", false), stderr = ("", false);
            var incomplete = false;
            try { stdout = await output.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { incomplete = true; }
            try { stderr = await error.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { incomplete = true; }
            if (incomplete) { try { process.Kill(entireProcessTree: true); } catch { } }
            return new(process.HasExited ? process.ExitCode : -1, stdout.Text, stderr.Text, timedOut, cancelled,
                stdout.Truncated || stderr.Truncated || incomplete);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        { return new(-1, StartError: ex is System.ComponentModel.Win32Exception { NativeErrorCode: 5 } ? "权限不足" : "命令通道不可用"); }
    }
    private static async Task<(string Text, bool Truncated)> DrainAsync(StreamReader reader)
    {
        var text = new StringBuilder(); var buffer = new char[4096]; var truncated = false; int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) != 0)
        { var count = Math.Min(read, OutputLimit - text.Length); if (count > 0) text.Append(buffer, 0, count); if (count < read) truncated = true; }
        return (text.ToString(), truncated);
    }
}

/// <summary>All dynamic values are single quoted at the shell boundary. No interactive authentication or automatic guest start.</summary>
public static class EnvironmentTransport
{
    public static string QuotePosix(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";
    // PowerShell also treats ‘ ’ ‚ ‛ as single quotes; each of them must be doubled inside a single-quoted string.
    public static string QuotePowerShell(string value) => "'" + value.Replace("'", "''").Replace("\u2018", "\u2018\u2018").Replace("\u2019", "\u2019\u2019").Replace("\u201A", "\u201A\u201A").Replace("\u201B", "\u201B\u201B") + "'";
    public static string EncodePowerShell(string script) => Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
    public static string PowerShellPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
    public static bool IsSafeAddress(string value)
    {
        if (value.Length is 0 or > 255 || value.StartsWith('-') || !Regex.IsMatch(value, @"\A[a-zA-Z0-9_.:@\[\]-]+\z")) return false;
        var parts = value.Split('@');
        if (parts.Length > 2 || parts.Length == 2 && !Regex.IsMatch(parts[0], @"\A[a-zA-Z0-9_.-]+\z")) return false;
        var host = parts[^1];
        return host.Length > 0 && (host.Contains(':') ? System.Net.IPAddress.TryParse(host.Trim('[', ']'), out _) : Regex.IsMatch(host, @"\A[a-zA-Z0-9_.-]+\z"));
    }
    public static void ValidateTarget(EnvironmentTarget target)
    {
        if (target is null || target.Id is null || target.Name is null || target.Address is null || target.Instance is null || target.Context is null || target.Message is null || !Enum.IsDefined(target.State)) throw new ArgumentException("目标登记包含 null 字段或无效状态；未覆盖原文件。");
        if (!Enum.IsDefined(target.Kind) || !Enum.IsDefined(target.Channel) || !Enum.IsDefined(target.Platform) || target.Id.Length is 0 or > 512 || target.Id.Any(char.IsControl) || target.Name.Length > 200) throw new ArgumentException("目标标识无效。");
        if (target.Channel == EnvironmentChannel.Wsl && (target.Kind != EnvironmentTargetKind.Wsl || target.Platform != EnvironmentPlatform.Posix) || target.Channel == EnvironmentChannel.Container && target.Kind is not (EnvironmentTargetKind.Docker or EnvironmentTargetKind.Podman)) throw new ArgumentException("目标类型与客体通道不匹配。");
        if (target.Channel is EnvironmentChannel.Ssh or EnvironmentChannel.WinRm && !IsSafeAddress(target.Address))
            throw new ArgumentException("使用已配置的 SSH 别名或主机名/IP；不接受密码、URL、选项或命令。");
        if (target.Channel is EnvironmentChannel.Wsl or EnvironmentChannel.Container &&
            (string.IsNullOrWhiteSpace(target.Instance) || target.Instance.Length > 200 || target.Instance.Any(char.IsControl) || target.Instance.StartsWith('-')))
            throw new ArgumentException("发行版/容器实例无效。");
        if (target.Context.Length > 200 || target.Context.Any(char.IsControl) || target.Context.StartsWith('-')) throw new ArgumentException("容器 context 无效。");
        if (target.Channel == EnvironmentChannel.WinRm && target.Platform != EnvironmentPlatform.Windows) throw new ArgumentException("WinRM 目标需使用 Windows 探针。");
    }
    public static EnvironmentCommand Script(EnvironmentTarget target, string script, TimeSpan? timeout = null)
    {
        ValidateTarget(target);
        var limit = timeout ?? TimeSpan.FromSeconds(12);
        string[] powerShell = ["-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", EncodePowerShell(script)];
        switch (target.Channel)
        {
            case EnvironmentChannel.Local:
                if (target.Id != "local" || target.Kind != EnvironmentTargetKind.LocalWindows) throw new ArgumentException("本机通道不可重定向。");
                return new(PowerShellPath, Array.AsReadOnly(powerShell), limit);
            case EnvironmentChannel.Wsl:
                return new("wsl.exe", Array.AsReadOnly(new[] { "--distribution", target.Instance, "--exec", "sh", "-lc", script }), limit);
            case EnvironmentChannel.Container:
                var engine = target.Kind == EnvironmentTargetKind.Podman ? "podman.exe" : "docker.exe";
                var args = new List<string>();
                if (target.Context.Length > 0) args.AddRange(target.Kind == EnvironmentTargetKind.Podman ? ["--connection", target.Context] : ["--context", target.Context]);
                args.AddRange(["exec", target.Instance]);
                args.AddRange(target.Platform == EnvironmentPlatform.Windows ? ["powershell.exe", .. powerShell] : ["sh", "-lc", script]);
                return new(engine, args.AsReadOnly(), limit);
            case EnvironmentChannel.Ssh:
                var remote = target.Platform == EnvironmentPlatform.Windows
                    ? "powershell.exe " + string.Join(" ", powerShell)
                    : "sh -lc " + QuotePosix(script);
                return new("ssh.exe", Array.AsReadOnly(new[] { "-o", "BatchMode=yes", "-o", "ConnectTimeout=5", "-o", "StrictHostKeyChecking=yes", "--", target.Address, remote }), limit);
            case EnvironmentChannel.WinRm:
                var wrapped = BuildWinRmScript(target.Address, script, Guid.NewGuid().ToString("N"));
                return new(PowerShellPath, Array.AsReadOnly(new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", EncodePowerShell(wrapped) }), limit);
            default: throw new InvalidOperationException("尚未为虚拟机配置 SSH/WinRM 客体通道。");
        }
    }
    // Remoting does not transfer a native process's exit status to the calling PowerShell process.
    // Keep ordinary output streaming, but require one per-call completion object before claiming success.
    internal static string BuildWinRmScript(string address, string script, string token)
    {
        if (!IsSafeAddress(address) || !Guid.TryParseExact(token, "N", out _)) throw new ArgumentException("WinRM 结果通道无效。");
        // Native process status is written into the PowerShell global scope when invocation occurs inside a remoting scriptblock.
        var remote = "$ErrorActionPreference='Stop';$global:LASTEXITCODE=0;\n" + script
            + "\n;[pscustomobject]@{__WinKitExitToken=" + QuotePowerShell(token) + ";ExitCode=[int]$global:LASTEXITCODE}";
        return "$ErrorActionPreference='Stop';$winKitResultCount=0;$winKitExitCode=$null;$s=[Text.Encoding]::Unicode.GetString([Convert]::FromBase64String("
            + QuotePowerShell(EncodePowerShell(remote)) + "));try{Invoke-Command -ComputerName " + QuotePowerShell(address)
            + " -SessionOption (New-PSSessionOption -OpenTimeout 5000 -OperationTimeout 10000) -ScriptBlock ([scriptblock]::Create($s)) -ErrorAction Stop|ForEach-Object{"
            + "if($_ -isnot [string] -and $_.PSObject.Properties['__WinKitExitToken'] -and $_.__WinKitExitToken -ceq " + QuotePowerShell(token)
            + "){if($_.ExitCode -isnot [int]){throw 'Invalid WinKit remote exit status'};$winKitResultCount++;$winKitExitCode=$_.ExitCode}else{$_}};"
            + "if($winKitResultCount -ne 1){throw 'Missing or duplicate WinKit remote exit status'};exit $winKitExitCode}"
            + "catch{[Console]::Error.WriteLine($_.Exception.Message);exit 1}";
    }
    public static EnvironmentCommand Command(EnvironmentTarget target, string executable, IEnumerable<string> arguments, TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(executable) || executable.Any(char.IsControl)) throw new ArgumentException("可执行文件无效。");
        var args = arguments.ToArray();
        var script = target.Platform == EnvironmentPlatform.Windows
            ? "$ErrorActionPreference='Stop';& " + QuotePowerShell(executable) + " " + string.Join(" ", args.Select(QuotePowerShell))
                + (target.Channel == EnvironmentChannel.WinRm ? "" : ";if($null -ne $LASTEXITCODE){exit $LASTEXITCODE}")
            : "exec " + QuotePosix(executable) + " " + string.Join(" ", args.Select(QuotePosix));
        return Script(target, script, timeout);
    }
    public static EnvironmentState ClassifyFailure(EnvironmentCommandResult result)
    {
        var text = (result.StandardError + result.StartError).ToLowerInvariant();
        if (text.Contains("permission denied") || text.Contains("access is denied") || text.Contains("access denied") || text.Contains("权限") || text.Contains("unauthorized")) return EnvironmentState.PermissionDenied;
        return result.StartError.Length > 0 ? EnvironmentState.NotConfigured : EnvironmentState.Unreachable;
    }
}
