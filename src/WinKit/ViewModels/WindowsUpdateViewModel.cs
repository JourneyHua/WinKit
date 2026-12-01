using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using WinKit.Core;
using WinKit.Services;

namespace WinKit.ViewModels;

public sealed class WindowsUpdateViewModel : ObservableObject, IModule
{
    private readonly WindowsUpdateService _service;
    private readonly Action<string> _status;
    private readonly Action<bool>? _setBusy;
    private bool _isBusy;
    private string _stateText = "";
    private string _noteText = "";

    public WindowsUpdateViewModel(ChangeJournal journal, Action<string> status, Action<bool>? setBusy = null)
    {
        _service = new WindowsUpdateService(journal);
        _status = status;
        _setBusy = setBusy;

        Installed = new ObservableCollection<WindowsUpdateInfo>();

        RefreshCommand = new RelayCommand(() => _ = RefreshAsync(), () => !IsBusy);
        Pause7Command = new RelayCommand(() => Pause(7), () => !IsBusy);
        Pause14Command = new RelayCommand(() => Pause(14), () => !IsBusy);
        Pause35Command = new RelayCommand(() => Pause(35), () => !IsBusy);
        ResumeCommand = new RelayCommand(Resume, () => !IsBusy);
        CleanCacheCommand = new RelayCommand(() => _ = CleanCacheAsync(), () => !IsBusy);
        RestartServiceCommand = new RelayCommand(() => _ = RestartServiceAsync(), () => !IsBusy);
        OpenSettingsCommand = new RelayCommand(OpenSettings);
        OpenCacheFolderCommand = new RelayCommand(OpenCacheFolder);
    }

    public ObservableCollection<WindowsUpdateInfo> Installed { get; }
    public bool HasInstalledSizes => Installed.Any(i => !string.IsNullOrWhiteSpace(i.SizeText));

