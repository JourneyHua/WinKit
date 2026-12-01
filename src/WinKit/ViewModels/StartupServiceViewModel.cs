using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using WinKit.Core;
using WinKit.Services;
using WinKit.Views;

namespace WinKit.ViewModels;

public sealed class StartupServiceViewModel : ObservableObject, IModule
{
    private readonly StartupServiceManager _service;
    private readonly Action<string> _status;
    private readonly Action<bool>? _setBusy;

    private List<StartupEntryItem> _allStartups = new();
    private List<WinServiceItem> _allServices = new();
    private List<ScheduledTaskItem> _allTasks = new();

    private string _subView = "startup"; // startup | services | tasks
    private string _searchText = "";
    private bool _onlyThirdParty = true;
    private bool _isBusy;
    private string _summaryText = "";
    private readonly HashSet<string> _pendingLoads = new(StringComparer.Ordinal);
    private bool _servicesLoaded;
    private bool _tasksLoaded;

    public StartupServiceViewModel(ChangeJournal journal, Action<string> status, Action<bool>? setBusy = null)
    {
        _service = new StartupServiceManager(journal);
        _status = status;
        _setBusy = setBusy;

        Startups = new ObservableCollection<StartupEntryItem>();
        Services = new ObservableCollection<WinServiceItem>();
        Tasks = new ObservableCollection<ScheduledTaskItem>();

        ShowStartupViewCommand = new RelayCommand(() => SubView = "startup");
        ShowServicesViewCommand = new RelayCommand(() => SubView = "services");
        ShowTasksViewCommand = new RelayCommand(() => SubView = "tasks");
        RefreshCommand = new RelayCommand(RefreshCurrent, () => !IsBusy);

        OpenStartupFileCommand = new RelayCommand(p => OpenStartupFile(p as StartupEntryItem));
        OpenStartupRegeditCommand = new RelayCommand(p => OpenStartupRegedit(p as StartupEntryItem));
        DeleteStartupCommand = new RelayCommand(p => DeleteStartup(p as StartupEntryItem), p => !IsBusy && p is StartupEntryItem);

        ToggleServiceRunCommand = new RelayCommand(p => _ = ToggleServiceRunAsync(p as WinServiceItem), p => !IsBusy && p is WinServiceItem { CanToggle: true });
        ChangeServiceStartTypeCommand = new RelayCommand(p => _ = ChangeServiceStartTypeAsync(p as WinServiceItem), p => !IsBusy && p is WinServiceItem);
        OpenServiceRegeditCommand = new RelayCommand(p => OpenServiceRegedit(p as WinServiceItem));
        OpenServicesMscCommand = new RelayCommand(OpenServicesMsc);

        ToggleTaskCommand = new RelayCommand(p => _ = ToggleTaskAsync(p as ScheduledTaskItem), p => !IsBusy && p is ScheduledTaskItem);
        RunTaskNowCommand = new RelayCommand(p => _ = RunTaskNowAsync(p as ScheduledTaskItem), p => !IsBusy && p is ScheduledTaskItem);
        OpenTaskSchedulerCommand = new RelayCommand(OpenTaskScheduler);
    }

    public ObservableCollection<StartupEntryItem> Startups { get; }
    public ObservableCollection<WinServiceItem> Services { get; }
    public ObservableCollection<ScheduledTaskItem> Tasks { get; }

    public RelayCommand ShowStartupViewCommand { get; }
    public RelayCommand ShowServicesViewCommand { get; }
    public RelayCommand ShowTasksViewCommand { get; }
    public RelayCommand RefreshCommand { get; }

    public RelayCommand OpenStartupFileCommand { get; }
    public RelayCommand OpenStartupRegeditCommand { get; }
    public RelayCommand DeleteStartupCommand { get; }

    public RelayCommand ToggleServiceRunCommand { get; }
    public RelayCommand ChangeServiceStartTypeCommand { get; }
    public RelayCommand OpenServiceRegeditCommand { get; }
    public RelayCommand OpenServicesMscCommand { get; }

    public RelayCommand ToggleTaskCommand { get; }
    public RelayCommand RunTaskNowCommand { get; }
    public RelayCommand OpenTaskSchedulerCommand { get; }

    public string SubView
    {
        get => _subView;
        set
        {
            if (!Set(ref _subView, value)) return;
            OnPropertyChanged(nameof(ShowStartup));
            OnPropertyChanged(nameof(ShowServices));
            OnPropertyChanged(nameof(ShowTasks));

            ApplyFilter();
            if (value == "services" && !_servicesLoaded)
            {
                _ = LoadServicesAsync();
                return;
            }
            if (value == "tasks" && !_tasksLoaded)
            {
                _ = LoadTasksAsync();
                return;
            }
        }
    }

