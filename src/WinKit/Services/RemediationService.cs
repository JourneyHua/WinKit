using System.IO;
using System.Net;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WinKit.Services;

/// <summary>Manual two-phase operations. Preview never mutates the system; only this instance's unexpired plans may execute.</summary>
public sealed class RemediationService
{
    private readonly IRemediationCommandRunner _runner;
    private readonly IRemediationRecoveryStore _store;
    private readonly IRemediationFileAccess _files;
    private readonly Func<bool> _isAdministrator;
    private readonly Func<DateTimeOffset> _now;
    private readonly SemaphoreSlim _execution = new(1, 1);
    private readonly object _planLock = new();
    private readonly Dictionary<string, Prepared> _plans = new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private sealed record Prepared(RemediationPlan Plan, TimeSpan Duration = default, string[]? Management = null,
        RemediationServiceIdentity? Service = null, RemediationFrpIdentity? Frp = null, RemediationFrpEdit? Edit = null,
        string ConfigPath = "", string TunnelName = "", IReadOnlyDictionary<string, string>? TunnelStates = null,
        RemediationRecoveryRecord? Record = null);
    private sealed class Refusal(RemediationState state, string message) : Exception(message) { public RemediationState State { get; } = state; }

    public RemediationService(IRemediationCommandRunner? runner = null, IRemediationRecoveryStore? store = null,
        IRemediationFileAccess? files = null, Func<bool>? isAdministrator = null, Func<DateTimeOffset>? now = null)
    {
        _runner = runner ?? new RemediationCommandRunner(); _store = store ?? new RemediationRecoveryStore();
        _files = files ?? new RemediationFileAccess(); _isAdministrator = isAdministrator ?? IsElevated; _now = now ?? (() => DateTimeOffset.UtcNow);
    }
    public bool IsAdministrator => _isAdministrator();
    public RemediationRecoveryRead LoadRecoveryReport() => _store.LoadWithDiagnostics();
    private static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var identity = WindowsIdentity.GetCurrent(); return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
    private RemediationPlan Plan(RemediationKind kind, string title, string target, string impact, IReadOnlyList<string> evidence,
        RemediationState? state = null, RemediationRecoveryRecord? record = null) => new()
    {
        Kind = kind, Title = title, Target = target, Impact = impact, Evidence = evidence.ToArray(), CreatedAt = _now(),
        State = state ?? (IsAdministrator ? RemediationState.Ready : RemediationState.RequiresAdministrator),
        IsRecovery = record is not null, RecoveryRecordId = record?.Id
    };
    private RemediationPlan Remember(Prepared prepared)
    {
        lock (_planLock)
        {
            foreach (var id in _plans.Where(p => _now() - p.Value.Plan.CreatedAt > TimeSpan.FromMinutes(5)).Select(p => p.Key).ToArray()) _plans.Remove(id);
            if (_plans.Count >= 32) _plans.Clear();
            if (prepared.Plan.CanExecute) _plans[prepared.Plan.Id] = prepared;
        }
        return prepared.Plan;
    }
    private RemediationPlan Refused(RemediationKind kind, string title, string target, Exception exception, RemediationRecoveryRecord? record = null)
        => Plan(kind, title, target, exception is Refusal or InvalidDataException ? exception.Message : "无法确认目标、配置或权限；当前不支持执行，请补充证据后重新预览", [],
            exception is Refusal refusal ? refusal.State : RemediationState.Unsupported, record);

