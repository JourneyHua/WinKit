using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WinKit.Services.Development;

public sealed class ToolManagementService
{
    private readonly IEnvironmentCommandRunner _runner;
    private readonly EnvironmentTargetService _targets;
    private readonly IReadOnlyList<ManagedToolDefinition> _catalog;
    private readonly DevelopmentPathRegistry _paths;
    private readonly ConcurrentDictionary<Guid, ToolManagementPlan> _plans = new();
    public ToolManagementService(IEnvironmentCommandRunner? runner = null, EnvironmentTargetService? targets = null, DevelopmentPathRegistry? paths = null)
    {
        _runner = runner ?? new DevelopmentCommandRunner(); _targets = targets ?? new(_runner);
        _catalog = DevelopmentCatalog.GetAll().Concat(AgentCatalog.GetAll()).ToArray();
        _paths = paths ?? new();
    }
    public IReadOnlyList<ManagedToolDefinition> Catalog => _catalog;
    public Task<ToolInventory> DetectAsync(EnvironmentTarget target, CancellationToken ct = default, bool deep = false)
        => DetectCoreAsync(target, ct, deep);

    private async Task<ToolInventory> DetectCoreAsync(EnvironmentTarget target, CancellationToken ct, bool deep, ManagedToolDefinition? onlyTool = null, string? onlyManager = null)
    {
        IReadOnlyList<ManagedToolDefinition> catalog = onlyTool is null ? _catalog : [onlyTool];
        target = await _targets.CheckConnectionAsync(target, ct).ConfigureAwait(false);
        if (target.State != EnvironmentState.Ready)
            return new(target, catalog.Select(d => new DetectedTool(d, ToolPresence.Unknown, "", "", "", target.Message)).ToArray(), new ReadOnlyDictionary<string, string>(new Dictionary<string, string>()), DateTimeOffset.Now, target.Message);
        IReadOnlyList<RegisteredToolPath> registered;
        try { registered = await Task.Run(() => _paths.Load().Where(p => p.TargetId == target.Id).ToArray(), ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        { return new(target, catalog.Select(d => new DetectedTool(d, ToolPresence.Unknown, "", "", "", "路径登记不可读；为避免误报已中止检测")).ToArray(), new Dictionary<string, string>(), DateTimeOffset.Now, "路径登记不可读；未覆盖原文件。"); }
        var probe = await _runner.RunAsync(EnvironmentTransport.Script(target, BuildPathProbe(target.Platform, registered, onlyTool is null ? _catalog : catalog.Concat(_catalog.Where(d => d.Id == onlyManager)).DistinctBy(d => d.Id).ToArray()), TimeSpan.FromSeconds(12)), ct).ConfigureAwait(false);
        var complete = probe.Success && IsCompletePathProbe(probe.StandardOutput, target.Platform);
        var paths = ParsePathProbe(probe.StandardOutput, target.Platform);
        var messages = new List<string>();
        if (!complete) messages.Add("路径探针失败或格式不完整；未发现项保持未知。");
        var managers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in new[] { "npm", "uv", "winget", "code", "pipx", "scoop", "choco", "rustup", "conda" })
            if ((onlyManager is null || id == onlyManager) && paths.TryGetValue(id, out var path)) managers[id] = path;
        var tools = catalog.Select(d => new DetectedTool(d,
            paths.ContainsKey(d.Id) ? ToolPresence.Installed : complete && d.Commands.Length > 0 ? ToolPresence.NotFound : ToolPresence.Unknown,
            paths.ContainsKey(d.Id) ? "未查询版本" : "", paths.GetValueOrDefault(d.Id) ?? "", "", d.Notes.Length > 0 ? d.Notes : "PATH 与有限已知路径；不代表全部安装")).ToList();
        var inventory = new ToolInventory(target, tools.AsReadOnly(), new ReadOnlyDictionary<string, string>(managers), DateTimeOffset.Now, string.Join("；", messages));
        return deep ? await EnrichAsync(inventory, ct).ConfigureAwait(false) : inventory;
    }

    // Enrich the exact discovery snapshot: never rescan paths or discard positive discovery evidence.
    public async Task<ToolInventory> EnrichAsync(ToolInventory inventory, CancellationToken ct = default, IProgress<ToolInventory>? progress = null)
    {
        if (inventory.Target.State != EnvironmentState.Ready) return inventory;
        var target = inventory.Target;
        var tools = inventory.Tools.ToArray();
        var gate = new object();
        ToolInventory Snapshot(string message) => inventory with { Tools = Array.AsReadOnly(tools.ToArray()), Message = inventory.Message.Length == 0 ? message : inventory.Message + "；" + message };
        void Update(int index, Func<DetectedTool, DetectedTool> change)
        {
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                tools[index] = change(tools[index]);
                progress?.Report(Snapshot("已显示发现结果；正在后台补全版本与来源，可取消。"));
            }
        }
        using var throttle = new SemaphoreSlim(4);
        var versions = inventory.Tools.Select(async (tool, index) =>
        {
            if (tool.Presence != ToolPresence.Installed || tool.Executable.Length == 0) return;
            if (tool.Definition.VersionArguments.Length == 0 || tool.Definition.Kind == ManagedToolKind.VirtualEnvironment || tool.Definition.Id is "flutter" or "dart")
            {
                Update(index, current => current with { Version = "版本未确认", VersionEvidence = "未自动执行此工具的版本命令；避免初始化、更新或不受支持的查询。" });
                return;
            }
            await throttle.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var result = await _runner.RunAsync(EnvironmentTransport.Command(target, tool.Executable, tool.Definition.VersionArguments, TimeSpan.FromSeconds(4)), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var version = CleanVersion(result.StandardOutput.Length > 0 ? result.StandardOutput : result.StandardError);
                Update(index, current => current with { Version = result.Success && version.Length > 0 ? version : "版本未确认", VersionEvidence = result.Success && version.Length > 0 ? "由当前可执行路径的版本命令确认。" : result.Success ? "版本命令未返回版本文本。" : "版本查询：" + result.Failure });
            }
            finally { throttle.Release(); }
        }).ToArray();
        async Task SourcesAsync()
        {
            var sources = inventory.Tools.ToList();
            var messages = new List<string>();
            await ReadManagedSourcesAsync(target, sources, new Dictionary<string, string>(inventory.Managers, StringComparer.OrdinalIgnoreCase), messages, ct).ConfigureAwait(false);
            for (var i = 0; i < sources.Count; i++)
            {
                var source = sources[i];
                var reason = source.SourceEvidence.Length > 0 ? source.SourceEvidence : "未获得与此工具匹配的受支持管理器登记或所有权证据。";
                if (source.SourceManager.Length == 0 && messages.Count > 0) reason += " " + string.Join("；", messages);
                Update(i, current => current with
                {
                    Presence = current.Presence == ToolPresence.Installed ? current.Presence : source.Presence,
                    SourceManager = source.SourceManager, SourcePackage = source.SourcePackage, Scope = source.Scope,
                    SourceEvidence = reason, RegisteredSource = source.RegisteredSource, PackageVersion = source.PackageVersion,
                    Version = current.Executable.Length == 0 && source.Presence == ToolPresence.Installed ? (source.Version.Length > 0 ? source.Version : "版本未确认（仅包登记）") : current.Version,
                    VersionEvidence = current.Executable.Length == 0 && source.Presence == ToolPresence.Installed ? (source.Definition.ExtensionId.Length > 0 ? "版本来自默认 VS Code profile 的扩展登记。" : "只有包管理器登记，未发现可执行路径；登记版本单独展示。") : current.VersionEvidence
                });
            }
        }
        await Task.WhenAll(versions.Append(SourcesAsync())).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        lock (gate) return Snapshot("版本与来源补全完成；未确认字段保留原因，可用深度检测重试。未扫描任意项目或磁盘目录。");
    }
    private static string BuildPathProbe(EnvironmentPlatform platform, IReadOnlyList<RegisteredToolPath> registered, IReadOnlyList<ManagedToolDefinition> catalog)
    {
        if (platform == EnvironmentPlatform.Windows)
        {
            var data = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(catalog.Select(d => new { d.Id, d.Commands, Known = registered.Where(r => r.ToolId == d.Id).SelectMany(r => d.Id == "venv" ? VenvConfigs(r.Path) : new[] { r.Path }).Concat(d.KnownPaths ?? []).ToArray() }))));
            return "$ErrorActionPreference='Stop';[Console]::OutputEncoding=[Text.Encoding]::UTF8;$items=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('" + data + "'))|ConvertFrom-Json;$r=@();foreach($d in $items){$p=$null;foreach($c in $d.Commands){$all=@(Get-Command -Name $c -CommandType Application,ExternalScript -ErrorAction SilentlyContinue);$cmd=@($all|Where-Object{$_.CommandType -eq 'Application' -and $_.Extension})+@($all|Where-Object{$_.CommandType -ne 'Application' -or !$_.Extension})|Select-Object -First 1;if($cmd -and $cmd.Source -notlike '*WindowsApps*'){$p=$cmd.Source;break}};if(!$p){foreach($k in $d.Known){$k=[Environment]::ExpandEnvironmentVariables($k);if([IO.File]::Exists($k)){$p=$k;break}}};if($p){$r+=@{Id=$d.Id;Path=$p}}};ConvertTo-Json -InputObject @($r) -Compress";
        }
        var script = new StringBuilder("set +e; ");
        foreach (var d in catalog)
        {
            script.Append("p=''; ");
            foreach (var command in d.Commands)
                script.Append("if [ -z \"$p\" ]; then p=$(command -v ").Append(EnvironmentTransport.QuotePosix(command)).Append(" 2>/dev/null); fi; ");
            foreach (var entry in registered.Where(r => r.ToolId == d.Id))
            {
                foreach (var p in d.Id == "venv" ? VenvConfigs(entry.Path) : new[] { entry.Path })
                    script.Append("if [ -z \"$p\" ] && [ -f ").Append(EnvironmentTransport.QuotePosix(p)).Append(" ]; then p=").Append(EnvironmentTransport.QuotePosix(p)).Append("; fi; ");
            }
            // Finite conventional user bins; never search a directory recursively.
            foreach (var command in d.Commands)
            foreach (var bin in new[] { "$HOME/.local/bin/", "$HOME/.cargo/bin/", "$HOME/.bun/bin/", "$HOME/.deno/bin/" })
                script.Append("if [ -z \"$p\" ] && [ -x \"").Append(bin).Append(command).Append("\" ]; then p=\"").Append(bin).Append(command).Append("\"; fi; ");
            script.Append("if [ -n \"$p\" ]; then printf '%s\\t%s\\n' ").Append(EnvironmentTransport.QuotePosix(d.Id)).Append(" \"$p\"; fi; ");
        }
        script.Append("printf '%s\\n' 'WINKIT_PATH_DONE'; ");
        return script.ToString();
    }
    private static string[] VenvConfigs(string path)
    {
        var root = path.TrimEnd('\\', '/');
        return [root + "/pyvenv.cfg", root + "/.venv/pyvenv.cfg", root + "/venv/pyvenv.cfg"];
    }
    public static bool IsCompletePathProbe(string output, EnvironmentPlatform platform)
    {
        if (platform == EnvironmentPlatform.Posix) return output.TrimEnd().EndsWith("WINKIT_PATH_DONE", StringComparison.Ordinal);
        try { using var json = JsonDocument.Parse(output); return json.RootElement.ValueKind == JsonValueKind.Array && json.RootElement.EnumerateArray().All(x => x.ValueKind == JsonValueKind.Object && x.TryGetProperty("Id", out var id) && id.ValueKind == JsonValueKind.String && x.TryGetProperty("Path", out var path) && path.ValueKind == JsonValueKind.String); }
        catch (JsonException) { return false; }
    }
    public static Dictionary<string, string> ParsePathProbe(string output, EnvironmentPlatform platform)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (platform == EnvironmentPlatform.Windows)
        {
            try
            {
                using var json = JsonDocument.Parse(output);
                foreach (var item in json.RootElement.EnumerateArray())
                    if (item.TryGetProperty("Id", out var id) && item.TryGetProperty("Path", out var path) && id.GetString() is { Length: > 0 } key && path.GetString() is { Length: > 0 } value) result[key] = value;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        }
        else foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.TrimEnd('\r').Split('\t', 2);
            if (parts.Length == 2 && Regex.IsMatch(parts[0], "^[a-z0-9-]+$") && parts[1].StartsWith('/')) result[parts[0]] = parts[1];
        }
        return result;
    }
    private async Task ReadManagedSourcesAsync(EnvironmentTarget target, List<DetectedTool> tools, Dictionary<string, string> managers, List<string> messages, CancellationToken ct)
    {
        async Task<EnvironmentCommandResult> Run(string manager, params string[] args) => await _runner.RunAsync(EnvironmentTransport.Command(target, managers[manager], args, TimeSpan.FromSeconds(12)), ct).ConfigureAwait(false);
        if (managers.ContainsKey("npm"))
        {
            var npm = await Run("npm", "ls", "--global", "--depth=0", "--json").ConfigureAwait(false);
            var prefix = await Run("npm", "prefix", "--global").ConfigureAwait(false);
            var prefixVerified = prefix.Success && IsAbsoluteToolRoot(prefix.StandardOutput.Trim(), target.Platform);
            if (npm.Success)
            {
                try
                {
                    using var json = JsonDocument.Parse(npm.StandardOutput);
                    if (json.RootElement.TryGetProperty("dependencies", out var dependencies) && dependencies.ValueKind == JsonValueKind.Object)
                    for (var i = 0; i < tools.Count; i++)
                    {
                        var tool = tools[i];
                        var packages = new[] { tool.Definition.NpmPackage }.Concat(tool.Definition.LegacyNpmPackages ?? []).Where(p => p.Length > 0 && dependencies.TryGetProperty(p, out _)).ToArray();
                        if (packages.Length == 0) continue;
                        var package = dependencies.GetProperty(packages[0]);
                        var root = prefix.StandardOutput.Trim().Replace('\\', '/').TrimEnd('/') + "/";
                        var sourceMatches = prefixVerified && MatchesManagedExecutable(tool, root, target.Platform, npm: true);
                        tools[i] = tool with { Presence = ToolPresence.Installed, SourceManager = !prefixVerified ? "" : packages.Length == 1 && sourceMatches && tool.SourceManager.Length == 0 ? "npm" : "来源冲突", SourcePackage = string.Join(" + ", packages), RegisteredSource = "npm 全局包登记", Scope = "npm 全局 prefix", PackageVersion = package.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.String ? version.GetString() ?? "未知" : "未知", SourceEvidence = sourceMatches && packages.Length == 1 ? "npm 全局包登记 + 同 prefix 下对应命令的直接路径匹配；未验证 shim 内容；旧包名只识别，不自动迁移" : !prefixVerified ? "npm 已登记此包，但 prefix 未确认：" + (prefix.Success ? "不是绝对路径" : prefix.Failure) + "；登记不证明可执行路径来源" : "npm 已登记此包，但存在多个包、缺少可执行路径或路径不是此 prefix 下对应命令的直接 shim；请手动确认来源" };
                    }
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException) { messages.Add("npm 来源未确认：清单格式无效。"); }
            }
            else messages.Add("npm 包/prefix 清单不完整；" + (!npm.Success ? npm.Failure : !prefix.Success ? prefix.Failure : "prefix 不是绝对路径") + "；未推断来源");
        }
        if (managers.ContainsKey("uv"))
        {
            var uv = await Run("uv", "tool", "list").ConfigureAwait(false);
            var bin = await Run("uv", "tool", "dir", "--bin").ConfigureAwait(false);
            if (uv.Success && bin.Success && IsAbsoluteToolRoot(bin.StandardOutput.Trim(), target.Platform))
            for (var i = 0; i < tools.Count; i++)
            {
                var tool = tools[i];
                if (tool.Definition.UvPackage.Length == 0) continue;
                var match = Regex.Match(uv.StandardOutput, "(?m)^" + Regex.Escape(tool.Definition.UvPackage) + @"\s+v?(?<v>[^\s]+)");
                if (!match.Success) continue;
                var root = bin.StandardOutput.Trim().Replace('\\', '/').TrimEnd('/') + "/";
                var sourceMatches = MatchesManagedExecutable(tool, root, target.Platform, npm: false);
                tools[i] = tool with { Presence = ToolPresence.Installed, SourceManager = sourceMatches && tool.SourceManager.Length == 0 ? "uv" : "来源冲突", SourcePackage = tool.Definition.UvPackage, RegisteredSource = "uv tool 登记", Scope = "用户 uv tool", PackageVersion = match.Groups["v"].Value, SourceEvidence = sourceMatches ? "uv tool 登记 + tool dir --bin 中对应命令的直接路径匹配；不证明原始安装渠道" : "uv 已登记此工具，但缺少可执行路径或路径不是工具 bin 下对应命令；不自动切换或卸载" };
            }
            else messages.Add("uv 清单/二进制目录未确认；" + (!uv.Success ? uv.Failure : !bin.Success ? bin.Failure : "bin 不是绝对路径") + "；未推断来源");
        }
        if (target.Platform == EnvironmentPlatform.Windows && managers.ContainsKey("winget"))
        {
            var winget = await Run("winget", "list", "--disable-interactivity").ConfigureAwait(false);
            if (winget.Success)
            {
                for (var i = 0; i < tools.Count; i++)
                {
                    var tool = tools[i]; var id = tool.Definition.WingetId;
                    if (id.Length == 0 || tool.SourceManager.Length > 0) continue;
                    var line = winget.StandardOutput.Split('\n').FirstOrDefault(x => Regex.IsMatch(x, @"(?<![A-Za-z0-9_.-])" + Regex.Escape(id) + @"(?![A-Za-z0-9_.-])", RegexOptions.IgnoreCase));
                    if (line is null)
                    { if (tool.Definition.Kind == ManagedToolKind.Desktop && tool.Presence == ToolPresence.Unknown) tools[i] = tool with { Presence = ToolPresence.NotFound, Evidence = "WinGet 完整清单未发现此 ID；仍不代表全部手动安装" }; continue; }
                    var after = line[(line.IndexOf(id, StringComparison.OrdinalIgnoreCase) + id.Length)..].Trim();
                    tools[i] = tool with { Presence = ToolPresence.Installed, SourceManager = "winget", RegisteredSource = "WinGet 精确产品 ID 登记（不是可执行路径所有权）", PackageVersion = after.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "未知", SourceEvidence = "winget list 精确产品 ID 匹配，不证明最初安装渠道或当前 PATH 版本；动作只针对该产品 ID，执行前重新核验", Scope = "由原安装器决定" };
                }
            }
            else messages.Add("winget 清单不可用：" + winget.Failure + "；未接受来源协议或更改源设置");
        }
        if (managers.ContainsKey("code"))
        {
            var extensions = await Run("code", "--list-extensions", "--show-versions").ConfigureAwait(false);
            if (extensions.Success)
            for (var i = 0; i < tools.Count; i++)
            {
                var tool = tools[i]; if (tool.Definition.ExtensionId.Length == 0) continue;
                var extension = extensions.StandardOutput.Split('\n').Select(x => x.Trim()).FirstOrDefault(x => x.StartsWith(tool.Definition.ExtensionId + "@", StringComparison.OrdinalIgnoreCase));
                tools[i] = tool with { Presence = extension is null && tool.Presence != ToolPresence.Installed ? ToolPresence.NotFound : ToolPresence.Installed, SourceManager = extension is null ? "" : "code", RegisteredSource = extension is null ? "" : "VS Code 默认 profile 扩展登记", Scope = "VS Code 默认用户扩展", PackageVersion = extension is null ? "" : extension[(extension.LastIndexOf('@') + 1)..], Version = tool.Executable.Length > 0 || extension is null ? tool.Version : extension[(extension.LastIndexOf('@') + 1)..], SourceEvidence = extension is null ? "默认 VS Code profile 未登记此扩展；已发现的可执行路径仍保留" : "仅 code CLI 默认 profile；不代表 Cursor/Windsurf/远程扩展宿主" };
            }
            else messages.Add("VS Code 扩展清单未确认：" + extensions.Failure);
        }
    }
    private static bool MatchesManagedExecutable(DetectedTool tool, string root, EnvironmentPlatform platform, bool npm)
    {
        if (!IsAbsoluteToolRoot(tool.Executable, platform)) return false;
        var executable = tool.Executable.Replace('\\', '/');
        var bin = root.TrimEnd('/') + (npm && platform == EnvironmentPlatform.Posix ? "/bin/" : "/");
        var comparison = platform == EnvironmentPlatform.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var suffixes = platform == EnvironmentPlatform.Windows ? (npm ? new[] { "", ".cmd", ".ps1", ".exe" } : new[] { "", ".exe" }) : new[] { "" };
        return tool.Definition.Commands.Any(command => suffixes.Any(suffix => executable.Equals(bin + command + suffix, comparison)));
    }

    private static bool IsAbsoluteToolRoot(string value, EnvironmentPlatform platform) => value.Length > 1 && !value.Any(char.IsControl) && (platform == EnvironmentPlatform.Posix ? value.StartsWith('/') : value.Length > 3 && char.IsLetter(value[0]) && value[1] == ':' && value[2] is '\\' or '/');
    private static string CleanVersion(string text)
    {
        var cleaned = string.Join(" | ", text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(3)).Replace("\u001b", "");
        return cleaned[..Math.Min(cleaned.Length, 240)];
    }
    public static bool IsValidVersion(string version) => version.Length == 0 || version.Length <= 80 && Regex.IsMatch(version, @"\A[a-zA-Z0-9][a-zA-Z0-9._+-]*\z");

    public ToolManagementPlan CreatePlan(ToolInventory inventory, DetectedTool tool, ToolAction action, string version = "", ToolScope scope = ToolScope.User, string? preferredManager = null)
    {
        version = version.Trim();
        if (!IsValidVersion(version)) throw new ArgumentException("版本仅接受明确版本/标签，不接受路径、范围表达式或命令。");
        if (!inventory.CanManage || !inventory.Tools.Contains(tool)) throw new InvalidOperationException("请先成功检测并选择清单内项目。");
        if (tool.Presence is ToolPresence.Unknown or ToolPresence.Unsupported) throw new InvalidOperationException("当前安装状态未知，不能生成变更计划。");
        if (action != ToolAction.Install && tool.Presence != ToolPresence.Installed) throw new InvalidOperationException("未确认已安装。");
        if (action == ToolAction.Install && tool.Presence == ToolPresence.Installed) throw new InvalidOperationException("已发现该产品；请使用原来源更新，避免并存来源冲突。");
        var definition = tool.Definition;
        string manager;
        if (action != ToolAction.Install)
        {
            manager = tool.SourceManager;
            if (manager.Length == 0) throw new InvalidOperationException("来源未确认：先深度检测；手动/未知来源没有通用安全卸载 API。");
            if (preferredManager is { Length: > 0 } && preferredManager != manager) throw new InvalidOperationException("更新和卸载必须使用已确认的原来源。");
        }
        else manager = preferredManager ?? (definition.NpmPackage.Length > 0 && inventory.Managers.ContainsKey("npm") ? "npm" : definition.UvPackage.Length > 0 && inventory.Managers.ContainsKey("uv") ? "uv" : definition.ExtensionId.Length > 0 && inventory.Managers.ContainsKey("code") ? "code" : inventory.Target.Platform == EnvironmentPlatform.Windows && definition.WingetId.Length > 0 ? "winget" : "");
        if (manager.Length == 0 || !inventory.Managers.TryGetValue(manager, out var executable)) throw new InvalidOperationException("该产品没有已就绪的受支持管理器。可先部署所需管理器；不会自动运行网络安装脚本。");
        if (!DevelopmentPackageEvidence.Supports(definition, manager, inventory.Target.Platform)) throw new InvalidOperationException("此包标识/平台管理支持未核验，或官方不支持此平台包管理；当前仅检测。请查看支持证据与官网。");
        if (manager == "npm" && tool.SourcePackage.Length > 0 && tool.SourcePackage != definition.NpmPackage) throw new InvalidOperationException("旧包/并存包只识别；请按厂商迁移说明显式处理，不会换成当前包静默更新或卸载。");
        if (action == ToolAction.Uninstall && version.Length > 0) throw new InvalidOperationException("卸载入口不支持按版本选择；请清空版本并核对目标产品。");
        if (scope == ToolScope.Machine && manager != "winget") throw new InvalidOperationException("此来源只支持其现有用户级环境；不自动 sudo 或提权。");
        var args = new List<string>();
        switch (manager)
        {
            case "npm" when definition.NpmPackage.Length > 0:
                args.AddRange([action == ToolAction.Uninstall ? "uninstall" : "install", "--global", "--no-audit", "--no-fund", "--progress=false", "--", definition.NpmPackage + (action == ToolAction.Uninstall ? "" : "@" + (version.Length == 0 ? "latest" : version))]); break;
            case "uv" when definition.UvPackage.Length > 0:
                if (action == ToolAction.Uninstall) args.AddRange(["tool", "uninstall", "--", definition.UvPackage]);
                else args.AddRange(["tool", "install", "--upgrade", "--python", "python3.12", "--with", "pip", "--", definition.UvPackage + (version.Length > 0 ? "==" + version : "")]); break;
            case "code" when definition.ExtensionId.Length > 0:
                args.AddRange([action == ToolAction.Uninstall ? "--uninstall-extension" : "--install-extension", definition.ExtensionId + (action == ToolAction.Uninstall || version.Length == 0 ? "" : "@" + version)]);
                // Without --force, --install-extension only reports "already installed" and exits 0 for an installed extension.
                if (action == ToolAction.Update) args.Add("--force");
                break;
            case "winget" when definition.WingetId.Length > 0 && inventory.Target.Platform == EnvironmentPlatform.Windows:
                if (action == ToolAction.Uninstall && version.Length > 0) throw new InvalidOperationException("WinGet 此入口不支持可靠的按版本卸载；请清空版本并确认具体产品。");
                args.AddRange([action == ToolAction.Install ? "install" : action == ToolAction.Update ? "upgrade" : "uninstall", "--id", definition.WingetId, "--exact", "--disable-interactivity"]);
                if (action != ToolAction.Uninstall)
                { args.AddRange(["--source", "winget", "--scope", scope == ToolScope.User ? "user" : "machine"]); if (version.Length > 0) args.AddRange(["--version", version]); }
                break;
            default: throw new InvalidOperationException("此来源/产品组合未实现可靠的管理动作；没有运行占位命令。");
        }
        var command = EnvironmentTransport.Command(inventory.Target, executable, args, TimeSpan.FromMinutes(8));
        var humanCommand = executable + " " + string.Join(" ", args.Select(x => JsonSerializer.Serialize(x)));
        var warnings = "将下载/执行来源提供的软件，依赖解析由原管理器完成。包安装脚本/安装器可能修改 PATH；完成后需新终端。默认不删除用户配置、凭据或其他版本；原安装器自身行为无法保证。不会自动安装管理器或提权。";
        if (manager == "winget") warnings += " WinGet 匹配的是安装产品 ID，不证明最初安装来源，也不保证当前 PATH 所见就是此版本。作用域/版本由 manifest 和安装器支持；不兼容会报错，不回退。卸载可能移除该产品所有由安装器关联的组件。来源协议未预先自动接受。";
        if (inventory.Target.Channel == EnvironmentChannel.Container) warnings += " 容器变更可能随重建丢失；不会修改镜像/Dockerfile。";
        var plan = new ToolManagementPlan(Guid.NewGuid(), DateTimeOffset.UtcNow, inventory.Target, tool, action, scope, version, manager, Array.AsReadOnly(new[] { command }), humanCommand, warnings);
        // Plans are in-memory, short-lived and cannot be reconstructed or changed by a caller.
        foreach (var old in _plans.Where(x => DateTimeOffset.UtcNow - x.Value.CreatedAt > TimeSpan.FromMinutes(10)).Select(x => x.Key)) _plans.TryRemove(old, out _);
        _plans[plan.Id] = plan; return plan;
    }
    public async Task<ToolOperationResult> ExecuteAsync(ToolManagementPlan plan, bool confirmed, CancellationToken ct = default)
    {
        if (!confirmed) return new(false, "未确认，未执行任何命令。");
        if (!_plans.TryGetValue(plan.Id, out var issued) || !ReferenceEquals(issued, plan) || DateTimeOffset.UtcNow - plan.CreatedAt > TimeSpan.FromMinutes(10)) return new(false, "计划无效或已过期，请重新预览。");
        if (!_plans.TryRemove(plan.Id, out _)) return new(false, "该计划已使用。");
        var current = await DetectCoreAsync(plan.Target, ct, deep: true, plan.Tool.Definition, plan.Manager).ConfigureAwait(false);
        var tool = current.Tools.First(x => x.Definition.Id == plan.Tool.Definition.Id);
        if (!current.CanManage || tool.Presence != plan.Tool.Presence || tool.SourceManager != plan.Tool.SourceManager || tool.SourcePackage != plan.Tool.SourcePackage || tool.Executable != plan.Tool.Executable ||
            plan.Action != ToolAction.Install && (tool.Version != plan.Tool.Version || tool.PackageVersion != plan.Tool.PackageVersion || tool.RegisteredSource != plan.Tool.RegisteredSource) ||
            !current.Managers.TryGetValue(plan.Manager, out var managerPath) || !plan.Summary.StartsWith(managerPath + " ", StringComparison.Ordinal))
            return new(false, "环境/版本/来源已变化或无法核验，未执行；请重新检测与预览。");
        foreach (var command in plan.Commands)
        {
            var result = await _runner.RunAsync(command, ct).ConfigureAwait(false);
            // Do not surface raw child output: installers may echo tokens or configuration values.
            if (!result.Success) return new(false, "管理器未确认成功：" + result.Failure + "。未自动回滚；请刷新检查实际状态。");
        }
        return new(true, "管理器返回成功；请刷新核验版本。用户配置与其他版本未由 WinKit 清理。");
    }
    public async Task<string> GetAvailableVersionsAsync(ToolInventory inventory, DetectedTool tool, CancellationToken ct = default)
    {
        if (!inventory.CanManage || !inventory.Tools.Contains(tool)) return "请先成功检测目标。";
        string manager; string[] args;
        if (tool.Definition.NpmPackage.Length > 0 && inventory.Managers.ContainsKey("npm")) { manager = "npm"; args = ["view", tool.Definition.NpmPackage, "versions", "--json"]; }
        else if (tool.Definition.WingetId.Length > 0 && inventory.Managers.ContainsKey("winget")) { manager = "winget"; args = ["show", "--id", tool.Definition.WingetId, "--exact", "--source", "winget", "--versions", "--disable-interactivity"]; }
        else return "此来源没有统一版本目录接口；可输入官方明确版本。不会自动切换全局版本管理器。";
        if (!DevelopmentPackageEvidence.Supports(tool.Definition, manager, inventory.Target.Platform)) return "包标识/平台支持未核验，未查询远程版本。";
        var result = await _runner.RunAsync(EnvironmentTransport.Command(inventory.Target, inventory.Managers[manager], args, TimeSpan.FromSeconds(15)), ct).ConfigureAwait(false);
        return result.Success ? result.StandardOutput[..Math.Min(12000, result.StandardOutput.Length)] : "版本目录不可用：" + result.Failure;
    }
}
