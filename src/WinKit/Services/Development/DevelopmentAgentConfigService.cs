using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace WinKit.Services.Development;

/// <summary>Finite allowlist, bounded config reads, no credential caches or secret values in inventory.</summary>
public sealed class AgentConfigService
{
    public sealed record ConfigSpec(string Id, string Agent, string RelativePath, bool Credential = false);
    public sealed record ConfigBackupFile(string SpecId, JsonNode Content);
    public sealed record ConfigBackup(int SchemaVersion, DateTimeOffset CreatedAt, IReadOnlyList<ConfigBackupFile> Files);
    private readonly IEnvironmentCommandRunner _runner;
    private readonly EnvironmentTargetService _targets;
    private readonly Dictionary<string, string> _localPaths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _restorePreviews = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _home;
    private readonly string _roaming;
    private static readonly JsonSerializerOptions CaseInsensitiveJsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };
    public AgentConfigService(IEnvironmentCommandRunner? runner = null, string? home = null)
    { _runner = runner ?? new DevelopmentCommandRunner(); _targets = new(_runner); _home = Path.GetFullPath(home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)); _roaming = home is null ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) : Path.Combine(_home, "AppData", "Roaming"); }
    public static IReadOnlyList<ConfigSpec> Specs { get; } = Array.AsReadOnly(new[]
    {
        new ConfigSpec("claude-settings", "Claude Code", ".claude/settings.json"),
        new ConfigSpec("claude-global", "Claude Code MCP", ".claude.json"),
        new ConfigSpec("claude-auth", "Claude Code 认证缓存", ".claude/.credentials.json", true),
        new ConfigSpec("codex-config", "Codex", ".codex/config.toml"),
        new ConfigSpec("codex-auth", "Codex 认证缓存", ".codex/auth.json", true),
        new ConfigSpec("gemini-settings", "Gemini CLI", ".gemini/settings.json"),
        new ConfigSpec("gemini-auth", "Gemini OAuth 缓存", ".gemini/oauth_creds.json", true),
        new ConfigSpec("qwen-settings", "Qwen Code", ".qwen/settings.json"),
        new ConfigSpec("opencode-config", "OpenCode", ".config/opencode/opencode.json"),
        new ConfigSpec("opencode-jsonc", "OpenCode", ".config/opencode/opencode.jsonc"),
        new ConfigSpec("aider-config", "Aider", ".aider.conf.yml"),
        new ConfigSpec("goose-config", "Goose", ".config/goose/config.yaml"),
        new ConfigSpec("amp-config", "Amp", ".config/amp/settings.json"),
        new ConfigSpec("continue-config", "Continue", ".continue/config.yaml"),
        new ConfigSpec("continue-json", "Continue", ".continue/config.json"),
        new ConfigSpec("claude-desktop-win", "Claude Desktop", "AppData/Roaming/Claude/claude_desktop_config.json")
    });
    private static readonly Regex SecretKey = new("token|secret|password|passwd|credential|authorization|api.?key|cookie|^env$|headers|private.?key|access.?key", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private const string Redacted = "[WINKIT_REDACTED]";
    public async Task<AgentConfigInventory> ScanAsync(EnvironmentTarget target, CancellationToken ct = default)
    {
        _localPaths.Clear(); _restorePreviews.Clear();
        target = await _targets.CheckConnectionAsync(target, ct).ConfigureAwait(false);
        if (target.State != EnvironmentState.Ready) return new(target, [], target.Message);
        if (target.Channel == EnvironmentChannel.Local)
        {
            return await Task.Run(() =>
            {
                var home = _home; var rows = new List<AgentConfigItem>();
                foreach (var spec in Specs)
                {
                    ct.ThrowIfCancellationRequested(); var path = Path.GetFullPath(spec.Id == "claude-desktop-win" ? Path.Combine(_roaming, "Claude", "claude_desktop_config.json") : Path.Combine(home, spec.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
                    _localPaths[spec.Id] = path;
                    if (!File.Exists(path)) { rows.Add(new(spec.Id, spec.Agent, path, false, spec.Credential, [], [], "未发现；也可能使用自定义路径")); continue; }
                    if (spec.Credential) { rows.Add(new(spec.Id, spec.Agent, path, true, true, [], [], "仅报告存在；未读取、未备份认证缓存")); continue; }
                    try
                    {
                        if (IsReparse(path) || new FileInfo(path).Length > 1024 * 1024) { rows.Add(new(spec.Id, spec.Agent, path, true, true, [], [], "链接或超过 1 MiB，不读取")); continue; }
                        var text = File.ReadAllText(path);
                        var (mcp, plugins, sensitive) = InspectConfiguration(text);
                        rows.Add(new(spec.Id, spec.Agent, path, true, sensitive, mcp, plugins, "仅公开 MCP/插件名称；配置值未输出"));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                    { rows.Add(new(spec.Id, spec.Agent, path, true, true, [], [], "不可读或格式未支持；不输出内容")); }
                }
                return new AgentConfigInventory(target, rows, "有限已知用户配置；项目/自定义 XDG 路径不在此清单。认证文件仅报告存在。备份恢复当前支持本机可解析 JSON/JSONC，TOML/YAML 仅清单。");
            }, ct).ConfigureAwait(false);
        }
        // Remote probe returns only metadata/key names. It never returns raw config values or opens credential files.
        var script = target.Platform == EnvironmentPlatform.Windows ? BuildWindowsInventory() : BuildPosixInventory();
        var result = await _runner.RunAsync(EnvironmentTransport.Script(target, script, TimeSpan.FromSeconds(12)), ct).ConfigureAwait(false);
        try
        {
            var rows = JsonSerializer.Deserialize<List<RemoteConfig>>(result.StandardOutput, CaseInsensitiveJsonOptions) ?? [];
            return new(target, rows.Select(x => new AgentConfigItem(x.Id, Specs.FirstOrDefault(s => s.Id == x.Id)?.Agent ?? x.Id, x.Path, x.Exists, x.Sensitive,
                x.Mcp ?? [], x.Plugins ?? [], "远程仅元数据；不会返回配置值")).ToArray(), result.Success ? "远程只清单；备份恢复请使用目标原生工具，当前未提供远程配置写入。" : "远程清单不完整：" + result.Failure);
        }
        catch (JsonException) { return new(target, [], "远程配置探针不可用；POSIX 目标需 python3，未自动安装。不会推断无配置。"); }
    }
    private sealed record RemoteConfig(string Id, string Path, bool Exists, bool Sensitive, string[]? Mcp, string[]? Plugins);
    public static (IReadOnlyList<string> Mcp, IReadOnlyList<string> Plugins, bool Sensitive) InspectConfiguration(string text)
    {
        var mcp = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var plugins = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var sensitive = false;
        try
        {
            var node = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            void Walk(JsonNode? item)
            {
                if (item is JsonObject obj) foreach (var pair in obj)
                {
                    if (SecretKey.IsMatch(pair.Key)) sensitive = true;
                    if (pair.Key is "mcpServers" or "mcp_servers" && pair.Value is JsonObject servers) foreach (var server in servers) mcp.Add(SafeName(server.Key));
                    if (pair.Key is "enabledPlugins" or "plugins")
                    {
                        if (pair.Value is JsonObject extensions) foreach (var extension in extensions) plugins.Add(SafeName(extension.Key));
                        if (pair.Value is JsonArray list) foreach (var value in list) if (value is JsonValue v && v.TryGetValue<string>(out var name)) plugins.Add(SafeName(name));
                    }
                    Walk(pair.Value);
                }
                else if (item is JsonArray array) foreach (var value in array) Walk(value);
            }
            Walk(node);
        }
        catch (JsonException)
        {
            // Conservative TOML section names only; YAML values are deliberately not surfaced.
            foreach (Match match in Regex.Matches(text, @"(?m)^\s*\[mcp_servers\.([A-Za-z0-9_.-]+)\]")) mcp.Add(SafeName(match.Groups[1].Value));
            sensitive = SecretKey.IsMatch(text);
        }
        return (mcp.Take(128).ToArray(), plugins.Take(128).ToArray(), sensitive);
    }
    public static JsonNode Redact(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            var copy = new JsonObject();
            foreach (var pair in obj) copy[pair.Key] = SecretKey.IsMatch(pair.Key) ? JsonValue.Create(Redacted) : pair.Value is null ? null : Redact(pair.Value);
            return copy;
        }
        // Arbitrary arguments, URLs and custom strings may be credentials. Keep only structure and typed preferences.
        if (node is JsonArray || node is JsonValue scalar && scalar.TryGetValue<string>(out _)) return JsonValue.Create(Redacted)!;
        return node.DeepClone();
    }
    public async Task<string> CreateBackupAsync(IEnumerable<AgentConfigItem> selected, string destination, CancellationToken ct = default)
    {
        var rows = selected.Where(x => x.Exists).ToArray();
        if (rows.Length != 1) throw new InvalidOperationException("每次请选择一项存在的本机 JSON 配置；单文件原子恢复。");
        var files = new List<ConfigBackupFile>();
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            var spec = Specs.FirstOrDefault(x => x.Id == row.AgentId);
            if (spec is null || spec.Credential || !_localPaths.TryGetValue(spec.Id, out var path) || path != row.Path || !IsJson(path)) throw new InvalidOperationException("备份仅支持已扫描的本机非认证 JSON/JSONC 配置；TOML/YAML 未实现安全脱敏写回。");
            if (IsReparse(path) || new FileInfo(path).Length > 1024 * 1024) throw new InvalidOperationException("拒绝链接或过大的配置文件。");
            var node = JsonNode.Parse(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) ?? throw new InvalidDataException("空配置。");
            files.Add(new(spec.Id, Redact(node)));
        }
        var full = Path.GetFullPath(destination);
        if (_localPaths.Values.Any(x => string.Equals(x, full, StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException("备份不能覆盖配置本身。");
        var json = JsonSerializer.Serialize(new ConfigBackup(2, DateTimeOffset.UtcNow, files), IndentedJsonOptions);
        if (IsReparse(full)) throw new InvalidOperationException("备份目标不能经过链接目录。");
        await using (var stream = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        await using (var writer = new StreamWriter(stream, Encoding.UTF8)) { await writer.WriteAsync(json.AsMemory(), ct).ConfigureAwait(false); }
        return "已保存保守脱敏 JSON 备份：所有字符串值、数组和敏感字段均隐藏；仅保留结构/数值/布尔偏好。认证缓存未读取。恢复保留目标隐藏值。";
    }
    public async Task<string> DescribeBackupAsync(string backupPath, CancellationToken ct = default)
    {
        if (new FileInfo(backupPath).Length > 8 * 1024 * 1024) throw new InvalidDataException("备份超过 8 MiB。");
        var text = await File.ReadAllTextAsync(backupPath, ct).ConfigureAwait(false);
        var backup = JsonSerializer.Deserialize<ConfigBackup>(text) ?? throw new InvalidDataException("备份无效。");
        if (backup.SchemaVersion != 2 || backup.Files is not { Count: 1 } || backup.Files[0]?.Content is null) throw new InvalidDataException("仅支持本模块 v2 单配置脱敏备份。");
        var spec = Specs.SingleOrDefault(s => s.Id == backup.Files[0].SpecId);
        if (spec is null || spec.Credential || !_localPaths.TryGetValue(spec.Id, out var path) || !IsJson(path) || IsReparse(path)) throw new InvalidDataException("请先检测本机配置，目标必须是非认证 JSON 配置。");
        _ = MergeRestore(null, backup.Files[0].Content);
        _restorePreviews[Path.GetFullPath(backupPath)] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        return "恢复目标：" + path + "\n只恢复结构/数值/布尔偏好；敏感字段、全部字符串和数组保留目标现有值。JSONC 注释会丢失。单文件替换，无认证缓存恢复。";
    }
    public async Task<string> RestoreAsync(string backupPath, bool confirmed, CancellationToken ct = default)
    {
        if (!confirmed) return "未确认，未写入配置。";
        if (new FileInfo(backupPath).Length > 8 * 1024 * 1024) throw new InvalidDataException("备份超过 8 MiB。");
        var text = await File.ReadAllTextAsync(backupPath, ct).ConfigureAwait(false);
        var backup = JsonSerializer.Deserialize<ConfigBackup>(text) ?? throw new InvalidDataException("备份无效。");
        var fullBackupPath = Path.GetFullPath(backupPath);
        if (!_restorePreviews.Remove(fullBackupPath, out var previewHash) || previewHash != Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))) throw new InvalidDataException("备份尚未预览或内容已变化；请重新预览确认。");
        if (backup.SchemaVersion != 2 || backup.Files is not { Count: 1 } || backup.Files[0]?.Content is null || backup.Files.Select(x => x.SpecId).Distinct().Count() != backup.Files.Count) throw new InvalidDataException("备份版本/条目无效。");
        var operations = new List<(string Path, JsonNode Content)>();
        foreach (var file in backup.Files)
        {
            var spec = Specs.FirstOrDefault(x => x.Id == file.SpecId);
            if (spec is null || spec.Credential || !_localPaths.TryGetValue(spec.Id, out var path) || !IsJson(path) || IsReparse(path)) throw new InvalidDataException("包含未扫描、认证、链接或非 JSON 目标。");
            JsonNode? original = null;
            if (File.Exists(path))
            { if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException("目标配置过大。"); original = JsonNode.Parse(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
            operations.Add((path, MergeRestore(original, file.Content) ?? new JsonObject()));
        }
        var written = 0;
        foreach (var op in operations)
        {
            ct.ThrowIfCancellationRequested(); Directory.CreateDirectory(Path.GetDirectoryName(op.Path)!);
            var temp = op.Path + ".winkit-" + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllTextAsync(temp, op.Content.ToJsonString(IndentedJsonOptions), ct).ConfigureAwait(false);
            if (File.Exists(op.Path)) File.Replace(temp, op.Path, null); else File.Move(temp, op.Path);
            written++;
        }
        return $"已原子恢复 {written} 项 JSON 配置，保留当前敏感字段/字符串/数组。JSONC 注释会丢失；没有恢复认证缓存。";
    }
    public static JsonNode? MergeRestore(JsonNode? current, JsonNode? backup)
    {
        if (backup is JsonValue scalar && scalar.TryGetValue<string>(out var s) && s == Redacted) return current?.DeepClone();
        if (backup is JsonObject obj)
        {
            var result = current is JsonObject c ? (JsonObject)c.DeepClone() : new JsonObject();
            foreach (var pair in obj) { if (SecretKey.IsMatch(pair.Key)) continue; var merged = MergeRestore(result[pair.Key], pair.Value); if (merged is not null) result[pair.Key] = merged; }
            return result;
        }
        if (backup is JsonArray || backup is JsonValue untrusted && untrusted.TryGetValue<string>(out _)) throw new InvalidDataException("备份含未脱敏字符串/数组，拒绝覆盖目标配置。");
        return backup?.DeepClone();
    }
    private static bool IsJson(string path) => path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase);
    private static bool IsReparse(string path)
    {
        // Reject reparse points in every existing ancestor, not only the final file.
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
        return false;
    }
    private static string SafeName(string name) => Regex.IsMatch(name, @"\A[a-zA-Z0-9_.@/+-]{1,160}\z") ? name : "[自定义名称已隐藏]";
    private static string BuildWindowsInventory()
    {
        var data = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Specs)));
        return "$ErrorActionPreference='Stop';$specs=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('" + data + "'))|ConvertFrom-Json;$r=@();foreach($s in $specs){$p=if($s.Id -eq 'claude-desktop-win'){Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'Claude/claude_desktop_config.json'}else{Join-Path $HOME $s.RelativePath};$exists=[IO.File]::Exists($p);$r+=@{Id=$s.Id;Path=$p;Exists=$exists;Sensitive=$exists;Mcp=@();Plugins=@()}};ConvertTo-Json -InputObject @($r) -Compress";
    }
    private static string BuildPosixInventory()
    {
        var specs = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Specs)));
        var python = "import os,json,base64,re\nrows=[]\nfor s in json.loads(base64.b64decode('" + specs + "')):\n p=os.path.join(os.path.expanduser('~'),s['RelativePath']); e=os.path.isfile(p); m=[];pl=[];secret=e\n if e and not s['Credential'] and not os.path.islink(p) and os.path.getsize(p)<=1048576:\n  try:\n   d=json.load(open(p,encoding='utf-8'));m=[k for k in d.get('mcpServers',{}) if re.fullmatch(r'[a-zA-Z0-9_.@/+-]{1,160}',k)]\n  except Exception: pass\n rows.append(dict(Id=s['Id'],Path=p,Exists=e,Sensitive=secret,Mcp=m,Plugins=pl))\nprint(json.dumps(rows))";
        return "exec python3 -c " + EnvironmentTransport.QuotePosix(python);
    }
}
