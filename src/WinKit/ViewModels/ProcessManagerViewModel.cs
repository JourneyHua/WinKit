using System.Collections.ObjectModel;
using System.Windows;
using WinKit.Core;
using WinKit.Services;

namespace WinKit.ViewModels;

public sealed class ProcessManagerViewModel : ObservableObject, IModule
{
    private readonly ProcessService _service = new();
    private readonly Action<string> _status;
    private readonly Action<bool>? _setBusy;
    private readonly List<ProcessItem> _all = new();
    private readonly Func<MonitoringSnapshot?>? _snapshotSource;
    private MonitoringSnapshot? _snapshot;
    private string _monitoringSummary = "监测尚未采集；未知指标不代表正常。";

    private bool _isBusy;
    private string _filter = "";
    private string _summary = "";
    private string _errorText = "";
    private ProcessItem? _selectedItem;

    public ProcessManagerViewModel(Action<string> status, Action<bool>? setBusy = null,
        Func<MonitoringSnapshot?>? snapshotSource = null)
    {
        _status = status;
        _setBusy = setBusy;
        _snapshotSource = snapshotSource;
        Items = new ObservableCollection<ProcessItem>();

        RefreshCommand = new RelayCommand(() => _ = RefreshAsync(), () => !IsBusy);
        KillCommand = new RelayCommand(p => _ = KillAsync(p as ProcessItem, wholeTree: false),
            p => !IsBusy && p is ProcessItem);
        KillTreeCommand = new RelayCommand(p => _ = KillAsync(p as ProcessItem, wholeTree: true),
            p => !IsBusy && p is ProcessItem);
        OpenLocationCommand = new RelayCommand(p => OpenLocation(p as ProcessItem));
        CopyCommand = new RelayCommand(p => Copy(p as ProcessItem));
    }

