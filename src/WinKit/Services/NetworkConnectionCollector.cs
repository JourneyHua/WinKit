using System.Diagnostics;

namespace WinKit.Services;

internal sealed class NetworkConnectionCollector
{
    internal async Task<NetworkConnectionParseResult> CaptureAsync(CancellationToken cancellationToken)
    {
        var table = await ExposureCommandRunner.RunAsync(ExposureCommandRunner.SystemExecutable("netstat.exe"),
            ["-ano"], 4 * 1024 * 1024, TimeSpan.FromSeconds(6), cancellationToken).ConfigureAwait(false);
        if (table.ExitCode != 0) return new([], [$"网络表查询失败（退出码 {table.ExitCode}）；未将失败视为空连接"]);
        var result = NetworkConnectionParser.Parse(table.Output);
        var issues = result.Issues.ToList();
        var notes = result.Notes.ToList();
        var identities = new Dictionary<int, (string Name, string Path, long? Start)>();
        var unknown = 0;
        foreach (var pid in result.Items.Select(i => i.ProcessId).Distinct().Take(1024))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pid == 0) { identities[pid] = ("System Idle / 无活动拥有者", "", null); continue; }
            try
            {
                using var process = Process.GetProcessById(pid);
                string name = "", path = "";
                long? start = null;
                try { name = process.ProcessName; } catch (Exception) { }
                try { path = process.MainModule?.FileName ?? ""; } catch (Exception) { }
                try { start = process.StartTime.ToUniversalTime().Ticks; } catch (Exception) { }
                identities[pid] = (name, path, start);
                if (name.Length == 0 || start is null) unknown++;
            }
            catch (Exception) { unknown++; }
        }
        if (unknown > 0) notes.Add($"{unknown} 个网络 PID 的身份不可完整读取（权限限制或已退出），保留原连接与 PID");
        if (result.Items.Select(i => i.ProcessId).Distinct().Count() > 1024) notes.Add("网络进程身份最多补充 1024 个 PID，连接行仍保留");
        return new(result.Items.Select(item => identities.TryGetValue(item.ProcessId, out var identity)
            ? item with { ProcessName = identity.Name, ProcessPath = identity.Path, ProcessStartTimeUtcTicks = identity.Start,
                Evidence = item.Evidence + "；进程身份在网络表之后读取，PID 关联存在采样竞态" }
            : item).ToArray(), issues.ToArray()) { Notes = notes.ToArray() };
    }
}
