using System.IO;
using WinKit.Core;
using WinKit.Services;

namespace WinKit.ViewModels;

/// <summary>更新的网络工作不占模块忙碌锁；只有用户主动重启才进入退出流程。</summary>
public sealed class AppUpdateViewModel : ObservableObject, IDisposable
{
    private readonly AppUpdateService _service;
    private readonly Func<bool> _isAppBusy;
    private readonly Func<bool> _hasPendingDrafts;
    private readonly Func<AppUpdateDownload, CancellationToken, Task<bool>> _prepareRestart;
    private readonly Action _closeAfterReady;
    private readonly Version _currentVersion;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _operation;
    private readonly SemaphoreSlim _preferenceWriteGate = new(1, 1);
    private readonly Task _preferenceInitialization;
    private long _preferenceChange;
    private AppUpdateRelease? _release;
    private AppUpdateDownload? _download;
    private bool _isPanelOpen;
    private bool _isChecking;
    private bool _isDownloading;
    private bool _isPreparing;
    private bool _closed;
    private bool _isRestartCommitted;
    private bool _hasOpenedPanel;
    private bool _showCheckOutcome;
    private bool _restartFailed;
    private string _statusText = "检查仅获取发布与校验信息，不会自动下载或重启。";
    private string _errorText = "";
    private double _downloadPercent;
    private string _progressText = "";
    private bool _automaticStarted;
    private bool _automaticChecksEnabled = true;
    private bool _savedAutomaticChecksEnabled = true;

    public AppUpdateViewModel(AppUpdateService service, Func<bool> isAppBusy,
        Func<bool> hasPendingDrafts,
        Func<AppUpdateDownload, CancellationToken, Task<bool>> prepareRestart,
        Action closeAfterReady, Version? currentVersion = null, Action? reviewDrafts = null)
    {
        _service = service;
        _preferenceInitialization = LoadAutomaticChecksEnabledAsync();
        _isAppBusy = isAppBusy;
        _hasPendingDrafts = hasPendingDrafts;
        _prepareRestart = prepareRestart;
        _closeAfterReady = closeAfterReady;
        var version = currentVersion ?? AppVersion.Current;
        _currentVersion = new Version(version.Major, version.Minor, Math.Max(0, version.Build));
        CheckCommand = new RelayCommand(() => _ = CheckAsync(true), () => !IsWorking);
        DownloadCommand = new RelayCommand(() => _ = DownloadAsync(), () => CanDownload);
        RestartCommand = new RelayCommand(() => _ = RestartAsync(), CanRestart);
        CancelCommand = new RelayCommand(Cancel, () => CanCancel);
        EntryCommand = new RelayCommand(TogglePanel, () => !IsPreparing);
        DismissCommand = new RelayCommand(() => IsPanelOpen = false, () => !IsPreparing);
        ReviewDraftsCommand = new RelayCommand(() => { IsPanelOpen = false; reviewDrafts?.Invoke(); },
            () => reviewDrafts is not null && ShowDraftWarning && !_isAppBusy() && !IsPreparing);
        OpenDownloadFolderCommand = new RelayCommand(() => Native.OpenPath(_service.DownloadDirectory), () => CanOpenDownloadFolder);
    }

    public RelayCommand CheckCommand { get; }
    public RelayCommand DownloadCommand { get; }
    public RelayCommand RestartCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand ReviewDraftsCommand { get; }
    public RelayCommand EntryCommand { get; }

    private void TogglePanel()
    {
        IsPanelOpen = !IsPanelOpen;
        if (!IsPanelOpen) return;
        if (_isChecking)
        {
            _hasOpenedPanel = true;
            _showCheckOutcome = true;
            StatusText = "正在获取发布与校验信息，不会下载 EXE…";
        }
        else if (!_hasOpenedPanel)
        {
            _hasOpenedPanel = true;
            if (_release is null && !IsWorking) _ = CheckAsync(true);
        }
    }
    private void Cancel()
    {
        if (!CanCancel) return;
        StatusText = "正在取消，请稍候…";
        _operation?.Cancel();
        NotifyState();
    }

    public bool IsRestartCommitted => _isRestartCommitted;
    public void CancelPendingRestart()
    {
        if (IsPreparing || IsRestartCommitted) _operation?.Cancel();
        ResetRestartCommit();
    }