    private ObservableCollection<ProcessItem> _items = [];
    public ObservableCollection<ProcessItem> Items { get => _items; private set => Set(ref _items, value); }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand KillCommand { get; }
    public RelayCommand KillTreeCommand { get; }
    public RelayCommand OpenLocationCommand { get; }
    public RelayCommand CopyCommand { get; }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(ShowEmptyState));
                RefreshCommand.RaiseCanExecuteChanged();
                KillCommand.RaiseCanExecuteChanged();
                KillTreeCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>按名字、描述、公司、路径或 PID 筛选；改一次就地重筛，不重新枚举进程。</summary>
    public string Filter
    {
        get => _filter;
        set
        {
            if (Set(ref _filter, value)) ApplyFilter();
        }
    }

    public string SummaryText
    {
        get => _summary;
        private set => Set(ref _summary, value);
    }

    public string MonitoringSummaryText
    {
        get => _monitoringSummary;
        private set => Set(ref _monitoringSummary, value);
    }

    public ProcessItem? SelectedItem
    {
        get => _selectedItem;
        set => Set(ref _selectedItem, value);
    }

    public string ErrorText
    {
        get => _errorText;
        private set
        {
            if (Set(ref _errorText, value)) OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(_errorText);

    public bool ShowEmptyState => !IsBusy && Items.Count == 0;
    public string EmptyStateText => _all.Count == 0
        ? "还没有进程数据。\n点「刷新」枚举一次；显示句柄计数、工作集和私有提交量。不可读字段会单独标注。"
        : "没有符合筛选条件的进程。\n请调整或清空筛选条件，已有进程数据会立即重新显示。";

    public void SetError(string? message) => ErrorText = message ?? "";

    public void Refresh() => _ = RefreshAsync();

    /// <summary>Apply the shared monitor on the UI thread. Existing rows keep their enumerated metrics and selection.</summary>
    public void ApplySnapshot(MonitoringSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _snapshot = snapshot;
        UpdateMonitoringAnnotations();
    }

    private void UpdateMonitoringAnnotations()
    {
        ApplyMonitoringAnnotations(_all, _snapshot);
        var state = _snapshot?.Collectors.FirstOrDefault(c => c.Source == "Processes");
        MonitoringSummaryText = _snapshot is null ? "监测尚未采集；未知指标不代表正常。"
            : !_snapshot.IsMonitoringEnabled ? "持续监测已关闭；进程指标仍来自手动枚举。"
            : state?.LastSuccessfulAt is not DateTimeOffset collected ? "进程监测尚无成功采样；无法判断异常。"
            : $"进程监测{(state.IsStale ? "已过期" : "采样")} {collected.ToLocalTime():HH:mm:ss} · 按 PID 与启动时间关联；未见告警不代表健康。";
    }

    internal static void ApplyMonitoringAnnotations(IEnumerable<ProcessItem> items, MonitoringSnapshot? snapshot)
    {
        var state = snapshot?.Collectors.FirstOrDefault(c => c.Source == "Processes");
        var samples = (snapshot?.Processes ?? Array.Empty<MonitoringProcessSample>())
            .Where(p => p.StartTimeUtcTicks is > 0)
            .GroupBy(p => (p.ProcessId, p.StartTimeUtcTicks))
            .ToDictionary(g => g.Key, g => g.First());
        var alerts = (snapshot?.Alerts ?? Array.Empty<AnomalyAlert>())
            .Where(a => a.Source == "Processes" && a.ProcessId.HasValue && a.ProcessStartTimeUtcTicks is > 0)
            .GroupBy(a => (a.ProcessId!.Value, a.ProcessStartTimeUtcTicks))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(a => a.Severity).ThenBy(a => a.Id, StringComparer.Ordinal).ToArray());
        foreach (var item in items)
        {
            if (snapshot is null)
            {
                item.SetMonitoringAnnotation(new("尚未采集监测", "监测数据尚不可用；未知值不代表正常。"));
                continue;
            }
            if (!snapshot.IsMonitoringEnabled)
            {
                item.SetMonitoringAnnotation(new("持续监测已关闭", "未执行当前异常判断；手动枚举指标不等同持续监测。", IsStale: true));
                continue;
            }
            var sourceUncollected = state?.LastSuccessfulAt is null;
            var sourceStale = sourceUncollected || state!.IsStale;
            var prefix = sourceUncollected ? "监测尚未采集 · " : sourceStale ? "监测已过期 · " : "";
            if (item.StartTimeUtcTicks is not > 0)
            {
                item.SetMonitoringAnnotation(new(prefix + "启动身份未知，未关联",
                    "无法读取当前行的启动时间；仅 PID 相同不足以关联告警，避免 PID 复用误标。", IsStale: sourceStale));
                continue;
            }
            var identity = (item.Pid, item.StartTimeUtcTicks);
            samples.TryGetValue(identity, out var sample);
            var matched = alerts.GetValueOrDefault(identity) ?? Array.Empty<AnomalyAlert>();
            var stale = sourceStale || sample is null || matched.Any(a => a.IsStale);
            var identityText = $"PID={item.Pid}; start={item.StartTimeUtcTicks}; 最近成功采样={state?.LastSuccessfulAt:O}";
            if (matched.Length > 0)
            {
                var detail = identityText + "\n" + string.Join("\n\n", matched.Select(a =>
                    $"{a.SeverityText} · {a.Title}{(a.IsStale ? "（保留的过期告警）" : "")}{(a.IsMuted ? "（通知已静音）" : "")}\n{a.Detail}\n首次 {a.FirstSeen:O} · 最近 {a.LastSeen:O}\n{string.Join("\n", a.Evidence)}"));
                if (stale) detail = "过期或缺少当前样本，仅保留既有证据；不能据此判断当前状态。\n" + detail;
                var text = (stale ? "过期告警 · " : "") + string.Join("；", matched.Select(a => $"{a.SeverityText} · {a.Title}：{a.Detail}"));
                item.SetMonitoringAnnotation(new(text, detail, true, matched.Any(a => a.Severity == AnomalySeverity.Critical), stale));
            }
            else if (sample is null)
                item.SetMonitoringAnnotation(new(prefix + "本进程身份尚无监测样本",
                    identityText + "\n没有 PID 与启动时间均相同的样本；同 PID 的旧实例告警不会关联到本行。", IsStale: sourceStale));
            else if (sourceStale)
                item.SetMonitoringAnnotation(new(prefix + "无法判断当前异常", identityText + "\n" + state?.Error, IsStale: true));
            else if (sample.HandleCount is null or < 0 || sample.CommitBytes is null or < 0
                     || sample.ThreadCount is null or < 0 || sample.WorkingSetBytes is null or < 0)
                item.SetMonitoringAnnotation(new("监测指标不全，无法完整判断", identityText + "\n部分计数不可读；未知值未按零或正常处理。"));
            else
                item.SetMonitoringAnnotation(new("本次未见规则告警", identityText + "\n本次未触发已配置规则；不代表进程健康，白名单和静音配置请在诊断页查看。"));
        }
    }

    private async Task RefreshAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            await LoadProcessesAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    // 调用方持有 busy；结束后的复查沿用同一次操作，不能从刷新入口重新进入。
    private async Task LoadProcessesAsync()
    {
        try
        {
            _status("正在枚举进程…");
            var (items, error) = await Task.Run(() => _service.Load());

            _all.Clear();
            _all.AddRange(items);
            try
            {
                if (_snapshotSource is not null) _snapshot = _snapshotSource();
                UpdateMonitoringAnnotations();
            }
            catch (Exception ex)
            {
                _snapshot = null;
                UpdateMonitoringAnnotations();
                MonitoringSummaryText = $"监测快照不可用（{ex.GetType().Name}）；无法判断异常。";
            }

            ErrorText = error ?? "";
            ApplyFilter();

            _status($"进程：{items.Count} 个");
        }
        catch (Exception ex)
        {
            SetError($"枚举进程失败：{ex.Message}");
            _status("枚举进程失败");
        }
    }

    private void ApplyFilter()
    {
        var selected = SelectedItem;
        var filtered = new ObservableCollection<ProcessItem>(_all.Where(item => item.Matches(_filter)));
        Items = filtered;
        SelectedItem = selected is not null && filtered.Contains(selected) ? selected : null;
        OnPropertyChanged(nameof(EmptyStateText));

        SummaryText = _all.Count == 0
            ? "还没有枚举进程"
            : string.IsNullOrWhiteSpace(_filter)
                ? ProcessService.Summarize(_all)
                : $"筛选出 {Items.Count} 个进程（共 {_all.Count} 个）";

        OnPropertyChanged(nameof(ShowEmptyState));
    }

    private async Task KillAsync(ProcessItem? item, bool wholeTree)
    {
        if (!MutationGuard.CanWrite(this) || IsBusy || item is null) return;
        IsBusy = true;
        var mutationBusy = false;

        try
        {
            var what = wholeTree ? "该进程及其所有子进程" : "仅该进程，不包含子进程";
            var confirm = MessageBox.Show(
                $"结束「{item.Name}」（PID {item.Pid}）？\n\n会结束{what}。\n未保存的数据可能丢失，可能导致应用退出、桌面或服务中断。此操作不可撤销。",
                wholeTree ? "结束进程树" : "结束进程",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Warning,
                MessageBoxResult.Cancel);

            if (confirm != MessageBoxResult.OK || !MutationGuard.CanWrite(this)) return;

            mutationBusy = true;
            _setBusy?.Invoke(true);
            SetError("");
            _status($"正在结束「{item.Name}」（PID {item.Pid}）…");
            var (ok, message) = await Task.Run(() => _service.Kill(item, wholeTree));
            _status(message);
            if (ok)
            {
                await LoadProcessesAsync();
            }
            else
            {
                SetError(message);
            }
        }
        catch (Exception ex)
        {
            SetError($"结束进程失败：{ex.Message}");
            _status("结束进程失败");
        }
        finally
        {
            IsBusy = false;
            if (mutationBusy) _setBusy?.Invoke(false);
        }
    }

    private void OpenLocation(ProcessItem? item)
    {
        if (item is null) return;

        if (string.IsNullOrEmpty(item.ExecutablePath))
        {
            SetError($"读不到「{item.Name}」的映像路径（多半是受保护的系统进程），无法定位");
            return;
        }

        if (!Native.RevealInExplorer(item.ExecutablePath))
            SetError($"定位失败：{item.ExecutablePath} 可能已被移动或删除");
    }

    private void Copy(ProcessItem? item)
    {
        if (item is null) return;

        var text = $"""
            {item.Name}（PID {item.Pid}）
            描述：{item.Description}
            公司：{item.Company}
            路径：{item.ExecutablePath}
            内存：{item.MemoryText} · 私有提交量：{item.CommitText} · 句柄：{item.HandleCountText} · 线程：{item.ThreadCountText}
            指标状态：{item.MetricsStatusText}
            监测：{item.MonitoringText}
            监测证据：{item.MonitoringDetailText}
            启动时间：{item.StartTimeText}
            """;

        try
        {
            Clipboard.SetText(text);
            _status("已复制进程信息");
        }
        catch (Exception ex)
        {
            SetError("复制失败：" + ex.Message);
        }
    }
}
