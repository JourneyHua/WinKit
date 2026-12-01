using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WinKit;
using WinKit.Core;
using WinKit.Services;
using WinKit.Services.Development;
using WinKit.ViewModels;

namespace IntegrationProbe;

internal static class Program
{
    private const string StartupGuardMessage = "Unexpected application startup in integration probe";
    private static readonly List<string> Failures = [];
    private static readonly List<string> Passes = [];
    private static readonly List<string> BindingErrors = [];
    private static readonly List<object> LayoutMeasurements = [];
    private static readonly List<string> FixtureDirectories = [];
    private static bool _startupGuardIntercepted;
    private static MainViewModel _vm = null!;
    private static MainWindow _window = null!;
    private static App _app = null!;
    private static string _outputDir = "";
    private static string _screenshotPath = "";
    private static string _screenshotBefore = "";
    private static bool _captureScreenshot;
    private static string _settingsBefore = "";
    private static string _sourceAssembly = "";
    private static string _sourceAssemblyHash = "";
    private static readonly JsonSerializerOptions ReportOptions = new() { WriteIndented = true };

    [STAThread]
    private static int Main(string[] args)
    {
        var assemblyDir = Path.GetFullPath(Option(args, "--assembly-dir", Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "WinKit", "bin", "Release", "net10.0-windows")));
        var sourceDll = Path.Combine(assemblyDir, "WinKit.dll");
        _outputDir = Path.GetFullPath(Option(args, "--output-dir", Path.Combine(AppContext.BaseDirectory, "integration-results")));
        Directory.CreateDirectory(_outputDir);
        _screenshotPath = Path.Combine(_outputDir, "overview-1024x680.png");
        _captureScreenshot = args.Contains("--capture-screenshot", StringComparer.Ordinal);
        var reportPath = Path.Combine(_outputDir, "integration-report.json");
        _settingsBefore = Fingerprint(UiSettingsService.FilePath);
        _sourceAssembly = sourceDll;
        var loadedDll = typeof(MainViewModel).Assembly.Location;
        var loadedHash = "";
        var moduleVersionId = typeof(MainViewModel).Assembly.ManifestModule.ModuleVersionId;