    public void ResetRestartCommit()
    {
        if (!_isRestartCommitted) return;
        _isRestartCommitted = false;
        _restartFailed = true;
        StatusText = "重启更新已停止，当前窗口保留，可再次重试。";
        NotifyState();
    }
    public void ShowRestartNotice(AppUpdateInstallNotice notice)
    {
        _hasOpenedPanel = true;
        IsPanelOpen = true;
        StatusText = notice.Updated ? notice.Message : "更新未完成。";
        ErrorText = notice.Updated ? "" : notice.Message;
    }
    public RelayCommand DismissCommand { get; }
    public RelayCommand OpenDownloadFolderCommand { get; }
    public AppUpdateRelease? AvailableRelease => _release;
    public bool HasUpdate => _release is not null;
    public bool IsVisible => IsPanelOpen;
    public bool IsWorking => _isChecking || _isDownloading || _isPreparing;
    public bool IsChecking => _isChecking;
    public bool IsDownloading => _isDownloading;
    public bool IsPreparing => _isPreparing;
    public bool IsReady => _download is not null;
    public bool CanDownload => _release is not null && _download is null && !IsWorking;
    public bool CanCancel => (_isChecking || _isDownloading || (_isPreparing && !_isRestartCommitted))
        && _operation is { IsCancellationRequested: false };
    public bool ShowCheckAction => !IsWorking && (!HasUpdate || HasError);
    public bool ShowRestartAction => IsReady && !IsWorking && !ShowDraftWarning;
    public bool ShowReviewDraftsAction => ShowDraftWarning && !IsWorking;
    private bool CanRestart() => ShowRestartAction && !_isAppBusy() && !_isRestartCommitted;
    public bool CanOpenDownloadFolder => IsReady && _restartFailed && !IsWorking && Directory.Exists(_service.DownloadDirectory);
    public bool IsPanelOpen { get => _isPanelOpen; private set { if (Set(ref _isPanelOpen, value)) NotifyState(); } }
    public bool AutomaticChecksEnabled
    {
        get => _automaticChecksEnabled;
        set
        {
            if (_automaticChecksEnabled == value) return;
            _automaticChecksEnabled = value;
            OnPropertyChanged();
            _ = SaveAutomaticChecksEnabledAsync(value, ++_preferenceChange);
        }
    }
    public string Title => _release is null ? "WinKit 更新" : $"WinKit {_release.VersionText} 可更新";
    public string CurrentVersionText => $"当前版本 v{_currentVersion}";
    public string ReleaseNotes => string.IsNullOrWhiteSpace(_release?.ReleaseNotes) ? "此版本未提供更新说明。" : _release!.ReleaseNotes;
    public string ReleaseSummary => _release is null ? "" : $"{_release.PublishedAt.ToLocalTime():yyyy-MM-dd} 发布 · 完整 EXE {FormatSize(_release.Size)}";
    public string EntryText => IsPanelOpen ? "收起 WinKit 更新" : _isDownloading ? $"下载更新 {_downloadPercent:0}%"
        : IsReady ? "更新已下载" : _release is not null ? $"WinKit 新版 {_release.VersionText}" : "WinKit 更新";
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public string ErrorText
    {
        get => _errorText;
        private set
        {
            if (!Set(ref _errorText, value)) return;
            OnPropertyChanged(nameof(HasError));
            OnPropertyChanged(nameof(ShowCheckAction));
        }
    }
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    public double DownloadPercent { get => _downloadPercent; private set => Set(ref _downloadPercent, value); }
    public string ProgressText { get => _progressText; private set => Set(ref _progressText, value); }
    public bool ShowDraftWarning => _download is not null && _hasPendingDrafts();
    public string RestartHint => _isAppBusy() ? "当前操作完成后可重启更新" : "关闭 WinKit，更新后自动重新打开";