    public async Task<RemediationPlan> PreviewIpBlockAsync(string ip, TimeSpan duration, IEnumerable<string>? managementSources = null, CancellationToken cancellationToken = default)
    {
        const RemediationKind kind = RemediationKind.TemporaryIpBlock;
        try
        {
            RemediationSafety.ValidateDuration(duration);
            var parsed = RemediationSafety.ParseSourceIp(ip) ?? throw new Refusal(RemediationState.ProtectedTarget, "只接受单个规范IP；拒绝回环、保留、广播、多播和链路本地地址");
            var target = parsed.ToString(); var management = (managementSources ?? []).ToArray();
            if (management.Length > 128 || management.Any(s => RemediationSafety.ParseSourceIp(s) is null)) throw new InvalidDataException("管理来源保护名单只能包含单个有效IP，每行一项，最多128项");
            var context = await QueryAsync<RemediationIpContext>("inspect-ip", RemediationObservation.IpContextScript, cancellationToken);
            ValidateIp(target, context, management);
            var plan = Plan(kind, "临时封禁来源IP", target,
                $"仅添加一条入站Block规则，所有端口/协议/网络配置文件，持续{duration.TotalMinutes:0}分钟。先注册SYSTEM到期任务，再加规则；退出应用后仍到期删除，关机期间在下次启动后清理。撤销仅删除本次自有规则/任务。不得依靠此动作认定来源恶意。",
                [$"采集时间：{_now():O}", "防火墙三种配置文件均已启用；规则和到期任务组件存在", "已保护本机地址、所有已建立TCP对端、SSH来源和登记管理来源", $"登记管理来源：{management.Length}项", "执行时重新采集，任一证据缺失即拒绝"]);
            return Remember(new(plan, duration, management));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Refused(kind, "临时封禁来源IP", ip, ex); }
    }
    private static void ValidateIp(string ip, RemediationIpContext context, string[] management)
    {
        if (context.LocalAddresses.Length == 0 || !context.FirewallEnabled) throw new Refusal(RemediationState.Unsupported, "无法确认本机地址或防火墙存在禁用配置文件；拒绝假装封禁生效");
        var reason = RemediationSafety.IpProtectionReason(ip, context.LocalAddresses, context.EstablishedPeers, management.Concat(context.ManagementPeers));
        if (reason is not null) throw new Refusal(RemediationState.ProtectedTarget, reason);
    }

    public async Task<RemediationPlan> PreviewServiceAsync(string serviceName, bool restart, CancellationToken cancellationToken = default)
    {
        var kind = restart ? RemediationKind.RestartService : RemediationKind.StopService;
        try
        {
            if (!RemediationSafety.IsSafeServiceName(serviceName)) throw new InvalidDataException("请输入精确服务名，不接受显示名称、通配符或命令");
            var identity = await QueryAsync<RemediationServiceIdentity>("inspect-service", RemediationObservation.ServiceScript(serviceName), cancellationToken);
            ValidateService(identity, serviceName, true);
            var plan = Plan(kind, restart ? "重启指定服务" : "停止指定服务", serviceName,
                "仅通过服务控制管理器操作这一个服务，不结束宿主进程，不修改启动类型，不强制停止依赖项。服务请求/会话可能中断；恢复仅可重新启动服务，不能恢复已丢失的内存或连接。",
                [$"精确服务名：{identity.Name}", $"状态：{identity.State}；PID：{identity.ProcessId}；启动时间标识：{identity.StartTicks}", $"程序：{identity.Executable}", $"文件SHA256：{identity.BinaryHash}", "已排除系统、共享宿主、安全、网络及远程管理服务；无运行中依赖项", $"身份摘要：{identity.Fingerprint}"]);
            return Remember(new(plan, Service: identity));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Refused(kind, "指定服务处置", serviceName, ex); }
    }
    private static void ValidateService(RemediationServiceIdentity identity, string name, bool mustBeRunning)
    {
        if (!string.Equals(identity.Name, name, StringComparison.OrdinalIgnoreCase)) throw new Refusal(RemediationState.Conflict, "查询返回的服务名与目标不一致，请重新预览");
        if (!RemediationSafety.IsSafeServiceName(name) || string.IsNullOrEmpty(identity.Executable) || !Path.IsPathFullyQualified(identity.Executable)
            || !Regex.IsMatch(identity.BinaryHash, @"\A[A-Fa-f0-9]{64}\z")) throw new Refusal(RemediationState.Conflict, "服务身份或二进制证据不完整");
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (RemediationSafety.IsProtectedService(name + " " + identity.DisplayName, identity.Executable) || RemediationSafety.IsProtectedService(name, identity.Executable) || identity.LaunchProtected != 0 || identity.ServiceType != "Own Process"
            || (!string.IsNullOrEmpty(windows) && identity.Executable.StartsWith(windows.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)))
            throw new Refusal(RemediationState.ProtectedTarget, "保护系统/共享宿主/安全/网络/远程管理服务；此入口仅支持可确认的独立第三方服务");
        if (identity.RunningDependents.Length != 0) throw new Refusal(RemediationState.ProtectedTarget, "存在运行中的依赖服务，拒绝级联停止");
        if (identity.State == "Running" && (identity.ServicesOnProcess != 1 || identity.ProcessId == Environment.ProcessId
            || !Path.IsPathFullyQualified(identity.ProcessExecutable)
            || !string.Equals(Path.GetFullPath(identity.ProcessExecutable), Path.GetFullPath(identity.Executable), StringComparison.OrdinalIgnoreCase)))
            throw new Refusal(RemediationState.ProtectedTarget, "运行进程与配置程序不一致、进程承载多个服务或为当前应用，拒绝处置");
        if (identity.State == "Stopped" && (identity.ProcessId != 0 || identity.StartTicks != 0))
            throw new Refusal(RemediationState.Conflict, "已停止服务仍有进程身份，证据不一致");
        if (identity.StartMode == "Disabled" || identity.State is not ("Running" or "Stopped")) throw new Refusal(RemediationState.Conflict, "服务已禁用或处于过渡状态");
        if (mustBeRunning && (identity.State != "Running" || !identity.AcceptStop || identity.ProcessId <= 0 || identity.StartTicks <= 0))
            throw new Refusal(RemediationState.Conflict, "仅可处置当前运行、支持停止且进程身份已确认的服务");
    }

