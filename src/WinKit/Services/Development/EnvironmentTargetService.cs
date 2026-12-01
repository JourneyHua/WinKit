using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace WinKit.Services.Development;

/// <summary>Only endpoint metadata; credentials and host-key policy are owned by the existing transport.</summary>
public sealed class EnvironmentTargetRegistry
{
    private readonly string _path;
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    public EnvironmentTargetRegistry(string? path = null) => _path = path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinKit", "environment-targets.json");
    public IReadOnlyList<EnvironmentTarget> Load()
    {
        List<EnvironmentTarget> targets;
        try
        {
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > 256 * 1024) throw new InvalidDataException("登记文件超过 256 KiB 上限。");
            targets = JsonSerializer.Deserialize<List<EnvironmentTarget>>(file, Options) ?? throw new InvalidDataException("目标登记必须是列表，不能为 null；未覆盖原文件。");
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        if (targets.Count > 128) throw new InvalidDataException("登记目标超过 128 项。");
        foreach (var target in targets) ValidateRegistration(target);
        if (targets.Select(t => t.Id).Distinct(StringComparer.Ordinal).Count() != targets.Count) throw new InvalidDataException("目标标识重复；未覆盖原文件。");
        return targets.Select(t => t with { State = EnvironmentState.Unknown, Message = "用户登记，尚未连接；使用已有认证" }).ToArray();
    }
    public void Save(IEnumerable<EnvironmentTarget> targets)
    {
        var items = targets.ToArray();
        if (items.Length > 128) throw new ArgumentException("最多登记 128 项。");
        foreach (var target in items) ValidateRegistration(target);
        if (items.Select(t => t.Id).Distinct(StringComparer.Ordinal).Count() != items.Length) throw new ArgumentException("目标标识重复。");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(items, Options));
        File.Move(temp, _path, true);
    }
    public static void ValidateRegistration(EnvironmentTarget target)
    {
        if (target is null) throw new InvalidDataException("目标登记包含 null 项；未覆盖原文件。");
        EnvironmentTransport.ValidateTarget(target);
        if (target.Id == "local" || target.Channel is EnvironmentChannel.Local or EnvironmentChannel.None)
            throw new ArgumentException("只登记已有 WSL/容器/SSH/WinRM 通道；虚拟机请登记客体通道。");
        if (string.IsNullOrWhiteSpace(target.Name) || target.Name.Any(char.IsControl)) throw new ArgumentException("请输入目标名称。");
        if (target.Kind == EnvironmentTargetKind.LocalWindows || target.Kind == EnvironmentTargetKind.Wsl && target.Channel != EnvironmentChannel.Wsl || target.Kind is EnvironmentTargetKind.Docker or EnvironmentTargetKind.Podman && target.Channel != EnvironmentChannel.Container || target.Kind == EnvironmentTargetKind.Ssh && target.Channel != EnvironmentChannel.Ssh || target.Kind == EnvironmentTargetKind.WinRm && target.Channel != EnvironmentChannel.WinRm || target.Kind is EnvironmentTargetKind.HyperV or EnvironmentTargetKind.Vmware or EnvironmentTargetKind.VirtualBox && target.Channel is not (EnvironmentChannel.Ssh or EnvironmentChannel.WinRm)) throw new ArgumentException("请选择与目标类型匹配的通道；VM 需已有 SSH/WinRM。");
    }
}

