using System.Globalization;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace WinKit.Services;

public sealed record FrpConfigEntry(string Name, string Type, string LocalAddress, int? LocalPort, int? RemotePort, bool Enabled);
public sealed record FrpConfigParseResult(IReadOnlyList<FrpConfigEntry> Entries, IReadOnlyList<string> Issues);

/// <summary>Reads only a small allowlist of proxy mapping fields from explicit INI or TOML config files.</summary>
public static class FrpConfigParser
{
    private const int MaximumConfigCharacters = 256 * 1024;
    private static readonly HashSet<string> ProxyTypes = new(StringComparer.OrdinalIgnoreCase)
        { "tcp", "udp", "http", "https", "stcp", "xtcp", "sudp", "tcpmux" };
    private static readonly Regex SafeName = new("^[A-Za-z0-9_.-]{1,128}$", RegexOptions.CultureInvariant);
    private static readonly Regex SafeHost = new("^[A-Za-z0-9.-]{1,253}$", RegexOptions.CultureInvariant);

    public static FrpConfigParseResult Parse(string configPath, string content, int maximumEntries = 128)
    {
        ArgumentNullException.ThrowIfNull(configPath);
        ArgumentNullException.ThrowIfNull(content);
        var limit = Math.Clamp(maximumEntries, 1, 128);
        if (content.Length > MaximumConfigCharacters) return new([], ["frpc 配置超过 256 Ki 字符上限"]);
        // Includes, selectors and templates can change which proxies are active; do not infer their result.
        if (content.Contains("{{", StringComparison.Ordinal) || content.Contains("}}", StringComparison.Ordinal)
            || content.Contains(new string((char)34, 3), StringComparison.Ordinal) || content.Contains(new string((char)39, 3), StringComparison.Ordinal)
            || Regex.IsMatch(content, @"(?mi)^\s*(includes?|start|start_names)\s*=", RegexOptions.CultureInvariant))
            return new([], ["frpc 配置含模板、多行字符串、include 或 start 选择器，不推断实际启用映射"]);
        var extension = Path.GetExtension(configPath);
        if (extension.Equals(".ini", StringComparison.OrdinalIgnoreCase)) return ParseIni(content, limit);
        if (extension.Equals(".toml", StringComparison.OrdinalIgnoreCase)) return ParseToml(content, limit);
        return new([], ["只读取显式关联的 .ini 或 .toml frpc 配置"]);
    }

