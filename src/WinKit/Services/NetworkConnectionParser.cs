using System.Globalization;
using System.IO;
using System.Net;

namespace WinKit.Services;

public sealed record NetworkConnectionParseResult(IReadOnlyList<NetworkConnectionItem> Items, IReadOnlyList<string> Issues);

/// <summary>Parses netstat -ano numeric tables without collapsing sessions that share a local endpoint.</summary>
public static class NetworkConnectionParser
{
    public static NetworkConnectionParseResult Parse(string output, int maximumRows = 8192)
    {
        var items = new List<NetworkConnectionItem>();
        var issues = new List<string>();
        if (output.Length > 4 * 1024 * 1024) return new([], ["网络表超过 4 Mi 字符上限"]);
        var limit = Math.Clamp(maximumRows, 1, 8192);
        var malformed = 0;
        using var lines = new StringReader(output);
        string? line;
        while ((line = lines.ReadLine()) is not null)
        {
            var columns = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (columns.Length == 0) continue;
            var tcp = columns[0].Equals("TCP", StringComparison.OrdinalIgnoreCase);
            var udp = columns[0].Equals("UDP", StringComparison.OrdinalIgnoreCase);
            if (!tcp && !udp) continue; // Localized column headings do not affect parsing.
            if (items.Count == limit) { issues.Add($"网络表达到 {limit} 行上限，余下连接未采集"); break; }
            if (columns.Length != (tcp ? 5 : 4)
                || !int.TryParse(columns[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid < 0
                || !TryEndpoint(columns[1], out var localAddress, out var localPort) || !localPort.HasValue
                || !TryEndpoint(columns[2], out var remoteAddress, out var remotePort))
            { malformed++; continue; }
            var state = tcp ? columns[3].ToUpperInvariant() : "Bound";
            var listener = tcp && state is "LISTENING" or "LISTEN";
            items.Add(new NetworkConnectionItem
            {
                Protocol = tcp ? "TCP" : "UDP", LocalAddress = localAddress, LocalPort = localPort.Value,
                RemoteAddress = listener ? "" : remoteAddress, RemotePort = listener ? null : remotePort,
                State = listener ? "Listening" : state, ProcessId = pid,
                Direction = listener ? "Listener" : "Unknown",
                Evidence = listener ? "netstat -ano: TCP LISTENING；本机绑定不证明公网可达"
                    : udp ? "netstat -ano: UDP 本机绑定；该表不提供每个 UDP 数据报远端或方向"
                    : "netstat -ano: 独立连接远端；表中没有可靠的主动/被动建连方向证据"
            });
        }
        if (malformed > 0) issues.Add($"{malformed} 行网络记录无法解析；未按零端口或未知 PID 伪造记录");
        return new(items.ToArray(), issues.ToArray());
    }

    internal static bool TryEndpoint(string value, out string address, out int? port)
    {
        address = "";
        port = null;
        if (value == "*:*") return true;
        string number;
        if (value.StartsWith('['))
        {
            var end = value.LastIndexOf("]:", StringComparison.Ordinal);
            if (end <= 1) return false;
            address = value[1..end];
            number = value[(end + 2)..];
        }
        else
        {
            var separator = value.LastIndexOf(':');
            if (separator <= 0 || value[..separator].Contains(':')) return false; // IPv6 must use brackets.
            address = value[..separator];
            number = value[(separator + 1)..];
        }
        if (address != "*" && !IPAddress.TryParse(address, out _)) return false;
        if (number == "*") return true;
        if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed is < 0 or > 65535) return false;
        port = parsed;
        return true;
    }
}