public sealed class EnvironmentTargetService
{
    private readonly IEnvironmentCommandRunner _runner;
    private readonly EnvironmentTargetRegistry _registry;
    public EnvironmentTargetService(IEnvironmentCommandRunner? runner = null, EnvironmentTargetRegistry? registry = null)
    { _runner = runner ?? new DevelopmentCommandRunner(); _registry = registry ?? new EnvironmentTargetRegistry(); }
    public async Task<IReadOnlyList<EnvironmentTarget>> DiscoverAsync(CancellationToken cancellationToken = default, bool includeVirtualMachines = false)
    {
        var targets = new List<EnvironmentTarget> { EnvironmentTarget.Local };
        try { targets.AddRange(_registry.Load()); }
        catch (Exception ex) when (ex is IOException or JsonException or ArgumentException or UnauthorizedAccessException or InvalidDataException)
        { targets.Add(new("registry-error", "目标登记文件", EnvironmentTargetKind.Ssh, EnvironmentChannel.None, EnvironmentPlatform.Posix, State: EnvironmentState.NotConfigured, Message: "登记文件无效或不可读；未覆盖原文件。")); }
        var discovered = await Task.WhenAll(DiscoverWslAsync(cancellationToken), DiscoverContainersAsync("docker", cancellationToken), DiscoverContainersAsync("podman", cancellationToken)).ConfigureAwait(false);
        foreach (var group in discovered) targets.AddRange(group);
        if (includeVirtualMachines) targets.AddRange(await DiscoverVirtualMachinesAsync(cancellationToken).ConfigureAwait(false));
        return targets.GroupBy(t => t.Id, StringComparer.Ordinal).Select(g => g.First()).ToArray();
    }
    private Task<EnvironmentCommandResult> Host(string executable, string[] arguments, CancellationToken ct)
        => _runner.RunAsync(new(executable, Array.AsReadOnly(arguments), TimeSpan.FromSeconds(6)), ct);
    private async Task<IReadOnlyList<EnvironmentTarget>> DiscoverWslAsync(CancellationToken ct)
    {
        var all = await Host("wsl.exe", ["--list", "--quiet"], ct).ConfigureAwait(false);
        if (!all.Success) return [new("wsl-channel", "WSL", EnvironmentTargetKind.Wsl, EnvironmentChannel.None, EnvironmentPlatform.Posix, State: EnvironmentTransport.ClassifyFailure(all), Message: "未获得发行版清单；未启动任何发行版。")];
        var running = await Host("wsl.exe", ["--list", "--running", "--quiet"], ct).ConfigureAwait(false);
        var active = CleanLines(running.StandardOutput).ToHashSet(StringComparer.Ordinal);
        return CleanLines(all.StandardOutput).Where(x => x.Length <= 200 && !x.StartsWith('-')).Select(x => new EnvironmentTarget("wsl:" + x, x, EnvironmentTargetKind.Wsl,
            EnvironmentChannel.Wsl, EnvironmentPlatform.Posix, Instance: x, State: running.Success && active.Contains(x) ? EnvironmentState.Ready : EnvironmentState.NotRunning,
            Message: running.Success && active.Contains(x) ? "已运行；检测仍需客体命令可执行" : "未确认运行；本模块不会自动启动发行版")).ToArray();
    }
    private async Task<IReadOnlyList<EnvironmentTarget>> DiscoverContainersAsync(string engine, CancellationToken ct)
    {
        var result = await Host(engine + ".exe", ["ps", "--all", "--format", "{{json .}}"], ct).ConfigureAwait(false);
        var kind = engine == "docker" ? EnvironmentTargetKind.Docker : EnvironmentTargetKind.Podman;
        if (!result.Success) return [new(engine + "-channel", engine, kind, EnvironmentChannel.None, EnvironmentPlatform.Posix, State: EnvironmentTransport.ClassifyFailure(result), Message: "CLI/daemon/context 未就绪或权限不足；未启动任何容器。")];
        var os = await Host(engine + ".exe", ["info", "--format", "{{.OSType}}"], ct).ConfigureAwait(false);
        var platform = os.Success && os.StandardOutput.Trim().Equals("windows", StringComparison.OrdinalIgnoreCase) ? EnvironmentPlatform.Windows : EnvironmentPlatform.Posix;
        var list = new List<EnvironmentTarget>();
        foreach (var line in CleanLines(result.StandardOutput))
        {
            try
            {
                using var doc = JsonDocument.Parse(line); var root = doc.RootElement;
                string Get(params string[] names) { foreach (var name in names) if (root.TryGetProperty(name, out var v)) return v.ValueKind == JsonValueKind.Array ? string.Join(",", v.EnumerateArray().Select(x => x.GetString())) : v.ToString(); return ""; }
                var id = Get("ID", "Id"); var name = Get("Names", "Name"); var state = Get("State", "Status");
                if (id.Length == 0) continue;
                var ready = state.Equals("running", StringComparison.OrdinalIgnoreCase) || state.StartsWith("Up ", StringComparison.OrdinalIgnoreCase);
                list.Add(new(engine + ":" + id, name.Length > 0 ? name : id, kind, EnvironmentChannel.Container, platform, Instance: id,
                    State: ready ? EnvironmentState.Ready : EnvironmentState.NotRunning, Message: ready ? "当前 CLI context 中的运行容器；更改仅影响该容器可写层" : "未运行；不会自动启动"));
            }
            catch (JsonException) { }
        }
        return list;
    }
    private async Task<IReadOnlyList<EnvironmentTarget>> DiscoverVirtualMachinesAsync(CancellationToken ct)
    {
        var result = new List<EnvironmentTarget>();
        var hyper = await _runner.RunAsync(EnvironmentTransport.Script(EnvironmentTarget.Local,
            "$ErrorActionPreference='Stop';if(Get-Command Get-VM -ErrorAction SilentlyContinue){@(Get-VM | Select-Object Name,State,VMId)|ConvertTo-Json -Compress}else{exit 3}", TimeSpan.FromSeconds(6)), ct).ConfigureAwait(false);
        if (hyper.Success)
        {
            try
            {
                using var doc = JsonDocument.Parse(hyper.StandardOutput);
                var items = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToArray() : [doc.RootElement];
                foreach (var vm in items) if (vm.TryGetProperty("Name", out var name))
                    result.Add(new("hyperv:" + vm.GetProperty("VMId").ToString(), name.GetString() ?? "Hyper-V VM", EnvironmentTargetKind.HyperV, EnvironmentChannel.None, EnvironmentPlatform.Windows,
                        State: EnvironmentState.NotConfigured, Message: "宿主已枚举；需另行登记 SSH/WinRM 客体通道，宿主清单不代表客体软件状态。"));
            }
            catch (JsonException) { }
        }
        else result.Add(new("hyperv-channel", "Hyper-V", EnvironmentTargetKind.HyperV, EnvironmentChannel.None, EnvironmentPlatform.Windows, State: EnvironmentTransport.ClassifyFailure(hyper), Message: "Get-VM 模块/权限不可用；不能据此断言未安装虚拟机。"));
        var vbox = await Host("VBoxManage.exe", ["list", "vms"], ct).ConfigureAwait(false);
        if (vbox.Success)
        foreach (var line in CleanLines(vbox.StandardOutput))
        {
            var match = Regex.Match(line, "^\"(?<name>.*)\" \\{(?<id>[a-fA-F0-9-]+)\\}$");
            if (match.Success) result.Add(new("vbox:" + match.Groups["id"].Value, match.Groups["name"].Value, EnvironmentTargetKind.VirtualBox, EnvironmentChannel.None, EnvironmentPlatform.Posix, State: EnvironmentState.NotConfigured, Message: "已登记 VM；需配置客体 SSH/WinRM，未启动 VM。"));
        }
        else result.Add(new("vbox-channel", "VirtualBox", EnvironmentTargetKind.VirtualBox, EnvironmentChannel.None, EnvironmentPlatform.Posix, State: EnvironmentTransport.ClassifyFailure(vbox), Message: "VBoxManage 清单不可用；不能据此断言未安装虚拟机。"));
        var vmware = await Host("vmrun.exe", ["list"], ct).ConfigureAwait(false);
        if (vmware.Success)
        foreach (var path in CleanLines(vmware.StandardOutput).Where(x => x.EndsWith(".vmx", StringComparison.OrdinalIgnoreCase)))
            result.Add(new("vmware:" + path, Path.GetFileNameWithoutExtension(path), EnvironmentTargetKind.Vmware, EnvironmentChannel.None, EnvironmentPlatform.Posix, State: EnvironmentState.NotConfigured, Message: "vmrun 仅列出运行 VM；需登记客体通道，无法断言全部虚拟机。"));
        else result.Add(new("vmware-channel", "VMware", EnvironmentTargetKind.Vmware, EnvironmentChannel.None, EnvironmentPlatform.Posix, State: EnvironmentTransport.ClassifyFailure(vmware), Message: "vmrun 清单不可用；不能据此断言未安装虚拟机。"));
        return result;
    }
    public async Task<EnvironmentTarget> CheckConnectionAsync(EnvironmentTarget target, CancellationToken ct = default)
    {
        if (target.Channel == EnvironmentChannel.None) return target;
        try
        {
            EnvironmentTransport.ValidateTarget(target);
            // WSL/exec must never implicitly boot a stopped instance. Re-enumerate immediately before every use.
            if (target.Channel == EnvironmentChannel.Wsl)
            {
                var running = await Host("wsl.exe", ["--list", "--running", "--quiet"], ct).ConfigureAwait(false);
                if (!running.Success || !CleanLines(running.StandardOutput).Contains(target.Instance, StringComparer.Ordinal))
                    return target with { State = EnvironmentState.NotRunning, Message = "发行版未确认运行；未启动" };
            }
            if (target.Channel == EnvironmentChannel.Container)
            {
                var engine = target.Kind == EnvironmentTargetKind.Podman ? "podman.exe" : "docker.exe";
                var args = new List<string>();
                if (target.Context.Length > 0) args.AddRange(target.Kind == EnvironmentTargetKind.Podman ? ["--connection", target.Context] : ["--context", target.Context]);
                args.AddRange(["inspect", "--format", "{{.State.Running}}", target.Instance]);
                var running = await Host(engine, args.ToArray(), ct).ConfigureAwait(false);
                if (!running.Success) return target with { State = EnvironmentTransport.ClassifyFailure(running), Message = "容器状态不可核验；未执行客体命令" };
                if (!running.StandardOutput.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)) return target with { State = EnvironmentState.NotRunning, Message = "容器未运行；未启动" };
            }
            var result = await _runner.RunAsync(EnvironmentTransport.Script(target,
                target.Platform == EnvironmentPlatform.Windows ? "Write-Output 'WINKIT_READY'" : "printf '%s' 'WINKIT_READY'", TimeSpan.FromSeconds(8)), ct).ConfigureAwait(false);
            return result.Success && result.StandardOutput.Contains("WINKIT_READY", StringComparison.Ordinal)
                ? target with { State = EnvironmentState.Ready, Message = "已连接；仅代表当前身份可执行探针" }
                : target with { State = EnvironmentTransport.ClassifyFailure(result), Message = result.Failure + "；未推断未安装" };
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        { return target with { State = EnvironmentState.NotConfigured, Message = ex.Message }; }
    }
    private static string[] CleanLines(string text) => text.Replace("\0", "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}