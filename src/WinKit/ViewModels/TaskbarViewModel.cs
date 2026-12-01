using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using WinKit.Core;
using WinKit.Services;

namespace WinKit.ViewModels;

/// <summary>
/// 任务栏管理：固定项（列出 / 取消固定 / 打开所在位置）+ 通知区域图标（显示 / 折叠 / 清理失效记录）。
///
/// 刻意没做「固定到任务栏」和「调整顺序」：Win11 没有对外暴露 Pin to taskbar 入口，
/// 而顺序调整等于「全部取消再按序固定」，没有固定就无从重排，硬做只能靠改
/// Taskband\Favorites 那段私有二进制——实测里面只有 AppUserModelID，没有可用的路径对应关系。
/// </summary>
public sealed class TaskbarViewModel : ObservableObject, IModuleActivation
{
    private readonly TaskbarService _service;
    private readonly Action<string> _status;
    private readonly Action<bool>? _setMutationBusy;

    private readonly List<TrayIconItem> _allTray = new();

    private string _pinnedSummary = "";
    private string _traySummary = "";
    private string _error = "";
    private bool _onlyMissing;
    private bool _isLoading;
    private bool _isActive;
    private bool _needsPinned = true;
    private bool _needsTray = true;
    private List<TaskbarPinnedItem>? _pendingPinned;
    private List<TrayIconItem>? _pendingTray;

    public TaskbarViewModel(ChangeJournal journal, Action<string> status, Action<bool>? setMutationBusy = null)
    {
        _service = new TaskbarService(journal);
        _status = status;
        _setMutationBusy = setMutationBusy;

        Pinned = new ObservableCollection<TaskbarPinnedItem>();
        TrayIcons = new ObservableCollection<TrayIconItem>();

        RefreshCommand = new RelayCommand(Refresh, () => !IsLoading);
        UnpinCommand = new RelayCommand(p => Unpin(p as TaskbarPinnedItem), p => p is TaskbarPinnedItem && !IsLoading);
        OpenPinnedLocationCommand = new RelayCommand(p => OpenPinnedLocation(p as TaskbarPinnedItem));
        OpenPinnedTargetCommand = new RelayCommand(p => OpenPinnedTarget(p as TaskbarPinnedItem));
        CollapseMissingCommand = new RelayCommand(() => CollapseMissing(), () => HasMissingTray && !IsLoading);
        DeleteMissingRecordsCommand = new RelayCommand(() => DeleteMissingRecords(), () => HasMissingTray && !IsLoading);
        OpenTrayLocationCommand = new RelayCommand(p => OpenTrayLocation(p as TrayIconItem));
        OpenPinnedFolderCommand = new RelayCommand(OpenPinnedFolder);
        RefreshTrayCommand = new RelayCommand(RefreshTray, () => !IsLoading);
    }

    public ObservableCollection<TaskbarPinnedItem> Pinned { get; }
    public ObservableCollection<TrayIconItem> TrayIcons { get; }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand UnpinCommand { get; }
    public RelayCommand OpenPinnedLocationCommand { get; }
    public RelayCommand OpenPinnedTargetCommand { get; }
    public RelayCommand CollapseMissingCommand { get; }
    public RelayCommand DeleteMissingRecordsCommand { get; }
    public RelayCommand OpenTrayLocationCommand { get; }
    public RelayCommand OpenPinnedFolderCommand { get; }
    public RelayCommand RefreshTrayCommand { get; }

    public string PinnedSummary
    {
        get => _pinnedSummary;
        private set => Set(ref _pinnedSummary, value);
    }

    public string TraySummary
    {
        get => _traySummary;
        private set => Set(ref _traySummary, value);
    }

    public string Error
    {
        get => _error;
        private set
        {
            if (!Set(ref _error, value)) return;
            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(_error);

    public bool OnlyMissing
    {
        get => _onlyMissing;
        set
        {
            if (!Set(ref _onlyMissing, value)) return;
            ApplyTrayFilter();
        }
    }

    public bool HasMissingTray => _allTray.Any(i => i.IsMissingFile);

    public string PinnedFolder => TaskbarService.PinnedFolder;

    // ---------- 加载 ----------

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (!Set(ref _isLoading, value)) return;
            RefreshCommand.RaiseCanExecuteChanged();
            RefreshTrayCommand.RaiseCanExecuteChanged();
            UnpinCommand.RaiseCanExecuteChanged();
            CollapseMissingCommand.RaiseCanExecuteChanged();
            DeleteMissingRecordsCommand.RaiseCanExecuteChanged();
        }
    }

    public void OnActivated()
    {
        _isActive = true;
        ApplyPending();
        EnsureLoaded();
    }

    public void OnDeactivated() => _isActive = false;

    internal void Invalidate()
    {
        _needsPinned = _needsTray = true;
        _pendingPinned = null;
        _pendingTray = null;
    }

    internal void EnsureLoaded()
    {
        if (_isActive && (_needsPinned || _needsTray)) _ = LoadAsync();
    }