    private static FrpConfigParseResult ParseIni(string content, int limit)
    {
        var entries = new List<FrpConfigEntry>();
        var issues = new List<string>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? current = null;
        string sectionName = "";
        var lines = new StringReader(content.TrimStart('\uFEFF'));
        string? line;
        var lineCount = 0;
        while ((line = lines.ReadLine()) is not null)
        {
            if (++lineCount > 16_384) return new([], ["frpc INI 配置超过 16384 行上限，未采用部分配置映射"]);
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith(';')) continue;
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                if (current is not null && !sectionName.Equals("common", StringComparison.OrdinalIgnoreCase))
                    TryAddEntry(sectionName, current, entries, seenNames, issues, limit);
                sectionName = trimmed[1..^1].Trim();
                current = sectionName.Length > 0 && !sectionName.Contains('[') && !sectionName.Contains(']')
                    ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) : null;
                if (current is null) issues.Add("frpc INI 含无效节名，已跳过该节");
                continue;
            }
            if (current is null || sectionName.Equals("common", StringComparison.OrdinalIgnoreCase)) continue;
            var separator = trimmed.IndexOf('=');
            if (separator <= 0) continue;
            var key = trimmed[..separator].Trim();
            if (key.Equals("plugin", StringComparison.OrdinalIgnoreCase) || key.StartsWith("plugin_", StringComparison.OrdinalIgnoreCase))
            { current["!invalid"] = "true"; issues.Add("frpc INI 插件代理未按本地端口映射推断"); continue; }
            var normalized = NormalizeIniKey(key);
            if (normalized is null) continue;
            var value = UnquoteIni(trimmed[(separator + 1)..].Trim());
            if (value is null) { issues.Add("frpc INI 映射字段含不支持的引号或控制字符，相关隧道已跳过"); current["!invalid"] = "true"; continue; }
            if (!current.TryAdd(normalized, value)) { issues.Add("frpc INI 节内存在重复映射字段，相关隧道已跳过"); current["!invalid"] = "true"; }
        }
        if (current is not null && !sectionName.Equals("common", StringComparison.OrdinalIgnoreCase))
            TryAddEntry(sectionName, current, entries, seenNames, issues, limit);
        return new(issues.Any(issue => issue.Contains("重名", StringComparison.Ordinal)) ? [] : entries.ToArray(),
            issues.Distinct(StringComparer.Ordinal).ToArray());
    }

    private static FrpConfigParseResult ParseToml(string content, int limit)
    {
        var entries = new List<FrpConfigEntry>();
        var issues = new List<string>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? current = null;
        var readingProxy = false;
        var atRoot = true;
        var lines = new StringReader(content.TrimStart('\uFEFF'));
        string? line;
        var lineCount = 0;
        while ((line = lines.ReadLine()) is not null)
        {
            if (++lineCount > 16_384) return new([], ["frpc TOML 配置超过 16384 行上限，未采用部分配置映射"]);
            var trimmed = StripTomlComment(line).Trim();
            if (trimmed.Length == 0) continue;
            if (trimmed.Equals("[[proxies]]", StringComparison.Ordinal))
            {
                atRoot = false;
                if (current is not null) TryAddEntry(null, current, entries, seenNames, issues, limit);
                current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                readingProxy = true;
                continue;
            }
            if (trimmed.StartsWith('['))
            {
                atRoot = false;
                if (current is not null
                    && Regex.IsMatch(trimmed, @"^\[\[?\s*(?:proxies|""proxies""|'proxies')\s*\.", RegexOptions.CultureInvariant))
                {
                    current["!invalid"] = "true";
                    issues.Add("frpc TOML 含嵌套代理表，相关代理未按本地端口映射推断");
                }
                // A later proxies.* header still belongs to the most recent array item,
                // even after an unrelated table. Commit only at the next item or EOF.
                readingProxy = false;
                continue;
            }
            if (current is null || !readingProxy)
            {
                if (atRoot && trimmed.StartsWith("proxies", StringComparison.Ordinal))
                {
                    if (TryParseInlineProxyArray(trimmed, out var objects, out var reason))
                    {
                        foreach (var fields in objects) TryAddEntry(null, fields, entries, seenNames, issues, limit);
                    }
                    else if (reason is not null) issues.Add(reason);
                }
                continue;
            }
            var separator = trimmed.IndexOf('=');
            if (separator <= 0) continue;
            var key = trimmed[..separator].Trim();
            if (key.StartsWith("plugin", StringComparison.Ordinal))
            { current["!invalid"] = "true"; issues.Add("frpc TOML 插件代理未按本地端口映射推断"); continue; }
            var normalized = NormalizeTomlKey(key);
            if (normalized is null) continue;
            var scalar = trimmed[(separator + 1)..].Trim();
            var value = ParseTomlMappingScalar(normalized, scalar);
            if (value is null) { issues.Add("frpc TOML 映射字段使用了不支持的值格式，相关隧道已跳过"); current["!invalid"] = "true"; continue; }
            if (!current.TryAdd(normalized, value)) { issues.Add("frpc TOML 映射节内存在重复字段，相关隧道已跳过"); current["!invalid"] = "true"; }
        }
        if (current is not null) TryAddEntry(null, current, entries, seenNames, issues, limit);
        return new(issues.Any(issue => issue.Contains("重名", StringComparison.Ordinal)) ? [] : entries.ToArray(),
            issues.Distinct(StringComparer.Ordinal).ToArray());
    }

    // Only flat scalar inline tables are accepted. Nested values, escapes and malformed syntax are
    // reported rather than guessed; the same field types and mapping validation apply to both forms.
    private static bool TryParseInlineProxyArray(string assignment, out List<Dictionary<string, string>> objects, out string? reason)
    {
        objects = [];
        reason = null;
        var separator = assignment.IndexOf('=');
        if (separator <= 0 || assignment[..separator].Trim() != "proxies") return false;
        reason = "frpc TOML 行内代理数组含不支持或不完整的格式，未采用该数组映射";
        var array = assignment[(separator + 1)..].Trim();
        if (array.Length < 2 || array[0] != '[' || array[^1] != ']' || !TrySplitToml(array[1..^1], out var tables)) return false;
        foreach (var table in tables)
        {
            if (table.Length == 0) continue; // An array may have a trailing comma.
            if (table.Length < 2 || table[0] != '{' || table[^1] != '}' || table[1..^1].TrimEnd().EndsWith(',')
                || !TrySplitToml(table[1..^1], out var pairs)) return false;
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pair in pairs)
            {
                separator = pair.IndexOf('=');
                if (separator <= 0) return false;
                var key = pair[..separator].Trim();
                if (!Regex.IsMatch(key, @"^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant) || !keys.Add(key)
                    || key.StartsWith("plugin", StringComparison.Ordinal)) return false;
                var scalar = pair[(separator + 1)..].Trim();
                var normalized = NormalizeTomlKey(key);
                var value = normalized is null ? ParseTomlScalar(scalar) : ParseTomlMappingScalar(normalized, scalar);
                if (value is null) return false;
                if (normalized is not null && !fields.TryAdd(normalized, value)) return false;
            }
            objects.Add(fields);
        }
        reason = null;
        return true;
    }

    private static bool TrySplitToml(string text, out List<string> parts)
    {
        parts = [];
        var nesting = new Stack<char>();
        var quote = '\0';
        var start = 0;
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (quote != '\0')
            {
                if (character == (char)92) return false;
                if (character == quote) quote = '\0';
                continue;
            }
            if (character is '"' or (char)39) quote = character;
            else if (character is '{' or '[') nesting.Push(character);
            else if (character is '}' or ']')
            {
                if (!nesting.TryPop(out var open) || (character == '}' ? open != '{' : open != '[')) return false;
            }
            else if (character == ',' && nesting.Count == 0)
            {
                var part = text[start..index].Trim();
                if (part.Length == 0) return false;
                parts.Add(part);
                start = index + 1;
            }
        }
        if (quote != '\0' || nesting.Count != 0) return false;
        var final = text[start..].Trim();
        if (final.Length > 0) parts.Add(final);
        return true;
    }

    private static string? ParseTomlMappingScalar(string key, string scalar)
    {
        var typed = key is "localPort" or "remotePort" ? scalar.Length > 0 && scalar.All(char.IsAsciiDigit)
            : key == "enabled" ? scalar is "true" or "false"
            : scalar.Length >= 2 && scalar[0] == scalar[^1] && (scalar[0] == (char)34 || scalar[0] == (char)39);
        return typed ? ParseTomlScalar(scalar) : null;
    }

    private static void TryAddEntry(string? sectionName, IReadOnlyDictionary<string, string> fields,
        ICollection<FrpConfigEntry> entries, ISet<string> seenNames, ICollection<string> issues, int limit)
    {
        if (fields.ContainsKey("!invalid")) return;
        var name = sectionName;
        if (name is null) fields.TryGetValue("name", out name);
        if (name is null || !SafeName.IsMatch(name) || !fields.TryGetValue("type", out var type)
            || !ProxyTypes.Contains(type))
        { issues.Add("frpc 配置含名称或类型不明确的代理节，已跳过"); return; }
        if (!seenNames.Add(name)) { issues.Add("frpc 配置含重名代理节，已跳过重名映射"); return; }
        if (entries.Count >= limit) { issues.Add($"frpc 配置达到 {limit} 个映射上限，余下映射未解析"); return; }
        fields.TryGetValue("localIP", out var localAddress);
        if (!string.IsNullOrEmpty(localAddress) && !IsSafeHost(localAddress))
        { issues.Add("frpc 本地绑定地址格式不受支持，已跳过该代理节"); return; }
        fields.TryGetValue("localPort", out var localPortText);
        fields.TryGetValue("remotePort", out var remotePortText);
        if (!TryPort(localPortText, out var localPort) || !TryOptionalPort(remotePortText, out var remotePort))
        { issues.Add("frpc 代理端口不是有效的 1–65535 整数，已跳过该代理节"); return; }
        var enabled = true; // A disk candidate, never a claim about current runtime acceptance.
        if (fields.TryGetValue("enabled", out var enabledText) && !bool.TryParse(enabledText, out enabled))
        { issues.Add("frpc enabled 字段不是明确布尔值，已跳过该代理节"); return; }
        entries.Add(new(name, type.ToLowerInvariant(), localAddress ?? "", localPort, remotePort, enabled));
    }

    private static string? NormalizeIniKey(string key) => key.ToLowerInvariant() switch
    {
        "type" => "type",
        "local_ip" => "localIP",
        "local_port" => "localPort",
        "remote_port" => "remotePort",
        "enabled" => "enabled",
        _ => null
    };

    private static string? NormalizeTomlKey(string key) => key switch
    {
        "name" => "name",
        "type" => "type",
        "localIP" => "localIP",
        "localPort" => "localPort",
        "remotePort" => "remotePort",
        "enabled" => "enabled",
        _ => null
    };

    private static string? UnquoteIni(string value)
    {
        if (value.Length >= 2 && value[0] == value[^1] && (value[0] == '"' || value[0] == (char)39)) value = value[1..^1];
        if (value.Any(char.IsControl) || value.Contains((char)92) || value.Contains('"') || value.Contains((char)39)) return null;
        return value;
    }

    private static string? ParseTomlScalar(string value)
    {
        if (value.Length >= 2 && value[0] == value[^1] && (value[0] == '"' || value[0] == (char)39))
        {
            var inner = value[1..^1];
            if (inner.Contains((char)92) || inner.Any(char.IsControl) || inner.Contains(value[0])) return null;
            return inner;
        }
        if (value is "true" or "false") return value;
        if (value.Length > 0 && value.All(char.IsAsciiDigit)) return value;
        return null;
    }

    private static string StripTomlComment(string line)
    {
        var quote = '\0';
        for (var index = 0; index < line.Length; index++)
        {
            if (quote != '\0')
            {
                if (line[index] == quote) quote = '\0';
            }
            else if (line[index] == '"' || line[index] == (char)39) quote = line[index];
            else if (line[index] == '#') return line[..index];
        }
        return line;
    }

    private static bool TryPort(string? value, out int port) => int.TryParse(value, NumberStyles.None,
        CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535;

    private static bool TryOptionalPort(string? value, out int? port)
    {
        port = null;
        if (string.IsNullOrEmpty(value)) return true;
        if (!TryPort(value, out var parsed)) return false;
        port = parsed;
        return true;
    }

    private static bool IsSafeHost(string value) => IPAddress.TryParse(value, out _) || SafeHost.IsMatch(value)
        && !value.StartsWith('.') && !value.EndsWith('.') && !value.Contains("..", StringComparison.Ordinal);
}
