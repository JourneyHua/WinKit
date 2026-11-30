using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using WinKit.Core;
using WinKit.Services;

namespace WinKit.ViewModels;

public sealed class OverviewViewModel : ObservableObject, IModule, IDisposable
{
    private readonly Func<CancellationToken, Task<List<OverviewCard>>> _loadOverview;
    private Task? _refreshTask;
    private bool _refreshHasError;
    private readonly Action<string> _status;
    private bool _isLoading;
    private string _summary = "尚未读取系统静态信息";
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;
    public DiagnosticsViewModel? Diagnostics { get; }

    public OverviewViewModel(Action<string> status, DiagnosticsViewModel? diagnostics = null)
        : this(status, diagnostics, new SystemOverviewService().LoadBoundedAsync) { }

    internal OverviewViewModel(Action<string> status, DiagnosticsViewModel? diagnostics,
        Func<CancellationToken, Task<List<OverviewCard>>> loadOverview)
    {
        _status = status;
        _loadOverview = loadOverview;
        Diagnostics = diagnostics;
        Cards = new ObservableCollection<OverviewCard>();
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync(), () => !_disposed && !IsLoading);
        if (Diagnostics is not null) Diagnostics.PropertyChanged += OnDiagnosticsChanged;
        CopyCommand = new RelayCommand(p => Copy(p as OverviewItem));
        OpenSystemInfoCommand = new RelayCommand(() => Open("msinfo32.exe"));
        OpenTaskManagerCommand = new RelayCommand(() => Open("taskmgr.exe"));
        OpenAboutCommand = new RelayCommand(() => Open("ms-settings:about"));
    }

    public ObservableCollection<OverviewCard> Cards { get; }

    /// <summary>顶部关键指标：从各卡片里挑出"一眼要知道有没有问题"的那几项。</summary>
    public ObservableCollection<OverviewItem> KeyMetrics { get; } = new();

    public RelayCommand RefreshCommand { get; }
    public RelayCommand CopyCommand { get; }
    public RelayCommand OpenSystemInfoCommand { get; }
    public RelayCommand OpenTaskManagerCommand { get; }
    public RelayCommand OpenAboutCommand { get; }

    public bool IsLoading => _isLoading || Diagnostics?.IsRefreshing == true;
    public string RefreshText => IsLoading ? "正在刷新…" : "刷新";
    public bool RefreshHasError { get => _refreshHasError; private set => Set(ref _refreshHasError, value); }

    public string SummaryText
    {
        get => _summary;
        private set => Set(ref _summary, value);
    }

    // Entering the page must not request another collection from the resident monitor.
    public void Refresh() => _ = BeginRefresh(refreshDiagnostics: false);
    public Task RefreshAsync() => BeginRefresh(refreshDiagnostics: true);

    private Task BeginRefresh(bool refreshDiagnostics)
    {
        if (_disposed) return Task.CompletedTask;
        if (_refreshTask is { IsCompleted: false }) return _refreshTask;
        return _refreshTask = RunRefreshAsync(refreshDiagnostics);
    }

    private async Task RunRefreshAsync(bool refreshDiagnostics)
    {
        _isLoading = true;
        RefreshHasError = false;
        SummaryText = refreshDiagnostics && Diagnostics is not null ? "正在刷新系统信息与监测…" : "正在读取系统信息…";
        NotifyRefreshState();
        try
        {
            var overview = ReadOverviewAsync();
            var monitoring = refreshDiagnostics && Diagnostics is not null
                ? ReadDiagnosticsAsync() : Task.FromResult(new RefreshResult("", false));
            var results = await Task.WhenAll(overview, monitoring);
            if (_disposed) return;
            RefreshHasError = results.Any(result => result.Incomplete);
            SummaryText = string.Join("；", results.Where(result => result.Text.Length > 0).Select(result => result.Text))
                + $" · {DateTime.Now:HH:mm:ss}";
            _status(SummaryText);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        finally
        {
            _isLoading = false;
            NotifyRefreshState();
        }
    }

    private async Task<RefreshResult> ReadOverviewAsync()
    {
        try
        {
            var cards = await _loadOverview(_lifetime.Token);
            _lifetime.Token.ThrowIfCancellationRequested();
            Cards.Clear();
            foreach (var card in cards) Cards.Add(card);
            UpdateKeyMetrics(cards);
            // The bounded service returns a status card when it has to retain an old snapshot.
            var stale = cards.Where(card => card.Title == "采集状态").SelectMany(card => card.Items)
                .FirstOrDefault(item => item.Label == "静态概览");
            return stale is null
                ? new("系统信息已刷新", false)
                : new($"静态信息未更新：{stale.Value}。{stale.Detail}", true);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new($"静态信息未更新：{ex.Message}。" + (Cards.Count > 0 ? "已保留现有结果" : "尚无可用结果"), true);
        }
    }

    private async Task<RefreshResult> ReadDiagnosticsAsync()
    {
        try
        {
            var snapshot = await Diagnostics!.RefreshAsync().WaitAsync(_lifetime.Token);
            if (snapshot is null) return new($"监测未刷新：{Diagnostics.Message}", true);
            if (!snapshot.IsMonitoringEnabled) return new("持续监测已关闭，未采集新数据", false);
            if (Diagnostics.CollectionStates.Any(state => state.IsStale) || snapshot.Alerts.Any(alert => alert.IsStale))
                return new("部分监测来源未能更新，最近证据已保留", true);
            return string.IsNullOrEmpty(snapshot.HistoryIssue)
                ? new("监测已刷新", false) : new($"监测已刷新；{snapshot.HistoryIssue}", true);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { throw; }
        catch (Exception ex) { return new($"监测未刷新：{ex.Message}。最近证据已保留", true); }
    }

    private void UpdateKeyMetrics(IReadOnlyList<OverviewCard> cards)
    {
        KeyMetrics.Clear();
        foreach (var key in new[] { "内存", "已运行" })
        {
            var item = cards.SelectMany(card => card.Items).FirstOrDefault(item => item.Label == key);
            if (item is not null) KeyMetrics.Add(item);
        }
        var systemRoot = System.IO.Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\');
        var systemVolume = cards.FirstOrDefault(card => card.Title == "存储")?.Items
            .FirstOrDefault(item => !string.IsNullOrEmpty(systemRoot)
                && item.Label.StartsWith(systemRoot + " ", StringComparison.OrdinalIgnoreCase));
        if (systemVolume is not null) KeyMetrics.Add(systemVolume);
        var pendingReboot = cards.FirstOrDefault(card => card.Title == "健康与安全")?.Items
            .FirstOrDefault(item => item.Label == "待重启");
        if (pendingReboot is not null) KeyMetrics.Add(pendingReboot);
    }

    private void OnDiagnosticsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(DiagnosticsViewModel.IsRefreshing)) NotifyRefreshState();
    }

    private void NotifyRefreshState()
    {
        OnPropertyChanged(nameof(IsLoading));
        OnPropertyChanged(nameof(RefreshText));
        RefreshCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (Diagnostics is not null) Diagnostics.PropertyChanged -= OnDiagnosticsChanged;
        _lifetime.Cancel();
        NotifyRefreshState();
    }

    private readonly record struct RefreshResult(string Text, bool Incomplete);

    private void Copy(OverviewItem? item)
    {
        if (item is null) return;
        try
        {
            Clipboard.SetText($"{item.Label}：{item.Value}" + (string.IsNullOrWhiteSpace(item.Detail) ? "" : $"\n{item.Detail}"));
            _status($"已复制：{item.Label}");
        }
        catch (Exception ex)
        {
            _status("复制失败：" + ex.Message);
        }
    }

    private void Open(string target)
    {
        try
        {
            Native.OpenPath(target);
        }
        catch (Exception ex)
        {
            _status($"打开失败：{ex.Message}");
        }
    }
}
