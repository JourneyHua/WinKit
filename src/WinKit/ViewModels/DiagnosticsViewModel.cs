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
    private MonitoringSnapshot _snapshot = new();
    private MonitoringSettings _settings = new();
    private string _settingsJson = "";
    private string _message = "尚未采集；采集失败或权限不足会明确显示，不代表没有异常。";
    private string _filter = "";
    private string _historyUsage = "尚未读取历史";
    private IReadOnlyList<AnomalyAlert> _historyAlerts = Array.Empty<AnomalyAlert>();
    private AnomalyAlert? _selectedAlert;
    private NetworkConnectionItem? _selectedConnection;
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
    }

    public event Action<MonitoringSnapshot>? SnapshotUpdated;
    public event Action<AnomalyAlert>? NotificationRaised;
    public MonitoringSnapshot Snapshot { get => _snapshot; private set => Set(ref _snapshot, value); }
    public IReadOnlyList<AnomalyAlert> Alerts => Snapshot.Alerts.OrderByDescending(a => a.Severity).ThenByDescending(a => a.LastSeen).ToArray();
    public IReadOnlyList<NetworkConnectionItem> Connections => (Snapshot.Exposure?.Connections ?? Array.Empty<NetworkConnectionItem>())
        .Where(c => string.IsNullOrWhiteSpace(Filter) || $"{c.Protocol} {c.LocalAddress}:{c.LocalPort} {c.RemoteAddress}:{c.RemotePort} {c.ProcessId} {c.ProcessName}".Contains(Filter, StringComparison.OrdinalIgnoreCase)).ToArray();
    public IReadOnlyList<LoginEventItem> LoginEvents => Snapshot.Exposure?.LoginEvents ?? Array.Empty<LoginEventItem>();
    public IReadOnlyList<FrpTunnelItem> Tunnels => Snapshot.Exposure?.Tunnels ?? Array.Empty<FrpTunnelItem>();
    public IReadOnlyList<string> ExposureIssues => Snapshot.Exposure?.Issues ?? Array.Empty<string>();
    public IReadOnlyList<MonitoringCollectionState> CollectionStates => Snapshot.Collectors
        .Concat(ExposureSources.All.Where(source => !Snapshot.Collectors.Any(c => c.Source == source))
            .Select(source => Snapshot.StateFor(source) ?? new MonitoringCollectionState { Source = source })).ToArray();
    public string NetworkStatus => DescribeSource(ExposureSources.Network, "网络证据");
    public string LoginStatus => DescribeSource(ExposureSources.Logins, "登录证据");
    public string FrpStatus => DescribeSource(ExposureSources.Frp, "frp 证据");
    private string DescribeSource(string source, string name)
    {
        var state = Snapshot.StateFor(source);
        var last = state?.LastSuccessfulAt?.ToLocalTime().ToString("MM-dd HH:mm:ss") ?? "尚无完整成功";
        return $"{name}：{(state is { IsStale: false } ? "完整" : "过期 / 不完整，不能确认异常已解除")} · 最近完整采集 {last}";
    }
    public IReadOnlyList<AnomalyAlert> HistoryAlerts { get => _historyAlerts; private set => Set(ref _historyAlerts, value); }
    public string HistoryUsage { get => _historyUsage; private set => Set(ref _historyUsage, value); }
    public string Message { get => _message; private set => Set(ref _message, value); }
    public string Filter { get => _filter; set { if (Set(ref _filter, value)) OnPropertyChanged(nameof(Connections)); } }
    public string SettingsJson { get => _settingsJson; set => Set(ref _settingsJson, value); }
    public bool IsWorking { get => _working; private set { if (!Set(ref _working, value)) return; RefreshCommand.RaiseCanExecuteChanged(); SaveSettingsCommand.RaiseCanExecuteChanged(); LoadHistoryCommand.RaiseCanExecuteChanged(); ClearHistoryCommand.RaiseCanExecuteChanged(); ExportHistoryCommand.RaiseCanExecuteChanged(); } }
    public AnomalyAlert? SelectedAlert { get => _selectedAlert; set { if (!Set(ref _selectedAlert, value)) return; OnPropertyChanged(nameof(SelectedEvidence)); MuteAlertCommand.RaiseCanExecuteChanged(); AllowProcessCommand.RaiseCanExecuteChanged(); } }
    public NetworkConnectionItem? SelectedConnection { get => _selectedConnection; set { if (Set(ref _selectedConnection, value)) AllowSourceCommand.RaiseCanExecuteChanged(); } }
    public string SelectedEvidence => SelectedAlert is null ? "选择告警查看原始采集证据与时间。" : $"{SelectedAlert.Title}\n首次 {SelectedAlert.FirstSeen:yyyy-MM-dd HH:mm:ss} · 最近 {SelectedAlert.LastSeen:yyyy-MM-dd HH:mm:ss}\n{SelectedAlert.Detail}\n" + string.Join("\n", SelectedAlert.Evidence);
    public string Summary => !_settings.Enabled ? "持续监测已关闭" : Snapshot.Collectors.Count == 0 ? "正在初始化监测…" : $"{Alerts.Count} 项告警 · {CollectionStates.Count(c => c.IsStale)} 个采集源不可用/过期 · 最近更新 {Snapshot.CapturedAt:HH:mm:ss}";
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
    public void Start() { if (!_disposed && _persist) _initialization ??= InitializeAsync(); }
    public void Refresh() => _ = RefreshAsync();
    private async Task InitializeAsync()
    {
        try { _settings = await Task.Run(_store.Load, _lifetime.Token); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { Message = $"监测配置未能读取（{ex.GetType().Name}），本次使用默认阈值；未覆盖原配置。"; }
        if (_disposed) return;
        SettingsJson = JsonSerializer.Serialize(_settings, JsonOptions);
        _monitor = new MonitorService(OnSnapshot, settings: _settings, collector: new MonitoringWindowsCollector(), history: new DiagnosticHistoryStore(_historyDirectory, _settings));
        _monitor.Start();
        OnPropertyChanged(nameof(Summary));
    }
    private void OnSnapshot(MonitoringSnapshot snapshot)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (_disposed || dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(new Action(() =>
        {
            if (_disposed) return;
            Snapshot = snapshot;
            if (SelectedAlert is { } selected) SelectedAlert = snapshot.Alerts.FirstOrDefault(a => a.Id == selected.Id);
            foreach (var name in new[] { nameof(Alerts), nameof(Connections), nameof(LoginEvents), nameof(Tunnels), nameof(ExposureIssues), nameof(CollectionStates), nameof(NetworkStatus), nameof(LoginStatus), nameof(FrpStatus), nameof(Summary), nameof(CommitHeadroom) }) OnPropertyChanged(name);
            Message = string.IsNullOrEmpty(snapshot.HistoryIssue) ? "监听不等于公网可达；登录与资源增长的时间关联不代表因果。来源可能被 frp 代理隐藏。" : snapshot.HistoryIssue;
            SnapshotUpdated?.Invoke(snapshot);
            foreach (var alert in snapshot.Notifications.Take(3)) NotificationRaised?.Invoke(alert);
        }));
    }
    private async Task RefreshAsync()
    {
        if (_disposed || IsWorking || !_persist) return;
        IsWorking = true;
        try { _initialization ??= InitializeAsync(); await _initialization; if (_monitor is not null) await _monitor.RefreshAsync(_lifetime.Token); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Message = $"采集未完成：{ex.Message}"; }
        finally { IsWorking = false; }
    }
    private async Task SaveAsync()
    {
        if (_disposed || IsWorking) return;
        IsWorking = true;
        try
        {
            var parsed = JsonSerializer.Deserialize<MonitoringSettings>(SettingsJson, JsonOptions) ?? throw new InvalidDataException("配置不能为空");
            var normalized = parsed.Normalize();
            if (_persist) await Task.Run(() => _store.Save(normalized), _lifetime.Token);
            _settings = normalized; _monitor?.UpdateSettings(normalized);
            SettingsJson = JsonSerializer.Serialize(normalized, JsonOptions);
            Message = "监测设置已应用；静音只停止通知，仍保留证据。";
            OnPropertyChanged(nameof(Summary));
        }
        catch (Exception ex) { Message = $"设置未应用：{ex.Message}"; }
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
        try { var draft = JsonSerializer.Deserialize<MonitoringSettings>(SettingsJson, JsonOptions) ?? _settings; SettingsJson = JsonSerializer.Serialize(change(draft).Normalize(), JsonOptions); Message = "规则已加入草稿，请到设置页检查并保存。"; }
        catch (JsonException) { Message = "配置草稿无效，未修改规则。"; }
    }
    private async Task LoadHistoryAsync()
    {
        if (_monitor is null || IsWorking) return;
        IsWorking = true;
        try { var result = await Task.Run(() => (_monitor.History.GetUsage(), _monitor.History.ReadRecentAlerts()), _lifetime.Token); HistoryUsage = $"{ThisPcService.FormatSize(result.Item1.Bytes)} · {result.Item1.Files} 个片段 · " + (result.Item1.Enabled ? "记录已开启" : "记录已关闭"); HistoryAlerts = result.Item2; }
        catch (Exception ex) { Message = "历史读取失败：" + ex.Message; }
        finally { IsWorking = false; }
    }
    private async Task ClearHistoryAsync()
    {
        if (_monitor is null || IsWorking) return;
        if (MessageBox.Show("清除 WinKit 的本地监测历史？此操作无法恢复。", "清除监测历史", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        IsWorking = true;
        try { await Task.Run(_monitor.History.Clear, _lifetime.Token); HistoryAlerts = Array.Empty<AnomalyAlert>(); HistoryUsage = "监测历史已清除"; }
        catch (Exception ex) { Message = "历史清除失败：" + ex.Message; }
        finally { IsWorking = false; }
    }
    private async Task ExportAsync()
    {
        if (_monitor is null || IsWorking) return;
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "脱敏 JSONL|*.jsonl", FileName = $"WinKit-Monitor-{DateTime.Now:yyyyMMdd-HHmmss}.jsonl", OverwritePrompt = true };
        if (dialog.ShowDialog() != true) return;
        if (File.Exists(dialog.FileName)) { Message = "为保护已有文件，请选择一个新文件名。"; return; }
        IsWorking = true;
        try { var r = await Task.Run(() => _monitor.History.ExportRedacted(dialog.FileName, _lifetime.Token)); Message = $"已导出 {r.DetailRecords} 条采样与 {r.AlertRecords} 条告警；跳过 {r.SkippedRecords} 条不可读取记录。地址、账户、路径和证据正文不会导出。"; }
        catch (Exception ex) { Message = "导出未完成：" + ex.Message; }
        finally { IsWorking = false; }
    }
    public void Dispose() { if (_disposed) return; _disposed = true; _lifetime.Cancel(); _monitor?.Dispose(); }
}