        try
        {
            _screenshotBefore = ScreenshotFingerprint();
            _sourceAssemblyHash = Hash(sourceDll);
            loadedHash = Hash(loadedDll);
            if (!StringComparer.OrdinalIgnoreCase.Equals(_sourceAssemblyHash, loadedHash))
                throw new InvalidOperationException($"Loaded WinKit assembly mismatch: source {sourceDll} ({_sourceAssemblyHash}), loaded {loadedDll} ({loadedHash})");
            _app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            _app.InitializeComponent();
            _app.Startup += (_, _) => throw new InvalidOperationException(StartupGuardMessage);
            _app.DispatcherUnhandledException += (_, e) =>
            {
                if (e.Exception is InvalidOperationException x && x.Message == StartupGuardMessage)
                {
                    _startupGuardIntercepted = true;
                    e.Handled = true;
                    _app.Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => RunAcceptance(reportPath, loadedDll, loadedHash, moduleVersionId)));
                    return;
                }
                Failures.Add("DispatcherUnhandledException: " + e.Exception);
                e.Handled = true;
            };
            _app.Run();
            return Failures.Count == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Failures.Add(ex.ToString());
            try
            {
                File.WriteAllText(reportPath, JsonSerializer.Serialize(new
                {
                    Result = "FAIL", SourceAssembly = _sourceAssembly, SourceAssemblySha256 = _sourceAssemblyHash,
                    MainAssembly = loadedDll, MainAssemblySha256 = loadedHash, Mvid = moduleVersionId,
                    SourceAndLoadedMatch = _sourceAssemblyHash.Length != 0 && StringComparer.OrdinalIgnoreCase.Equals(_sourceAssemblyHash, loadedHash),
                    StartupGuardIntercepted = _startupGuardIntercepted, Failures, Passes, BindingErrors, TimeUtc = DateTimeOffset.UtcNow
                }, ReportOptions));
            }
            catch (Exception reportError) { Console.Error.WriteLine("Write report failed: " + reportError); }
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void RunAcceptance(string reportPath, string loadedDll, string loadedHash, Guid moduleVersionId)
    {
        // Keep fixture async continuations above the nested pump sentinel. ApplicationIdle
        // would otherwise inherit a context priority lower than a Background sentinel.
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(_app.Dispatcher, DispatcherPriority.Normal));
        try
        {
            VerifySettingsFixture();
            VerifyStartupCommand();
            OverviewUxFixture.Verify(Check);
            WorkflowUxFixture.Verify(Check);
            MutationSetterFixture.Verify(Check);
            var resultFixtureRoot = Path.Combine(Path.GetTempPath(), "WinKit-IntegrationProbe", Guid.NewGuid().ToString("N"));
            FixtureDirectories.Add(resultFixtureRoot);
            SystemResultUxFixture.Verify(Check, resultFixtureRoot);
            CleanupMutationGuardFixture.Verify(Check, resultFixtureRoot);
            BackupReadFixture.Verify(Check, Wait, resultFixtureRoot);
            VerifyContextMenuRollbackBinding();
            BuildWindowAndInspectBindings();
            VerifyDeferredWindowClose();
            Check(_startupGuardIntercepted, "App real Startup was intercepted before production startup side effects");
            if (BindingErrors.Count > 0) Failures.AddRange(BindingErrors.Select(e => "WPF binding: " + e));
        }
        catch (Exception ex) { Failures.Add(ex.ToString()); }
        finally { Finish(reportPath, loadedDll, loadedHash, moduleVersionId); }
    }

    private static void Finish(string reportPath, string loadedDll, string loadedHash, Guid moduleVersionId)
    {
        Check(Fingerprint(UiSettingsService.FilePath) == _settingsBefore, "real user UiSettings.json unchanged at exit");
        var report = new
        {
            Result = Failures.Count == 0 ? "PASS" : "FAIL",
            SourceAssembly = _sourceAssembly, SourceAssemblySha256 = _sourceAssemblyHash,
            MainAssembly = loadedDll, MainAssemblySha256 = loadedHash, Mvid = moduleVersionId,
            SourceAndLoadedMatch = StringComparer.OrdinalIgnoreCase.Equals(_sourceAssemblyHash, loadedHash),
            StartupGuardIntercepted = _startupGuardIntercepted, SettingsBefore = _settingsBefore, SettingsAfter = Fingerprint(UiSettingsService.FilePath),
            Failures, Passes, BindingErrors, LayoutMeasurements, Screenshot = _captureScreenshot ? _screenshotPath : null, CaptureSize = _captureScreenshot ? "WPF content of 1024x680 outer window; native chrome excluded" : null, TimeUtc = DateTimeOffset.UtcNow
        };
        try { File.WriteAllText(reportPath, JsonSerializer.Serialize(report, ReportOptions)); } catch (Exception ex) { Failures.Add("Write report failed: " + ex); }
        Console.WriteLine(JsonSerializer.Serialize(report, ReportOptions));
        if (_window is { IsVisible: true }) _window.Close();
        foreach (var directory in FixtureDirectories)
            try { if (Directory.Exists(directory)) Directory.Delete(directory, true); } catch (Exception ex) { Console.Error.WriteLine("Fixture cleanup: " + ex.Message); }
        _app.Shutdown(Failures.Count == 0 ? 0 : 1);
    }

    private static void VerifySettingsFixture()
    {
        var dir = Path.Combine(Path.GetTempPath(), "WinKit-IntegrationProbe", Guid.NewGuid().ToString("N"));
        var file = Path.Combine(dir, "ui-fixture.json");
        try
        {
            var settings = new UiSettings { WindowLeft = double.NaN, WindowTop = double.NaN };
            Check(!settings.KeepInTrayOnClose && !settings.StartInTrayOnWindowsStartup, "resident defaults are opt-out");
            Check(UiSettingsService.TrySave(settings, out var error, file), "NaN UI bounds persist to fixture path: " + error);
            var roundTrip = JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(file), new JsonSerializerOptions { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals });
            Check(roundTrip is { WindowLeft: var left, WindowTop: var top } && double.IsNaN(left) && double.IsNaN(top), "NaN default bounds round-trip through named floating-point JSON");
            settings.KeepInTrayOnClose = true;
            settings.StartInTrayOnWindowsStartup = true;
            Check(UiSettingsService.TrySave(settings, out error, file), "resident opt-in fixture saves: " + error);
            roundTrip = JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(file), new JsonSerializerOptions { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals });
            Check(roundTrip?.KeepInTrayOnClose == true && roundTrip.StartInTrayOnWindowsStartup, "resident preference persists opt-in values");
            var blocker = Path.Combine(dir, "file-as-parent");
            File.WriteAllText(blocker, "fixture");
            Check(!UiSettingsService.TrySave(settings, out var badPathError, Path.Combine(blocker, "bad.json")), "invalid fixture path fails safely: " + badPathError);
        }
        finally { try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { } }
    }

    private static void VerifyStartupCommand()
    {
        var method = typeof(ResidentSettingsService).GetMethod("StartupCommand", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingMethodException("ResidentSettingsService.StartupCommand(string?)");
        string? Invoke(string? path) => (string?)method.Invoke(null, [path]);
        var validExe = @"C:\Program Files\WinKit\WinKit.EXE";
        Check(Invoke(null) is null && Invoke(" ") is null && Invoke("WinKit.exe") is null && Invoke(@"C:\WinKit.dll") is null && Invoke(@"C:\bad""quote.exe") is null, "StartupCommand rejects blank, relative, non-exe, and quoted paths");
        Check(Invoke(validExe) == string.Concat((char)34, validExe, (char)34, " --resident"), "StartupCommand quotes absolute EXE and appends --resident");
    }

    private static void BuildWindowAndInspectBindings()
    {
        var settings = new UiSettings
        {
            LastModuleKey = "filelock", Theme = AppTheme.Light, Density = TableDensity.Compact,
            WindowWidth = 1280, WindowHeight = 820, WindowLeft = double.NaN, WindowTop = double.NaN,
            KeepInTrayOnClose = false, StartInTrayOnWindowsStartup = false
        };
        var fixtureRoot = Path.Combine(Path.GetTempPath(), "WinKit-IntegrationProbe", Guid.NewGuid().ToString("N"));
        FixtureDirectories.Add(fixtureRoot);
        var journal = new ChangeJournal(Path.Combine(fixtureRoot, "journal"));
        var ctor = typeof(MainViewModel).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(UiSettings), typeof(ChangeJournal), typeof(bool)], null)
            ?? throw new MissingMethodException("MainViewModel(settings, journal, saveSettings) may not start monitors, save settings, or update");
        _vm = (MainViewModel)ctor.Invoke([settings, journal, false]);
        var setBusyFor = typeof(MainViewModel).GetMethod("SetBusyFor", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var actionsCallback = (Action<bool>)setBusyFor.Invoke(_vm, ["securityactions"])!;
        var actionStatus = (Action<string>)typeof(MainViewModel).GetMethod("SetStatusFor", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_vm, ["securityactions"])!;
        Check(_vm.Settings.LastModuleKey == "filelock", "legacy LastModule=filelock fixture retained");
        Check(_vm.Diagnostics == _vm.NavItems.Single(i => i.Key == "diagnostics").ViewModel, "diagnostics navigation uses the single shared DiagnosticsViewModel");
        Check(_vm.NavItems.Single(i => i.Key == "overview").ViewModel is OverviewViewModel overview && overview.Diagnostics == _vm.Diagnostics, "overview and diagnostics reference the same diagnostic state");
        foreach (var item in _vm.NavItems)
        {
            item.WarmedUp = true;
            if (item.Key == "devtools" && item.Factory() is EnvironmentManagerViewModel env)
            {
                typeof(EnvironmentManagerViewModel).GetField("_initialized", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(env, true);
                // Keep the page in a representative selected-tool state without scanning the host.
                var definition = new ManagedToolDefinition("integration-probe-fixture", "合成测试工具", ManagedToolKind.Cli, "Fixture", [], [], "https://example.invalid", Notes: "仅集成探针合成数据");
                var detectedTool = new DetectedTool(definition, ToolPresence.Unknown, "", "", "", "仅合成 QA fixture");
                env.Tools.Add(detectedTool);
                env.SelectedTool = detectedTool;
                item.Instance = env;
            }
            if (item.Key == "securityactions")
                item.Instance = new SecurityActionsViewModel(actionStatus, actionsCallback, new RemediationService(store: new EmptyRecoveryStore(), isAdministrator: () => false));
        }

        var windowCtor = typeof(MainWindow).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(MainViewModel), typeof(bool)], null)
            ?? throw new MissingMethodException("MainWindow(viewModel, enableResident)");
        _window = (MainWindow)windowCtor.Invoke([_vm, false]);
        _window.Title = "WinKit IntegrationProbe (fixture only)";
        _window.ShowInTaskbar = false;
        _window.ShowActivated = false;
        _window.Width = 1280;
        _window.Height = 820;
        _window.MinWidth = 1024;
        _window.MinHeight = 680;
        _window.DataContext = _vm;
        var bindingSink = new BindingErrorListener(BindingErrors);
        PresentationTraceSources.DataBindingSource.Listeners.Add(bindingSink);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
        _window.Show();
        PumpUntil(() => _vm.SelectedNav?.Key == "overview" && _vm.CurrentViewModel is OverviewViewModel, TimeSpan.FromSeconds(5), "window Loaded initializes overview");
        Check(_vm.SelectedNav?.Key == "overview", "legacy LastModule=filelock opens overview on actual window Loaded");
        Check(GetField<object?>(_vm.Diagnostics, "_monitor") is null && GetField<object?>(_vm.Diagnostics, "_initialization") is null, "saveSettings=false leaves monitor and monitor initialization unstarted");
        PumpUntil(() => !((SecurityActionsViewModel)_vm.NavItems.Single(n => n.Key == "securityactions").ViewModel).IsBusy, TimeSpan.FromSeconds(5), "fixture recovery-store initial read finishes");
        Check(_vm.NavItems.Single(i => i.Key == "overview").WarmedUp, "pre-warmed fixture avoids live system overview refresh");

        VerifySnapshotShareAndProcessIdentity();
        BusyUxFixture.Verify(_vm, Check);
        VerifyBusyAndNavigation();
        PopulateOverviewFixtures(overview: (OverviewViewModel)_vm.CurrentViewModel!);

        RenderAndInspect("overview", width:1024, height:680);
        Check(MeasuredClientSizeFits(_window, 1024, 680), "overview content arranged inside 1024x680 outer window");
        if (_captureScreenshot)
        {
            var overviewRoot = _window.Content as FrameworkElement ?? throw new InvalidOperationException("MainWindow content root missing");
            SaveScreenshot(overviewRoot, _screenshotPath);
            Check(new FileInfo(_screenshotPath).Length > 0, "overview minimum-size screenshot written");
        }
        else Check(ScreenshotFingerprint() == _screenshotBefore, "default integration run leaves the screenshot unchanged");

        var workArea = SystemParameters.WorkArea;
        var layoutWidth = Math.Max(_window.MinWidth, Math.Min(1280, workArea.Width));
        var layoutHeight = Math.Max(_window.MinHeight, Math.Min(820, workArea.Height));
        LayoutMeasurements.Add(new
        {
            Page = "desktop-layout-target", RequestedWindowWidth = 1280, RequestedWindowHeight = 820,
            TargetWindowWidth = layoutWidth, TargetWindowHeight = layoutHeight,
            WorkAreaWidth = workArea.Width, WorkAreaHeight = workArea.Height,
            FullLargeSizeAvailable = layoutWidth == 1280 && layoutHeight == 820
        });

        foreach (var key in new[] { "overview", "diagnostics", "devtools", "securityactions", "processes" })
        {
            Navigate(key);
            if (key == "devtools")
                Check(_vm.CurrentViewModel is EnvironmentManagerViewModel environment && GetField<bool>(environment, "_initialized"), "EnvironmentManager fixture prevents real local/remote scan");
            RenderAndInspect(key, layoutWidth, layoutHeight);
            Check(MeasuredClientSizeFits(_window, layoutWidth, layoutHeight), key + " content arranged inside " + layoutWidth + "x" + layoutHeight + " outer window (requested 1280x820)");
            RenderAndInspect(key, 1024, 680);
            Check(MeasuredClientSizeFits(_window, 1024, 680), key + " content arranged inside minimum 1024x680 outer window");
        }
    }

    private static void VerifyContextMenuRollbackBinding()
    {
        var rollback = typeof(ContextMenuViewModel).GetMethod("Rollback", BindingFlags.Static | BindingFlags.NonPublic,
            null, [typeof(MenuEntry), typeof(bool)], null)
            ?? throw new MissingMethodException(nameof(ContextMenuViewModel), "Rollback(MenuEntry, bool)");
        foreach (var initiallyDisabled in new[] { false, true })
        {
            var entry = new MenuEntry { IsDisabled = initiallyDisabled };
            var callbacks = 0;
            var refreshes = 0;
            entry.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MenuEntry.IsEnabledOn)) refreshes++; };
            // Call only the production rollback branch: no VM construction or registry operation.
            Action<MenuEntry, bool> handler = (item, attemptedEnabled) =>
            {
                callbacks++;
                rollback.Invoke(null, [item, attemptedEnabled]);
            };
            entry.ToggleRequested = handler;
            var checkbox = new CheckBox();
            var binding = checkbox.SetBinding(CheckBox.IsCheckedProperty, new Binding(nameof(MenuEntry.IsEnabledOn))
            {
                Source = entry, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
            });
            DrainDispatcher();
            var direction = initiallyDisabled ? "enable" : "disable";
            Check(binding.Status == BindingStatus.Active && checkbox.IsChecked == !initiallyDisabled,
                "classic menu " + direction + " fixture starts with actual model/checkbox binding");
            checkbox.SetCurrentValue(CheckBox.IsCheckedProperty, initiallyDisabled);
            DrainDispatcher();
            Check(callbacks == 1 && ReferenceEquals(entry.ToggleRequested, handler),
                "classic menu failed " + direction + " restores callback without recursive write");
            Check(entry.IsDisabled == initiallyDisabled && entry.IsEnabledOn == !initiallyDisabled,
                "classic menu failed " + direction + " preserves original model state");
            Check(refreshes > 0 && checkbox.IsChecked == !initiallyDisabled && binding.Status == BindingStatus.Active,
                "classic menu failed " + direction + " refreshes unchanged source back into checkbox");
            BindingOperations.ClearBinding(checkbox, CheckBox.IsCheckedProperty);
        }

        var reportFailure = typeof(ContextMenuViewModel).GetMethod("RollbackFailure", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(nameof(ContextMenuViewModel), "RollbackFailure");
        var interrupted = new MenuEntry { IsDisabled = false };
        Action<MenuEntry, bool> retainedHandler = (_, _) => { };
        interrupted.ToggleRequested = retainedHandler;
        interrupted.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MenuEntry.IsDisabled)) throw new InvalidOperationException("rollback-notification-fixture");
        };
        var failure = (string)reportFailure.Invoke(null, [interrupted, true, "operation-denied-fixture"])!;
        Check(failure.Contains("operation-denied-fixture") && failure.Contains("rollback-notification-fixture"),
            "classic menu preserves both operation and rollback notification errors");
        Check(ReferenceEquals(interrupted.ToggleRequested, retainedHandler),
            "classic menu restores toggle callback when rollback property notification throws");
    }

    private static void VerifySnapshotShareAndProcessIdentity()
    {
        var diagnostics = _vm.Diagnostics;
        var processesNav = _vm.NavItems.Single(x => x.Key == "processes");
        var processVm = (ProcessManagerViewModel)processesNav.ViewModel;
        var itemType = typeof(ProcessItem);
        var allField = itemType.Assembly.GetType("WinKit.ViewModels.ProcessManagerViewModel")!.GetField("_all", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var oldIdentity = new ProcessItem { Pid = 9123, Name = "old-instance", WorkingSetBytes = 111, HandleCount = 5, CommitBytes = 777, ThreadCount = 2, StartTimeUtcTicks = 1001 };
        var newIdentity = new ProcessItem { Pid = 9123, Name = "new-instance", WorkingSetBytes = 222, HandleCount = 6, CommitBytes = 888, ThreadCount = 3, StartTimeUtcTicks = 2002 };
        var unknownIdentity = new ProcessItem { Pid = 9123, Name = "unknown-instance", WorkingSetBytes = 333, StartTimeUtcTicks = null };
        var rows = (IList)allField.GetValue(processVm)!;
        rows.Add(oldIdentity); rows.Add(newIdentity); rows.Add(unknownIdentity);
        processVm.Items.Add(oldIdentity); processVm.Items.Add(newIdentity); processVm.Items.Add(unknownIdentity);
        processVm.SelectedItem = newIdentity;
        var now = DateTimeOffset.UtcNow;
        var snapshot = new MonitoringSnapshot
        {
            IsMonitoringEnabled = true,
            CapturedAt = now,
            Processes = [new() { ProcessId = 9123, Name = "new", StartTimeUtcTicks = 2002, HandleCount = 6, CommitBytes = 888, ThreadCount = 3, WorkingSetBytes = 222 }],
            Collectors = [new() { Source = "Processes", LastSuccessfulAt = now, IsStale = false }],
            Alerts = [new() { Id = "strict-match", Source = "Processes", ProcessId = 9123, ProcessStartTimeUtcTicks = 2002, Severity = AnomalySeverity.Critical, Title = "fixture current identity", Detail = "fixture evidence" },
                      new() { Id = "unknown-start", Source = "Processes", ProcessId = 9123, ProcessStartTimeUtcTicks = null, Severity = AnomalySeverity.Critical, Title = "must never PID-only associate" },
                      new() { Id = "wrong-source", Source = "Connections", ProcessId = 9123, ProcessStartTimeUtcTicks = 2002, Severity = AnomalySeverity.Critical, Title = "must not match process row" }]
        };
        processVm.ApplySnapshot(snapshot);
        Check(ReferenceEquals(processVm.SelectedItem, newIdentity) && oldIdentity.WorkingSetBytes == 111 && newIdentity.WorkingSetBytes == 222 && newIdentity.HandleCount == 6, "ApplySnapshot preserves selection and enumeration metrics");
        Check(oldIdentity.HasMonitoringAlert == false && !oldIdentity.MonitoringText.Contains("fixture current identity"), "same PID, different start identity does not inherit alert");
        Check(newIdentity.HasCriticalMonitoringAlert && newIdentity.MonitoringText.Contains("fixture current identity"), "only exact PID plus start ticks matches process alert");
        Check(!unknownIdentity.HasMonitoringAlert && unknownIdentity.MonitoringText.Contains("启动身份未知"), "missing row start identity never falls back to PID-only matching");
        Check(diagnostics.Snapshot != snapshot, "fixture starts with shared diagnostic snapshot untouched");
        var onSnapshot = typeof(DiagnosticsViewModel).GetMethod("OnSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!;
        onSnapshot.Invoke(diagnostics, [snapshot]);
        DrainDispatcher();
        Check(ReferenceEquals(diagnostics.Snapshot, snapshot), "Diagnostics accepts fixture snapshot through production dispatcher callback");
        Check(ReferenceEquals(GetField<MonitoringSnapshot?>(processVm, "_snapshot"), snapshot), "shared diagnostics event forwards snapshot into cached process page while inactive");
        Check(processVm.Items.Count == 3 && processVm.Items[0] == oldIdentity && processVm.Items[1] == newIdentity && processVm.Items[2] == unknownIdentity, "snapshot annotation retains the exact fixture rows without process enumeration");
        Check(!newIdentity.MonitoringText.Contains("must never PID-only associate") && !newIdentity.MonitoringText.Contains("must not match process row"), "unknown start and wrong-source alerts are excluded even on matching PID");
    }

    private static void VerifyBusyAndNavigation()
    {
        var overview = _vm.NavItems.Single(x => x.Key == "overview");
        var actionsNav = _vm.NavItems.Single(x => x.Key == "securityactions");
        var devToolsNav = _vm.NavItems.Single(x => x.Key == "devtools");
        var processNav = _vm.NavItems.Single(x => x.Key == "processes");
        var processes = (ProcessManagerViewModel)processNav.ViewModel;
        typeof(ProcessManagerViewModel).GetProperty(nameof(ProcessManagerViewModel.IsBusy))!.SetValue(processes, true);
        Check(processes.IsBusy && !_vm.IsGlobalBusy && _vm.IsMainContentEnabled, "production process IsBusy local-state setter does not hold global busy (no process enumeration)");
        typeof(ProcessManagerViewModel).GetProperty(nameof(ProcessManagerViewModel.IsBusy))!.SetValue(processes, false);
        Navigate("processes");

        var pendingWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actionVm = (SecurityActionsViewModel)actionsNav.ViewModel;
        var actionRun = typeof(SecurityActionsViewModel).GetMethod("RunAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var writeTask = (Task)actionRun.Invoke(actionVm, [new Func<CancellationToken, Task>(_ => pendingWrite.Task), true])!;
        PumpUntil(() => actionVm.IsBusy && _vm.IsGlobalBusy, TimeSpan.FromSeconds(4), "security write marks local and global busy");
        Check(_vm.IsMainContentEnabled, "global write keeps non-owner page available for safe reads");
        Navigate("devtools");
        Check(_vm.SelectedNav == devToolsNav && _vm.IsMainContentEnabled && actionsNav.Instance == actionVm, "navigation and other page reads remain available during background write");
        Navigate("overview");
        Check(_vm.IsMainContentEnabled, "read-only overview remains interactive during global write");
        Navigate("securityactions");
        Check(ReferenceEquals(_vm.CurrentViewModel, actionVm) && _vm.IsMainContentEnabled, "write owner page is interactive while its own operation runs");
        pendingWrite.SetResult();
        PumpUntil(() => !actionVm.IsBusy && !_vm.IsGlobalBusy, TimeSpan.FromSeconds(4), "security write releases global busy after completion");
        Wait(writeTask);
        Navigate("devtools");
        var environment = (EnvironmentManagerViewModel)devToolsNav.ViewModel;
        var envRun = typeof(EnvironmentManagerViewModel).GetMethod("RunAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var envPending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var envLocalTask = (Task)envRun.Invoke(environment, [new Func<CancellationToken, Task>(_ => envPending.Task), false])!;
        PumpUntil(() => environment.IsWorking, TimeSpan.FromSeconds(4), "environment read fixture marks local working");
        Check(!_vm.IsGlobalBusy && _vm.IsMainContentEnabled, "read-only environment operation stays local and keeps pages enabled");
        Navigate("processes");
        Check(_vm.IsMainContentEnabled, "can leave local read in flight without application-wide lock");
        envPending.SetResult(); PumpUntil(() => !environment.IsWorking, TimeSpan.FromSeconds(4), "environment read fixture completes"); Wait(envLocalTask);

        Navigate("securityactions");
        var secondPending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstTask = (Task)actionRun.Invoke(actionVm, [new Func<CancellationToken, Task>(_ => secondPending.Task), true])!;
        PumpUntil(() => actionVm.IsBusy, TimeSpan.FromSeconds(4), "first safety operation is in flight");
        var duplicateExecuted = false;
        var secondTask = (Task)actionRun.Invoke(actionVm, [new Func<CancellationToken, Task>(_ => { duplicateExecuted = true; return Task.CompletedTask; }), true])!;
        PumpDispatcher();
        Check(secondTask.IsCompletedSuccessfully && !duplicateExecuted && _vm.IsGlobalBusy, "second mutating operation returns without executing while single write is active");
        secondPending.SetResult(); PumpUntil(() => !actionVm.IsBusy && !_vm.IsGlobalBusy, TimeSpan.FromSeconds(4), "single write fixture releases"); Wait(firstTask); Wait(secondTask);

        var readPending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readTask = (Task)actionRun.Invoke(actionVm, [new Func<CancellationToken, Task>(_ => readPending.Task), false])!;
        Check(actionVm.IsBusy && !_vm.IsGlobalBusy, "security read operation has local busy but no global lock");
        Navigate("diagnostics");
        Check(_vm.IsMainContentEnabled && _vm.IsNavigationEnabled, "diagnostics remains interactive during local recovery read");
        readPending.SetResult(); Wait(readTask);
        Navigate("overview");
    }

    private static void VerifyDeferredWindowClose()
    {
        Navigate("processes");
        var actionVm = (SecurityActionsViewModel)_vm.NavItems.Single(x => x.Key == "securityactions").ViewModel;
        var closePending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeTask = (Task)typeof(SecurityActionsViewModel).GetMethod("RunAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(actionVm, [new Func<CancellationToken, Task>(_ => closePending.Task), true])!;
        Check(actionVm.IsBusy && _vm.IsGlobalBusy && _vm.IsMainContentEnabled, "module-bound write retains security owner and keeps process browsing available");
        var closeRequested = false; var windowClosed = false;
        _vm.CloseRequested += () => closeRequested = true;
        _window.Closed += (_, _) => windowClosed = true;
        _window.Close(); PumpDispatcher();
        Check(_vm.IsClosePending && !closeRequested && !windowClosed && _window.IsVisible, "actual MainWindow.Close is deferred during in-flight write");
        closePending.SetResult();
        PumpUntil(() => closeRequested && windowClosed && !_vm.IsGlobalBusy, TimeSpan.FromSeconds(5), "actual window closes only after final busy release");
        Wait(closeTask);
    }

    private static void PopulateOverviewFixtures(OverviewViewModel overview)
    {
        var now = DateTimeOffset.Now;
        var alerts = new[]
        {
            new AnomalyAlert { Id = "process.handles:fixture-a", Source = "Processes", ProcessId = 9123, ProcessStartTimeUtcTicks = 2002, Severity = AnomalySeverity.Critical, Title = "句柄夹具 A", Detail = "合成证据，不代表真实主机风险。", Evidence = ["fixture PID + start ticks"], FirstSeen = now.AddMinutes(-2), LastSeen = now, IsStale = true },
            new AnomalyAlert { Id = "process.handles:fixture-b", Source = "Processes", Severity = AnomalySeverity.Critical, Title = "句柄夹具 B", Detail = "第二个进程实例应合并为一类。", FirstSeen = now.AddMinutes(-1), LastSeen = now },
            new AnomalyAlert { Id = "system.commit:fixture", Source = "System", Severity = AnomalySeverity.Warning, Title = "提交夹具", Detail = "仅验证建议与窄窗口布局。", FirstSeen = now.AddMinutes(-1), LastSeen = now },
            new AnomalyAlert { Id = "system.disk:fixture", Source = "System", Severity = AnomalySeverity.Warning, Title = "磁盘夹具", Detail = "清理必须先扫描预览。", FirstSeen = now.AddMinutes(-1), LastSeen = now },
            new AnomalyAlert { Id = "security.firewall:fixture", Source = "Security", Severity = AnomalySeverity.Warning, Title = "防火墙夹具", Detail = "设置入口不自动修改策略。", FirstSeen = now.AddMinutes(-1), LastSeen = now },
            new AnomalyAlert { Id = "system.physical:muted", Source = "System", Severity = AnomalySeverity.Critical, Title = "静音夹具不进入首页", Detail = "仍保留原始证据。", FirstSeen = now.AddMinutes(-1), LastSeen = now, IsMuted = true }
        }.Concat(Enumerable.Range(0, 12).Select(index => new AnomalyAlert
        {
            Id = "exposure.listener:fixture-" + index, Source = "Connections", Severity = AnomalySeverity.Information,
            Title = "普通监听夹具不进入首页", Detail = "本机监听不代表公网可达。", FirstSeen = now, LastSeen = now
        })).ToArray();
        // Apply muting only to the isolated VM; real settings remain untouched.
        var settingsField = typeof(DiagnosticsViewModel).GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var monitoringSettings = (MonitoringSettings)settingsField.GetValue(_vm.Diagnostics)!;
        settingsField.SetValue(_vm.Diagnostics, monitoringSettings with { Enabled = true, MutedRules = ["system.physical"], MuteUntil = null });
        var snapshot = new MonitoringSnapshot { CapturedAt = now, IsMonitoringEnabled = true, Alerts = alerts, Collectors = [new() { Source = "Fixture", LastSuccessfulAt = now, IsStale = false }] };
        typeof(DiagnosticsViewModel).GetMethod("OnSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_vm.Diagnostics, [snapshot]);
        DrainDispatcher();
        Check(_vm.Diagnostics.AllPriorityIssues.Count == 4 && _vm.Diagnostics.PriorityIssues.Count == 3, "home limits four grouped warning rules to three priority issues");
        Check(_vm.Diagnostics.PriorityIssues[0] is { RuleId: "process.handles", Count: 2, IsStale: true }, "home merges process instances and retains stale sibling evidence");
        Check(_vm.Diagnostics.AllPriorityIssues.All(issue => issue.RuleId != "system.physical" && !issue.RuleId.StartsWith("exposure.", StringComparison.Ordinal)), "snapshot mute and informational listeners stay out of home warnings");
        Check(_vm.Diagnostics.Alerts.Count == alerts.Length, "raw diagnostic observations and muted evidence remain available");
        overview.Cards.Clear();
        foreach (var title in new[] { "系统信息", "处理器与内存", "存储状态", "防护状态" })
            overview.Cards.Add(new OverviewCard
            {
                Title = title + " · fixture", Subtitle = "合成 QA 数据；未执行主机扫描",
                Items = [new() { Label = "状态", Value = "fixture", Detail = "仅临时测试数据", Level = "ok" }, new() { Label = "证据", Value = "8 cores / 16 GB", Detail = "非真实硬件信息", Level = "ok" }, new() { Label = "路径", Value = @"C:\Fixture", Detail = "不遍历磁盘", Level = "" }]
            });
        overview.KeyMetrics.Clear();
        foreach (var label in new[] { "内存", "已运行", "系统盘", "待重启" })
            overview.KeyMetrics.Add(new OverviewItem { Label = label, Value = "fixture", Detail = "synthetic QA", Level = "ok" });
    }

    private static void Navigate(string key)
    {
        var item = _vm.NavItems.Single(x => x.Key == key);
        item.WarmedUp = true;
        _vm.SelectedNav = item;
        PumpDispatcher();
        Check(_vm.SelectedNav == item && _vm.CurrentViewModel == item.ViewModel, "navigates to " + key);
    }

    private static void RenderAndInspect(string page, double width, double height)
    {
        _window.Width = width; _window.Height = height;
        _window.UpdateLayout(); DrainDispatcher(); _window.UpdateLayout();
        var root = FindVisualChild<ContentControl>(_window, c => c.Content == _vm.CurrentViewModel);
        if (root is null) { Failures.Add(page + " ContentControl not found"); return; }
        var expectedView = page switch
        {
            "overview" => "OverviewView", "diagnostics" => "DiagnosticsView", "devtools" => "EnvironmentManagerView",
            "securityactions" => "SecurityActionsView", "processes" => "ProcessManagerView", _ => throw new ArgumentOutOfRangeException(nameof(page))
        };
        var view = FindVisualChild<UserControl>(root, c => c.GetType().Namespace == "WinKit.Views" && c.GetType().Name == expectedView);
        Check(view is not null && ReferenceEquals(view.DataContext, _vm.CurrentViewModel), page + " resolves actual compiled " + expectedView + " with correct DataContext");
        if (view is null) return;
        if (page == "diagnostics") InspectDiagnosticGuidance(view);
        var tabs = FindVisualChild<TabControl>(view, _ => true);
        var tabsInspected = 0;
        if (tabs is not null)
        {
            for (var index = 0; index < tabs.Items.Count; index++)
            {
                tabs.SelectedIndex = index; DrainDispatcher(); _window.UpdateLayout();
                InspectBindings(view, page + "/tab-" + index); tabsInspected++;
            }
            tabs.SelectedIndex = 0; DrainDispatcher(); _window.UpdateLayout();
        }
        InspectBindings(view, page);
        var viewBounds = view.TransformToAncestor(root).TransformBounds(new Rect(0, 0, view.ActualWidth, view.ActualHeight));
        Check(view.ActualWidth > 1 && view.ActualHeight > 1 && viewBounds.Left >= -1 && viewBounds.Top >= -1 && viewBounds.Right <= root.ActualWidth + 1 && viewBounds.Bottom <= root.ActualHeight + 1,
            page + " real page bounds stay inside shell at " + width + "x" + height);
        var elements = Descendants(view).OfType<FrameworkElement>().Where(e => e.IsVisible).ToArray();
        Check(elements.All(e => double.IsFinite(e.ActualWidth) && double.IsFinite(e.ActualHeight)), page + " visible layout has finite dimensions at " + width + "x" + height);
        LayoutMeasurements.Add(new
        {
            Page = page, RequestedWindowWidth = width, RequestedWindowHeight = height,
            WindowWidth = _window.ActualWidth, WindowHeight = _window.ActualHeight,
            ShellWidth = root.ActualWidth, ShellHeight = root.ActualHeight, PageWidth = view.ActualWidth, PageHeight = view.ActualHeight,
            VisibleElements = elements.Length, TabsInspected = tabsInspected,
            ScrollViewports = elements.OfType<ScrollViewer>().Where(s => s.ActualHeight > 0).Select(s => new { s.ActualWidth, s.ActualHeight, s.ViewportHeight, s.ScrollableHeight, s.ScrollableWidth }).ToArray()
        });
        if (page == "overview") InspectOverviewVisibility(view, width, height);
    }

    private static void InspectDiagnosticGuidance(UserControl view)
    {
        var panel = Descendants(view).OfType<ContentControl>().Single(c => c.Name == "SelectedGuidancePanel");
        _vm.Diagnostics.SelectedAlert = null; DrainDispatcher(); _window.UpdateLayout();
        Check(panel.Content is null && panel.Visibility == Visibility.Collapsed, "diagnostic guidance has no content before a warning is selected");
        InspectBindings(view, "diagnostics/no-selection");
        _vm.Diagnostics.SelectedAlert = _vm.Diagnostics.Snapshot.Alerts.First(a => a.Id == "process.handles:fixture-a");
        DrainDispatcher(); _window.UpdateLayout();
        var issue = panel.Content as DiagnosticIssue;
        Check(panel.IsVisible && issue is { RuleId: "process.handles", IsStale: true }, "selecting a warning displays its factual guidance and stale state");
        var button = Descendants(panel).OfType<Button>().Single();
        Check(ReferenceEquals(button.Command, _vm.Diagnostics.OpenIssueCommand) && button.CommandParameter is DiagnosticIssue { RuleId: "process.handles" }, "selected diagnostic guidance binds its action and exact issue");
        Check(Descendants(panel).OfType<TextBlock>().Any(t => t.IsVisible && t.Text == issue?.Recommendation), "selected diagnostic guidance displays its concrete recommendation");
        InspectBindings(view, "diagnostics/selected-guidance");
        _vm.Diagnostics.SelectedAlert = null; DrainDispatcher(); _window.UpdateLayout();
        Check(panel.Content is null && panel.Visibility == Visibility.Collapsed, "clearing selection removes the guidance template safely");
        InspectBindings(view, "diagnostics/cleared-selection");
    }

    private static void InspectBindings(DependencyObject root, string page)
    {
        foreach (var element in Descendants(root).Prepend(root))
        {
            var values = element.GetLocalValueEnumerator();
            while (values.MoveNext())
            {
                var property = values.Current.Property;
                var expression = BindingOperations.GetBindingExpressionBase(element, property);
                if (expression?.Status is BindingStatus.PathError or BindingStatus.UpdateSourceError or BindingStatus.UpdateTargetError)
                {
                    var binding = BindingOperations.GetBinding(element, property);
                    var path = binding?.Path?.Path ?? "<unknown path>";
                    var context = element.GetValue(FrameworkElement.DataContextProperty)?.GetType().Name ?? "<null>";
                    var text = element is TextBlock textBlock ? ", text=\"" + textBlock.Text + "\"" : "";
                    BindingErrors.Add(page + ": " + element.GetType().Name + "." + property.Name + " path=" + path + " context=" + context + text + " => " + expression.Status);
                }
            }
        }
    }

    private static void InspectOverviewVisibility(UserControl view, double width, double height)
    {
        var overview = (OverviewViewModel)_vm.NavItems.Single(x => x.Key == "overview").ViewModel;
        var elements = Descendants(view).OfType<FrameworkElement>().ToArray();
        var scroll = elements.OfType<ScrollViewer>().First();
        scroll.ScrollToTop(); DrainDispatcher(); _window.UpdateLayout();
        var details = elements.OfType<Expander>().Single(e => Equals(e.Header, "系统、硬件与技术明细"));
        Check(!details.IsExpanded, "home hardware and technical details start collapsed at " + width + "x" + height);
        var titles = elements.OfType<TextBlock>().Where(t => overview.Cards.Any(c => c.Title == t.Text)).ToArray();
        Check(titles.All(t => !t.IsVisible), "collapsed hardware cards do not add visible text to home");
        var issues = elements.OfType<ItemsControl>().Single(e => System.Windows.Automation.AutomationProperties.GetName(e) == "首页优先问题");
        Check(issues.Items.Count == 3, "real home view binds only three grouped issues");
        var issueButtons = Descendants(issues).OfType<Button>().Where(b => b.DataContext is DiagnosticIssue).ToArray();
        Check(issueButtons.Length == 3 && issueButtons.All(b => ReferenceEquals(b.Command, _vm.Diagnostics.OpenIssueCommand) && b.CommandParameter is DiagnosticIssue { Recommendation.Length: > 0, ActionLabel.Length: > 0 }), "each visible issue binds a concrete recommendation and action command");
        var texts = elements.OfType<TextBlock>().Where(t => t.IsVisible).ToArray();
        Check(!texts.Any(t => t.Text is "普通监听夹具不进入首页" or "静音夹具不进入首页"), "listener observations and muted warnings are not repeated on home");
        Check(texts.Any(t => t.Text.Contains("证据已过期", StringComparison.Ordinal)), "grouped stale evidence remains explicit");
        Check(texts.Any(t => t.Text == "严重" && Equals(t.Foreground, _app.TryFindResource("Brush.Danger"))) && texts.Any(t => t.Text == "警告" && Equals(t.Foreground, _app.TryFindResource("Brush.Warn"))), "group severity labels retain distinct danger and warning theme brushes");
        var issueBorders = Descendants(issues).OfType<Border>().ToArray();
        Check(issueBorders.Any(b => b.DataContext is DiagnosticIssue { Severity: AnomalySeverity.Critical } && Equals(b.BorderBrush, _app.TryFindResource("Brush.DangerSoftBorder")))
            && issueBorders.Any(b => b.DataContext is DiagnosticIssue { Severity: AnomalySeverity.Warning } && Equals(b.BorderBrush, _app.TryFindResource("Brush.WarnSoftBorder"))), "home critical and warning cards retain distinct theme borders");
        var elevate = elements.OfType<Button>().Single(b => Equals(b.Content, "以管理员身份重新启动"));
        Check(ReferenceEquals(elevate.Command, _vm.ElevateCommand) && elevate.Visibility == (_vm.ShowElevateButton ? Visibility.Visible : Visibility.Collapsed), "home administrator command and visibility bind through Window.DataContext");
        var footerElevate = Descendants(_window).OfType<Button>().Single(b => Equals(b.Content, "以管理员身份重新启动") && ReferenceEquals(b.Style, _app.TryFindResource("BtnSmall")));
        Check(ReferenceEquals(footerElevate.Command, _vm.ElevateCommand) && footerElevate.Visibility == elevate.Visibility, "sidebar offers the same administrator restart entry without navigating to a restricted page");
        var notice = elements.OfType<Border>().Single(b => System.Windows.Automation.AutomationProperties.GetName(b) == "监测采集状态");
        var expectedNotice = string.IsNullOrWhiteSpace(_vm.Diagnostics.MonitoringNotice) ? Visibility.Collapsed : Visibility.Visible;
        Check(notice.Visibility == expectedNotice, "home monitoring notice is visible exactly when its message is nonempty");
        Check(_window.Icon is not null, "actual window loads the packaged application icon");
        details.IsExpanded = true; DrainDispatcher(); _window.UpdateLayout();
        var expandedTitles = Descendants(details).OfType<TextBlock>().Count(t => t.IsVisible && overview.Cards.Any(c => c.Title == t.Text));
        Check(expandedTitles == overview.Cards.Count, "hardware detail cards remain accessible by expanding the section");
        var reachableTitles = 0;
        foreach (var title in Descendants(details).OfType<TextBlock>().Where(t => overview.Cards.Any(c => c.Title == t.Text)))
        {
            title.BringIntoView(); DrainDispatcher(); _window.UpdateLayout();
            var rect = title.TransformToAncestor(scroll).TransformBounds(new Rect(0, 0, title.ActualWidth, title.ActualHeight));
            if (Rect.Intersect(rect, new Rect(0, 0, scroll.ActualWidth, scroll.ActualHeight)).Height > 1) reachableTitles++;
        }
        Check(reachableTitles == overview.Cards.Count, "every expanded hardware card is reachable by scrolling at " + width + "x" + height);
        details.IsExpanded = false; scroll.ScrollToTop(); DrainDispatcher(); _window.UpdateLayout();
        LayoutMeasurements.Add(new { Page = "overview-priority-visibility", RequestedWindowWidth = width, RequestedWindowHeight = height, WindowWidth = _window.ActualWidth, WindowHeight = _window.ActualHeight, PriorityIssues = issues.Items.Count, HardwareCards = overview.Cards.Count, DetailsCollapsed = !details.IsExpanded });
    }

    private static void SaveScreenshot(FrameworkElement element, string path)
    {
        var width = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));
        var background = new DrawingVisual();
        using (var dc = background.RenderOpen())
            dc.DrawRectangle(_window.Background ?? Brushes.White, null, new Rect(0, 0, width, height));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(background);
        // Render the arranged root directly, not an auto-bounded VisualBrush that can
        // re-scale scroll extents or omit the native Window background.
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path); encoder.Save(output);
    }

    private static bool MeasuredClientSizeFits(Window window, double width, double height)
    {
        var client = window.Content as FrameworkElement;
        var content = FindVisualChild<ContentControl>(window, c => c.Content == _vm.CurrentViewModel);
        return client is not null && content is not null && Math.Abs(window.ActualWidth - width) < 1 && Math.Abs(window.ActualHeight - height) < 1
            && content.ActualWidth > 0 && content.ActualHeight > 0 && content.ActualWidth <= client.ActualWidth + 1 && content.ActualHeight <= client.ActualHeight + 1;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i); yield return child;
            foreach (var grandchild in Descendants(child)) yield return grandchild;
        }
    }

    private static T? FindVisualChild<T>(DependencyObject root, Func<T, bool> predicate) where T : DependencyObject
    {
        if (root is T match && predicate(match)) return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var found = FindVisualChild(VisualTreeHelper.GetChild(root, i), predicate);
            if (found is not null) return found;
        }
        return null;
    }

    private static void DrainDispatcher()
    {
        for (var i = 0; i < 3; i++) PumpDispatcher();
    }
    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.SystemIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }
    private static void PumpUntil(Func<bool> predicate, TimeSpan timeout, string description)
    {
        var timer = Stopwatch.StartNew();
        while (!predicate() && timer.Elapsed < timeout)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.SystemIdle, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }
        Check(predicate(), description);
    }
    private static void Wait(Task task)
    {
        var timer = Stopwatch.StartNew();
        while (!task.IsCompleted && timer.Elapsed < TimeSpan.FromSeconds(4)) PumpDispatcher();
        if (!task.IsCompleted) throw new TimeoutException("Fixture task did not finish");
        task.GetAwaiter().GetResult();
    }
    private sealed class EmptyRecoveryStore : IRemediationRecoveryStore
    {
        public IReadOnlyList<RemediationRecoveryRecord> Load() => [];
        public void Save(RemediationRecoveryRecord record, byte[]? originalConfig = null) => throw new InvalidOperationException("fixture store is read-only");
        public byte[] ReadOriginalConfig(string id) => throw new InvalidOperationException("fixture store is read-only");
    }

    private static T GetField<T>(object instance, string name) => (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;
    private static string Option(string[] args, string name, string fallback)
    {
        var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
    }
    private static string Hash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
    private static string Fingerprint(string path) => File.Exists(path) ? Hash(path) : "<missing>";
    private static string ScreenshotFingerprint() => File.Exists(_screenshotPath) ? $"{File.GetLastWriteTimeUtc(_screenshotPath):O}:{Fingerprint(_screenshotPath)}" : "<missing>";
    private static void Check(bool condition, string description)
    {
        if (condition) Passes.Add(description); else Failures.Add(description);
    }

    private sealed class BindingErrorListener(List<string> errors) : TraceListener
    {
        public override void Write(string? message) { }
        public override void WriteLine(string? message) { if (!string.IsNullOrWhiteSpace(message)) errors.Add(message); }
    }
}
