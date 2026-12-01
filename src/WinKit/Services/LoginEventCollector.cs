using System.Globalization;
using System.Text;

namespace WinKit.Services;

/// <summary>Reads only bounded, recent named Security and Terminal Services login events.</summary>
internal sealed class LoginEventCollector
{
    private const int MaximumEventsPerChannel = 128;
    private static readonly (string Channel, int[] EventIds)[] Channels =
    [
        ("Security", [4624, 4625]),
        ("Microsoft-Windows-TerminalServices-RemoteConnectionManager/Operational", [1149]),
        ("Microsoft-Windows-TerminalServices-LocalSessionManager/Operational", [21, 22, 25])
    ];

    internal async Task<(IReadOnlyList<LoginEventItem> Items, IReadOnlyList<string> Issues, IReadOnlyList<string> Notes)> CaptureAsync(CancellationToken cancellationToken)
    {
        var reads = Channels.Select(channel => ReadChannelAsync(channel.Channel, channel.EventIds, cancellationToken)).ToArray();
        var results = await Task.WhenAll(reads).ConfigureAwait(false);
        var items = results.SelectMany(result => result.Items).OrderByDescending(item => item.TimeCreated).Take(384).ToArray();
        var issues = results.SelectMany(result => result.Issues).Distinct(StringComparer.Ordinal).ToArray();
        var notes = results.SelectMany(result => result.Notes).ToList();
        return (items, issues, notes.Distinct(StringComparer.Ordinal).ToArray());
    }

    private static async Task<LoginEventParseResult> ReadChannelAsync(string channel, IReadOnlyList<int> eventIds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var windowMilliseconds = (long)TimeSpan.FromDays(7).TotalMilliseconds;
            var idQuery = string.Join(" or ", eventIds.Select(id => $"EventID={id.ToString(CultureInfo.InvariantCulture)}"));
            var query = $"*[System[({idQuery}) and TimeCreated[timediff(@SystemTime) <= {windowMilliseconds.ToString(CultureInfo.InvariantCulture)}]]]";
            var result = await ExposureCommandRunner.RunAsync(ExposureCommandRunner.SystemExecutable("wevtutil.exe"),
                ["qe", channel, $"/q:{query}", "/f:xml", "/uni:true", $"/c:{(MaximumEventsPerChannel + 1).ToString(CultureInfo.InvariantCulture)}", "/rd:true"],
                1024 * 1024, TimeSpan.FromSeconds(8), cancellationToken, Encoding.Unicode).ConfigureAwait(false);
            if (result.ExitCode == 5)
                return new([], []) { Notes = [$"{channel} 登录事件权限不足；仅对可读事件判断，未读取不代表没有事件"] };
            if (result.ExitCode != 0)
                return new([], [$"{channel} 登录事件读取失败（退出码 {result.ExitCode}）；权限或日志不可用时不视为空事件"]);
            var parsed = LoginEventParser.Parse(channel, result.Output, MaximumEventsPerChannel);
            return parsed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new([], [$"{channel} 登录事件读取不可用：{ExposureCommandRunner.DescribeFailure(exception)}"]);
        }
    }
}
