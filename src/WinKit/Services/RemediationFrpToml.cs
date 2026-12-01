using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace WinKit.Services;

public sealed record RemediationFrpEdit(byte[] Original, byte[] Changed, int AdminPort, IReadOnlyList<string> TunnelNames);

/// <summary>Deliberately narrow, line-preserving TOML editor. Complex configs are unsupported, never guessed.</summary>
public static class RemediationFrpToml
{
    public static RemediationFrpEdit Plan(byte[] bytes, string tunnelName)
    {
        if (!Regex.IsMatch(tunnelName, @"\A[A-Za-z0-9_.-]{1,128}\z")) throw Unsupported();
        var bom = bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf });
        var text = new UTF8Encoding(false, true).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
        if (text.Contains("{{", StringComparison.Ordinal) || text.Contains('\0')) throw Unsupported();
        var sections = new HashSet<string>(StringComparer.Ordinal);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var blocks = new List<(int Start, int End, Dictionary<string, string> Values)>();
        var root = new Dictionary<string, string>(StringComparer.Ordinal);
        Dictionary<string, string> current = root;
        var section = ""; var offset = 0; var firstProxy = false;
        foreach (Match match in Regex.Matches(text, @"[^\r\n]*(?:\r\n|\n|\r|$)"))
        {
            var raw = match.Value; if (raw.Length == 0) continue;
            var line = StripComment(raw.TrimEnd('\r', '\n')).Trim();
            if (line.Length == 0) { offset += raw.Length; continue; }
            if (line == "[[proxies]]")
            {
                if (blocks.Count > 0) { var previous = blocks[^1]; blocks[^1] = (previous.Start, offset, previous.Values); }
                current = new(StringComparer.Ordinal); blocks.Add((offset, text.Length, current));
                section = "proxies"; keys = new(StringComparer.Ordinal); firstProxy = true;
            }
            else if (line.StartsWith('['))
            {
                if (firstProxy || !Regex.IsMatch(line, @"\A\[(auth|transport|log|webServer)\]\z")) throw Unsupported();
                section = line[1..^1]; if (!sections.Add(section)) throw Unsupported(); keys = new(StringComparer.Ordinal);
            }
            else
            {
                var pair = Regex.Match(line, @"\A([A-Za-z][A-Za-z0-9_.]*)\s*=\s*(.+)\z");
                if (!pair.Success || !keys.Add(pair.Groups[1].Value)) throw Unsupported();
                var key = pair.Groups[1].Value; var value = Scalar(pair.Groups[2].Value.Trim());
                if (key.Contains("includes", StringComparison.OrdinalIgnoreCase) || key is "start" or "user" || key.StartsWith("webServer.tls.", StringComparison.Ordinal) || (section == "webServer" && key.StartsWith("tls.", StringComparison.Ordinal))) throw Unsupported();
                if (section == "proxies") { if (key.Contains('.')) throw Unsupported(); current.Add(key, value); }
                else { var fullKey = section.Length > 0 ? section + "." + key : key; if (!root.TryAdd(fullKey, value)) throw Unsupported(); }
            }
            offset += raw.Length;
        }
        if (!root.TryGetValue("webServer.addr", out var address) || !IPAddress.TryParse(address, out var adminIp) || !IPAddress.IsLoopback(adminIp)
            || !root.TryGetValue("webServer.port", out var portText) || !int.TryParse(portText, out var port) || port is < 1 or > 65535)
            throw new InvalidDataException("不支持：必须在同一TOML中明确配置回环webServer.addr和端口，以验证控制接口归属");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var block in blocks)
            if (!block.Values.TryGetValue("name", out var name) || !Regex.IsMatch(name, @"\A[A-Za-z0-9_.-]{1,128}\z") || !names.Add(name)
                || !block.Values.TryGetValue("type", out var type) || type is not ("tcp" or "udp")) throw Unsupported();
        var selected = blocks.Where(b => b.Values["name"] == tunnelName).ToArray();
        if (selected.Length != 1) throw new InvalidDataException("不支持：配置中不能唯一确认指定隧道");
        var target = selected[0]; var changed = text.Remove(target.Start, target.End - target.Start);
        var encoded = new UTF8Encoding(false).GetBytes(changed);
        if (bom) encoded = new byte[] { 0xef, 0xbb, 0xbf }.Concat(encoded).ToArray();
        return new(bytes.ToArray(), encoded, port, names.Order(StringComparer.Ordinal).ToArray());
    }
    private static InvalidDataException Unsupported() => new("不支持：仅处理UTF-8、单行标量、无includes/start/user/模板/visitors/嵌套代理表的TCP/UDP TOML；其他格式请在原管理工具中手动处置");
    private static string StripComment(string line)
    {
        char quote = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '\\' && quote == '"') { i++; continue; }
            if ((c is '\'' or '"') && (quote == '\0' || quote == c)) quote = quote == '\0' ? c : '\0';
            if (c == '#' && quote == '\0') return line[..i];
        }
        if (quote != '\0') throw Unsupported(); return line;
    }
    private static string Scalar(string value)
    {
        if (value.Length >= 2 && (value[0] is '\'' or '"') && value[^1] == value[0])
        {
            var body = value[1..^1];
            if (body.Contains(value[0]) || (value[0] == '"' && body.Contains('\\')) || body.Any(char.IsControl)) throw Unsupported();
            return body;
        }
        if (Regex.IsMatch(value, @"\A(?:true|false|-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?)\z")) return value;
        throw Unsupported();
    }
}