    public void Refresh()
    {
        if (IsLoading) return;
        Invalidate();
        EnsureLoaded();
    }

    private void RefreshTray()
    {
        if (IsLoading) return;
        _needsTray = true;
        _pendingTray = null;
        EnsureLoaded();
    }

    private async Task LoadAsync()
    {
        if (IsLoading || !_isActive) return;
        var pinned = _needsPinned;
        var tray = _needsTray;
        _needsPinned = _needsTray = false;
        IsLoading = true;
        Error = "";
        try
        {
            // .lnk 和已知文件夹的 Shell 查询都留在独立 STA 内，不跨线程传递 COM。
            var snapshot = await ShellReadWorker.RunAsync(() =>
            {
                List<TaskbarPinnedItem>? pins = null;
                List<TrayIconItem>? icons = null;
                var errors = new List<string>();
                if (pinned)
                {
                    try { pins = _service.LoadPinned(); }
                    catch (Exception ex) { errors.Add($"读取任务栏固定项失败：{ex.Message}"); }
                }
                if (tray)
                {
                    try { icons = _service.LoadTrayIcons(); }
                    catch (Exception ex) { errors.Add($"读取通知区域记录失败：{ex.Message}"); }
                }
                return (pins, icons, error: string.Join("\n", errors));
            });
            if (!_needsPinned) _pendingPinned = snapshot.pins ?? _pendingPinned;
            if (!_needsTray) _pendingTray = snapshot.icons ?? _pendingTray;
            Error = snapshot.error;
            if (_isActive) ApplyPending();
        }
        catch (Exception ex) { Error = $"读取任务栏失败：{ex.Message}"; }
        finally
        {
            IsLoading = false;
            // 读取期间发生的外部失效只补一轮，隐藏时留到下次激活。
            if (_isActive && (_needsPinned || _needsTray)) EnsureLoaded();
        }
    }

    private void ApplyPending()
    {
        if (_pendingPinned is { } pins)
        {
            _pendingPinned = null;
            Pinned.Clear();
            foreach (var item in pins) Pinned.Add(item);
            UpdatePinnedSummary();
        }
        if (_pendingTray is { } icons)
        {
            _pendingTray = null;
            _allTray.Clear();
            _allTray.AddRange(icons);
            ApplyTrayFilter();
            UpdateTraySummary();
        }
    }

    private void UpdatePinnedSummary()
    {
        var missing = Pinned.Count(i => i.IsMissing);
        var shell = Pinned.Count(i => i.IsShellItem);
        var unknown = Pinned.Count(i => i.IsTargetMissing is null && !i.IsShellItem);
        PinnedSummary = Pinned.Count == 0
            ? "任务栏没有固定项（Win11 不提供供 WinKit 添加固定项的入口）"
            : $"共 {Pinned.Count} 个固定项"
                + (shell > 0 ? $"，其中 {shell} 个是系统内置入口" : "")
                + (missing > 0 ? $"，{missing} 个目标已失效" : "")
                + (unknown > 0 ? $"，{unknown} 个目标无法解析" : "");
    }