    public async Task<RemediationPlan> PreviewFrpAsync(string configPath, int processId, string tunnelName, CancellationToken cancellationToken = default)
    {
        const RemediationKind kind = RemediationKind.DisableFrpTunnel;
        try
        {
            if (!Path.IsPathFullyQualified(configPath) || !string.Equals(Path.GetExtension(configPath), ".toml", StringComparison.OrdinalIgnoreCase) || processId <= 0)
                throw new InvalidDataException("不支持：必须指定本机绝对TOML路径、准确frpc PID与隧道名；INI/JSON/YAML与未知实例不支持自动处置");
            configPath = Path.GetFullPath(configPath);
            var edit = RemediationFrpToml.Plan(_files.Read(configPath), tunnelName);
            var identity = await ReadFrpIdentityAsync(configPath, processId, edit.AdminPort, cancellationToken);
            var states = await FrpStatusAsync(identity, configPath, cancellationToken);
            ValidateInitialFrpStatus(states, edit.TunnelNames);
            var plan = Plan(kind, "停用指定frp隧道", tunnelName,
                "仅移除该TOML中的一个TCP/UDP代理块，并调用同一frpc的官方reload。先加密备份，再校验配置与进程，最后验证目标消失、其他隧道保持运行。控制接口必须回环且归属该PID。该隧道的现有连接可能断开；恢复为原字节并reload。若其他人改过配置，拒绝覆盖。",
                [$"配置：{configPath}", $"配置SHA256：{RemediationSafety.Sha256(edit.Original)}", $"PID：{identity.ProcessId}；启动标识：{identity.StartTicks}", $"程序：{identity.ExecutablePath}", $"二进制SHA256：{identity.BinaryHash}", $"回环管理端口：{edit.AdminPort}，所有者PID已确认", $"唯一目标：{tunnelName}；其他隧道{states.Count - 1}个均运行中", "不支持复杂/模板/includes/start/user/visitors配置，绝不结束整个frpc进程"]);
            return Remember(new(plan, Frp: identity, Edit: edit, ConfigPath: configPath, TunnelName: tunnelName, TunnelStates: states));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Refused(kind, "停用指定frp隧道", tunnelName, ex); }
    }
    private async Task<RemediationFrpIdentity> ReadFrpIdentityAsync(string path, int pid, int port, CancellationToken ct)
    {
        var identity = await QueryAsync<RemediationFrpIdentity>("inspect-frp", RemediationObservation.FrpScript(pid, port), ct);
        var args = RemediationSafety.SplitWindowsCommandLine(identity.CommandLine);
        if (identity.ProcessId != pid || identity.StartTicks <= 0 || identity.ListenerOwner != pid || identity.MatchingInstances != 1
            || !IPAddress.TryParse(identity.ListenerAddress, out var address) || !IPAddress.IsLoopback(address)
            || !Path.IsPathFullyQualified(identity.ExecutablePath) || !string.Equals(Path.GetFileName(identity.ExecutablePath), "frpc.exe", StringComparison.OrdinalIgnoreCase)
            || !Regex.IsMatch(identity.BinaryHash, @"\A[A-Fa-f0-9]{64}\z") || args.Count == 0 || !Path.IsPathFullyQualified(args[0])
            || !string.Equals(Path.GetFullPath(args[0]), Path.GetFullPath(identity.ExecutablePath), StringComparison.OrdinalIgnoreCase)
            || !RemediationSafety.MatchesFrpCommandLine(identity.CommandLine, path))
            throw new Refusal(RemediationState.Unsupported, "不支持：无法唯一确认配置、frpc启动参数、进程身份及其回环控制端口");
        // Validate path reparse status without launching an unverified binary; fake file access supplies pure bytes in probes.
        if (!string.Equals(RemediationSafety.Sha256(_files.Read(identity.ExecutablePath, 128 * 1024 * 1024)), identity.BinaryHash, StringComparison.OrdinalIgnoreCase))
            throw new Refusal(RemediationState.Conflict, "frpc程序文件已变化");
        var version = await _runner.RunAsync(FrpCommand("frp-version", identity, path, "--version"), ct);
        if (!version.Success || !Regex.IsMatch(version.Output.Trim(), @"\A0\.61\.1\z"))
            throw new Refusal(RemediationState.Unsupported, "不支持：仅已确认frpc 0.61.1稳定版的status/verify/reload格式；其他版本请使用原工具");
        return identity;
    }
    private static RemediationCommand FrpCommand(string operation, RemediationFrpIdentity identity, string path, string action)
        => new(operation, identity.ExecutablePath, action == "--version" ? [action] : [action, "-c", path], TimeSpan.FromSeconds(40), Path.GetDirectoryName(path));
    private async Task<IReadOnlyDictionary<string, string>> FrpStatusAsync(RemediationFrpIdentity identity, string path, CancellationToken ct)
    {
        var result = await _runner.RunAsync(FrpCommand("frp-status", identity, path, "status"), ct);
        if (!result.Success) throw new Refusal(RemediationState.Unsupported, "无法读取frp官方status；控制接口可能未配置、无权限或不兼容");
        return RemediationSafety.ParseFrpStatus(result.Output);
    }
    private static void ValidateInitialFrpStatus(IReadOnlyDictionary<string, string> states, IReadOnlyList<string> names)
    {
        if (states.Count != names.Count || names.Any(n => !states.TryGetValue(n, out var state) || state != "running"))
            throw new Refusal(RemediationState.Conflict, "配置与实例隧道集合或状态不一致；只在全部已确认且运行中时支持单隧道停用");
    }

