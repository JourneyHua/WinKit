using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace WinKit.Services;

internal sealed record ExposureCommandResult(int ExitCode, string Output, string Error);

/// <summary>Runs only the collector's fixed, absolute system executables; output and child lifetime are bounded.</summary>
internal static class ExposureCommandRunner
{
    internal static async Task<ExposureCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments,
        int maximumCharacters, TimeSpan timeout, CancellationToken cancellationToken, Encoding? encoding = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo
        {
            FileName = executable, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = encoding ?? Encoding.UTF8, StandardErrorEncoding = encoding ?? Encoding.UTF8
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new InvalidOperationException("只读采集子进程未启动");
        using var registration = deadline.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception) { /* Only our query child is eligible for termination. */ }
        });
        async Task<string> ReadAsync(TextReader reader, int limit)
        {
            try { return await ReadBoundedAsync(reader, limit, deadline.Token).ConfigureAwait(false); }
            catch { deadline.Cancel(); throw; }
        }
        var output = ReadAsync(process.StandardOutput, maximumCharacters);
        var error = ReadAsync(process.StandardError, 4096);
        var exited = process.WaitForExitAsync(deadline.Token);
        try
        {
            await Task.WhenAll(output, error, exited).ConfigureAwait(false);
            return new(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("只读采集子进程超过限定时长");
        }
    }

    internal static async Task<string> ReadBoundedAsync(TextReader reader, int maximum, CancellationToken cancellationToken)
    {
        var result = new StringBuilder(Math.Min(maximum, 8192));
        var buffer = new char[4096];
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (count == 0) return result.ToString();
            if (result.Length > maximum - count) throw new InvalidDataException("只读采集输出超过上限，已停止查询");
            result.Append(buffer, 0, count);
        }
    }

    internal static string SystemExecutable(string name) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), name);
    internal static string DescribeFailure(Exception exception) => exception switch
    {
        TimeoutException => "采集超时",
        UnauthorizedAccessException => "权限不足",
        Win32Exception e when e.NativeErrorCode == 5 => "权限不足",
        Win32Exception => "系统查询工具不可用",
        InvalidDataException => "结果格式无效或超过上限",
        OperationCanceledException => "采集已取消或达到总时限",
        _ => "采集不可用（权限、进程退出或组件限制）"
    };
}