    public RelayCommand RefreshCommand { get; }
    public RelayCommand Pause7Command { get; }
    public RelayCommand Pause14Command { get; }
    public RelayCommand Pause35Command { get; }
    public RelayCommand ResumeCommand { get; }
    public RelayCommand CleanCacheCommand { get; }
    public RelayCommand RestartServiceCommand { get; }
    public RelayCommand OpenSettingsCommand { get; }
    public RelayCommand OpenCacheFolderCommand { get; }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value)) CommandManager.InvalidateRequerySuggested();
        }
    }

    private void RunGlobalWrite(Action action)
    {
        if (!MutationGuard.CanWrite(this))
            throw new InvalidOperationException("其他系统操作正在进行，请等待完成后重试");
        _setBusy?.Invoke(true);
        try { action(); }
        finally { _setBusy?.Invoke(false); }
    }

    private async Task<T> RunGlobalWriteAsync<T>(Func<Task<T>> action)
    {
        if (!MutationGuard.CanWrite(this))
            throw new InvalidOperationException("其他系统操作正在进行，请等待完成后重试");
        _setBusy?.Invoke(true);
        try { return await action(); }
        finally { _setBusy?.Invoke(false); }
    }

    public string StateText
    {
        get => _stateText;
        private set => Set(ref _stateText, value);
    }

    public string NoteText
    {
        get => _noteText;
        private set
        {
            if (Set(ref _noteText, value)) OnPropertyChanged(nameof(HasNote));
        }
    }

    public bool HasNote => !string.IsNullOrWhiteSpace(_noteText);

    public void Refresh() => _ = RefreshAsync();

    private async Task RefreshAsync(bool preserveResult = false)
    {
        if (IsBusy) return;
        IsBusy = true;

        try
        {
            var state = await Task.Run(() => _service.LoadState());
            var parts = new List<string>
            {
                state.PausedText,
                $"服务 {state.ServiceStateText}" + (!state.ServiceStateKnown ? "（运行状态未知）"
                    : state.ServiceRunning ? "（运行中）" : "（未运行）"),
                $"下载缓存 {state.UpdateCacheText}"
            };

            if (_service.PendingReboot()) parts.Add("待重启生效");
            StateText = string.Join(" · ", parts);

            var note = _service.PolicyNote();
            NoteText = string.Join("；", new[] { note, state.Note }.Where(text => !string.IsNullOrWhiteSpace(text)));

            if (!preserveResult) _status("更新状态已刷新");

            var (installed, error) = await _service.LoadInstalledAsync(40);
            Installed.Clear();
            foreach (var item in installed) Installed.Add(item);
            OnPropertyChanged(nameof(HasInstalledSizes));
            if (!preserveResult) SetError(error);

            if (!string.IsNullOrWhiteSpace(error))
            {
                NoteText = string.IsNullOrWhiteSpace(NoteText) ? error : $"{NoteText}；{error}";
            }
        }
        catch (Exception ex)
        {
            SetError($"读取更新信息失败：{ex.Message}");
            _status(ErrorText);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Pause(int days)
    {
        if (IsBusy) return;
        if (Native.RequireAdmin("暂停系统更新") is { } adminNeeded)
        {
            SetError(adminNeeded);
            return;
        }

        try
        {
            RunGlobalWrite(() => _service.Pause(days));
            SetError("");
            _status($"已暂停 Windows 更新 {days} 天");
            _ = RefreshAsync(preserveResult: true);
        }
        catch (Exception ex)
        {
            SetError($"暂停失败：{ex.Message}");
        }
    }

    private void Resume()
    {
        if (IsBusy) return;
        if (Native.RequireAdmin("恢复系统更新") is { } adminNeeded)
        {
            SetError(adminNeeded);
            return;
        }

        try
        {
            RunGlobalWrite(() => _service.Resume());
            SetError("");
            _status("已恢复 Windows 更新");
            _ = RefreshAsync(preserveResult: true);
        }
        catch (Exception ex)
        {
            SetError($"恢复失败：{ex.Message}");
        }
    }

    private async Task CleanCacheAsync()
    {
        if (Native.RequireAdmin("清理更新缓存") is { } adminNeeded)
        {
            SetError(adminNeeded);
            return;
        }

        if (IsBusy) return;

        var confirm = MessageBox.Show(
            Application.Current.MainWindow,
            $"将清空 Windows 更新的下载缓存（{WindowsUpdateService.DownloadFolder}）。\n\n" +
            "若 wuauserv 原本运行，将临时停止并在结束后恢复；原本停止的服务保持停止。\n" +
            "已安装的补丁不受影响，正在下载的更新需要重新下载。确定继续吗？",
            "清理更新下载缓存", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);

        if (confirm != MessageBoxResult.OK) return;

        IsBusy = true;
        try
        {
            var (freed, count, error) = await RunGlobalWriteAsync(() => Task.Run(() => _service.CleanCache(_status.Invoke)));
            var freedText = ThisPcService.FormatSize(freed);

            if (error is not null)
            {
                var outcome = count > 0 ? "更新缓存清理部分完成" : "更新缓存清理未完成";
                SetError($"{outcome}：{error}");
                _status($"{outcome}：已删除 {count} 个文件，释放 {freedText}；{error}");

            }
            else
            {
                SetError("");
                _status($"更新缓存清理完成：{count} 个文件，释放 {freedText}");

            }
        }
        catch (Exception ex)
        {
            SetError($"清理失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }

        await RefreshAsync(preserveResult: true);
    }

    private async Task RestartServiceAsync()
    {
        if (Native.RequireAdmin("重启更新服务") is { } adminNeeded)
        {
            SetError(adminNeeded);
            return;
        }

        if (IsBusy) return;
        if (!MutationGuard.CanWrite(this))
        {
            SetError("重启服务失败：其他系统操作正在进行，请等待完成后重试");
            return;
        }

        IsBusy = true;
        _status("正在重启 Windows 更新服务…");

        _setBusy?.Invoke(true);
        try
        {
            // 服务请求完成后还需确认实际状态，整个等待放在后台。
            var (stopOk, stopMsg) = await Task.Run(() => _service.RunService("wuauserv", "stop"));
            if (!stopOk)
            {
                // 不提前 return：停止失败也要走到方法末尾的 Refresh()，让状态行反映服务的实际状态。
                SetError($"重启服务失败（停止阶段）：{stopMsg}");
            }
            else
            {
                var (startOk, startMsg) = await Task.Run(() => _service.RunService("wuauserv", "start"));

                if (startOk)
                {
                    SetError("");
                    _status("已重启 Windows 更新服务");
                }
                else
                {
                    SetError($"重启 Windows 更新服务失败：{startMsg}；停止阶段已完成。");
                    _status(ErrorText);
                }
            }
        }
        catch (Exception ex)
        {
            SetError($"重启服务失败：{ex.Message}");
        }
        finally
        {
            try { _setBusy?.Invoke(false); }
            finally { IsBusy = false; }
        }

        await RefreshAsync(preserveResult: true);
    }

    private void OpenSettings()
        => Open("ms-settings:windowsupdate");

    private void OpenCacheFolder()
        => Open(WindowsUpdateService.DownloadFolder);

    private void Open(string target)
    {
        try
        {
            if (!Native.OpenPath(target)) SetError($"无法打开：{target}");
        }
        catch (Exception ex)
        {
            SetError($"打开失败：{ex.Message}");
        }
    }

    private string _errorText = "";

    /// <summary>页面级错误：失败时统一由 ErrorBar 展示，不再只靠底部状态栏一行灰字。</summary>
    public string ErrorText
    {
        get => _errorText;
        private set
        {
            if (Set(ref _errorText, value)) OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(_errorText);

    public void SetError(string? message) => ErrorText = message ?? "";}
