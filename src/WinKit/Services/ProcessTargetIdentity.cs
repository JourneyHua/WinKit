using System.Diagnostics;
using System.IO;

namespace WinKit.Services;

/// <summary>身份必须来自用户看到的查询快照；路径可读时也必须一致，不能只凭 PID 或名称结束。</summary>
public sealed record ProcessTargetIdentity(int ProcessId, long? StartTimeUtcTicks, string ExecutablePath = "")
{
    public bool IsKnown => ProcessId > 0 && StartTimeUtcTicks is > 0;

    public static ProcessTargetIdentity Capture(Process process)
    {
        var pid = process.Id;
        try
        {
            // 保持同一内核进程实例，防止读取启动时间和路径期间 PID 被复用。
            _ = process.SafeHandle;
            var start = process.StartTime.ToUniversalTime().Ticks;
            var path = "";
            try { path = process.MainModule?.FileName ?? ""; } catch (Exception) { }
            return process.HasExited ? new(pid, null) : new(pid, start, path);
        }
        catch (Exception) { return new(pid, null); }
    }

    internal (bool Ok, string Message) Validate(ProcessTargetIdentity current)
    {
        if (!IsKnown || !current.IsKnown)
            return (false, "无法确认进程启动身份，请刷新查询后重试");
        if (ProcessId != current.ProcessId || StartTimeUtcTicks != current.StartTimeUtcTicks)
            return (false, $"PID {ProcessId} 的进程身份已变化，已拒绝结束，请刷新查询后重试");
        if (!string.IsNullOrWhiteSpace(ExecutablePath))
        {
            if (string.IsNullOrWhiteSpace(current.ExecutablePath))
                return (false, "无法再次确认进程完整路径，已拒绝结束，请刷新查询后重试");
            if (!Path.IsPathFullyQualified(ExecutablePath) || !Path.IsPathFullyQualified(current.ExecutablePath)
                || !string.Equals(Path.GetFullPath(ExecutablePath), Path.GetFullPath(current.ExecutablePath),
                    StringComparison.OrdinalIgnoreCase))
                return (false, $"PID {ProcessId} 的进程路径已变化，已拒绝结束，请刷新查询后重试");
        }
        return (true, "进程身份一致");
    }
}

/// <summary>隔离本机进程访问，回归只使用假对象，不会枚举或结束用户进程。</summary>
internal interface IProcessTerminationTarget : IDisposable
{
    ProcessTargetIdentity Identity { get; }
    bool HasExited { get; }
    void Kill(bool wholeTree);
    bool WaitForExit(int milliseconds);
}

internal sealed class ProcessTerminationTarget : IProcessTerminationTarget
{
    private readonly Process _process;

    public ProcessTerminationTarget(int processId)
    {
        _process = Process.GetProcessById(processId);
        try { _ = _process.SafeHandle; }
        catch { _process.Dispose(); throw; }
    }

    public ProcessTargetIdentity Identity => ProcessTargetIdentity.Capture(_process);
    public bool HasExited => _process.HasExited;
    public void Kill(bool wholeTree) => _process.Kill(wholeTree);
    public bool WaitForExit(int milliseconds) => _process.WaitForExit(milliseconds);
    public void Dispose() => _process.Dispose();
}
