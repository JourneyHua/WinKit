namespace WinKit.Services.Development;

public enum EnvironmentTargetKind { LocalWindows, Wsl, Docker, Podman, HyperV, Vmware, VirtualBox, Ssh, WinRm }
public enum EnvironmentChannel { Local, Wsl, Container, Ssh, WinRm, None }
public enum EnvironmentPlatform { Windows, Posix }
public enum EnvironmentState { Ready, NotConfigured, Unreachable, PermissionDenied, NotRunning, Unsupported, Unknown }
public enum ManagedToolKind { Runtime, Sdk, Toolchain, PackageManager, Cli, Desktop, Extension, VirtualEnvironment }
public enum ToolPresence { Installed, NotFound, Unknown, Unsupported }
public enum ToolAction { Install, Update, Uninstall }
public enum ToolScope { User, Machine }

public static class EnvironmentDisplay
{
    public static IReadOnlyList<KeyValuePair<T, string>> Choices<T>(IEnumerable<T> values) where T : struct, Enum
        => values.Select(value => new KeyValuePair<T, string>(value, ((Enum)(object)value).Display())).ToArray();

    public static string Display(this Enum value) => value switch
    {
        EnvironmentTargetKind.LocalWindows => "本机 Windows", EnvironmentTargetKind.Wsl => "WSL", EnvironmentTargetKind.Docker => "Docker", EnvironmentTargetKind.Podman => "Podman", EnvironmentTargetKind.HyperV => "Hyper-V", EnvironmentTargetKind.Vmware => "VMware", EnvironmentTargetKind.VirtualBox => "VirtualBox", EnvironmentTargetKind.Ssh => "SSH", EnvironmentTargetKind.WinRm => "WinRM",
        EnvironmentChannel.Local => "本机", EnvironmentChannel.Wsl => "WSL", EnvironmentChannel.Container => "容器", EnvironmentChannel.Ssh => "SSH", EnvironmentChannel.WinRm => "WinRM", EnvironmentChannel.None => "未配置",
        EnvironmentPlatform.Windows => "Windows", EnvironmentPlatform.Posix => "Linux / Unix",
        EnvironmentState.Ready => "就绪", EnvironmentState.NotConfigured => "未配置", EnvironmentState.Unreachable => "不可达", EnvironmentState.PermissionDenied => "权限不足", EnvironmentState.NotRunning => "未运行", EnvironmentState.Unsupported => "不支持", EnvironmentState.Unknown => "未知",
        ManagedToolKind.Runtime => "运行时", ManagedToolKind.Sdk => "开发套件", ManagedToolKind.Toolchain => "工具链", ManagedToolKind.PackageManager => "包管理器", ManagedToolKind.Cli => "命令行工具", ManagedToolKind.Desktop => "桌面工具", ManagedToolKind.Extension => "扩展", ManagedToolKind.VirtualEnvironment => "虚拟环境",
        ToolAction.Install => "安装", ToolAction.Update => "更新", ToolAction.Uninstall => "卸载", ToolScope.User => "当前用户", ToolScope.Machine => "整台电脑",
        _ => "未知"
    };
}

public sealed record EnvironmentTarget(
    string Id, string Name, EnvironmentTargetKind Kind, EnvironmentChannel Channel,
    EnvironmentPlatform Platform, string Address = "", string Instance = "", string Context = "",
    EnvironmentState State = EnvironmentState.Unknown, string Message = "")
{
    public static EnvironmentTarget Local { get; } = new("local", "本机 Windows", EnvironmentTargetKind.LocalWindows,
        EnvironmentChannel.Local, EnvironmentPlatform.Windows, State: EnvironmentState.Ready);
    public string DisplayName => $"{Name} · {Kind.Display()} · {State.Display()}";
}

public sealed record ManagedToolDefinition(string Id, string Name, ManagedToolKind Kind, string Group,
    string[] Commands, string[] VersionArguments, string OfficialUrl,
    string WingetId = "", string NpmPackage = "", string UvPackage = "", string ExtensionId = "",
    string Notes = "", string[]? KnownPaths = null, string[]? LegacyNpmPackages = null);