    public Task<RemediationResult> ExecuteAsync(RemediationPlan plan, bool userConfirmed, CancellationToken cancellationToken = default)
        => ExecuteCoreAsync(plan, userConfirmed, false, cancellationToken);
    public Task<RemediationResult> ExecuteRecoveryAsync(RemediationPlan plan, bool userConfirmed, CancellationToken cancellationToken = default)
        => ExecuteCoreAsync(plan, userConfirmed, true, cancellationToken);
    private async Task<RemediationResult> ExecuteCoreAsync(RemediationPlan plan, bool confirmed, bool recovery, CancellationToken ct)
    {
        if (!confirmed) return Result(RemediationState.Conflict, "需要用户在查看预览后明确确认");
        if (!await _execution.WaitAsync(0, ct)) return Result(RemediationState.Conflict, "另一项处置正在进行");
        RemediationRecoveryRecord? record = null; bool wroteEvidence = false;
        try
        {
            Prepared prepared;
            lock (_planLock)
            {
                if (!_plans.TryGetValue(plan.Id, out prepared!) || !ReferenceEquals(plan, prepared.Plan) || recovery != plan.IsRecovery || !plan.CanExecute
                    || _now() - plan.CreatedAt > TimeSpan.FromMinutes(5) || _now() < plan.CreatedAt)
                    return Result(RemediationState.Conflict, "预览已过期、已使用或不属于当前服务实例，请重新预览");
                _plans.Remove(plan.Id);
            }
            if (!IsAdministrator) return Result(RemediationState.RequiresAdministrator, "执行需要管理员权限；请由用户点击按需提权，再重新预览");
            ct.ThrowIfCancellationRequested();
            if (recovery)
            {
                record = FindRecord(prepared.Record!.Id);
                if (RecordFingerprint(record) != RecordFingerprint(prepared.Record)) throw new Refusal(RemediationState.Conflict, "恢复记录已变化，请重新预览");
                await ValidateRecoveryAsync(record, ct);
                record.State = RemediationState.RecoveryRequired; record.Summary = "用户已确认恢复；即将执行"; _store.Save(record); wroteEvidence = true;
                await RecoverAsync(record, ct);
                record.State = RemediationState.Recovered; record.Summary = "已验证恢复"; _store.Save(record);
                return Result(record.State, "恢复完成并已验证；配置与进程内存/已断开连接不属于同一恢复范围", record.Id);
            }
            await RevalidateAsync(prepared, ct);
            record = CreateRecord(prepared);
            _store.Save(record, prepared.Edit?.Original); wroteEvidence = true;
            ct.ThrowIfCancellationRequested();
            switch (plan.Kind)
            {
                case RemediationKind.TemporaryIpBlock:
                    await RequireSuccessAsync(RemediationSafety.PowerShell("apply-ip", RemediationSafety.AddTemporaryBlockScript(record.Id, record.Target, record.ExpiresAt!.Value, prepared.Management)), ct);
                    break;
                case RemediationKind.StopService:
                case RemediationKind.RestartService:
                    await RequireSuccessAsync(RemediationSafety.PowerShell("apply-service", RemediationObservation.MutateServiceScript(prepared.Service!, plan.Kind == RemediationKind.RestartService, false)), ct);
                    var after = await QueryAsync<RemediationServiceIdentity>("inspect-service", RemediationObservation.ServiceScript(record.ServiceName), ct);
                    if (after.Fingerprint != record.ServiceFingerprint || after.State != record.ExpectedServiceState) throw new Refusal(RemediationState.RecoveryRequired, "服务结果未确认，请从恢复记录核实");
                    break;
                case RemediationKind.DisableFrpTunnel:
                    // Check again after durable encrypted backup. A config hash conflict never overwrites another writer.
                    await RevalidateAsync(prepared, ct);
                    _files.WriteIfHash(prepared.ConfigPath, record.OriginalHash, prepared.Edit!.Changed);
                    await VerifyAndReloadFrpAsync(prepared.Frp!, record, false, ct);
                    break;
            }
            record.State = RemediationState.Applied; record.Summary = "用户手动执行，结果已验证"; _store.Save(record);
            return Result(record.State, "处置已完成；恢复记录已保存。临时规则由SYSTEM任务到期清理，其他动作可从下方恢复入口重新预览", record.Id);
        }
        catch (Exception ex)
        {
            var state = wroteEvidence ? RemediationState.RecoveryRequired : ex is Refusal refusal ? refusal.State : ex is OperationCanceledException ? RemediationState.Conflict : RemediationState.Failed;
            if (record is not null && wroteEvidence)
            {
                record.State = state; record.Summary = "操作未完整确认，可能部分完成；保留证据和备份，请预览恢复";
                try { _store.Save(record); } catch { /* Original durable record still exists; never claim successful rollback. */ }
            }
            return Result(state, wroteEvidence ? "操作未完整确认或已取消，可能部分完成；请通过恢复记录核实并恢复" : ex is Refusal ? ex.Message : "操作未开始：重新验证、权限或证据存储失败，请重新预览", record?.Id);
        }
        finally { _execution.Release(); }
    }
    private async Task RevalidateAsync(Prepared prepared, CancellationToken ct)
    {
        switch (prepared.Plan.Kind)
        {
            case RemediationKind.TemporaryIpBlock:
                ValidateIp(prepared.Plan.Target, await QueryAsync<RemediationIpContext>("inspect-ip", RemediationObservation.IpContextScript, ct), prepared.Management!); break;
            case RemediationKind.StopService:
            case RemediationKind.RestartService:
                var service = await QueryAsync<RemediationServiceIdentity>("inspect-service", RemediationObservation.ServiceScript(prepared.Plan.Target), ct);
                ValidateService(service, prepared.Plan.Target, true);
                if (service.Fingerprint != prepared.Service!.Fingerprint || service.ProcessId != prepared.Service.ProcessId || service.StartTicks != prepared.Service.StartTicks)
                    throw new Refusal(RemediationState.Conflict, "服务或进程身份自预览后已变化");
                break;
            case RemediationKind.DisableFrpTunnel:
                if (RemediationSafety.Sha256(_files.Read(prepared.ConfigPath)) != RemediationSafety.Sha256(prepared.Edit!.Original)) throw new Refusal(RemediationState.Conflict, "配置自预览后已变化");
                var frp = await ReadFrpIdentityAsync(prepared.ConfigPath, prepared.Frp!.ProcessId, prepared.Edit.AdminPort, ct);
                RequireSameFrp(prepared.Frp, frp);
                var states = await FrpStatusAsync(frp, prepared.ConfigPath, ct); ValidateInitialFrpStatus(states, prepared.Edit.TunnelNames);
                break;
        }
    }
    private RemediationRecoveryRecord CreateRecord(Prepared prepared)
    {
        var plan = prepared.Plan;
        return new()
        {
            Id = plan.Id, Kind = plan.Kind, State = RemediationState.RecoveryRequired, CreatedAt = _now(), Target = plan.Target,
            Evidence = plan.Evidence.ToArray(), Summary = "执行前证据已保存；如应用中断，请核实恢复",
            ExpiresAt = plan.Kind == RemediationKind.TemporaryIpBlock ? _now().Add(prepared.Duration) : null,
            ServiceName = prepared.Service?.Name ?? "", ServiceFingerprint = prepared.Service?.Fingerprint ?? "",
            OriginalServiceState = prepared.Service?.State ?? "", ExpectedServiceState = plan.Kind == RemediationKind.StopService ? "Stopped" : "Running",
            ConfigPath = prepared.ConfigPath, OriginalHash = prepared.Edit is null ? "" : RemediationSafety.Sha256(prepared.Edit.Original),
            ChangedHash = prepared.Edit is null ? "" : RemediationSafety.Sha256(prepared.Edit.Changed), TunnelName = prepared.TunnelName,
            ProcessId = prepared.Frp?.ProcessId ?? prepared.Service?.ProcessId ?? 0, ProcessStartTimeUtcTicks = prepared.Frp?.StartTicks ?? prepared.Service?.StartTicks ?? 0,
            FrpcPath = prepared.Frp?.ExecutablePath ?? "", FrpcHash = prepared.Frp?.BinaryHash ?? "", FrpAdminPort = prepared.Edit?.AdminPort ?? 0,
            OtherTunnelStates = prepared.TunnelStates?.Where(p => p.Key != prepared.TunnelName).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal) ?? new Dictionary<string, string>()
        };
    }

    public async Task<RemediationPlan> PreviewRecoveryAsync(RemediationRecoveryRecord record, CancellationToken cancellationToken = default)
    {
        try
        {
            record = FindRecord(record.Id); await ValidateRecoveryAsync(record, cancellationToken);
            var plan = Plan(record.Kind, "恢复本次手动处置", record.Target,
                record.Kind == RemediationKind.TemporaryIpBlock ? "仅移除本次标识、目标、描述、方向与地址均匹配的自有规则及到期任务；任何归属变化均拒绝。已自动过期也可核实并关闭记录。" :
                record.Kind == RemediationKind.DisableFrpTunnel ? "仅在原进程身份不变、配置仍为本次修改哈希时还原加密备份并reload；其他隧道必须保持运行。外部修改或实例重启时不自动恢复。" :
                "仅把同一精确服务恢复为原Running状态；已处于原状态时只核实。不会恢复进程内存、已断开的连接或修改启动类型。",
                [$"原始记录：{record.Id}", $"时间：{record.CreatedAt:O}", $"记录状态：{record.State.ToDisplayText()}", record.Summary], record: record);
            return Remember(new(plan, Record: CloneRecord(record)));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Refused(record.Kind, "恢复本次手动处置", record.Target, ex, record); }
    }
    private RemediationRecoveryRecord FindRecord(string id)
    {
        RemediationSafety.ValidId(id);
        var record = _store.Load().SingleOrDefault(r => r.Id == id) ?? throw new Refusal(RemediationState.Conflict, "恢复记录不存在或无法验证");
        if (!record.CanRecover) throw new Refusal(RemediationState.Conflict, "记录不处于可恢复状态");
        return record;
    }
    private async Task ValidateRecoveryAsync(RemediationRecoveryRecord record, CancellationToken ct)
    {
        switch (record.Kind)
        {
            case RemediationKind.TemporaryIpBlock:
                if (RemediationSafety.ParseSourceIp(record.Target)?.ToString() != record.Target || record.ExpiresAt is null) throw new Refusal(RemediationState.Conflict, "恢复记录中的IP或期限无效");
                await RequireSuccessAsync(RemediationSafety.PowerShell("inspect-own-ip", RemediationSafety.InspectOwnRuleScript(record.Id, record.Target, record.ExpiresAt.Value)), ct);
                break;
            case RemediationKind.StopService:
            case RemediationKind.RestartService:
                if (!RemediationSafety.IsSafeServiceName(record.ServiceName) || record.OriginalServiceState != "Running") throw new Refusal(RemediationState.Conflict, "原始服务证据无效");
                var service = await QueryAsync<RemediationServiceIdentity>("inspect-service", RemediationObservation.ServiceScript(record.ServiceName), ct);
                ValidateService(service, record.ServiceName, false);
                if (service.Fingerprint != record.ServiceFingerprint) throw new Refusal(RemediationState.Conflict, "服务配置或程序已变化，拒绝恢复其他服务");
                break;
            case RemediationKind.DisableFrpTunnel:
                var backup = _store.ReadOriginalConfig(record.Id);
                var edit = RemediationFrpToml.Plan(backup, record.TunnelName);
                if (RemediationSafety.Sha256(backup) != record.OriginalHash || RemediationSafety.Sha256(edit.Changed) != record.ChangedHash || edit.AdminPort != record.FrpAdminPort)
                    throw new Refusal(RemediationState.Conflict, "备份与原始计划不匹配");
                var hash = RemediationSafety.Sha256(_files.Read(record.ConfigPath));
                if (hash != record.ChangedHash && hash != record.OriginalHash) throw new Refusal(RemediationState.Conflict, "配置已被其他程序修改，拒绝覆盖；请使用加密备份通过原管理工具核实");
                var frp = await ReadFrpIdentityAsync(record.ConfigPath, record.ProcessId, record.FrpAdminPort, ct); RequireRecordFrp(record, frp);
                var states = await FrpStatusAsync(frp, record.ConfigPath, ct);
                if (states.Count != record.OtherTunnelStates.Count && states.Count != record.OtherTunnelStates.Count + 1 || !OtherStatesMatch(record, states)
                    || states.ContainsKey(record.TunnelName) && states[record.TunnelName] != "running") throw new Refusal(RemediationState.Conflict, "当前隧道集合或状态不匹配，拒绝覆盖其他隧道");
                break;
            default: throw new Refusal(RemediationState.Unsupported, "不支持此类恢复");
        }
    }
    private async Task RecoverAsync(RemediationRecoveryRecord record, CancellationToken ct)
    {
        switch (record.Kind)
        {
            case RemediationKind.TemporaryIpBlock:
                await RequireSuccessAsync(RemediationSafety.PowerShell("recover-ip", RemediationSafety.RemoveOwnRuleScript(record.Id, record.Target, record.ExpiresAt!.Value)), ct); break;
            case RemediationKind.StopService:
            case RemediationKind.RestartService:
                var service = await QueryAsync<RemediationServiceIdentity>("inspect-service", RemediationObservation.ServiceScript(record.ServiceName), ct);
                ValidateService(service, record.ServiceName, false);
                if (service.Fingerprint != record.ServiceFingerprint) throw new Refusal(RemediationState.Conflict, "服务配置变化");
                await RequireSuccessAsync(RemediationSafety.PowerShell("recover-service", RemediationObservation.MutateServiceScript(service, false, true)), ct);
                var after = await QueryAsync<RemediationServiceIdentity>("inspect-service", RemediationObservation.ServiceScript(record.ServiceName), ct);
                if (after.Fingerprint != record.ServiceFingerprint || after.State != "Running") throw new Refusal(RemediationState.RecoveryRequired, "服务恢复未确认");
                break;
            case RemediationKind.DisableFrpTunnel:
                var frp = await ReadFrpIdentityAsync(record.ConfigPath, record.ProcessId, record.FrpAdminPort, ct); RequireRecordFrp(record, frp);
                var hash = RemediationSafety.Sha256(_files.Read(record.ConfigPath));
                if (hash != record.OriginalHash) _files.WriteIfHash(record.ConfigPath, record.ChangedHash, _store.ReadOriginalConfig(record.Id));
                await VerifyAndReloadFrpAsync(frp, record, true, ct); break;
        }
    }
    private async Task VerifyAndReloadFrpAsync(RemediationFrpIdentity expected, RemediationRecoveryRecord record, bool recovery, CancellationToken ct)
    {
        var identity = await ReadFrpIdentityAsync(record.ConfigPath, record.ProcessId, record.FrpAdminPort, ct); RequireSameFrp(expected, identity);
        var expectedHash = recovery ? record.OriginalHash : record.ChangedHash;
        if (RemediationSafety.Sha256(_files.Read(record.ConfigPath)) != expectedHash) throw new Refusal(RemediationState.Conflict, "配置发生外部修改");
        await RequireSuccessAsync(FrpCommand("frp-verify", identity, record.ConfigPath, "verify"), ct);
        // Recheck process and bytes immediately before the only control mutation.
        identity = await ReadFrpIdentityAsync(record.ConfigPath, record.ProcessId, record.FrpAdminPort, ct); RequireSameFrp(expected, identity);
        if (RemediationSafety.Sha256(_files.Read(record.ConfigPath)) != expectedHash) throw new Refusal(RemediationState.Conflict, "配置发生外部修改");
        await RequireSuccessAsync(FrpCommand("frp-reload", identity, record.ConfigPath, "reload"), ct);
        for (var attempt = 0; attempt < 8; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyDictionary<string, string> states;
            try { states = await FrpStatusAsync(identity, record.ConfigPath, ct); }
            catch (InvalidDataException) when (attempt < 7)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
                continue;
            }
            var targetMatches = recovery ? states.TryGetValue(record.TunnelName, out var value) && value == "running" : !states.ContainsKey(record.TunnelName);
            if (targetMatches && OtherStatesMatch(record, states) && states.Count == record.OtherTunnelStates.Count + (recovery ? 1 : 0)) return;
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }
        throw new Refusal(RemediationState.RecoveryRequired, "reload结果未确认；保留恢复记录，不结束frpc或假装成功");
    }
    private static bool OtherStatesMatch(RemediationRecoveryRecord record, IReadOnlyDictionary<string, string> states)
        => record.OtherTunnelStates.All(pair => states.TryGetValue(pair.Key, out var value) && value == pair.Value);
    private static void RequireSameFrp(RemediationFrpIdentity expected, RemediationFrpIdentity actual)
    {
        if (expected.ProcessId != actual.ProcessId || expected.StartTicks != actual.StartTicks || expected.BinaryHash != actual.BinaryHash
            || !string.Equals(expected.ExecutablePath, actual.ExecutablePath, StringComparison.OrdinalIgnoreCase) || expected.CommandLine != actual.CommandLine)
            throw new Refusal(RemediationState.Conflict, "frpc实例自预览后已重启或变化");
    }
    private static void RequireRecordFrp(RemediationRecoveryRecord record, RemediationFrpIdentity identity)
    {
        if (identity.StartTicks != record.ProcessStartTimeUtcTicks || identity.BinaryHash != record.FrpcHash || !string.Equals(identity.ExecutablePath, record.FrpcPath, StringComparison.OrdinalIgnoreCase))
            throw new Refusal(RemediationState.Conflict, "frpc原实例已变化；不向其他实例reload");
    }
    private async Task<T> QueryAsync<T>(string operation, string script, CancellationToken ct)
    {
        var result = await _runner.RunAsync(RemediationSafety.PowerShell(operation, script), ct);
        if (!result.Success) throw new Refusal(RemediationState.Unsupported, "只读证据采集失败、超时或权限不足；拒绝猜测目标");
        return JsonSerializer.Deserialize<T>(result.Output, JsonOptions) ?? throw new InvalidDataException("只读证据不完整");
    }
    private async Task RequireSuccessAsync(RemediationCommand command, CancellationToken ct)
    {
        var result = await _runner.RunAsync(command, ct);
        if (!result.Success || command.Operation.StartsWith("frp-", StringComparison.Ordinal) && command.Operation is "frp-verify" or "frp-reload" && string.IsNullOrWhiteSpace(result.Output))
            throw new Refusal(RemediationState.Failed, "命令失败、超时或未返回预期结果；不展示可能包含凭据的原始输出");
        if (!command.Operation.StartsWith("frp-", StringComparison.Ordinal) && result.Output.Trim() != "OK") throw new Refusal(RemediationState.Failed, "系统未返回完整确认");
    }
    private static RemediationRecoveryRecord CloneRecord(RemediationRecoveryRecord record) => JsonSerializer.Deserialize<RemediationRecoveryRecord>(JsonSerializer.Serialize(record))!;
    private static string RecordFingerprint(RemediationRecoveryRecord record) => JsonSerializer.Serialize(record);
    private static RemediationResult Result(RemediationState state, string message, string? recordId = null) => new() { State = state, Message = message, RecordId = recordId };
}
