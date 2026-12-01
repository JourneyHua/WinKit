# IntegrationProbe

WPF STA integration acceptance against the **actual prebuilt Release WinKit.dll**. The project has an assembly reference, not a ProjectReference; it never builds main sources or copies production source/model implementations. Build the main Release application first.

## Run

From the WinKit repository root:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools/IntegrationProbe/Run.ps1
```

The runner uses the current user’s `dotnet-sdk/dotnet.exe` when present, otherwise `dotnet` from PATH. It preserves the current Windows identity and keeps TEMP, CLI home, packages and artifacts inside this tool directory. ASP.NET certificate generation is disabled. Optional parameters: `-Dotnet`, `-AssemblyDir`, `-OutputDir`. `-AssemblyDir` must contain an already-built `WinKit.dll`. The copied runtime assembly must have exactly the same SHA256 as that binary; the report records SHA256 and MVID.

Direct commands, with the Windows/.NET environment already supplied:

```powershell
$assemblyDir = (Resolve-Path src/WinKit/bin/Release/net10.0-windows).Path
dotnet build tools/IntegrationProbe/IntegrationProbe.csproj -c Release "-p:WinKitAssemblyDir=$assemblyDir"
dotnet tools/IntegrationProbe/bin/Release/net10.0-windows/IntegrationProbe.dll --assembly-dir $assemblyDir --output-dir tools/IntegrationProbe/artifacts
```

`Run.ps1` writes `tools/IntegrationProbe/artifacts/integration-report.json` by default; run directly without `--output-dir`, the probe writes `integration-results/integration-report.json` next to `IntegrationProbe.dll`. Screenshots are disabled unless `--capture-screenshot` is supplied directly to the probe. An optional screenshot contains the arranged WPF client area, excluding native title-bar chrome.

## Coverage and safety

- Actual `App.InitializeComponent`, with a Startup exception guard before production startup side effects; actual internal `MainViewModel(settings, journal, false)` and `MainWindow(vm, false)`. Legacy LastModule=filelock still opens Overview on real Loaded.
- Shared Diagnostics instance plus its production snapshot event; production `ProcessManagerViewModel.ApplySnapshot` strict `(PID, start ticks)`/source matching, unknown identity rejection, enumeration metrics and selection retention.
- Module-local read-only busy; module-bound SetBusyFor owner across navigation; one mutating fixture at a time and actual MainWindow Close deferred until the final busy release. Cancelling a committed update cancels its preparation token, resets restart state and raises the state notification for a retry. All action delegates only await in-memory fixture tasks.
- UiSettings defaults/NaN fixture JSON round trip, opt-in persistence and invalid-path handling; pure Resident StartupCommand validation/quoting. No HKCU Run call. Real user UI settings are fingerprinted before/after.
- Actual compiled Overview, Diagnostics (every tab), EnvironmentManager (every tab), SecurityActions and ProcessManager views at outer size 1024×680 and a second target up to 1280×820 bounded by the desktop work area, while preserving the window minimum. Reports distinguish requested, target and actual sizes and explicitly record unavailable large-size coverage. Exact size assertions, binding checks, finite/bounded page layout and Overview priority, action and collapsed-detail checks remain enabled.
- The redesigned Overview groups warnings, excludes muted/informational observations, caps the list at three, preserves stale evidence, binds administrator actions through the actual window DataContext, and keeps hardware cards collapsed until expanded. Every expanded card must remain reachable by scrolling; severity borders, muted-warning summary and actual two-way context-menu rollback bindings are checked.
- Production restore-status, comparison-coverage and cleanup summaries keep unknown/error/partial states visible. Cache-service lifecycle fixtures inject their query, state-transition and cleanup delegates; they never call SCM or clean a real cache. The duplicate-file view has no recycle action. A joint fixture calls the production recycle service and verifies its refusal reason, zero moved files, both public UI commands disabled and both file contents preserved. Busy/update-preparation and direct private-entry refusal checks remain. Backup-list fixtures retain valid rows beside unreadable/malformed entries, expose the error and clear it after a successful refresh.
- No real monitor/update launch, environment scan, install, remediation or registry mutation. Pre-warmed pages skip refresh; EnvironmentManager uses `_initialized=true` and a clearly synthetic selected DetectedTool. SecurityActions uses an in-memory empty recovery store. Only explicit fixture files are written.

The nested dispatcher test pump runs below Normal-priority async continuations, avoiding false timeouts from an inherited ApplicationIdle synchronization context. EnvironmentManager’s `SelectedTool.Name`, `.Detail` and `.SupportText` bindings produce PathError when SelectedTool is null; a synthetic selected tool exercises the actual contract without scanning the host. A cleared-selection state is not asserted as a missing-property error.

## Isolated layout smoke package

`Build-TextSmoke.ps1 -OutputDirectory <fresh-directory>` copies tracked product sources and replaces the screenshot helper in that copy. `-PackageKind self-contained` is the default; `-PackageKind framework-dependent` produces a single EXE without a runtime and requires .NET 10 Desktop Runtime (Windows x64). The main workflow selects the latter for ordinary master pushes, matching its delivery package. That copy also selects explicit update UI rejection checks: the real production service must reject the framework-dependent download, leave no ready/partial file and keep restart blocked while preserving the window and PATH draft. Both modes retain the other page/layout checks; successful ready/draft/restart checks run in self-contained mode. `fixture.json` records the package kind, update UI mode, source revision and executable SHA256; the fixture is never shipped.

## Interpretation

Exit 0 / Result PASS means the listed fixtures and layout contracts passed. Exit 1 preserves all failures and binding paths; it does not authorize real operations. Finite/bounded layout checks do not replace manual accessibility or interactive QA for every possible data set.