    public bool ShowStartup => _subView == "startup";
    public bool ShowServices => _subView == "services";
    public bool ShowTasks => _subView == "tasks";

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (Set(ref _searchText, value)) ApplyFilter();
        }
    }

    public bool OnlyThirdParty
    {
        get => _onlyThirdParty;
        set
        {
            if (Set(ref _onlyThirdParty, value)) ApplyFilter();
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!Set(ref _isBusy, value)) return;
            CommandManager.InvalidateRequerySuggested();
            if (!value) DrainPendingLoads();
        }
    }

    private void DrainPendingLoads()
    {
        if (IsBusy || _pendingLoads.Count == 0) return;
        var next = _pendingLoads.Contains(SubView) ? SubView : _pendingLoads.First();
        _pendingLoads.Remove(next);
        if (next == "services") _ = LoadServicesAsync();
        else if (next == "tasks") _ = LoadTasksAsync();
        else _ = LoadStartupsAsync();
    }

    private void RunGlobalWrite(Action action)
    {
        _setBusy?.Invoke(true);
        try { action(); }
        finally { _setBusy?.Invoke(false); }
    }

    private async Task<T> RunGlobalWriteAsync<T>(Func<Task<T>> action)
    {
        _setBusy?.Invoke(true);
        try { return await action(); }
        finally { _setBusy?.Invoke(false); }
    }

    public string SummaryText
    {
        get => _summaryText;
        private set => Set(ref _summaryText, value);
    }

    public void Refresh()
    {
        _ = LoadStartupsAsync();
    }

    private void RefreshCurrent()
    {
        if (ShowServices) _ = LoadServicesAsync();
        else if (ShowTasks) _ = LoadTasksAsync();
        else _ = LoadStartupsAsync();
    }

    private async Task LoadStartupsAsync()
    {
        if (IsBusy) { _pendingLoads.Add("startup"); return; }
        _pendingLoads.Remove("startup");
        IsBusy = true;

        try
        {
            var (items, errors) = await Task.Run(() =>
            {
                var loaded = _service.LoadStartupEntries(out var issues);
                return (loaded, issues);
            });
            _allStartups = items;
            SetError(string.Join("；", errors));
            foreach (var item in _allStartups)
            {
                item.ToggleRequested = OnStartupToggled;
            }
            ApplyFilter();
            _status(HasError ? $"已加载 {_allStartups.Count} 个开机启动项，部分来源未能读取" : $"已加载 {_allStartups.Count} 个开机启动项");
        }
        catch (Exception ex)
        {
            SetError($"加载开机启动项失败：{ex.Message}");
            _status(ErrorText);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadServicesAsync()
    {
        if (IsBusy) { _pendingLoads.Add("services"); return; }
        _pendingLoads.Remove("services");
        IsBusy = true;

        try
        {
            _status("正在扫描本机后台服务…");
            _allServices = await _service.LoadServicesAsync();
            _servicesLoaded = true;
            SetError(_service.ServiceQueryError);
            ApplyFilter();
            _status(_service.ServiceQueryError.Length == 0 ? $"已加载 {_allServices.Count} 个后台服务" : _service.ServiceQueryError);
        }
        catch (Exception ex)
        {
            SetError($"加载服务失败：{ex.Message}");
            _status(ErrorText);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadTasksAsync()
    {
        if (IsBusy) { _pendingLoads.Add("tasks"); return; }
        _pendingLoads.Remove("tasks");
        IsBusy = true;

        try
        {
            _status("正在枚举系统计划任务…");
            _allTasks = await _service.LoadScheduledTasksAsync();
            _tasksLoaded = string.IsNullOrWhiteSpace(_service.TaskQueryError);
            SetError(_service.TaskQueryError);
            ApplyFilter();
            _status(HasError ? ErrorText : $"已加载 {_allTasks.Count} 个计划任务");
        }
        catch (Exception ex)
        {
            SetError($"加载计划任务失败：{ex.Message}");
            _status(ErrorText);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyFilter()
    {
        var kw = _searchText.Trim().ToLowerInvariant();

        if (ShowStartup)
        {
            Startups.Clear();
            var query = _allStartups
                .Where(s => !_onlyThirdParty || !s.IsMicrosoft)
                .Where(s => kw.Length == 0 || s.SearchBlob.Contains(kw));
            foreach (var item in query) Startups.Add(item);

            var enabledCount = _allStartups.Count(s => s.IsEnabled);
            SummaryText = $"开机启动项共 {_allStartups.Count} 项（已启用 {enabledCount} 项）· 当前显示 {Startups.Count} 项";
        }
        else if (ShowServices)
        {
            Services.Clear();
            var query = _allServices
                .Where(s => !_onlyThirdParty || !s.IsMicrosoft)
                .Where(s => kw.Length == 0 || s.SearchBlob.Contains(kw));
            foreach (var item in query) Services.Add(item);

            var runningCount = Services.Count(s => s.IsRunning);
            var unknownCount = Services.Count(s => s.State == ServiceRunState.Unknown);
            SummaryText = $"系统服务共 {_allServices.Count} 个 · 当前显示 {Services.Count} 个（运行中 {runningCount} 个，状态未知 {unknownCount} 个）";
        }
        else
        {
            Tasks.Clear();
            var query = _allTasks
                .Where(t => !_onlyThirdParty || !t.IsMicrosoft)
                .Where(t => kw.Length == 0 || t.SearchBlob.Contains(kw));
            foreach (var item in query) Tasks.Add(item);

            var enabledCount = Tasks.Count(t => t.IsEnabled);
            SummaryText = $"计划任务共 {_allTasks.Count} 个 · 当前显示 {Tasks.Count} 个（已启用 {enabledCount} 个）";
        }
    }

    private bool CanStartWrite()
    {
        if (!IsBusy && MutationGuard.CanWrite(this)) return true;
        SetError("正在处理其他操作，请完成后重试。");
        return false;
    }

    private static bool RequiresStartupElevation(StartupEntryItem item) => item.Hive != HiveKind.CurrentUser;

    private void OnStartupToggled(StartupEntryItem item, bool enabled)
    {
        if (!MutationGuard.CanWrite(this) || IsBusy)
        {
            item.ToggleRequested = null;
            item.IsEnabled = !enabled;
            item.ToggleRequested = OnStartupToggled;
            SetError("正在处理其他操作，启动项未更改，请稍后重试。");
            return;
        }
        if (RequiresStartupElevation(item) && Native.RequireAdmin("修改系统开机启动项") is { } adminNeeded)
        {
            item.ToggleRequested = null;
            item.IsEnabled = !enabled;
            item.ToggleRequested = OnStartupToggled;
            SetError(adminNeeded);
            return;
        }

        try
        {
            RunGlobalWrite(() => _service.SetStartupEnabled(item, enabled));
            SetError("");
            _status($"{(enabled ? "已启用" : "已禁用")}开机自启：{item.Name}");
            ApplyFilter();
        }
        catch (Exception ex)
        {
            item.ToggleRequested = null;
            item.IsEnabled = !enabled;
            item.ToggleRequested = OnStartupToggled;
            SetError($"修改开机启动状态失败：{ex.Message}");
        }
    }

    private void OpenStartupFile(StartupEntryItem? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.ExecutablePath)) return;
        var dir = Path.GetDirectoryName(item.ExecutablePath);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            SetError("目标文件所在目录不存在。");
            return;
        }

        var opened = File.Exists(item.ExecutablePath) ? Native.RevealInExplorer(item.ExecutablePath) : Native.OpenPath(dir);
        if (!opened) SetError($"无法打开：{item.ExecutablePath}");
    }

    private void OpenStartupRegedit(StartupEntryItem? item)
    {
        if (item is null) return;
        if (item.IsStartupFolder)
        {
            OpenStartupFile(item);
            return;
        }

        var path = RegPath.Of(item.Hive, item.SubKey).FullPath;
        if (Native.OpenInRegedit(path))
            _status($"已在注册表编辑器中定位：{item.Name}");
        else SetError($"无法在注册表编辑器中打开：{path}");
    }

    private void DeleteStartup(StartupEntryItem? item)
    {
        if (item is null || !CanStartWrite()) return;
        if (RequiresStartupElevation(item) && Native.RequireAdmin("删除系统开机启动项") is { } adminNeeded)
        {
            SetError(adminNeeded);
            return;
        }

        try
        {
            RunGlobalWrite(() => _service.DeleteStartupItem(item));
            SetError("");
            _allStartups.Remove(item);
            Startups.Remove(item);
            ApplyFilter();
            _status($"已删除启动项：{item.Name}");
        }
        catch (Exception ex)
        {
            SetError($"删除失败：{ex.Message}");
        }
    }

    private async Task ToggleServiceRunAsync(WinServiceItem? item)
    {
        if (item is null || !item.CanToggle || !CanStartWrite()) return;
        if (Native.RequireAdmin("启动或停止服务") is { } adminNeeded)
        {
            SetError(adminNeeded);
            return;
        }
        var targetRun = !item.IsRunning;

        if (!targetRun && item.IsMicrosoft)
        {
            var confirm = MessageBox.Show(
                Application.Current.MainWindow,
                $"「{item.DisplayName}」是微软系统组件服务，停止它可能影响相关系统功能。确定继续吗？",
                "停止系统服务", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
            if (confirm != MessageBoxResult.OK) return;
        }

        if (!CanStartWrite()) return;
        IsBusy = true;
        try
        {
            _status($"正在{(targetRun ? "启动" : "停止")}服务：{item.DisplayName}…");
            var (ok, msg) = await RunGlobalWriteAsync(() => _service.StartOrStopServiceAsync(item, targetRun));
            _status(msg);
            if (ok) SetError("");
            if (!ok)
            {
                SetError(msg);
            }
        }
        catch (Exception ex) { SetError($"服务操作未完成：{ex.Message}"); }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ChangeServiceStartTypeAsync(WinServiceItem? item)
    {
        if (item is null || !CanStartWrite()) return;
        if (Native.RequireAdmin("修改服务启动类型") is { } adminNeeded)
        {
            SetError(adminNeeded);
            return;
        }

        var options = new[]
        {
            "自动（随开机自动启动）",
            "手动（按需由程序拉起）",
            "禁用（禁止启动）"
        };

        var picked = ChoiceDialog.Pick(
            Application.Current.MainWindow,
            "修改服务自启类型",
            $"服务名称：{item.DisplayName} ({item.ServiceName})\n当前类型：{item.StartTypeText}\n\n修改前将保存当前系统设置，可随时撤销：",
            options);

        if (picked is null) return;

        var newType = picked.StartsWith("自动", StringComparison.Ordinal) ? 2 : picked.StartsWith("手动", StringComparison.Ordinal) ? 3 : 4;
        if (newType == item.StartType || !CanStartWrite()) return;

        try
        {
            IsBusy = true;
            await RunGlobalWriteAsync(async () =>
            {
                await Task.Run(() => _service.SetServiceStartType(item, newType));
                return true;
            });
            SetError("");
            _status($"已将「{item.DisplayName}」设为：{item.StartTypeText}");
        }
        catch (Exception ex)
        {
            SetError($"修改服务启动类型失败：{ex.Message}");
        }
        finally { IsBusy = false; }
    }

    private void OpenServiceRegedit(WinServiceItem? item)
    {
        if (item is null) return;
        if (Native.OpenInRegedit(item.RegistryPath))
            _status($"已在注册表编辑器中定位：{item.ServiceName}");
        else SetError($"无法在注册表编辑器中打开：{item.RegistryPath}");
    }

    private void OpenServicesMsc()
    {
        if (!Native.OpenPath("services.msc")) SetError("无法打开系统服务管理器。");
    }

    private async Task ToggleTaskAsync(ScheduledTaskItem? item)
    {
        if (item is null || !CanStartWrite()) return;
        if (Native.RequireAdmin("启用或禁用计划任务") is { } adminNeeded)
        {
            SetError(adminNeeded);
            return;
        }
        IsBusy = true;

        try
        {
            var target = !item.IsEnabled;
            var (ok, msg) = await RunGlobalWriteAsync(() => _service.SetTaskEnabledAsync(item, target));
            _status(msg);
            if (ok) SetError("");
            if (!ok)
                SetError(msg);
        }
        catch (Exception ex) { SetError($"计划任务操作未完成：{ex.Message}"); }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunTaskNowAsync(ScheduledTaskItem? item)
    {
        if (item is null || !CanStartWrite()) return;
        IsBusy = true;

        try
        {
            var (ok, msg) = await RunGlobalWriteAsync(() => _service.RunTaskNowAsync(item));
            _status(msg);
            if (ok) SetError("");
            if (!ok)
                SetError(msg);
        }
        catch (Exception ex) { SetError($"计划任务操作未完成：{ex.Message}"); }
        finally
        {
            IsBusy = false;
        }
    }

    private void OpenTaskScheduler()
    {
        if (!Native.OpenPath("taskschd.msc")) SetError("无法打开系统任务计划程序。");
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
