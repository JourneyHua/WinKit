using System.IO;
using System.Text.Json;
using System.Windows;
using WinKit.Core;
using WinKit.Services;

namespace WinKit.ViewModels;

/// <summary>One resident read-only monitor shared by the overview and the diagnostics page.</summary>
public sealed class DiagnosticsViewModel : ObservableObject, IModule, IDisposable
{
    private readonly Action<string> _status;
    private readonly Action<string>? _navigate;
    private readonly bool _persist;
    private readonly MonitoringSettingsStore _store;
    private readonly string? _historyDirectory;
    private readonly CancellationTokenSource _lifetime = new();
    private MonitorService? _monitor;
    private Task? _initialization;
    private Task<MonitoringSnapshot?>? _refreshTask;
    private bool _initializing;
    private MonitoringSnapshot _snapshot = new();
    private MonitoringSettings _settings = new();
    private string _settingsJson = "";
    private string _message = "";
    private string _errorText = "";
    private string _filter = "";
    private string _historyUsage = "尚未读取历史";
    private IReadOnlyList<DiagnosticHistoryEvent> _historyAlerts = Array.Empty<DiagnosticHistoryEvent>();
    private AnomalyAlert? _selectedAlert;
    private NetworkConnectionItem? _selectedConnection;
    private IReadOnlyList<DiagnosticIssue> _allPriorityIssues = Array.Empty<DiagnosticIssue>();
    private IReadOnlyList<DiagnosticIssue> _priorityIssues = Array.Empty<DiagnosticIssue>();
    private int _selectedTabIndex;
    private bool _working;
    private bool _disposed;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };

    public DiagnosticsViewModel(Action<string> status, Action<string>? navigate = null, bool persist = true, string? storageDirectory = null)
    {
        _status = status; _navigate = navigate; _persist = persist;
        _store = new MonitoringSettingsStore(storageDirectory);
        _historyDirectory = storageDirectory is null ? null : Path.Combine(storageDirectory, "History");
        _settingsJson = JsonSerializer.Serialize(_settings, JsonOptions);
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync(), () => !IsWorking);
        SaveSettingsCommand = new RelayCommand(() => _ = SaveAsync(), () => !IsWorking);
        LowProfileCommand = new RelayCommand(() => SetProfile(15, 60));
        StandardProfileCommand = new RelayCommand(() => SetProfile(5, 30));
        DetailedProfileCommand = new RelayCommand(() => SetProfile(2, 15));
        LoadHistoryCommand = new RelayCommand(() => _ = LoadHistoryAsync(), () => !IsWorking);
        ClearHistoryCommand = new RelayCommand(() => _ = ClearHistoryAsync(), () => !IsWorking);
        ExportHistoryCommand = new RelayCommand(() => _ = ExportAsync(), () => !IsWorking);
        MuteAlertCommand = new RelayCommand(MuteSelected, () => SelectedAlert is not null);
        AllowProcessCommand = new RelayCommand(AllowSelectedProcess, () => SelectedAlert?.ProcessId is not null);
        AllowSourceCommand = new RelayCommand(AllowSelectedSource, () => SelectedConnection is not null);
        OpenProcessesCommand = new RelayCommand(() => _navigate?.Invoke("processes"));
        OpenActionsCommand = new RelayCommand(() => _navigate?.Invoke("securityactions"));
        OpenDiagnosticsCommand = new RelayCommand(() => _navigate?.Invoke("diagnostics"));
        OpenIssueCommand = new RelayCommand(parameter => OpenIssue(parameter as DiagnosticIssue), parameter => !_disposed && parameter is DiagnosticIssue);
    }

    public event Action<MonitoringSnapshot>? SnapshotUpdated;
    public event Action<AnomalyAlert>? NotificationRaised;
    public MonitoringSnapshot Snapshot { get => _snapshot; private set => Set(ref _snapshot, value); }
    public IReadOnlyList<AnomalyAlert> Alerts => Snapshot.Alerts.OrderByDescending(a => a.Severity).ThenByDescending(a => a.LastSeen).ToArray();
    public IReadOnlyList<NetworkConnectionItem> Connections => (Snapshot.Exposure?.Connections ?? Array.Empty<NetworkConnectionItem>())
        .Where(c => string.IsNullOrWhiteSpace(Filter) || $"{c.Protocol} {c.LocalAddress}:{c.LocalPort} {c.RemoteAddress}:{c.RemotePort} {c.ProcessId} {c.ProcessName}".Contains(Filter, StringComparison.OrdinalIgnoreCase)).ToArray();
    public IReadOnlyList<LoginEventItem> LoginEvents => Snapshot.Exposure?.LoginEvents ?? Array.Empty<LoginEventItem>();
    public IReadOnlyList<FrpTunnelItem> Tunnels => Snapshot.Exposure?.Tunnels ?? Array.Empty<FrpTunnelItem>();
    public IReadOnlyList<string> ExposureIssues => Snapshot.Exposure is { } exposure
        ? exposure.Issues.Concat(ExposureSources.All.SelectMany(s => exposure.StateFor(s).Notes)).Distinct(StringComparer.Ordinal).ToArray() : [];
    public IReadOnlyList<DiagnosticCollectionState> CollectionStates => Snapshot.Collectors
        .Concat(ExposureSources.All.Where(source => !Snapshot.Collectors.Any(c => c.Source == source))
            .Select(source => Snapshot.StateFor(source) ?? new MonitoringCollectionState { Source = source }))
        .Select(c => new DiagnosticCollectionState(c.Source, c.IsStale, c.TimedOut,
            c.LastSuccessfulAt?.ToLocalTime().ToString("HH:mm:ss") ?? "尚无", c.Error)).ToArray();
    public string NetworkStatus => DescribeSource(ExposureSources.Network, "网络证据");
    public string LoginStatus => DescribeSource(ExposureSources.Logins, "登录证据");
    public string FrpStatus => DescribeSource(ExposureSources.Frp, "frp 证据");
    private string DescribeSource(string source, string name)
    {
        var state = Snapshot.StateFor(source);
        var last = state?.LastSuccessfulAt?.ToLocalTime().ToString("MM-dd HH:mm:ss") ?? "尚无成功采集";
        return $"{name}：{(state is { IsStale: false } ? "采集成功" : "过期 / 不完整，不能确认异常已解除")} · 最近成功采集 {last}";
    }
    public IReadOnlyList<DiagnosticHistoryEvent> HistoryAlerts { get => _historyAlerts; private set => Set(ref _historyAlerts, value); }
    public string HistoryUsage { get => _historyUsage; private set => Set(ref _historyUsage, value); }
    public string Message { get => _message; private set => Set(ref _message, value); }
    public string SnapshotMessage => string.IsNullOrEmpty(Snapshot.HistoryIssue)
        ? "监听不等于公网可达；登录与资源增长的时间关联不代表因果。来源可能被 frp 代理隐藏。" : Snapshot.HistoryIssue;
    public string ErrorText { get => _errorText; private set { if (Set(ref _errorText, value)) OnPropertyChanged(nameof(HasError)); } }
    public bool HasError => !string.IsNullOrEmpty(ErrorText);
    public void SetError(string? message) => ErrorText = message ?? "";
    public string Filter { get => _filter; set { if (Set(ref _filter, value)) OnPropertyChanged(nameof(Connections)); } }
    public string SettingsJson { get => _settingsJson; set => Set(ref _settingsJson, value); }
    public bool IsWorking { get => _working; private set { if (!Set(ref _working, value)) return; OnPropertyChanged(nameof(IsRefreshing)); RefreshCommand.RaiseCanExecuteChanged(); SaveSettingsCommand.RaiseCanExecuteChanged(); LoadHistoryCommand.RaiseCanExecuteChanged(); ClearHistoryCommand.RaiseCanExecuteChanged(); ExportHistoryCommand.RaiseCanExecuteChanged(); } }
    // Resident collectors can remain running after their bounded request times out; only foreground work owns this UI lock.
    public bool IsRefreshing => IsWorking || _initializing;
    public AnomalyAlert? SelectedAlert { get => _selectedAlert; set { if (!Set(ref _selectedAlert, value)) return; OnPropertyChanged(nameof(SelectedEvidence)); OnPropertyChanged(nameof(SelectedGuidance)); MuteAlertCommand.RaiseCanExecuteChanged(); AllowProcessCommand.RaiseCanExecuteChanged(); } }
    public DiagnosticIssue? SelectedGuidance => SelectedAlert is { } alert ? DiagnosticGuidance.ForAlert(alert) : null;
    public int SelectedTabIndex { get => _selectedTabIndex; set => Set(ref _selectedTabIndex, value); }
    public NetworkConnectionItem? SelectedConnection { get => _selectedConnection; set { if (Set(ref _selectedConnection, value)) AllowSourceCommand.RaiseCanExecuteChanged(); } }
    public string SelectedEvidence => SelectedAlert is null ? "选择告警查看原始采集证据与时间。" : $"{SelectedAlert.Title}\n首次 {SelectedAlert.FirstSeen.ToLocalTime():yyyy-MM-dd HH:mm:ss} · 最近 {SelectedAlert.LastSeen.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n{SelectedAlert.Detail}\n" + string.Join("\n", SelectedAlert.Evidence);
    public IReadOnlyList<DiagnosticIssue> PriorityIssues => _priorityIssues;
    public IReadOnlyList<DiagnosticIssue> AllPriorityIssues => _allPriorityIssues;
    public bool HasPriorityIssues => AllPriorityIssues.Count > 0;
    private bool MonitoringEnabled => _settings.Enabled && Snapshot.IsMonitoringEnabled;
    private int ActiveWarningCount => AllPriorityIssues.Sum(issue => issue.Count);
    private int MutedWarningCount => Snapshot.Alerts.Count(a => (a.Severity is AnomalySeverity.Warning or AnomalySeverity.Critical) && IsMutedBySettings(a));
    private int CoverageGapCount => Snapshot.Alerts.Count(a => DiagnosticGuidance.RuleIdFor(a) == "coverage");
    private int UnavailableSourceCount => CollectionStates.Count(c => c.IsStale);
    private bool IncompleteCoverage => UnavailableSourceCount > 0 || CoverageGapCount > 0 || Snapshot.Alerts.Any(a => a.IsStale);
    public string HomeStatusTitle => !MonitoringEnabled ? "持续监测已关闭"
        : Snapshot.Collectors.Count == 0 ? "正在初始化监测"
        : HasPriorityIssues ? $"有 {AllPriorityIssues.Count} 类异常需要关注"
        : IncompleteCoverage ? "监测覆盖尚不完整"
        : MutedWarningCount > 0 ? "当前无未静音的警告"
        : "已采集项目暂未发现警告";
    public string HomeStatusDetail => !MonitoringEnabled ? "可在异常与端口的阈值与记录设置中开启；关闭期间无法判断新的异常。"
        : Snapshot.Collectors.Count == 0 ? "正在等待首次采集结果，尚不能判断系统状态。"
        : HasPriorityIssues ? $"共 {ActiveWarningCount} 项未静音警告，已按规则合并；先核对原因与证据，再选择下一步。" + (MutedWarningCount > 0 ? $"另有 {MutedWarningCount} 项警告已静音。" : "")
        : (IncompleteCoverage ? "部分来源不可用、证据过期或存在覆盖缺口，未读取的数据保持未知。" : "结论仅限当前已读取的数据，信息观察可在异常与端口中查看。")
            + (MutedWarningCount > 0 ? $"另有 {MutedWarningCount} 项警告已静音，原始证据仍保留。" : "");
    public string MonitoringNotice => !MonitoringEnabled ? "监测已关闭 · 当前状态未知"
        : Snapshot.Collectors.Count == 0 ? "等待首次采集 · 状态尚未知"
        : UnavailableSourceCount > 0 ? $"{UnavailableSourceCount} 个采集源不可用/过期 · 保留最近证据"
        : Snapshot.Alerts.Any(a => a.IsStale) ? "部分证据已过期 · 当前状态待重新确认"
        : CoverageGapCount > 0 ? $"{CoverageGapCount} 项采集覆盖缺口 · 最近更新 {Snapshot.CapturedAt.ToLocalTime():HH:mm:ss}"
        : $"只读监测 · 最近更新 {Snapshot.CapturedAt.ToLocalTime():HH:mm:ss}";
    public string Summary => !MonitoringEnabled ? "持续监测已关闭" : Snapshot.Collectors.Count == 0 ? "正在初始化监测…"
        : $"{ActiveWarningCount} 项未静音警告（{AllPriorityIssues.Count} 类） · {Snapshot.Alerts.Count(a => a.Severity == AnomalySeverity.Information)} 条信息观察 · {UnavailableSourceCount} 个采集源不可用/过期";
    public string CommitHeadroom => Snapshot.System?.CommitAvailableBytes is long n ? $"系统提交余量 {ThisPcService.FormatSize(n)}" : "系统提交余量尚不可用";
    public RelayCommand RefreshCommand { get; }
    public RelayCommand SaveSettingsCommand { get; }
    public RelayCommand LowProfileCommand { get; }
    public RelayCommand StandardProfileCommand { get; }
    public RelayCommand DetailedProfileCommand { get; }
    public RelayCommand LoadHistoryCommand { get; }
    public RelayCommand ClearHistoryCommand { get; }
    public RelayCommand ExportHistoryCommand { get; }
    public RelayCommand MuteAlertCommand { get; }
    public RelayCommand AllowProcessCommand { get; }
    public RelayCommand AllowSourceCommand { get; }
    public RelayCommand OpenProcessesCommand { get; }
    public RelayCommand OpenActionsCommand { get; }
    public RelayCommand OpenDiagnosticsCommand { get; }
    public RelayCommand OpenIssueCommand { get; }
    private bool IsMutedBySettings(AnomalyAlert alert) => alert.IsMuted || _settings.MuteUntil > DateTimeOffset.UtcNow
        || _settings.MutedRules.Contains(alert.Id, StringComparer.OrdinalIgnoreCase)
        || _settings.MutedRules.Contains(DiagnosticGuidance.RuleIdFor(alert), StringComparer.OrdinalIgnoreCase);

    private void RebuildIssues()
    {
        _allPriorityIssues = MonitoringEnabled
            ? DiagnosticGuidance.Group(Snapshot.Alerts.Select(a => a with { IsMuted = IsMutedBySettings(a) })) : Array.Empty<DiagnosticIssue>();
        _priorityIssues = _allPriorityIssues.Take(3).ToArray();
        foreach (var name in new[] { nameof(PriorityIssues), nameof(AllPriorityIssues), nameof(HasPriorityIssues), nameof(HomeStatusTitle), nameof(HomeStatusDetail), nameof(MonitoringNotice), nameof(Summary) }) OnPropertyChanged(name);
    }

    private void OpenIssue(DiagnosticIssue? issue)
    {
        if (_disposed || issue is null) return;
        if (issue.Alert is { } alert) SelectedAlert = Snapshot.Alerts.FirstOrDefault(a => a.Id == alert.Id) ?? alert;
        // Only known module keys and these two settings pages can be launched. No repair runs here.
        switch (issue.Target)
        {
            case "processes":
            case "clean":
                if (_navigate is null) { Message = "当前无法切换模块，请从侧栏打开对应页面。"; break; }
                _navigate(issue.Target);
                Message = issue.Target == "clean" ? "已打开系统清理，请先扫描并预览后再选择清理。"
                    : "已打开进程管理，请核对进程实例及相关计数。";
                break;
            case "windowsdefender://network":
            case "windowsdefender://threatsettings":
                if (Native.OpenPath(issue.Target)) Message = "已打开 Windows 安全中心，请核对当前配置和保护提供程序。";
                else
                {
                    SelectedTabIndex = 0;
                    _navigate?.Invoke("diagnostics");
                    Message = "无法打开 Windows 安全中心；请从开始菜单手动打开并核对防火墙或防病毒状态。采集证据已保留。";
                }
                break;
            case "diagnostics":
                SelectedTabIndex = issue.RuleId switch { "collector.unavailable" or "coverage" => 3, "exposure.listener" => 1, "login.failures" or "login.success-after-failures" or "exposure.frp" => 2, _ => 0 };
                _navigate?.Invoke("diagnostics");
                Message = $"已定位：{issue.Title}。" + (issue.IsStale ? "证据含过期项，请先重新采集确认。" : "请结合原始证据核对实际影响。");
                break;
            default:
                Message = "该建议的目标暂不支持，请查看原始证据后从侧栏选择相应模块。";
                break;
        }
        _status(Message);
    }

    public void Start() { if (!_disposed && _persist) _initialization ??= InitializeAsync(); }
    public void Refresh() => _ = RefreshAsync();
    private async Task InitializeAsync()
    {
        _initializing = true;
        OnPropertyChanged(nameof(IsRefreshing));
        try
        {
            try { _settings = await Task.Run(_store.Load, _lifetime.Token); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { SetError($"监测配置未能读取（{ex.GetType().Name}），本次使用默认阈值；未覆盖原配置。"); }
            if (_disposed) return;
            SettingsJson = JsonSerializer.Serialize(_settings, JsonOptions);
            _monitor = new MonitorService(OnSnapshot, settings: _settings, collector: new MonitoringWindowsCollector(), history: new DiagnosticHistoryStore(_historyDirectory, _settings));
            _monitor.Start();
            RebuildIssues();
        }
        finally { _initializing = false; OnPropertyChanged(nameof(IsRefreshing)); }
    }
    private void OnSnapshot(MonitoringSnapshot snapshot)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (_disposed || dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(new Action(() => ApplySnapshot(snapshot)));
    }
    private void ApplySnapshot(MonitoringSnapshot snapshot)
    {
        if (_disposed || ReferenceEquals(Snapshot, snapshot)) return;
        Snapshot = snapshot;
        RebuildIssues();
        if (SelectedAlert is { } selected) SelectedAlert = snapshot.Alerts.FirstOrDefault(a => a.Id == selected.Id);
        foreach (var name in new[] { nameof(Alerts), nameof(Connections), nameof(LoginEvents), nameof(Tunnels), nameof(ExposureIssues), nameof(CollectionStates), nameof(NetworkStatus), nameof(LoginStatus), nameof(FrpStatus), nameof(Summary), nameof(CommitHeadroom), nameof(IsRefreshing) }) OnPropertyChanged(name);
        OnPropertyChanged(nameof(SnapshotMessage));
        SnapshotUpdated?.Invoke(snapshot);
        foreach (var alert in snapshot.Notifications.Take(3)) NotificationRaised?.Invoke(alert);
    }
    /// <summary>Joins an existing refresh and completes only after the resulting snapshot is applied to the UI.</summary>
    public Task<MonitoringSnapshot?> RefreshAsync()
    {
        if (_refreshTask is { IsCompleted: false }) return _refreshTask;
        if (_disposed || !_persist)
        {
            if (!_disposed) Message = "此会话未启动持续监测，未采集新数据。";
            return Task.FromResult<MonitoringSnapshot?>(null);
        }
        if (IsWorking)
        {
            Message = "监测正在处理其他操作，请完成后重试。";
            return Task.FromResult<MonitoringSnapshot?>(null);
        }
        return _refreshTask = RefreshCoreAsync();
    }
    private async Task<MonitoringSnapshot?> RefreshCoreAsync()
    {
        IsWorking = true;
        try
        {
            _initialization ??= InitializeAsync();
            await _initialization;
            if (_monitor is null || _disposed) return null;
            await _monitor.RefreshAsync(_lifetime.Token);
            if (_disposed) return null;
            // The worker callback is posted to the dispatcher; do not return before its result is visible.
            ApplySnapshot(_monitor.Latest);
            return Snapshot;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex) { Message = $"采集未完成：{ex.Message}"; return null; }
        finally { IsWorking = false; }
    }
    private async Task SaveAsync()
    {
        if (_disposed || IsWorking) return;
        IsWorking = true;
        SetError(null);
        try
        {
            var parsed = JsonSerializer.Deserialize<MonitoringSettings>(SettingsJson, JsonOptions) ?? throw new InvalidDataException("配置不能为空");
            var normalized = parsed.Normalize();
            if (_persist) await Task.Run(() => _store.Save(normalized), _lifetime.Token);
            _settings = normalized; _monitor?.UpdateSettings(normalized);
            SettingsJson = JsonSerializer.Serialize(normalized, JsonOptions);
            Message = "监测设置已应用；静音只停止通知，仍保留证据。";
            RebuildIssues();
        }
        catch (Exception ex) { SetError($"设置未应用：{ex.Message}"); }
        finally { IsWorking = false; }
    }
    private void SetProfile(int processSeconds, int exposureSeconds)
    {
        try { var draft = JsonSerializer.Deserialize<MonitoringSettings>(SettingsJson, JsonOptions) ?? _settings; SettingsJson = JsonSerializer.Serialize(draft with { SampleIntervalSeconds = processSeconds, ExposureIntervalSeconds = exposureSeconds }, JsonOptions); Message = "采样方案已填入草稿，点击保存后生效。"; }
        catch (JsonException) { Message = "请先修正配置 JSON，再选择采样方案。"; }
    }
    private void MuteSelected() { if (SelectedAlert is { } a) ChangeDraft(s => s with { MutedRules = s.MutedRules.Append(a.Id).Distinct().ToArray() }); }
    private void AllowSelectedProcess()
    {
        var process = Snapshot.Processes.FirstOrDefault(p => p.ProcessId == SelectedAlert?.ProcessId && p.StartTimeUtcTicks == SelectedAlert?.ProcessStartTimeUtcTicks);
        if (process is null || !Path.IsPathFullyQualified(process.ExecutablePath)) { Message = "该进程映像路径不可确认，不能创建白名单。"; return; }
        ChangeDraft(s => s with { WhitelistedProcessPaths = s.WhitelistedProcessPaths.Append(process.ExecutablePath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() });
    }
    private void AllowSelectedSource() { if (SelectedConnection is { RemoteAddress: var address } && System.Net.IPAddress.TryParse(address, out _)) ChangeDraft(s => s with { WhitelistedSourceAddresses = s.WhitelistedSourceAddresses.Append(address).Distinct().ToArray() }); }
    private void ChangeDraft(Func<MonitoringSettings, MonitoringSettings> change)
    {
        try { var draft = (JsonSerializer.Deserialize<MonitoringSettings>(SettingsJson, JsonOptions) ?? _settings).Normalize(); SettingsJson = JsonSerializer.Serialize(change(draft).Normalize(), JsonOptions); Message = "规则已加入草稿，请到设置页检查并保存。"; }
        catch (JsonException) { Message = "配置草稿无效，未修改规则。"; }
    }
    private async Task LoadHistoryAsync()
    {
        if (_monitor is null || IsWorking) return;
        IsWorking = true;
        SetError(null);
        try { var result = await Task.Run(() => (_monitor.History.GetUsage(), _monitor.History.ReadRecentEvents(cancellationToken: _lifetime.Token)), _lifetime.Token); HistoryUsage = $"{ThisPcService.FormatSize(result.Item1.Bytes)} · {result.Item1.Files} 个片段 · " + (result.Item1.Enabled ? "记录已开启" : "记录已关闭"); HistoryAlerts = result.Item2.Events; HistoryUsage += $" · 跳过 {result.Item2.SkippedRecords} 条记录 / {result.Item2.SkippedSegments} 个片段" + (result.Item2.LimitReached ? " · 达到读取预算，仅显示部分结果" : ""); }
        catch (Exception ex) { SetError("历史读取失败：" + ex.Message); }
        finally { IsWorking = false; }
    }
    private async Task ClearHistoryAsync()
    {
        if (_monitor is null || IsWorking) return;
        if (MessageBox.Show(Application.Current.MainWindow, "清除 WinKit 的本地监测历史？此操作无法恢复。", "清除监测历史", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        IsWorking = true;
        SetError(null);
        try { await Task.Run(_monitor.History.Clear, _lifetime.Token); HistoryAlerts = Array.Empty<DiagnosticHistoryEvent>(); HistoryUsage = "监测历史已清除"; }
        catch (Exception ex) { SetError("历史清除失败：" + ex.Message); }
        finally { IsWorking = false; }
    }
    private async Task ExportAsync()
    {
        if (_monitor is null || IsWorking) return;
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "脱敏 JSONL|*.jsonl", FileName = $"WinKit-Monitor-{DateTime.Now:yyyyMMdd-HHmmss}.jsonl", OverwritePrompt = false };
        if (dialog.ShowDialog(Application.Current.MainWindow) != true) return;
        if (File.Exists(dialog.FileName)) { Message = "为保护已有文件，请选择一个新文件名。"; return; }
        IsWorking = true;
        SetError(null);
        try { var r = await Task.Run(() => _monitor.History.ExportRedacted(dialog.FileName, _lifetime.Token)); Message = $"已导出 {r.DetailRecords} 条采样与 {r.AlertRecords} 条告警；跳过 {r.SkippedRecords} 条不可读取记录 / {r.SkippedSegments} 个片段。" + (r.LimitReached ? "达到导出预算，结果不完整。" : "") + "地址、账户、路径和证据正文不会导出。"; }
        catch (Exception ex) { SetError("导出未完成：" + ex.Message); }
        finally { IsWorking = false; }
    }
    public void Dispose() { if (_disposed) return; _disposed = true; _lifetime.Cancel(); _monitor?.Dispose(); }
}

public sealed record DiagnosticCollectionState(string Source, bool IsStale, bool TimedOut, string LastSuccessfulText, string Error);