public sealed record DetectedTool(ManagedToolDefinition Definition, ToolPresence Presence, string Version,
    string Executable, string SourceManager, string Evidence, string Scope = "未知", string SourcePackage = "",
    string VersionEvidence = "", string SourceEvidence = "", string RegisteredSource = "", string PackageVersion = "")
{
    public string Name => Definition.Name;
    public string KindText => Definition.Kind.Display();
    public string Group => Definition.Group;
    public string StatusText => Presence switch { ToolPresence.Installed => "已发现", ToolPresence.NotFound => "未在检测范围发现", ToolPresence.Unsupported => "此目标不支持", _ => "未知" };
    public string SourceText => string.IsNullOrEmpty(SourceManager) ? "来源未确认" : (SourceManager switch { "winget" => "WinGet 产品匹配（非 PATH 来源）", "npm" => "npm 登记/命令路径匹配", "uv" => "uv 登记/命令路径匹配", _ => SourceManager }) + (SourcePackage.Length > 0 ? " · " + SourcePackage : "");
    public string Detail => $"{Definition.Notes}\n{Evidence}\n可执行路径：{(Executable.Length == 0 ? "未发现；包登记不证明 PATH 命中" : Executable)}\n版本证据：{(VersionEvidence.Length == 0 ? "等待版本查询或没有可查询的可执行路径" : VersionEvidence)}\n来源证据：{(SourceEvidence.Length == 0 ? "等待来源核实" : SourceEvidence)}\n包管理器登记：{(RegisteredSource.Length == 0 ? "未确认" : RegisteredSource)}\n登记版本：{(PackageVersion.Length == 0 ? "未确认" : PackageVersion)}\n作用域：{Scope}\n官网：{Definition.OfficialUrl}";
    public string SearchText => $"{Name} {Group} {KindText} {Definition.Id} {Version} {SourceManager}";
    public string SupportText => DevelopmentPackageEvidence.Describe(Definition);
}

public sealed record ToolInventory(EnvironmentTarget Target, IReadOnlyList<DetectedTool> Tools,
    IReadOnlyDictionary<string, string> Managers, DateTimeOffset CollectedAt, string Message)
{
    public bool CanManage => Target.State == EnvironmentState.Ready;
}

public sealed record EnvironmentCommand(string Executable, IReadOnlyList<string> Arguments, TimeSpan Timeout)
{
    public string Preview => string.Join(" ", new[] { Executable }.Concat(Arguments).Select(x => System.Text.Json.JsonSerializer.Serialize(x)));
}

public sealed record EnvironmentCommandResult(int ExitCode, string StandardOutput = "", string StandardError = "",
    bool TimedOut = false, bool Cancelled = false, bool Truncated = false, string StartError = "")
{
    public bool Success => ExitCode == 0 && !TimedOut && !Cancelled && !Truncated && StartError.Length == 0;
    public string Failure => Cancelled ? "操作已取消" : TimedOut ? "命令超时" : Truncated ? "输出超出上限，结果不完整" : StartError.Length > 0 ? StartError : $"命令返回 {ExitCode}";
}

public interface IEnvironmentCommandRunner
{
    Task<EnvironmentCommandResult> RunAsync(EnvironmentCommand command, CancellationToken cancellationToken = default);
}

public sealed record ToolManagementPlan(Guid Id, DateTimeOffset CreatedAt, EnvironmentTarget Target,
    DetectedTool Tool, ToolAction Action, ToolScope Scope, string RequestedVersion, string Manager,
    IReadOnlyList<EnvironmentCommand> Commands, string Summary, string Warnings)
{
    public string Preview => $"{Summary}\n目标：{Target.Name} ({Target.Kind.Display()}/{Target.Platform.Display()})\n工具：{Tool.Name}\n动作：{Action.Display()} · 作用域：{Scope.Display()} · 版本：{(RequestedVersion.Length == 0 ? "管理器默认" : RequestedVersion)}\n来源：{Manager}\n{Warnings}\n\n" + string.Join("\n", Commands.Select(c => c.Preview));
}
public sealed record ToolOperationResult(bool Success, string Message);

public sealed record AgentConfigItem(string AgentId, string AgentName, string Path, bool Exists, bool ContainsSensitiveData,
    IReadOnlyList<string> McpServers, IReadOnlyList<string> Plugins, string Message)
{
    public string Summary => $"{AgentName} · {(Exists ? "存在" : "未发现")} · MCP {McpServers.Count} · 插件 {Plugins.Count} · {(ContainsSensitiveData ? "可能含敏感数据；不显示值" : "配置")}";
    public string NamesText => "MCP: " + string.Join(", ", McpServers) + " · 插件: " + string.Join(", ", Plugins);
}
public sealed record AgentConfigInventory(EnvironmentTarget Target, IReadOnlyList<AgentConfigItem> Items, string Message);
