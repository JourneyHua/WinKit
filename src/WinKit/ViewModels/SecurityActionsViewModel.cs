using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using WinKit.Core;
using WinKit.Services;

namespace WinKit.ViewModels;

/// <summary>No action runs on navigation, refresh or selection. Execution always follows a visible plan and a fresh confirmation.</summary>
public sealed class SecurityActionsViewModel : ObservableObject, IModule, IDisposable
{
    private readonly RemediationService _service;
    private readonly Action<string> _status;
    private readonly Action<bool>? _setBusy;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed, _isBusy;
    private string _sourceIp = "", _durationMinutes = "15", _managementSources = "", _serviceName = "", _frpConfigPath = "", _frpProcessId = "", _tunnelName = "";
    private string _resultText = "先输入精确目标并预览；预览不会修改系统。没有自动封禁、自动停止或批量操作。";
    private RemediationPlan? _plan;
    private RemediationRecoveryRecord? _selectedRecovery;
    private Task<RemediationRecoveryRead>? _recoveryRead;
    private string _recoveryReadSummary = "尚未读取恢复记录";

    public SecurityActionsViewModel(Action<string> status, Action<bool>? setBusy = null, RemediationService? service = null)
    {
        _service = service ?? new RemediationService(); _status = status; _setBusy = setBusy;
        PreviewIpCommand = new RelayCommand(() => _ = PreviewIpAsync(), () => !IsBusy);
        PreviewStopServiceCommand = new RelayCommand(() => _ = PreviewServiceAsync(false), () => !IsBusy);
        PreviewRestartServiceCommand = new RelayCommand(() => _ = PreviewServiceAsync(true), () => !IsBusy);
        PreviewFrpCommand = new RelayCommand(() => _ = PreviewFrpAsync(), () => !IsBusy);
        ExecuteCommand = new RelayCommand(() => _ = ExecuteAsync(), () => !IsBusy && _plan?.CanExecute == true);
        PreviewRecoveryCommand = new RelayCommand(() => _ = PreviewRecoveryAsync(), () => !IsBusy && SelectedRecovery?.CanRecover == true);
        RefreshCommand = new RelayCommand(Refresh, () => !IsBusy);
        ElevateCommand = new RelayCommand(RequestElevation, () => !IsBusy && !_service.IsAdministrator);
        Refresh();
    }
    public ObservableCollection<RemediationRecoveryRecord> Recoveries { get; } = [];
    public RelayCommand PreviewIpCommand { get; }
    public RelayCommand PreviewStopServiceCommand { get; }
    public RelayCommand PreviewRestartServiceCommand { get; }
    public RelayCommand PreviewFrpCommand { get; }
    public RelayCommand ExecuteCommand { get; }
    public RelayCommand PreviewRecoveryCommand { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand ElevateCommand { get; }
    public string SourceIp { get => _sourceIp; set { if (Set(ref _sourceIp, value)) InvalidatePlan(); } }
    public string DurationMinutes { get => _durationMinutes; set { if (Set(ref _durationMinutes, value)) InvalidatePlan(); } }
    public string ManagementSources { get => _managementSources; set { if (Set(ref _managementSources, value)) InvalidatePlan(); } }
    public string ServiceName { get => _serviceName; set { if (Set(ref _serviceName, value)) InvalidatePlan(); } }
    public string FrpConfigPath { get => _frpConfigPath; set { if (Set(ref _frpConfigPath, value)) InvalidatePlan(); } }
    public string FrpProcessId { get => _frpProcessId; set { if (Set(ref _frpProcessId, value)) InvalidatePlan(); } }
    public string TunnelName { get => _tunnelName; set { if (Set(ref _tunnelName, value)) InvalidatePlan(); } }
    public RemediationRecoveryRecord? SelectedRecovery { get => _selectedRecovery; set { if (Set(ref _selectedRecovery, value)) { InvalidatePlan(); NotifyCommands(); } } }
    public bool IsBusy { get => _isBusy; private set { if (Set(ref _isBusy, value)) NotifyCommands(); } }
    public bool InputsEnabled => !IsBusy;
    public string PrivilegeText => _service.IsAdministrator ? "管理员模式：仍需先预览，再由用户确认执行" : "普通模式：可预览；执行前需用户主动按需提权并重新预览";
    public string PreviewText => _plan?.PreviewText ?? "尚无可执行预览。输入改变后需重新预览；预览5分钟后失效，每份仅可执行一次。";
    public string ExecuteText => _plan?.IsRecovery == true ? "确认并执行恢复…" : "确认并执行预览操作…";
    public string ResultText { get => _resultText; private set => Set(ref _resultText, value); }
    public string RecoveryReadSummary { get => _recoveryReadSummary; private set => Set(ref _recoveryReadSummary, value); }
    private void InvalidatePlan() { _plan = null; OnPropertyChanged(nameof(PreviewText)); OnPropertyChanged(nameof(ExecuteText)); NotifyCommands(); }
    private void ShowPlan(RemediationPlan plan) { _plan = plan; OnPropertyChanged(nameof(PreviewText)); OnPropertyChanged(nameof(ExecuteText)); NotifyCommands(); ResultText = plan.CanExecute ? "只读预览完成。请核对目标、影响和证据，然后点击确认执行。" : "当前不能执行，请查看预览中的拒绝或不支持原因。"; }
    private void NotifyCommands()
    {
        OnPropertyChanged(nameof(InputsEnabled));
        foreach (var command in new[] { PreviewIpCommand, PreviewStopServiceCommand, PreviewRestartServiceCommand, PreviewFrpCommand, ExecuteCommand, PreviewRecoveryCommand, RefreshCommand, ElevateCommand }) command?.RaiseCanExecuteChanged();
    }
    private Task PreviewIpAsync() => RunAsync(async ct =>
    {
        InvalidatePlan();
        if (!int.TryParse(DurationMinutes, out var minutes) || minutes is < 1 or > 1440) { ResultText = "期限只能是1至1440分钟的整数"; return; }
        var management = ManagementSources.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToArray();
        ShowPlan(await _service.PreviewIpBlockAsync(SourceIp, TimeSpan.FromMinutes(minutes), management, ct));
    });
    private Task PreviewServiceAsync(bool restart) => RunAsync(async ct => { InvalidatePlan(); ShowPlan(await _service.PreviewServiceAsync(ServiceName, restart, ct)); });
    private Task PreviewFrpAsync() => RunAsync(async ct =>
    {
        InvalidatePlan();
        if (!int.TryParse(FrpProcessId, out var pid) || pid <= 0) { ResultText = "请输入准确的frpc进程PID；未知实例不支持自动处置"; return; }
        ShowPlan(await _service.PreviewFrpAsync(FrpConfigPath, pid, TunnelName, ct));
    });
    private Task PreviewRecoveryAsync() => RunAsync(async ct =>
    {
        var record = SelectedRecovery; InvalidatePlan();
        if (record is not null) ShowPlan(await _service.PreviewRecoveryAsync(record, ct));
    });
    private async Task ExecuteAsync()
    {
        var plan = _plan; if (_disposed || IsBusy || plan?.CanExecute != true || !MutationGuard.CanWrite(this)) return;
        // Default is Cancel. This is the only call site that can authorize a mutation.
        if (MessageBox.Show(plan.PreviewText + "\n\n是否按以上预览执行？执行时还会复核；证据变化即拒绝。", "手动处置确认", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK
            || _disposed || IsBusy || !ReferenceEquals(plan, _plan) || !MutationGuard.CanWrite(this)) return;
        await RunAsync(async ct =>
        {
            InvalidatePlan();
            var result = plan.IsRecovery ? await _service.ExecuteRecoveryAsync(plan, true, ct) : await _service.ExecuteAsync(plan, true, ct);
            ResultText = result.Message + (result.RecordId is null ? "" : $"\n记录：{result.RecordId}");
            _status(ResultText); await LoadRecoveriesAsync(ct);
        }, writesSystem: true);
    }
    private async Task RunAsync(Func<CancellationToken, Task> work, bool writesSystem = false)
    {
        if (_disposed || IsBusy || (writesSystem && !MutationGuard.CanWrite(this))) return;
        IsBusy = true;
        try
        {
            if (writesSystem) _setBusy?.Invoke(true);
            await work(_lifetime.Token);
        }
        catch (OperationCanceledException) { if (!_disposed) ResultText = "操作已取消；如执行已经开始，请检查恢复记录。"; }
        catch { if (!_disposed) ResultText = "无法完成证据采集或读取恢复记录；未确认成功，请重新预览。"; }
        finally
        {
            try { if (writesSystem) _setBusy?.Invoke(false); }
            finally { IsBusy = false; }
        }
    }
    public void Refresh() => _ = RunAsync(async ct => { InvalidatePlan(); await LoadRecoveriesAsync(ct); });
    private async Task LoadRecoveriesAsync(CancellationToken cancellationToken)
    {
        // Keep slow or unavailable storage off the dispatcher. A timed-out read is quarantined,
        // so repeated navigation/refresh cannot accumulate blocked worker threads.
        _recoveryRead ??= Task.Run(_service.LoadRecoveryReport);
        try
        {
            var records = await _recoveryRead.WaitAsync(TimeSpan.FromSeconds(8), cancellationToken);
            _recoveryRead = null;
            if (_disposed) return;
            Recoveries.Clear(); foreach (var record in records.Records) Recoveries.Add(record); SelectedRecovery = null;
            RecoveryReadSummary = records.Summary;
        }
        catch (TimeoutException) { ResultText = "恢复记录读取超时；保留上次结果，后台读取结束前不会重复启动。可继续切换页面。"; }
        catch (OperationCanceledException) { throw; }
        catch { _recoveryRead = null; ResultText = "恢复记录无法读取或完整性检查失败；保留上次结果，请保留原记录并核实当前系统状态。"; }
    }
    private void RequestElevation()
    {
        if (_service.IsAdministrator || _disposed || IsBusy || !MutationGuard.CanWrite(this)) return;
        if (MessageBox.Show("由Windows显示UAC并打开管理员窗口；不会自动执行任何处置。请在新窗口重新输入并预览。", "按需提权", MessageBoxButton.OKCancel, MessageBoxImage.Information, MessageBoxResult.Cancel) != MessageBoxResult.OK
            || _disposed || IsBusy || !MutationGuard.CanWrite(this)) return;
        try
        {
            var executable = Environment.ProcessPath;
            if (string.IsNullOrEmpty(executable) || !string.Equals(System.IO.Path.GetFileNameWithoutExtension(executable), "WinKit", StringComparison.OrdinalIgnoreCase)) { ResultText = "当前启动方式不支持按需提权，请从WinKit应用本身以管理员身份打开。"; return; }
            Process.Start(new ProcessStartInfo(executable) { UseShellExecute = true, Verb = "runas" });
            ResultText = "已请求新的管理员窗口；当前窗口不会自动执行或关闭。";
        }
        catch { ResultText = "用户取消提权或无法打开管理员窗口。"; }
    }
    public void Dispose() { if (_disposed) return; _disposed = true; _lifetime.Cancel(); }
}
