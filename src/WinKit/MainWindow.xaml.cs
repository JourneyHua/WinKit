using System.Windows;
using System.Windows.Input;
using WinKit.Services;
using WinKit.ViewModels;

namespace WinKit;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly bool _allowResident;
    private TrayIconService? _tray;
    private bool _initialized;
    private bool _exitRequested;

    public MainWindow() : this(new MainViewModel(), enableResident: true)
    {
    }

    internal MainWindow(MainViewModel viewModel) : this(viewModel, enableResident: false) { }

    internal MainWindow(MainViewModel viewModel, bool enableResident)
    {
        _allowResident = enableResident;
        InitializeComponent();

        _vm = viewModel;
        DataContext = _vm;

        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            _vm.Diagnostics.NotificationRaised -= OnNotificationRaised;
            _tray?.Dispose(); _tray = null;
            _vm.OnWindowClosed();
        };
        SourceInitialized += OnSourceInitialized;

        _vm.CloseRequested += () => Dispatcher.BeginInvoke(new Action(RequestExit));
        _vm.Diagnostics.NotificationRaised += OnNotificationRaised;
    }

    private void LayoutRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        // Track the client area continuously; the native title bar and borders are not part of layout.
        var width = Math.Clamp(190 + (e.NewSize.Width - 1024) * 0.25, 190, 228);
        if (NavigationColumn.Width.Value != width) NavigationColumn.Width = new GridLength(width);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        // 普通启动使用 asInvoker；用户主动提权后，进程完整性级别才高于资源管理器。
        // 先放行传统文件拖放消息；卸载页面可见时才注册 DragAcceptFiles 与 WM_DROPFILES 钩子。
        // WPF OLE 的跨完整性限制不由这个消息过滤器解除。
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        Core.Native.AllowDragDropFromLowerIntegrity(hwnd);
        UpdateTray();
    }

    internal void Start(bool residentRequested)
    {
        if (residentRequested && _allowResident && _vm.Settings.KeepInTrayOnClose)
        {
            new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();
            if (_tray?.IsRegistered == true) { InitializeOnce(); return; }
        }
        Show();
    }

    internal void RequestExit()
    {
        _exitRequested = true;
        try { Close(); }
        finally { _exitRequested = false; } // 取消退出后，下次点关闭仍应遵循托盘设置。
    }

    private bool UpdateTray()
    {
        if (!_allowResident || !_vm.Settings.KeepInTrayOnClose)
        {
            _tray?.Dispose(); _tray = null;
            return false;
        }
        if (_tray?.IsRegistered == true) return true;
        _tray?.Dispose(); _tray = null;
        try
        {
            _tray = new TrayIconService(this, ShowOverview, RequestExit);
            return true;
        }
        catch (Exception ex)
        {
            _vm.ReportHostStatus(ex.Message, isError: true);
            return false;
        }
    }

    private void ShowOverview()
    {
        _vm.NavigateTo("overview");
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void OnNotificationRaised(AnomalyAlert alert) => _tray?.Notify(alert);

    private void OnLoaded(object sender, RoutedEventArgs e) => InitializeOnce();

    private void InitializeOnce()
    {
        if (_initialized) return;
        _initialized = true;
        ApplyWindowBounds();
        _vm.Initialize();
        if (App.RestartNotice is { } notice)
        {
            App.RestartNotice = null;
            _vm.Updater.ShowRestartNotice(notice);
        }
        SyncSettingsToggles();
    }

    private void ApplyWindowBounds()
    {
        var s = _vm.Settings;

        if (!double.IsNaN(s.WindowLeft) && !double.IsNaN(s.WindowTop))
        {
            // 只在落点仍在可见区域内时恢复，避免拔掉副屏后窗口跑到屏幕外
            var left = s.WindowLeft;
            var top = s.WindowTop;
            var virtualLeft = SystemParameters.VirtualScreenLeft;
            var virtualTop = SystemParameters.VirtualScreenTop;
            var virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
            var virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;

            if (left >= virtualLeft - 100 && top >= virtualTop - 100
                && left < virtualRight - 200 && top < virtualBottom - 200)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = left;
                Top = top;
            }
        }

        if (s.WindowWidth >= MinWidth) Width = s.WindowWidth;
        if (s.WindowHeight >= MinHeight) Height = s.WindowHeight;

        if (s.WindowMaximized) WindowState = WindowState.Maximized;
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_vm.Updater.IsPreparing && !_vm.Updater.IsRestartCommitted)
        {
            e.Cancel = true;
            _vm.Updater.CancelPendingRestart();
            return;
        }
        if (_vm.IsGlobalBusy)
        {
            e.Cancel = true;
            _vm.RequestCloseWhenIdle();
            return;
        }
        if (!_exitRequested && !_vm.Updater.IsRestartCommitted && _allowResident &&
            _vm.Settings.KeepInTrayOnClose && UpdateTray())
        {
            SaveBounds();
            e.Cancel = true;
            SettingsPopup.IsOpen = false;
            Hide();
            return;
        }

        if (_vm.HasPendingPathDrafts && MessageBox.Show(this,
                "关闭 WinKit 会丢弃尚未应用的 PATH 更改。要丢弃更改并关闭吗？\n\n选择「否」可返回检查更改。",
                "关闭 WinKit", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            _vm.CancelUpdateRestart();
            _vm.ReviewPendingPathDrafts();
            return;
        }

        SaveBounds();
    }

    private void SaveBounds()
    {
        var maximized = WindowState == WindowState.Maximized;
        var bounds = maximized ? RestoreBounds : new Rect(Left, Top, Width, Height);
        _vm.SaveWindowState(bounds.Width, bounds.Height, bounds.Left, bounds.Top, maximized);
    }

    // ---------- 导航选中态 ----------

    private void NavRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: NavItem item }) _vm.SelectedNav = item;
    }

    private void ClearNavSearch_Click(object sender, RoutedEventArgs e) => NavSearchBox.Focus();

    private void NavSearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _vm.HasNavSearchText)
        {
            _vm.ClearNavSearchCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _vm.IsNavigationEnabled && _vm.NavSearchResults.Count == 1)
        {
            _vm.SelectedNav = _vm.NavSearchResults[0];
            e.Handled = true;
        }
    }

    // ---------- 设置浮层 ----------

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => ShowSettingsPopup();

    private void ShowSettingsPopup()
    {
        ReconcileStartupSetting();
        SyncSettingsToggles();
        SettingsPopup.IsOpen = true;
    }

    /// <summary>
    /// 登录启动以系统里的 Run 项为准：用户可能已在任务管理器、Windows 设置或「启动与服务」里删除或禁用它。
    /// 打开设置时把勾选同步成真实状态，避免界面显示已开启、登录后却不启动。
    /// </summary>
    private void ReconcileStartupSetting()
    {
        if (!_allowResident || ResidentSettingsService.IsStartupActive() is not { } active) return;
        var settings = _vm.Settings;
        if (active == settings.StartInTrayOnWindowsStartup) return;
        settings.StartInTrayOnWindowsStartup = active;
        if (active) settings.KeepInTrayOnClose = true; // 登录启动到托盘依赖托盘驻留，与勾选时的联动一致。
        var saved = UiSettingsService.TrySave(settings, out var saveError);
        UpdateTray();
        _vm.ReportHostStatus(!saved ? saveError
            : active ? "检测到当前路径已登记登录启动，设置已同步为开启"
            : "登录启动项已在系统中被删除或禁用，设置已同步为关闭", isError: !saved);
    }

    private void SyncSettingsToggles()
    {
        var s = _vm.Settings;
        ThemeSystem.IsChecked = s.Theme == AppTheme.System;
        ThemeLight.IsChecked = s.Theme == AppTheme.Light;
        ThemeDark.IsChecked = s.Theme == AppTheme.Dark;

        DensityCompact.IsChecked = s.Density == TableDensity.Compact;
        DensityComfortable.IsChecked = s.Density == TableDensity.Comfortable;
        KeepInTray.IsChecked = s.KeepInTrayOnClose;
        StartOnLogin.IsChecked = s.StartInTrayOnWindowsStartup;
    }

    private void Resident_Click(object sender, RoutedEventArgs e)
    {
        if (!_allowResident) { SyncSettingsToggles(); return; }
        var settings = _vm.Settings;
        var keep = KeepInTray.IsChecked == true;
        var startup = StartOnLogin.IsChecked == true;
        if (ReferenceEquals(sender, StartOnLogin) && startup) keep = true;
        if (ReferenceEquals(sender, KeepInTray) && !keep) startup = false;
        var previousKeep = settings.KeepInTrayOnClose;
        var previousStartup = settings.StartInTrayOnWindowsStartup;
        settings.KeepInTrayOnClose = keep;
        settings.StartInTrayOnWindowsStartup = startup;
        if (!UiSettingsService.TrySave(settings, out var saveError))
        {
            settings.KeepInTrayOnClose = previousKeep;
            settings.StartInTrayOnWindowsStartup = previousStartup;
            _vm.ReportHostStatus(saveError, isError: true);
            SyncSettingsToggles();
            return;
        }
        if (startup != previousStartup && !ResidentSettingsService.ApplyStartup(startup, out var startupError))
        {
            settings.KeepInTrayOnClose = previousKeep;
            settings.StartInTrayOnWindowsStartup = previousStartup;
            var restored = UiSettingsService.TrySave(settings, out var rollbackError);
            _vm.ReportHostStatus(startupError + (restored ? "；已恢复原设置" : "；" + rollbackError), isError: true);
            SyncSettingsToggles();
            return;
        }
        var registered = UpdateTray();
        if (!keep || registered)
            _vm.ReportHostStatus(startup ? "已启用当前用户登录后在托盘启动" : keep ? "关闭窗口后继续在托盘监测" : "已关闭托盘驻留和登录启动");
        SyncSettingsToggles();
    }

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag }) return;
        if (!Enum.TryParse<AppTheme>(tag, out var mode)) return;

        _vm.Settings.Theme = mode;
        var saved = UiSettingsService.TrySave(_vm.Settings, out var saveError);
        ThemeService.Apply(mode);
        SyncSettingsToggles();
        if (!saved) _vm.ReportHostStatus(saveError + "；新主题仅在本次运行中生效", isError: true);
    }

    private void Density_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag }) return;
        if (!Enum.TryParse<TableDensity>(tag, out var density)) return;

        _vm.Settings.Density = density;
        var saved = UiSettingsService.TrySave(_vm.Settings, out var saveError);
        ApplyDensity(density);
        SyncSettingsToggles();
        if (!saved) _vm.ReportHostStatus(saveError + "；新的表格密度仅在本次运行中生效", isError: true);
    }

    /// <summary>表格密度：改 Grid 样式的行高，作用于所有 DataGrid。</summary>
    public static void ApplyDensity(TableDensity density)
    {
        var app = Application.Current;
        if (app is null) return;

        // 动态尺寸资源会更新已创建的行；替换样式会留下静态引用并不断延长 BasedOn 链。
        app.Resources["Grid.RowHeight"] = density == TableDensity.Compact ? 30.0 : 34.0;
    }
}
