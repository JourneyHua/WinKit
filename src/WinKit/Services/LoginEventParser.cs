using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Linq;

namespace WinKit.Services;

public sealed record LoginEventParseResult(IReadOnlyList<LoginEventItem> Items, IReadOnlyList<string> Issues)
{
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>Parses only explicitly named, allowlisted fields from Windows login event XML.</summary>
public static class LoginEventParser
{
    private const int MaximumXmlCharacters = 4 * 1024 * 1024;
    private static readonly HashSet<string> SecurityChannels = new(StringComparer.OrdinalIgnoreCase) { "Security" };
    private const string RdpConnectionChannel = "Microsoft-Windows-TerminalServices-RemoteConnectionManager/Operational";
    private const string RdpSessionChannel = "Microsoft-Windows-TerminalServices-LocalSessionManager/Operational";
    private static readonly HashSet<string> AllowedFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "TargetUserName", "TargetDomainName", "SubjectUserName", "SubjectDomainName",
        "User", "UserName", "AccountName", "Domain", "IpAddress", "SourceNetworkAddress",
        "ClientAddress", "Address", "WorkstationName", "Workstation", "LogonType",
        "ProcessName", "FailureReason", "Status", "SubStatus", "AuthenticationPackageName",
        "SessionID", "SessionId"
    };

    /// <summary>Input is concatenated wevtutil XML for one known event channel. Unknown channels/IDs are ignored.</summary>
    public static LoginEventParseResult Parse(string channel, string output, int maximumEvents = 512)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(output);
        var issues = new List<string>();
        var notes = new List<string>();
        var limit = Math.Clamp(maximumEvents, 1, 512);
        if (!IsSupportedChannel(channel)) return new([], ["未支持的登录事件通道"]);
        if (output.Length > MaximumXmlCharacters) return new([], ["登录事件 XML 超过 4 Mi 字符上限"]);

