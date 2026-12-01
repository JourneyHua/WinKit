using System.Diagnostics;
using System.IO;
using System.Text;

namespace WinKit.Services;

public enum RemediationKind { TemporaryIpBlock, StopService, RestartService, DisableFrpTunnel }
public enum RemediationState { Ready, RequiresAdministrator, Unsupported, Conflict, ProtectedTarget, Failed, Applied, RecoveryRequired, Recovered }

public static class RemediationDisplay
{
    public static string ToDisplayText(this RemediationKind kind) => kind switch
    {
        RemediationKind.TemporaryIpBlock => "临时封禁来源 IP", RemediationKind.StopService => "停止服务",
        RemediationKind.RestartService => "重启服务", RemediationKind.DisableFrpTunnel => "停用 frp 隧道", _ => "未知处置"
    };
    public static string ToDisplayText(this RemediationState state) => state switch
    {
        RemediationState.Ready => "可执行", RemediationState.RequiresAdministrator => "需要管理员权限",
        RemediationState.Unsupported => "暂不支持", RemediationState.Conflict => "证据冲突", RemediationState.ProtectedTarget => "受保护目标",
        RemediationState.Failed => "执行失败", RemediationState.Applied => "已执行", RemediationState.RecoveryRequired => "需要核实恢复",
        RemediationState.Recovered => "已恢复", _ => "未知状态"
    };
}

public sealed class RemediationPlan
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public RemediationKind Kind { get; init; }
    public RemediationState State { get; init; }
    public string Title { get; init; } = "";
    public string Target { get; init; } = "";
    public string Impact { get; init; } = "";
    public IReadOnlyList<string> Evidence { get; init; } = [];
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public bool IsRecovery { get; init; }
    public string? RecoveryRecordId { get; init; }
    public bool CanExecute => State == RemediationState.Ready;
    public string PreviewText => string.Join(Environment.NewLine, new[] { Title, $"状态：{State.ToDisplayText()}", $"目标：{Target}", Impact, "证据：" }.Concat(Evidence));
}

public sealed class RemediationResult
{
    public RemediationState State { get; init; }
    public string Message { get; init; } = "";
    public string? RecordId { get; init; }
    public bool Success => State is RemediationState.Applied or RemediationState.Recovered;
}

public sealed record RemediationRecoveryRead(IReadOnlyList<RemediationRecoveryRecord> Records, int UnreadableRecords = 0, bool HasMoreRecords = false)
{
    public string Summary => $"已读取 {Records.Count} 条有效恢复记录"
        + (UnreadableRecords > 0 ? $"；{UnreadableRecords} 条记录无法读取或验证，原文件已保留，请核实当前系统状态" : "")
        + (HasMoreRecords ? "；仅显示最新512条有效记录，其余记录仍保留" : "");
}

/// <summary>Contains recovery metadata only. Config bytes and credentials are never serialized here.</summary>
public sealed class RemediationRecoveryRecord
{
    public string Id { get; set; } = "";
    public RemediationKind Kind { get; set; }
    public RemediationState State { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string Target { get; set; } = "";
    public string Summary { get; set; } = "";
    public IReadOnlyList<string> Evidence { get; set; } = [];
    public string ServiceName { get; set; } = "";
    public string OriginalServiceState { get; set; } = "";
    public string ServiceFingerprint { get; set; } = "";
    public string ExpectedServiceState { get; set; } = "";
    public string ConfigPath { get; set; } = "";
    public string OriginalHash { get; set; } = "";
    public string ChangedHash { get; set; } = "";
    public string TunnelName { get; set; } = "";
    public int ProcessId { get; set; }
    public long ProcessStartTimeUtcTicks { get; set; }
    public string FrpcPath { get; set; } = "";
    public string FrpcHash { get; set; } = "";
    public int FrpAdminPort { get; set; }
    public IReadOnlyDictionary<string, string> OtherTunnelStates { get; set; } = new Dictionary<string, string>();
    public string StatusText => $"{CreatedAt.ToLocalTime():MM-dd HH:mm} · {Kind.ToDisplayText()} · {State.ToDisplayText()} · {Target}";
    public bool CanRecover => State is RemediationState.Applied or RemediationState.RecoveryRequired or RemediationState.Failed;
}

/// <summary>Operation identifies commands in fake executors. Arguments are passed through ArgumentList.</summary>
public sealed record RemediationCommand(string Operation, string FileName, IReadOnlyList<string> Arguments, TimeSpan Timeout, string? WorkingDirectory = null);
public sealed record RemediationCommandResult(int ExitCode, string Output, bool TimedOut = false, bool OutputTruncated = false)
{
    public bool Success => ExitCode == 0 && !TimedOut && !OutputTruncated;
}
public interface IRemediationCommandRunner
{
    Task<RemediationCommandResult> RunAsync(RemediationCommand command, CancellationToken cancellationToken = default);
}

/// <summary>No shell interpolation, no raw command/config logging, bounded pipe draining and execution time.</summary>
public sealed class RemediationCommandRunner : IRemediationCommandRunner
{
    public async Task<RemediationCommandResult> RunAsync(RemediationCommand command, CancellationToken cancellationToken = default)
    {
        var info = new ProcessStartInfo(command.FileName) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        if (command.WorkingDirectory is not null) info.WorkingDirectory = command.WorkingDirectory;
        foreach (var arg in command.Arguments) info.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = info };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(command.Timeout);
        try
        {
            timeout.Token.ThrowIfCancellationRequested();
            if (!process.Start()) return new(-1, "无法启动命令");
            var output = DrainAsync(process.StandardOutput, timeout.Token);
            var error = DrainAsync(process.StandardError, timeout.Token);
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
                await Task.WhenAll(output, error);
                return new(-1, "操作超时或已取消；系统操作可能已部分完成，请检查恢复记录", true);
            }
            // Do not echo stderr: a tool may echo config contents, tokens or connection credentials.
            await Task.WhenAll(output, error);
            return timeout.IsCancellationRequested ? new(-1, "命令输出超时或已取消", true) : new(process.ExitCode, output.Result.Output, OutputTruncated: output.Result.Truncated || error.Result.Truncated);
        }
        catch (OperationCanceledException) { return new(-1, "已取消", true); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        { return new(-1, "无法启动或读取命令；请检查权限和组件是否可用"); }
    }

    private static async Task<(string Output, bool Truncated)> DrainAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var kept = new StringBuilder(); var truncated = false;
        var buffer = new char[2048];
        while (true)
        {
            int count;
            try { count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken); }
            catch (OperationCanceledException) { break; }
            if (count == 0) break;
            if (kept.Length + count > 65536) truncated = true;
            if (kept.Length < 65536) kept.Append(buffer, 0, Math.Min(count, 65536 - kept.Length));
        }
        return (kept.ToString(), truncated);
    }
}