    public void NotifyHostStateChanged()
    {
        RestartCommand.RaiseCanExecuteChanged();
        ReviewDraftsCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(ShowDraftWarning));
        OnPropertyChanged(nameof(ShowRestartAction));
        OnPropertyChanged(nameof(ShowReviewDraftsAction));
        OnPropertyChanged(nameof(RestartHint));
    }

    public void StartAutomaticChecks()
    {
        if (_automaticStarted || _closed) return;
        _automaticStarted = true;
        _ = AutomaticLoopAsync();
    }

    private async Task AutomaticLoopAsync()
    {
        var token = _lifetime.Token;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), token);
            try
            {
                await _service.CleanupDownloadsAsync(_currentVersion, token);
                await AppUpdateInstaller.CleanupHelpersAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch { }
            while (!token.IsCancellationRequested)
            {
                await CheckAsync(false);
                await Task.Delay(TimeSpan.FromHours(1), token);
            }
        }
        catch (OperationCanceledException) { }
    }

    internal async Task CheckAsync(bool manual)
    {
        if (_closed || IsWorking) return;
        if (!manual)
        {
            try
            {
                await _preferenceInitialization;
                if (IsPanelOpen || IsReady || !AutomaticChecksEnabled || !await _service.IsAutomaticCheckDueAsync(_lifetime.Token)) return;
            }
            catch { return; }
        }
        else
        {
            _hasOpenedPanel = true;
            IsPanelOpen = true;
            ErrorText = "";
            StatusText = "正在获取发布与校验信息，不会下载 EXE…";
        }
        if (_closed || IsWorking || (!manual && (IsPanelOpen || IsReady || !AutomaticChecksEnabled))) return;
        _showCheckOutcome = manual;
        _isChecking = true;
        _operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        NotifyState();
        try
        {
            var (checkedRelease, release) = await _service.CheckWithOutcomeAsync(_currentVersion, manual, _operation.Token);
            if (_closed) return;
            if (!checkedRelease)
            {
                if (_showCheckOutcome) StatusText = "本次未请求更新，可以手动检查。";
                return;
            }
            if (release is null)
            {
                _release = null;
                _download = null;
                _restartFailed = false;
                ErrorText = "";
                StatusText = "当前没有可用的新版。";
            }
            else
            {
                if (_release?.Version != release.Version || !string.Equals(_release.Sha256, release.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    _download = null;
                    _restartFailed = false;
                    ErrorText = "";
                }
                _release = release;
                StatusText = IsReady ? "单文件 EXE 已核验，可在方便时重启更新。" : "可下载完整单文件 EXE；下载期间可继续工作，完成后由你选择重启更新。";
            }
        }
        catch (OperationCanceledException) { if (!_closed && _showCheckOutcome) StatusText = "已取消检查，可随时重试。"; }
        catch (Exception ex)
        {
            if (!_closed && _showCheckOutcome)
            {
                ErrorText = ex is InvalidDataException
                    ? "兼容的 Windows x64 单文件 EXE 或校验信息暂不可用。请稍后重新检查；若持续失败，请向发布者反馈以下详情。\n详情：" + ex.Message
                    : "检查失败，可稍后点击“检查更新”重试。详情：" + ex.Message;
                StatusText = "当前程序未更改，可重新检查。";
            }
        }
        finally { _isChecking = false; EndOperation(); }
    }

    internal async Task DownloadAsync()
    {
        if (_closed || !CanDownload || _release is not { } release) return;
        IsPanelOpen = true;
        ErrorText = "";
        _restartFailed = false;
        _isDownloading = true;
        DownloadPercent = 0;
        ProgressText = "";
        StatusText = "正在下载完整单文件 EXE；你可以继续使用工具。";
        _operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        NotifyState();
        try
        {
            var progress = new Progress<AppUpdateProgress>(value =>
            {
                if (_closed || !_isDownloading) return;
                DownloadPercent = value.Percent;
                ProgressText = $"{FormatSize(value.BytesReceived)} / {FormatSize(value.TotalBytes)}";
                OnPropertyChanged(nameof(EntryText));
            });
            _download = await _service.DownloadAsync(release, progress, _operation.Token);
            if (_closed) return;
            DownloadPercent = 100;
            StatusText = "单文件 EXE 已下载并通过校验；点击“重启并更新”后才会替换当前程序。";
        }
        catch (OperationCanceledException) { if (!_closed) StatusText = "已取消下载。当前程序未更改，可重新下载。"; }
        catch (Exception ex)
        {
            if (!_closed)
            {
                ErrorText = ex is InvalidDataException
                    ? "单文件 EXE 未通过完整性或兼容性校验。请先点击“检查更新”，再重新下载。\n详情：" + ex.Message
                    : "下载失败，可重新下载。详情：" + ex.Message;
                StatusText = "当前程序未更改。";
            }
        }
        finally { _isDownloading = false; EndOperation(); }
    }

    internal async Task RestartAsync()
    {
        if (_closed || !CanRestart() || _download is not { } download) return;
        ErrorText = "";
        _restartFailed = false;
        _isPreparing = true;
        StatusText = "正在准备更新，当前窗口会在助手就绪后关闭…";
        _operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        NotifyState();
        try
        {
            // 安装器在固定句柄上重新校验下载包，避免同一进程重复读取整份文件且保留防替换保护。
            if (_isAppBusy()) throw new InvalidOperationException("请等待当前操作完成后再重启更新。");
            var token = _operation.Token;
            if (await _prepareRestart(download, token))
            {
                token.ThrowIfCancellationRequested();
                _isRestartCommitted = true;
                NotifyState();
                _closeAfterReady();
            }
            else
            {
                _restartFailed = true;
                StatusText = "更新尚未启动，当前窗口保留。可以重试。";
            }
        }
        catch (OperationCanceledException) { if (!_closed) StatusText = "已取消重启更新，当前程序保持不变。"; }
        catch (Exception ex)
        {
            if (!_closed)
            {
                _restartFailed = true;
                if (ex is InvalidDataException) _download = null;
                ErrorText = "无法开始更新：" + ex.Message;
                StatusText = ex is AppUpdateRuntimeMissingException
                    ? "当前程序和版本已保留。请手动安装 x64 .NET 10 Windows Desktop Runtime 后重试。"
                    : IsReady ? "当前窗口保留，可以重试。" : "当前窗口保留，请重新下载。";
            }
        }
        finally { _isPreparing = false; EndOperation(); }
    }

    private async Task LoadAutomaticChecksEnabledAsync()
    {
        try
        {
            var enabled = await _service.GetAutomaticChecksEnabledAsync(_lifetime.Token);
            if (_closed) return;
            _savedAutomaticChecksEnabled = enabled;
            if (_preferenceChange != 0) return;
            _automaticChecksEnabled = enabled;
            OnPropertyChanged(nameof(AutomaticChecksEnabled));
        }
        catch { /* 偏好不可用时，检查服务会安全跳过自动请求。 */ }
    }

    private async Task SaveAutomaticChecksEnabledAsync(bool value, long change)
    {
        try
        {
            await _preferenceInitialization;
            await _preferenceWriteGate.WaitAsync(_lifetime.Token);
            try
            {
                if (change != _preferenceChange) return;
                await _service.SetAutomaticChecksEnabledAsync(value, _lifetime.Token);
                _savedAutomaticChecksEnabled = value;
            }
            finally { _preferenceWriteGate.Release(); }
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception exception)
        {
            if (_closed || change != _preferenceChange) return;
            _automaticChecksEnabled = _savedAutomaticChecksEnabled;
            OnPropertyChanged(nameof(AutomaticChecksEnabled));
            ErrorText = "无法保存更新偏好：" + exception.Message;
            IsPanelOpen = true;
        }
    }

    private void EndOperation()
    {
        _operation?.Dispose();
        _operation = null;
        NotifyState();
    }

    private void NotifyState()
    {
        foreach (var property in new[] { nameof(AvailableRelease), nameof(HasUpdate), nameof(IsVisible), nameof(IsWorking), nameof(IsChecking), nameof(IsDownloading), nameof(IsPreparing), nameof(IsRestartCommitted), nameof(IsReady), nameof(CanDownload), nameof(CanCancel), nameof(Title), nameof(ReleaseNotes), nameof(ReleaseSummary), nameof(EntryText), nameof(ShowCheckAction), nameof(CanOpenDownloadFolder) }) OnPropertyChanged(property);
        NotifyHostStateChanged();
        EntryCommand.RaiseCanExecuteChanged(); CheckCommand.RaiseCanExecuteChanged(); DownloadCommand.RaiseCanExecuteChanged(); CancelCommand.RaiseCanExecuteChanged(); DismissCommand.RaiseCanExecuteChanged(); OpenDownloadFolderCommand.RaiseCanExecuteChanged();
    }

    private static string FormatSize(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / 1024d / 1024d:0.0} MiB" : $"{Math.Max(0, bytes) / 1024d:0.0} KiB";

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _lifetime.Cancel();
        _operation?.Cancel();
        _service.Dispose();
        _lifetime.Dispose();
    }
}