    private void UpdateTraySummary()
    {
        var missing = _allTray.Count(i => i.IsMissingFile);
        var promoted = _allTray.Count(i => i.IsPromoted);
        TraySummary = $"共 {_allTray.Count} 条通知区域记录，{promoted} 个显示在托盘"
                      + (missing > 0 ? $"，{missing} 个指向已不存在的文件" : "");
        if (missing == 0 && _allTray.Count > 0)
            TraySummary += "。scoop 每升级一次就会多一条历史记录，定期来这里看一眼比较省事。";
        CollapseMissingCommand.RaiseCanExecuteChanged();
        DeleteMissingRecordsCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(HasMissingTray));
    }


    private void ApplyTrayFilter()
    {
        TrayIcons.Clear();

        foreach (var item in _allTray)
        {
            if (OnlyMissing && !item.IsMissingFile) continue;

            item.ToggleRequested = OnTrayToggleRequested;
            TrayIcons.Add(item);
        }
    }

    /// <summary>
    /// 复选框被点时的收口。失败要先摘回调再回滚，否则回滚赋值会再次触发回调，
    /// 双向失败会直接把进程递归到 StackOverflow（v1.4.0 踩过这个坑）。
    /// </summary>
    private void OnTrayToggleRequested(TrayIconItem item, bool requested)
    {
        var previous = !requested;
        if (!MutationGuard.CanWrite(this) || IsLoading)
        {
            item.ToggleRequested = null;
            item.IsPromoted = previous;
            item.ToggleRequested = OnTrayToggleRequested;
            return;
        }

        try
        {
            _setMutationBusy?.Invoke(true);
            _service.SetPromoted(item, requested);
            UpdateTraySummary();
            _status($"{(requested ? "已显示" : "已折叠")}托盘图标：{item.DisplayName}");
        }
        catch (Exception ex)
        {
            item.ToggleRequested = null;
            item.IsPromoted = previous;
            item.ToggleRequested = OnTrayToggleRequested;

            Warn($"修改托盘图标设置失败：{ex.Message}");
        }
        finally { _setMutationBusy?.Invoke(false); }
    }

    // ---------- 固定项动作 ----------

    private async void Unpin(TaskbarPinnedItem? item)
    {
        if (item is null || IsLoading || !MutationGuard.CanWrite(this)) return;
        if (MessageBox.Show(Application.Current.MainWindow,
                $"取消任务栏固定「{item.Name}」？\n\nWinKit 无法撤销此次取消固定，也无法重新固定。需要恢复时，请从开始菜单或资源管理器手动固定到任务栏。",
                "取消固定", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;
        if (IsLoading || !MutationGuard.CanWrite(this)) return;

        try
        {
            // Shell verb 与等待通知都不占用 UI；COM 在同一 STA 内释放。
            _setMutationBusy?.Invoke(true);
            IsLoading = true;
            await ShellReadWorker.RunAsync(() => { _service.Unpin(item); return true; });
            _status($"已取消固定：{item.Name}");
            if (!_isActive)
            {
                _needsPinned = true;
                return;
            }
            Pinned.Remove(item);

            UpdatePinnedSummary();

        }
        catch (Exception ex)
        {
            Warn($"取消固定失败：{ex.Message}\n\n" +
                 "如果该固定项来自系统内置入口，需要在任务栏上右键取消。");
        }
        finally
        {
            IsLoading = false;
            _setMutationBusy?.Invoke(false);
        }
    }

    private void OpenPinnedFolder()
    {
        try
        {
            if (!Directory.Exists(TaskbarService.PinnedFolder))
            {
                _status("当前用户的任务栏固定项文件夹尚不存在。");
                return;
            }
            if (!Native.OpenPath(TaskbarService.PinnedFolder)) Error = $"无法打开：{TaskbarService.PinnedFolder}";
        }
        catch (Exception ex)
        {
            _status($"打开失败：{ex.Message}");
        }
    }

    private void OpenPinnedLocation(TaskbarPinnedItem? item)
    {
        if (item is null) return;

        try
        {
            if (!Native.RevealInExplorer(item.ShortcutPath)) Error = $"无法定位：{item.ShortcutPath}";
        }
        catch (Exception ex)
        {
            _status($"打开失败：{ex.Message}");
        }
    }

    private void OpenPinnedTarget(TaskbarPinnedItem? item)
    {
        if (item is null || item.IsShellItem) return;
        if (string.IsNullOrWhiteSpace(item.TargetPath)) { Error = "无法解析该固定项的目标路径。"; return; }

        try
        {
            if (!Native.OpenPath(item.TargetPath)) Error = $"无法打开：{item.TargetPath}";
        }
        catch (Exception ex)
        {
            _status($"启动失败：{ex.Message}");
        }
    }

    // ---------- 托盘动作 ----------

    private void CollapseMissing()
    {
        if (IsLoading || !MutationGuard.CanWrite(this)) return;
        try
        {
            _setMutationBusy?.Invoke(true);
            var count = _service.CollapseMissing(_allTray);

            if (count == 0)
            {
                _status("没有需要折叠的失效记录");
                return;
            }

            RefreshTray();
            _status($"已折叠 {count} 条失效托盘图标记录（可用「撤销上一步」恢复）");
        }
        catch (Exception ex)
        {
            Warn($"折叠失效记录失败：{ex.Message}");
        }
        finally { _setMutationBusy?.Invoke(false); }
    }

    private void DeleteMissingRecords()
    {
        if (IsLoading || !MutationGuard.CanWrite(this)) return;

        var missing = _allTray.Where(i => i.IsMissingFile).ToList();
        if (missing.Count == 0) return;

        if (IsLoading || !MutationGuard.CanWrite(this)) return;
        try
        {
            _setMutationBusy?.Invoke(true);
            var count = _service.DeleteMissingRecords(missing);
            RefreshTray();
            _status($"已删除 {count} 条失效托盘图标记录（可用「撤销上一步」恢复）");
        }
        catch (Exception ex)
        {
            Warn($"删除失效记录失败：{ex.Message}");
        }
        finally { _setMutationBusy?.Invoke(false); }
    }

    private void OpenTrayLocation(TrayIconItem? item)
    {
        if (item is null) return;

        var path = item.ResolvedPath;

        try
        {
            if (File.Exists(path))
            {
                if (!Native.RevealInExplorer(path)) Error = $"无法定位：{path}";
                return;
            }

            if (!Native.OpenInRegedit($@"HKEY_CURRENT_USER\Control Panel\NotifyIconSettings\{item.KeyName}")) Error = "无法打开该托盘记录的注册表位置。";
        }
        catch (Exception ex)
        {
            _status($"打开失败：{ex.Message}");
        }
    }

    private void Warn(string message) => Error = message;
}