        var xml = output.TrimStart('\uFEFF', '\r', '\n', ' ');
        if (string.IsNullOrWhiteSpace(xml)) return new([], []);
        try
        {
            using var text = new StringReader("<Events>" + xml + "</Events>");
            using var reader = XmlReader.Create(text, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaximumXmlCharacters + 16
            });
            var document = XDocument.Load(reader, LoadOptions.None);
            var items = new List<LoginEventItem>();
            var malformed = 0;
            foreach (var ev in document.Root?.Elements().Where(element => element.Name.LocalName == "Event") ?? [])
            {
                if (items.Count >= limit) { notes.Add($"登录事件达到 {limit} 条上限，余下事件未解析"); break; }
                try
                {
                    var system = ev.Elements().FirstOrDefault(element => element.Name.LocalName == "System");
                    if (system is null) { malformed++; continue; }
                    var eventIdText = Child(system, "EventID");
                    if (!int.TryParse(eventIdText, NumberStyles.None, CultureInfo.InvariantCulture, out var eventId)
                        || !IsSupportedEvent(channel, eventId)) continue;
                    var timeText = system.Elements().FirstOrDefault(element => element.Name.LocalName == "TimeCreated")?.Attribute("SystemTime")?.Value;
                    if (!DateTimeOffset.TryParse(timeText, CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created))
                    { malformed++; continue; }
                    var provider = system.Elements().FirstOrDefault(element => element.Name.LocalName == "Provider")?.Attribute("Name")?.Value ?? "";
                    var recordText = Child(system, "EventRecordID");
                    long? recordId = long.TryParse(recordText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedRecord) ? parsedRecord : null;
                    var fields = ReadNamedFields(ev, channel, eventId);
                    fields.TryGetValue("TargetUserName", out var targetUser);
                    fields.TryGetValue("TargetDomainName", out var targetDomain);
                    if (string.IsNullOrWhiteSpace(targetUser)) fields.TryGetValue("UserName", out targetUser);
                    if (string.IsNullOrWhiteSpace(targetUser)) fields.TryGetValue("User", out targetUser);
                    if (string.IsNullOrWhiteSpace(targetUser)) fields.TryGetValue("AccountName", out targetUser);
                    if (string.IsNullOrWhiteSpace(targetDomain)) fields.TryGetValue("Domain", out targetDomain);
                    var account = ComposeAccount(targetDomain, targetUser);
                    var source = First(fields, "IpAddress", "SourceNetworkAddress", "ClientAddress", "Address");
                    var workstation = First(fields, "WorkstationName", "Workstation");
                    fields.TryGetValue("ProcessName", out var processName);
                    fields.TryGetValue("LogonType", out var rawLogonType);
                    var logonType = DescribeLogonType(rawLogonType);
                    var outcome = DescribeOutcome(channel, eventId);
                    items.Add(new LoginEventItem
                    {
                        TimeCreated = created,
                        EventId = eventId,
                        RecordId = recordId,
                        Channel = channel,
                        Provider = Limit(provider, 160),
                        SourceAddress = IsUnavailable(source) ? "" : Limit(source!, 128),
                        Account = account,
                        LogonType = logonType,
                        Outcome = outcome,
                        Workstation = IsUnavailable(workstation) ? "" : Limit(workstation!, 128),
                        ProcessName = IsUnavailable(processName) ? "" : Limit(processName!, 256),
                        Fields = fields
                    });
                }
                catch (Exception ex) when (ex is InvalidDataException or FormatException or OverflowException)
                { malformed++; }
            }
            var note = malformed > 0 ? $"{malformed} 条登录事件缺少有效命名字段或时间，已跳过" : "";
            if (note.Length > 0) (items.Count > 0 ? notes : issues).Add(note);
            return new(items.OrderByDescending(item => item.TimeCreated).ToArray(), issues.ToArray()) { Notes = notes.ToArray() };
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException)
        {
            return new([], ["登录事件 XML 格式无效，未采用位置字段解析"]);
        }
    }

    private static bool IsSupportedChannel(string channel) => SecurityChannels.Contains(channel)
        || channel.Equals(RdpConnectionChannel, StringComparison.OrdinalIgnoreCase)
        || channel.Equals(RdpSessionChannel, StringComparison.OrdinalIgnoreCase);

    private static bool IsSupportedEvent(string channel, int eventId)
    {
        if (SecurityChannels.Contains(channel)) return eventId is 4624 or 4625;
        if (channel.Equals(RdpConnectionChannel, StringComparison.OrdinalIgnoreCase)) return eventId == 1149;
        return eventId is 21 or 22 or 25;
    }

    private static Dictionary<string, string> ReadNamedFields(XElement ev, string channel, int eventId)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var data in ev.Descendants().Where(element => element.Name.LocalName == "Data"))
        {
            var name = data.Attribute("Name")?.Value;
            if (name is not null) AddField(fields, name, data.Value);
        }
        // Some RDP providers use named UserData elements instead of EventData/Data nodes.
        foreach (var value in ev.Elements().FirstOrDefault(element => element.Name.LocalName == "UserData")?
                     .Descendants().Where(element => !element.HasElements) ?? [])
            AddField(fields, value.Name.LocalName, value.Value);
        // RCM 1149 uses schema-named Param1/Param2/Param3 nodes; never index the property array.
        if (eventId == 1149 && channel.Equals(RdpConnectionChannel, StringComparison.OrdinalIgnoreCase))
        {
            var schema = ev.Elements().FirstOrDefault(element => element.Name.LocalName == "UserData")?
                .Elements().SingleOrDefault(element => element.Name.LocalName == "EventXML");
            if (schema is not null)
            {
                AddField(fields, "UserName", Child(schema, "Param1"));
                AddField(fields, "Domain", Child(schema, "Param2"));
                AddField(fields, "IpAddress", Child(schema, "Param3"));
            }
        }
        return fields;
    }

    private static void AddField(IDictionary<string, string> fields, string name, string value)
    {
        if (!AllowedFields.Contains(name) || fields.ContainsKey(name)) return;
        var cleaned = value.Trim();
        if (cleaned.Length == 0 || cleaned.Length > 256 || cleaned.Any(char.IsControl)) return;
        fields[name] = cleaned;
    }

    private static string Child(XElement parent, string localName) =>
        parent.Elements().FirstOrDefault(element => element.Name.LocalName == localName)?.Value ?? "";

    private static string First(IReadOnlyDictionary<string, string> fields, params string[] names)
    {
        foreach (var name in names)
            if (fields.TryGetValue(name, out var value) && !IsUnavailable(value)) return value;
        return "";
    }

    private static string ComposeAccount(string? domain, string? user)
    {
        if (IsUnavailable(user)) return "";
        var cleanUser = Limit(user!, 128);
        return IsUnavailable(domain) ? cleanUser : $"{Limit(domain!, 128)}\\{cleanUser}";
    }

    private static string DescribeLogonType(string? value) => value switch
    {
        "2" => "2 · 交互式",
        "3" => "3 · 网络",
        "4" => "4 · 批处理",
        "5" => "5 · 服务",
        "7" => "7 · 解锁",
        "8" => "8 · 网络明文凭据",
        "9" => "9 · 新凭据",
        "10" => "10 · 远程交互（RDP）",
        "11" => "11 · 缓存交互",
        "12" => "12 · 缓存远程交互",
        "13" => "13 · 缓存解锁",
        _ when IsUnavailable(value) => "",
        _ => Limit(value!, 64)
    };

    private static string DescribeOutcome(string channel, int eventId)
    {
        if (SecurityChannels.Contains(channel)) return eventId == 4624 ? "登录成功（Security 4624）" : "登录失败（Security 4625）";
        return eventId switch
        {
            1149 => "RDP 身份验证成功事件（不代表会话已建立）",
            21 => "RDP 会话创建事件",
            22 => "RDP Shell 启动事件",
            25 => "RDP 会话重连事件",
            _ => "Windows 登录相关事件"
        };
    }

    private static bool IsUnavailable(string? value) => string.IsNullOrWhiteSpace(value)
        || value is "-" or "%%1843" or "%%1842" or "0x0";

    private static string Limit(string value, int maximum) => value.Length <= maximum ? value : value[..maximum];
}
