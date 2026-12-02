using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Data;
using Microsoft.Win32;
using WinKit.Core;
using WinKit.Services.Development;

namespace WinKit.ViewModels;

public sealed class EnvironmentManagerViewModel : ObservableObject, IModule, IModuleActivation, IDisposable
{
    private readonly Action<string> _status;
    private readonly Action<bool>? _setBusy;
    private readonly EnvironmentTargetRegistry _registry;
    private readonly DevelopmentPathRegistry _paths;
    private readonly EnvironmentTargetService _targets;
    private readonly ToolManagementService _tools;
    private readonly AgentConfigService _configs;
    private CancellationTokenSource? _operation;
    private ToolInventory? _inventory;
    private ToolManagementPlan? _plan;
    private bool _initialized, _disposed, _isWorking, _publishingTarget;
    private EnvironmentTarget? _selectedTarget;
    private DetectedTool? _selectedTool;
    private AgentConfigItem? _selectedConfig;
    private string _searchText = "", _summaryText = "先显示本机发现结果，再自动补全版本与来源。远程/容器连接和可用版本查询需主动点击。", _errorText = "", _planText = "选择产品并预览计划后，才能确认执行。", _versionsText = "";
    private string _requestedVersion = "", _registeredName = "", _registeredAddress = "", _registeredInstance = "", _registeredContext = "", _registeredPath = "";
    private EnvironmentTargetKind _registeredKind = EnvironmentTargetKind.Ssh;
    private EnvironmentChannel _registeredChannel = EnvironmentChannel.Ssh;
    private EnvironmentPlatform _registeredPlatform = EnvironmentPlatform.Posix;
    private ToolScope _scope = ToolScope.User;
    private bool _includeVirtualMachines;

    public EnvironmentManagerViewModel(Action<string> status, Action<bool>? setBusy = null)
        : this(status, setBusy, new DevelopmentCommandRunner(), new EnvironmentTargetRegistry(), new DevelopmentPathRegistry()) { }

    // Dependency overload keeps probes entirely offline; neither constructor executes commands or scans files.
    public EnvironmentManagerViewModel(Action<string> status, Action<bool>? setBusy, IEnvironmentCommandRunner runner,
        EnvironmentTargetRegistry registry, DevelopmentPathRegistry paths, string? configHome = null)
    {
        _status = status; _setBusy = setBusy; _registry = registry; _paths = paths;
        _targets = new(runner, registry); _tools = new(runner, _targets, paths); _configs = new(runner, configHome);
        Targets.Add(EnvironmentTarget.Local); _selectedTarget = EnvironmentTarget.Local;
        ToolView = CollectionViewSource.GetDefaultView(Tools);
        ToolView.Filter = value => value is DetectedTool tool && (SearchText.Length == 0 || tool.SearchText.Contains(SearchText, StringComparison.OrdinalIgnoreCase));
        DiscoverCommand = new(() => _ = DiscoverAsync(), () => CanEdit);
        DetectCommand = new(() => _ = DetectAsync(false), () => CanDetect);
        DeepDetectCommand = new(() => _ = DetectAsync(true), () => CanDetect);
        CancelCommand = new(() => _operation?.Cancel(), () => IsWorking);
        RegisterTargetCommand = new(() => _ = RegisterTargetAsync(), () => CanEdit);
        RemoveTargetCommand = new(() => _ = RemoveTargetAsync(), () => CanEdit && SelectedTarget?.Id.StartsWith("registered:", StringComparison.Ordinal) == true);
        RegisterPathCommand = new(() => _ = RegisterPathAsync(), () => CanEdit && SelectedTarget is not null && SelectedTool is not null);
        InstallCommand = new(() => Preview(ToolAction.Install), () => CanPreview(ToolAction.Install));
        UpdateCommand = new(() => Preview(ToolAction.Update), () => CanPreview(ToolAction.Update));
        UninstallCommand = new(() => Preview(ToolAction.Uninstall), () => CanPreview(ToolAction.Uninstall));
        ExecuteCommand = new(() => _ = ExecuteAsync(), () => CanEdit && _plan is not null);
        VersionsCommand = new(() => _ = QueryVersionsAsync(), () => CanEdit && _inventory?.CanManage == true && SelectedTool is not null);
        ConfigScanCommand = new(() => _ = ScanConfigsAsync(), () => CanDetect);
        BackupCommand = new(() => _ = BackupAsync(), () => CanEdit && SelectedTarget?.Channel == EnvironmentChannel.Local && SelectedConfig is { Exists: true } && IsJsonConfig(SelectedConfig));
        RestoreCommand = new(() => _ = RestoreAsync(), () => CanEdit && SelectedTarget?.Channel == EnvironmentChannel.Local && Configs.Count > 0);
    }
    public ObservableCollection<EnvironmentTarget> Targets { get; } = [];
    public ObservableCollection<DetectedTool> Tools { get; } = [];
    public ObservableCollection<AgentConfigItem> Configs { get; } = [];
    public ICollectionView ToolView { get; }
    public IReadOnlyList<EnvironmentTargetKind> RegistrationKinds { get; } = [EnvironmentTargetKind.Wsl, EnvironmentTargetKind.Docker, EnvironmentTargetKind.Podman, EnvironmentTargetKind.HyperV, EnvironmentTargetKind.Vmware, EnvironmentTargetKind.VirtualBox, EnvironmentTargetKind.Ssh, EnvironmentTargetKind.WinRm];
    public IReadOnlyList<EnvironmentChannel> RegistrationChannels { get; } = [EnvironmentChannel.Wsl, EnvironmentChannel.Container, EnvironmentChannel.Ssh, EnvironmentChannel.WinRm];
    public IReadOnlyList<EnvironmentPlatform> Platforms { get; } = [EnvironmentPlatform.Windows, EnvironmentPlatform.Posix];
    public IReadOnlyList<ToolScope> Scopes { get; } = [ToolScope.User, ToolScope.Machine];
    public IReadOnlyList<KeyValuePair<EnvironmentTargetKind, string>> RegistrationKindChoices => EnvironmentDisplay.Choices(RegistrationKinds);
    public IReadOnlyList<KeyValuePair<EnvironmentChannel, string>> RegistrationChannelChoices => EnvironmentDisplay.Choices(RegistrationChannels);
    public IReadOnlyList<KeyValuePair<EnvironmentPlatform, string>> PlatformChoices => EnvironmentDisplay.Choices(Platforms);
    public IReadOnlyList<KeyValuePair<ToolScope, string>> ScopeChoices => EnvironmentDisplay.Choices(Scopes);
    public EnvironmentTarget? SelectedTarget { get => _selectedTarget; set { if (_publishingTarget) return; if (Set(ref _selectedTarget, value)) { _operation?.Cancel(); InvalidateInventory(); Configs.Clear(); SelectedConfig = null; OnPropertyChanged(nameof(TargetMessage)); Notify(); } } }
    public DetectedTool? SelectedTool { get => _selectedTool; set { if (Set(ref _selectedTool, value)) { ClearPlan(); VersionsText = ""; Notify(); } } }
    public AgentConfigItem? SelectedConfig { get => _selectedConfig; set { if (Set(ref _selectedConfig, value)) Notify(); } }
    public string SearchText { get => _searchText; set { if (Set(ref _searchText, value)) ToolView.Refresh(); } }
    public string SummaryText { get => _summaryText; private set => Set(ref _summaryText, value); }
    public string ErrorText { get => _errorText; private set { Set(ref _errorText, value); OnPropertyChanged(nameof(HasError)); } }
    public bool HasError => ErrorText.Length > 0;
    public bool IsWorking { get => _isWorking; private set { Set(ref _isWorking, value); Notify(); } }
    public bool CanEdit => !IsWorking && !_disposed;
    public bool CanDetect => CanEdit && SelectedTarget?.Channel is not (null or EnvironmentChannel.None);
    public string TargetMessage => SelectedTarget?.Message ?? "请选择目标";
    public string PlanText { get => _planText; private set => Set(ref _planText, value); }
    public string VersionsText { get => _versionsText; private set => Set(ref _versionsText, value); }
    public string RequestedVersion { get => _requestedVersion; set { if (Set(ref _requestedVersion, value)) ClearPlan(); } }
    public ToolScope Scope { get => _scope; set { if (Set(ref _scope, value)) ClearPlan(); } }
    public bool IncludeVirtualMachines { get => _includeVirtualMachines; set => Set(ref _includeVirtualMachines, value); }
    public string RegisteredName { get => _registeredName; set => Set(ref _registeredName, value); }
    public string RegisteredAddress { get => _registeredAddress; set => Set(ref _registeredAddress, value); }
    public string RegisteredInstance { get => _registeredInstance; set => Set(ref _registeredInstance, value); }
    public string RegisteredContext { get => _registeredContext; set => Set(ref _registeredContext, value); }
    public string RegisteredPath { get => _registeredPath; set => Set(ref _registeredPath, value); }
    public EnvironmentTargetKind RegisteredKind { get => _registeredKind; set => Set(ref _registeredKind, value); }
    public EnvironmentChannel RegisteredChannel { get => _registeredChannel; set => Set(ref _registeredChannel, value); }
    public EnvironmentPlatform RegisteredPlatform { get => _registeredPlatform; set => Set(ref _registeredPlatform, value); }
    public RelayCommand DiscoverCommand { get; }
    public RelayCommand DetectCommand { get; }
    public RelayCommand DeepDetectCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand RegisterTargetCommand { get; }
    public RelayCommand RemoveTargetCommand { get; }
    public RelayCommand RegisterPathCommand { get; }
    public RelayCommand InstallCommand { get; }
    public RelayCommand UpdateCommand { get; }
    public RelayCommand UninstallCommand { get; }
    public RelayCommand ExecuteCommand { get; }
    public RelayCommand VersionsCommand { get; }
    public RelayCommand ConfigScanCommand { get; }
    public RelayCommand BackupCommand { get; }
    public RelayCommand RestoreCommand { get; }
    public void Refresh() { if (CanEdit) _ = DetectAsync(false); }
    public void OnActivated() { if (!_initialized && CanEdit) { _initialized = true; _ = InitializeAsync(); } }
    public void OnDeactivated() => _operation?.Cancel();
    private async Task InitializeAsync() => await RunAsync(async ct =>
    {
        string? registrationError = null;
        try
        {
            var registered = await Task.Run(_registry.Load, ct);
            foreach (var target in registered) Targets.Add(target);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        { registrationError = "目标登记无效或不可读；已继续本机检测，原文件未覆盖。"; }
        await CollectAsync(EnvironmentTarget.Local, false, ct);
        if (registrationError is not null) ErrorText = registrationError;
    });
    private async Task DiscoverAsync() => await RunAsync(async ct =>
    {
        var selected = SelectedTarget?.Id;
        var targets = await _targets.DiscoverAsync(ct, IncludeVirtualMachines);
        ct.ThrowIfCancellationRequested(); Targets.Clear(); foreach (var target in targets) Targets.Add(target);
        SelectedTarget = Targets.FirstOrDefault(t => t.Id == selected) ?? Targets.FirstOrDefault();
        SummaryText = $"已枚举 {Targets.Count} 个目标/通道。只列举，不自动进入客体或启动实例；选中后检测。";
    });
    private async Task DetectAsync(bool deep)
    {
        if (SelectedTarget is not { } target) return;
        await RunAsync(ct => CollectAsync(target, deep, ct));
    }
    private async Task CollectAsync(EnvironmentTarget target, bool deep, CancellationToken ct, bool preserveOnUnknown = false)
    {
        ClearPlan(); var inventory = await _tools.DetectAsync(target, ct); ct.ThrowIfCancellationRequested();
        if (SelectedTarget?.Id != target.Id) return;
        if (preserveOnUnknown && (inventory.Target.State != EnvironmentState.Ready || inventory.Tools.All(tool => tool.Presence == ToolPresence.Unknown)))
            throw new InvalidOperationException(inventory.Message);
        // Collection replacement raises two-way ComboBox selection changes; these are not a user target switch.
        _publishingTarget = true;
        try
        {
            var index = Targets.IndexOf(SelectedTarget); if (index >= 0) Targets[index] = inventory.Target;
            _selectedTarget = inventory.Target; OnPropertyChanged(nameof(SelectedTarget)); OnPropertyChanged(nameof(TargetMessage));
        }
        finally { _publishingTarget = false; }
        _inventory = inventory; Tools.Clear(); foreach (var tool in inventory.Tools) Tools.Add(tool);
        SelectedTool = Tools.FirstOrDefault();
        SummaryText = $"{inventory.CollectedAt:HH:mm:ss} · {inventory.Target.Name} · 已发现 {Tools.Count(t => t.Presence == ToolPresence.Installed)}/{Tools.Count}。{(deep ? "正在重试版本与来源" : "正在后台补全版本与来源")}，可取消。";
        var acceptingProgress = true;
        var progress = new Progress<ToolInventory>(updated => { if (acceptingProgress) ApplyMetadata(updated); });
        try
        {
            var enriched = await _tools.EnrichAsync(inventory, ct, progress);
            ct.ThrowIfCancellationRequested();
            acceptingProgress = false;
            ApplyMetadata(enriched);
        }
        catch (OperationCanceledException)
        {
            if (!_disposed && SelectedTarget?.Id == target.Id)
            {
                ApplyIncompleteMetadata();
            }
            throw;
        }
        finally { acceptingProgress = false; }

        void ApplyIncompleteMetadata()
        {
            var selectedId = SelectedTool?.Definition.Id;
            for (var i = 0; i < Tools.Count; i++)
            {
                var tool = Tools[i];
                Tools[i] = tool with
                {
                    Version = tool.Version == "未查询版本" ? "版本未确认" : tool.Version,
                    VersionEvidence = tool.VersionEvidence.Length == 0 ? "版本补全已取消；保留发现证据。" : tool.VersionEvidence,
                    SourceEvidence = tool.SourceEvidence.Length == 0 ? "来源补全已取消；保留发现证据。" : tool.SourceEvidence
                };
            }
            if (_inventory is not null) _inventory = _inventory with { Tools = Tools.ToArray() };
            SelectedTool = Tools.FirstOrDefault(t => t.Definition.Id == selectedId);
        }

        void ApplyMetadata(ToolInventory updated)
        {
            if (_disposed || ct.IsCancellationRequested || SelectedTarget?.Id != target.Id || _inventory?.CollectedAt != inventory.CollectedAt) return;
            var selectedId = SelectedTool?.Definition.Id;
            _inventory = updated;
            for (var i = 0; i < updated.Tools.Count; i++)
                if (Tools[i] != updated.Tools[i]) Tools[i] = updated.Tools[i];
            SelectedTool = Tools.FirstOrDefault(t => t.Definition.Id == selectedId) ?? Tools.FirstOrDefault();
            SummaryText = $"{updated.CollectedAt:HH:mm:ss} · {updated.Target.Name} · 已发现 {Tools.Count(t => t.Presence == ToolPresence.Installed)}/{Tools.Count}。{updated.Message}";
        }
    }
    private bool CanPreview(ToolAction action)
    {
        if (!CanEdit || _inventory?.CanManage != true || SelectedTool is not { } tool) return false;
        if (action == ToolAction.Install) return tool.Presence == ToolPresence.NotFound && new[] { "npm", "uv", "code", "winget" }.Any(m => _inventory.Managers.ContainsKey(m) && DevelopmentPackageEvidence.Supports(tool.Definition, m, _inventory.Target.Platform));
        return tool.Presence == ToolPresence.Installed && tool.SourceManager.Length > 0 && DevelopmentPackageEvidence.Supports(tool.Definition, tool.SourceManager, _inventory.Target.Platform) && (tool.SourceManager != "npm" || tool.SourcePackage.Length == 0 || tool.SourcePackage == tool.Definition.NpmPackage);
    }
    private void Preview(ToolAction action)
    {
        try { ErrorText = ""; _plan = _tools.CreatePlan(_inventory!, SelectedTool!, action, RequestedVersion, Scope); PlanText = _plan.Preview; Notify(); }
        catch (Exception ex) { ErrorText = ex.Message; ClearPlan(); }
    }
    private async Task ExecuteAsync()
    {
        if (_plan is not { } plan || !Confirm("确认执行以下计划？\n\n" + plan.Preview, "执行环境变更")) return;
        await RunAsync(async ct =>
        {
            var result = await _tools.ExecuteAsync(plan, true, ct); SummaryText = result.Message; ClearPlan();
            if (!result.Success) ErrorText = result.Message;
            await RefreshAfterMutationAsync(plan.Target, result.Message, ct);
        }, writing: true);
    }
    private async Task QueryVersionsAsync()
    {
        if (_inventory is not { } inventory || SelectedTool is not { } tool) return;
        await RunAsync(async ct => VersionsText = await _tools.GetAvailableVersionsAsync(inventory, tool, ct));
    }
    private async Task ScanConfigsAsync()
    {
        if (SelectedTarget is not { } target) return;
        await RunAsync(async ct => { var inventory = await _configs.ScanAsync(target, ct); ct.ThrowIfCancellationRequested(); Configs.Clear(); foreach (var config in inventory.Items) Configs.Add(config); SelectedConfig = Configs.FirstOrDefault(); SummaryText = inventory.Message; });
    }
    private async Task RegisterTargetAsync() => await RunAsync(async ct =>
    {
        var target = new EnvironmentTarget("registered:" + Guid.NewGuid().ToString("N"), RegisteredName.Trim(), RegisteredKind, RegisteredChannel, RegisteredPlatform, RegisteredAddress.Trim(), RegisteredInstance.Trim(), RegisteredContext.Trim(), Message: "用户登记，尚未连接；已有认证由通道维护");
        EnvironmentTargetRegistry.ValidateRegistration(target);
        await Task.Run(() => { ct.ThrowIfCancellationRequested(); _registry.Save(_registry.Load().Append(target)); }, ct);
        Targets.Add(target); SelectedTarget = target; SummaryText = "已保存目标元数据；未连接，也未存储密码或私钥。";
    }, writing: true);
    private async Task RemoveTargetAsync()
    {
        if (SelectedTarget is not { } target || !target.Id.StartsWith("registered:", StringComparison.Ordinal)) return;
        if (!Confirm($"移除「{target.Name}」及该目标的工具路径登记？\n\n此登记删除无法撤销，客体与软件不受影响。", "移除目标登记")) return;
        await RunAsync(async ct =>
        {
            await Task.Run(() =>
            {
                var targets = _registry.Load(); var paths = _paths.Load();
                ct.ThrowIfCancellationRequested();
                _paths.Save(paths.Where(p => p.TargetId != target.Id));
                try { _registry.Save(targets.Where(t => t.Id != target.Id)); }
                catch { _paths.Save(paths); throw; }
            }, ct);
            Targets.Remove(target); SelectedTarget = Targets.FirstOrDefault(); SummaryText = "已移除目标和工具路径登记；未删除客体或软件。";
        }, writing: true);
    }
    private async Task RegisterPathAsync()
    {
        if (SelectedTarget is not { } target || SelectedTool is not { } tool) return;
        var entry = new RegisteredToolPath(target.Id, tool.Definition.Id, RegisteredPath.Trim());
        await RunAsync(async ct => { DevelopmentPathRegistry.Validate(entry); await Task.Run(() => _paths.Save(_paths.Load().Where(p => p.TargetId != entry.TargetId || p.ToolId != entry.ToolId).Append(entry)), ct); await RefreshAfterMutationAsync(target, "已保存选中工具的显式路径。venv 只检查所填根目录及 .venv/venv 子目录的 pyvenv.cfg。", ct); }, writing: true);
    }
    private async Task BackupAsync()
    {
        if (SelectedConfig is not { } config) return;
        var dialog = new SaveFileDialog { Filter = "WinKit 脱敏配置 (*.json)|*.json", FileName = "winkit-" + config.AgentId + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json", Title = "另存为新备份文件", OverwritePrompt = false };
        dialog.FileOk += (_, args) =>
        {
            if (IsNewBackupPath(dialog.FileName)) return;
            args.Cancel = true;
            ErrorText = "备份必须使用新文件名；请选择尚不存在且可写的路径。";
            MessageBox.Show(ErrorText, "另存为新备份", MessageBoxButton.OK, MessageBoxImage.Information);
        };
        if (dialog.ShowDialog() != true) return;
        await RunAsync(async ct => SummaryText = await _configs.CreateBackupAsync([config], dialog.FileName, ct), writing: true);
    }
    internal static bool IsNewBackupPath(string path)
    {
        try { _ = File.GetAttributes(path); return false; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return false; }
        catch { return false; }
    }
    private async Task RestoreAsync()
    {
        var dialog = new OpenFileDialog { Filter = "WinKit 脱敏配置 (*.json)|*.json", CheckFileExists = true };
        if (dialog.ShowDialog() != true) return;
        string? preview = null;
        await RunAsync(async ct => preview = await _configs.DescribeBackupAsync(dialog.FileName, ct));
        if (preview is null || !Confirm(preview, "确认恢复配置")) return;
        await RunAsync(async ct => SummaryText = await _configs.RestoreAsync(dialog.FileName, true, ct), writing: true);
    }
    private static bool IsJsonConfig(AgentConfigItem row) => !AgentConfigService.Specs.Any(s => s.Id == row.AgentId && s.Credential) && (row.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || row.Path.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase));
    private static bool Confirm(string message, string title) => MessageBox.Show(Application.Current.MainWindow, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    private async Task RunAsync(Func<CancellationToken, Task> action, bool writing = false)
    {
        if (!CanEdit || (writing && !MutationGuard.CanWrite(this))) return;
        using var operation = new CancellationTokenSource(); _operation = operation; IsWorking = true; ErrorText = "";
        if (writing) _setBusy?.Invoke(true);
        try { await action(operation.Token); if (!_disposed) _status(SummaryText); }
        catch (OperationCanceledException) { SummaryText = "操作已取消；未把不完整结果当作未安装。若已执行变更，请重新检测实际状态。"; }
        catch (Exception ex) { ErrorText = ex is UnauthorizedAccessException ? "权限不足；未推断未安装或覆盖配置。" : ex.Message; }
        finally { if (writing) _setBusy?.Invoke(false); _operation = null; IsWorking = false; }
    }
    private async Task RefreshAfterMutationAsync(EnvironmentTarget target, string operationMessage, CancellationToken ct)
    {
        if (SelectedTarget?.Id != target.Id) return;
        // 旧结果留在列表供核对，但在新检测完成前不得再用它创建写入计划。
        _inventory = null;
        ClearPlan();
        if (target.Channel != EnvironmentChannel.Local)
        {
            SummaryText = operationMessage + " 列表保留上次检测结果；请主动检测核验，未自动重连目标。";
            return;
        }
        try
        {
            await CollectAsync(target, false, ct, preserveOnUnknown: true);
            if (SelectedTarget?.Id == target.Id)
                SummaryText = operationMessage + " 已自动刷新本机发现结果并补全版本与来源；未确认项可深度检测重试。 " + SummaryText;
        }
        catch (OperationCanceledException)
        {
            SummaryText = operationMessage + " 操作后的本机初检已取消；列表保留上次检测结果，请刷新核验。";
        }
        catch (Exception ex)
        {
            var message = "操作后的本机初检失败：" + ex.Message + "。列表保留上次检测结果，请刷新核验。";
            ErrorText = ErrorText.Length == 0 ? message : ErrorText + Environment.NewLine + message;
            SummaryText = operationMessage + " " + message;
        }
    }
    private void ClearPlan() { _plan = null; PlanText = "选择产品并预览计划后，才能确认执行。"; Notify(); }
    private void InvalidateInventory() { _inventory = null; Tools.Clear(); SelectedTool = null; ClearPlan(); }
    private void Notify() { OnPropertyChanged(nameof(CanEdit)); OnPropertyChanged(nameof(CanDetect)); System.Windows.Input.CommandManager.InvalidateRequerySuggested(); }
    public void Dispose() { if (_disposed) return; _disposed = true; _operation?.Cancel(); Notify(); }
}
