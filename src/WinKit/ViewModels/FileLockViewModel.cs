using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using WinKit.Core;
using WinKit.Services;

namespace WinKit.ViewModels;

public sealed class FileLockViewModel : ObservableObject, IModule
{
    private readonly IFileLockViewService _service;
    private readonly Action<string> _status;
    private readonly Action<bool>? _setBusy;
    private readonly Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult, MessageBoxResult> _confirm;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<bool>? _canWriteOverride;
    private string _pathText = "";
    private string _resultText = "请选择或拖入文件/文件夹，然后查询占用范围。";
    private string _queriedPath = "";
    private string _errorText = "";
    private bool _isBusy;
    private int _pathVersion;
    private FileOperationPreview? _preview;
    private FileLockScanResult? _scan;
    private CancellationTokenSource? _operationCts;

    public FileLockViewModel(Action<string> status, Action<bool>? setBusy = null)
        : this(status, setBusy, new FileLockService(), ShowConfirmation, Task.Delay)
    {
    }

    internal FileLockViewModel(Action<string> status, Action<bool>? setBusy,
        IFileLockViewService service,
        Func<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult, MessageBoxResult> confirm,
        Func<TimeSpan, CancellationToken, Task> delay,
        Func<bool>? canWriteOverride = null)
    {
        _status = status;
        _setBusy = setBusy;
        _service = service;
        _confirm = confirm;
        _delay = delay;
        _canWriteOverride = canWriteOverride;
        Lockers = new ObservableCollection<FileLocker>();
        BrowseFileCommand = new RelayCommand(BrowseFile, () => !IsBusy);
        BrowseFolderCommand = new RelayCommand(BrowseFolder, () => !IsBusy);
        ScanCommand = new RelayCommand(() => _ = ScanAsync(), () => !IsBusy && !string.IsNullOrWhiteSpace(PathText));
        UnlockCommand = new RelayCommand(() => _ = UnlockAsync(), CanUnlock);
        DeleteCommand = new RelayCommand(() => _ = DeleteAsync(), CanDelete);
        CancelCommand = new RelayCommand(Cancel, () => IsBusy);
        CopyPathCommand = new RelayCommand(p => CopyPath(p as FileLocker));
        OpenFolderCommand = new RelayCommand(p => OpenFolder(p as FileLocker));
        ClearCommand = new RelayCommand(Clear, () => !IsBusy);
    }

    public ObservableCollection<FileLocker> Lockers { get; }
    public RelayCommand BrowseFileCommand { get; }
    public RelayCommand BrowseFolderCommand { get; }
    public RelayCommand ScanCommand { get; }
    public RelayCommand UnlockCommand { get; }
    public RelayCommand DeleteCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand CopyPathCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public RelayCommand ClearCommand { get; }

    public string PathText
    {
        get => _pathText;
        set
        {
            if (IsBusy)
            {
                OnPropertyChanged(nameof(PathText));
                return;
            }
            if (!Set(ref _pathText, value ?? "")) return;
            _pathVersion++;
            ResetResults();
            ResultText = string.IsNullOrWhiteSpace(value)
                ? "请选择或拖入文件/文件夹，然后查询占用范围。"
                : "目标已修改，请查询占用范围后再执行操作。";
            UpdateCommands();
        }
    }

    public string QueriedPath
    {
        get => _queriedPath;
        private set
        {
            if (Set(ref _queriedPath, value)) OnPropertyChanged(nameof(HasCurrentResults));
        }
    }

    public bool HasCurrentResults => _preview is not null
        && string.Equals(QueriedPath, NormalizeInput(PathText), StringComparison.OrdinalIgnoreCase);
    public bool HasScope => _preview is not null;
    public string ScopeText => _preview?.ScopeText ?? "";
    public string ResultText
    {
        get => _resultText;
        private set => Set(ref _resultText, value);
    }

    public string ErrorText
    {
        get => _errorText;
        private set
        {
            if (Set(ref _errorText, value)) OnPropertyChanged(nameof(HasError));
        }
    }
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    public bool HasLockers => Lockers.Count > 0;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!Set(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(CanChangeTarget));
            UpdateCommands();
        }
    }
    public bool CanChangeTarget => !IsBusy;

    private bool CanUnlock() => !IsBusy && HasCurrentResults && HasLockers;
    private bool CanDelete() => !IsBusy && HasCurrentResults && _preview?.CanMutate == true && _scan is not null;

    private bool CanWrite() => _canWriteOverride?.Invoke() ?? MutationGuard.CanWrite(this);

    private static MessageBoxResult ShowConfirmation(string message, string caption, MessageBoxButton button, MessageBoxImage image, MessageBoxResult defaultResult)
        => MessageBox.Show(message, caption, button, image, defaultResult);

    public void Refresh()
    {
        if (!IsBusy && !string.IsNullOrWhiteSpace(PathText)) _ = ScanAsync();
    }

    public void AcceptDroppedPath(string path)
    {
        if (!CanChangeTarget) return;
        PathText = path;
        _ = ScanAsync();
    }

    public void ReportDropRejected(string message)
    {
        if (IsBusy) return;
        ResultText = message;
        SetError(message);
    }

    private void BrowseFile()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要检查的文件",
            CheckFileExists = true,
            Multiselect = false
        };
        var current = NormalizeInput(PathText);
        if (File.Exists(current)) dialog.InitialDirectory = Path.GetDirectoryName(current);
        if (dialog.ShowDialog(Application.Current.MainWindow) == true) PathText = dialog.FileName;
    }

    private void BrowseFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择要检查的文件夹",
            Multiselect = false
        };
        var current = NormalizeInput(PathText);
        if (Directory.Exists(current)) dialog.FolderName = current;
        if (dialog.ShowDialog(Application.Current.MainWindow) == true) PathText = dialog.FolderName;
    }

    private async Task ScanAsync()
    {
        if (IsBusy) return;
        var path = NormalizeInput(PathText);
        if (string.IsNullOrWhiteSpace(path))
        {
            ResultText = "请先选择或粘贴文件或文件夹路径。";
            return;
        }
        var version = _pathVersion;
        await RunBusyAsync(async token =>
        {
            ResultText = "正在读取目标范围并查询占用…";
            SetError("");
            var bundle = await ReadTargetAsync(path, token);
            if (version == _pathVersion) ApplyBundle(path, bundle);
        });
    }

    private async Task UnlockAsync()
    {
        if (!CanUnlock() || !CanWrite()) return;
        var path = QueriedPath;
        var version = _pathVersion;
        var confirmedScope = _preview!;
        var targets = Lockers.ToArray();
        var response = _confirm(
            $"目标范围：\n{confirmedScope.ScopeText}\n\n将只向可核验的普通桌面程序发送正常关闭请求。解除占用不会删除文件或文件夹。\n\n当前占用进程：\n{FormatLockers(targets)}\n\n继续请求正常关闭吗？",
            "解除占用", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (response != MessageBoxResult.Yes || !CanWrite()
            || version != _pathVersion || !ReferenceEquals(confirmedScope, _preview)) return;

        await RunBusyAsync(async token =>
        {
            var result = await ResolveLocksAsync(path, version, confirmedScope, token);
            if (version != _pathVersion) return;
            if (result)
                ResultText = "占用已解除；未执行任何删除。";
            else if (_scan is { Lockers.Count: > 0 })
                ResultText = $"仍有 {_scan.Lockers.Count} 个占用进程；没有删除任何文件。";
        });
    }

    private async Task DeleteAsync()
    {
        if (!CanDelete() || !CanWrite()) return;
        var path = QueriedPath;
        var version = _pathVersion;
        var confirmedScope = _preview!;
        var response = _confirm(
            $"永久删除确认\n\n{confirmedScope.ScopeText}\n\n此操作会永久删除以上目标范围内的项目，无法撤销，也不会安排重启后删除。删除前会先请求占用程序正常关闭；若仍被占用，会再次询问是否结束经过身份核验的非关键进程。\n\n{FormatLockCoverageDetails(_scan!)}\n\n确定永久删除吗？",
            "强制删除", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (response != MessageBoxResult.Yes || !CanWrite()
            || version != _pathVersion || !ReferenceEquals(confirmedScope, _preview)) return;

        await RunBusyAsync(async token =>
        {
            ResultText = "已确认永久删除；正在重新核验目标并解除占用…";
            if (!await ResolveLocksAsync(path, version, confirmedScope, token, allowDeleteWithUnresolved: true)) return;
            if (version != _pathVersion) return;

            var final = await ReadTargetAsync(path, token);
            if (!await TargetStillMatchesAsync(confirmedScope, token)
                || !FileOperationService.SameSnapshot(confirmedScope, final.Preview)
                || !final.Preview.CanMutate)
            {
                ApplyBundle(path, final);
                SetError("最终核验发现目标范围或身份发生变化；已取消删除，请重新检查并确认。");
                ResultText = "最终核验未通过，没有删除目标。";
                return;
            }

            var lockCoverageDetails = FormatLockCoverageDetails(final.Scan);
            var knownLockers = final.Scan.Lockers.Count == 0 ? "" :
                $"仍报告 {final.Scan.Lockers.Count} 个占用进程；逐项删除会分别报告失败项。\n{FormatLockers(final.Scan.Lockers)}";
            ResultText = "正在永久删除已确认范围…取消操作无法恢复已删除项目。";
            var deleteResult = await Task.Run(() => _service.DeleteTarget(confirmedScope, token), token);
            ResultText = deleteResult.Summary;
            SetError(JoinDetails(lockCoverageDetails, knownLockers, FormatDeleteDetails(deleteResult)));
            _status(deleteResult.Summary);

            if (deleteResult.Completed)
            {
                ResetResults();
                QueriedPath = "";
                OnPropertyChanged(nameof(HasCurrentResults));
                ResultText = lockCoverageDetails.Length == 0
                    ? $"已永久删除：{path}"
                    : $"已永久删除：{path}（占用查询存在覆盖限制，逐项删除均成功）";
                _status(ResultText);
            }
            else if (!deleteResult.Cancelled)
            {
                var refreshed = await ReadTargetAsync(path, CancellationToken.None);
                if (version == _pathVersion) ApplyBundle(path, refreshed);
                ResultText = deleteResult.Summary;
                SetError(JoinDetails(lockCoverageDetails, knownLockers, FormatDeleteDetails(deleteResult)));
            }
        });
    }

    // For both unlock and delete: request graceful close, refresh actual identities/locks, then ask separately before any force action.
    private async Task<bool> ResolveLocksAsync(string path, int version, FileOperationPreview confirmedScope, CancellationToken token, bool allowDeleteWithUnresolved = false)
    {
        if (!await TargetStillMatchesAsync(confirmedScope, token))
        {
            var changed = await ReadTargetAsync(path, token);
            if (version == _pathVersion) ApplyBundle(path, changed);
            SetError("确认后目标范围已变化，已停止操作；请重新查询并确认。");
            return false;
        }

        var fresh = await ReadTargetAsync(path, token);
        if (!FileOperationService.SameSnapshot(confirmedScope, fresh.Preview)
            || allowDeleteWithUnresolved && !fresh.Preview.CanMutate)
        {
            if (version == _pathVersion) ApplyBundle(path, fresh);
            SetError("确认后目标范围或目录身份发生变化，已停止操作。");
            return false;
        }
        if (!fresh.Scan.IsComplete && !allowDeleteWithUnresolved)
        {
            ApplyBundle(path, fresh);
            SetError("占用查询覆盖不完整，不能确认文件范围内的全部占用；没有结束进程。");
            return false;
        }
        ApplyBundle(path, fresh);
        if (fresh.Scan.Lockers.Count == 0)
        {
            if (!allowDeleteWithUnresolved && fresh.Scan.HasLimitedDirectoryCoverage)
            {
                SetError("Restart Manager 不能查询目录句柄；无法确认整个文件夹范围均已解除占用。");
                return false;
            }
            return true;
        }

        var gracefulTargets = fresh.Scan.Lockers.Where(locker => locker.CanGracefullyClose).ToArray();
        var closeResults = await Task.Run(() =>
        {
            var results = new List<(string Name, int Pid, bool Ok, string Message)>();
            foreach (var locker in gracefulTargets)
            {
                token.ThrowIfCancellationRequested();
                var (ok, message) = _service.RequestGracefulClose(locker);
                results.Add((locker.ProcessName, locker.ProcessId, ok, message));
            }
            return results;
        }, token);
        if (gracefulTargets.Length > 0)
            await _delay(TimeSpan.FromMilliseconds(1200), token);

        fresh = await ReadTargetAsync(path, token);
        if (!await TargetStillMatchesAsync(confirmedScope, token)
            || !FileOperationService.SameSnapshot(confirmedScope, fresh.Preview))
        {
            ApplyBundle(path, fresh);
            SetError("正常关闭请求后目标范围发生变化；已停止后续操作。");
            return false;
        }
        ApplyBundle(path, fresh);
        if (!fresh.Scan.IsComplete && !allowDeleteWithUnresolved)
        {
            SetError("刷新后的占用查询不完整；没有结束任何进程。");
            return false;
        }
        if (fresh.Scan.Lockers.Count == 0)
        {
            if (!allowDeleteWithUnresolved && fresh.Scan.HasLimitedDirectoryCoverage)
            {
                SetError("正常关闭请求后，Restart Manager 仍不能查询目录句柄；无法确认整个文件夹范围均已解除占用。");
                return false;
            }
            return true;
        }

        var forceTargets = fresh.Scan.Lockers.Where(locker => locker.CanKill && !locker.IsCritical).ToArray();
        if (forceTargets.Length == 0)
        {
            SetError((allowDeleteWithUnresolved
                    ? "剩余占用进程无法安全结束；将继续尝试已确认范围内的逐项删除。\n"
                    : "剩余占用进程无法确认身份或非关键状态，不能结束。没有删除目标。\n") +
                string.Join("\n", fresh.Scan.Lockers.Select(locker => $"{locker.ProcessName} (PID {locker.ProcessId})：{locker.Note}")));
            return allowDeleteWithUnresolved;
        }

        var gracefulSummary = closeResults.Count == 0 ? "没有可请求正常关闭的桌面程序。" :
            string.Join("\n", closeResults.Select(item => $"{item.Name} (PID {item.Pid})：{item.Message}"));
        var forceConfirmation = _confirm(
            $"目标仍被占用：\n{confirmedScope.ScopeText}\n\n以下进程身份已刷新并核验为非关键进程。确认后只结束列出的单个进程，不结束子进程；未保存的数据可能丢失。\n\n{FormatLockers(forceTargets)}\n\n此前正常关闭请求：\n{gracefulSummary}\n\n是否继续结束这些进程？",
            "单独确认结束占用进程", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (version != _pathVersion || token.IsCancellationRequested)
        {
            SetError("目标已切换或操作已取消；没有执行强制结束或删除。");
            return false;
        }
        if (forceConfirmation != MessageBoxResult.Yes)
        {
            SetError(allowDeleteWithUnresolved
                ? "未确认结束进程；没有执行强制结束，将继续尝试已确认范围内的逐项删除。"
                : "未确认结束进程；没有执行强制结束，也没有删除目标。");
            return allowDeleteWithUnresolved;
        }

        if (!await TargetStillMatchesAsync(confirmedScope, token))
        {
            var changed = await ReadTargetAsync(path, token);
            if (version == _pathVersion) ApplyBundle(path, changed);
            SetError("强制结束确认期间目标范围或身份发生变化；没有结束任何进程，也没有删除目标。");
            return false;
        }

        var forceResults = await Task.Run(() =>
        {
            var results = new List<(string Name, int Pid, bool Ok, string Message)>();
            foreach (var locker in forceTargets)
            {
                token.ThrowIfCancellationRequested();
                var (ok, message) = _service.ForceTerminate(locker);
                results.Add((locker.ProcessName, locker.ProcessId, ok, message));
            }
            return results;
        }, token);
        await _delay(TimeSpan.FromMilliseconds(1200), token);
        fresh = await ReadTargetAsync(path, token);
        if (!await TargetStillMatchesAsync(confirmedScope, token)
            || !FileOperationService.SameSnapshot(confirmedScope, fresh.Preview))
        {
            ApplyBundle(path, fresh);
            SetError("结束请求后目标范围发生变化；已停止后续操作。\n" + FormatActionResults(forceResults));
            return false;
        }
        ApplyBundle(path, fresh);
        if (!fresh.Scan.IsComplete || fresh.Scan.Lockers.Count != 0 || fresh.Scan.HasLimitedDirectoryCoverage)
        {
            var lockText = fresh.Scan.Lockers.Count == 0 ? "占用查询覆盖不完整或未覆盖目录句柄。" :
                $"仍有 {fresh.Scan.Lockers.Count} 个占用进程。\n{FormatLockers(fresh.Scan.Lockers)}";
            if (allowDeleteWithUnresolved)
            {
                SetError($"结束请求后仍存在未确认的占用；将继续尝试已确认范围内的逐项删除。\n{FormatActionResults(forceResults)}\n{lockText}");
                return true;
            }
            SetError($"结束请求后仍无法确认目标已解除占用；没有删除目标。\n{FormatActionResults(forceResults)}\n{lockText}");
            return false;
        }
        return true;
    }

    private async Task<bool> TargetStillMatchesAsync(FileOperationPreview scope, CancellationToken token)
        => await Task.Run(() => _service.TargetMatchesCurrent(scope, token), token);

    private async Task<ScanBundle> ReadTargetAsync(string path, CancellationToken token)
        => await Task.Run(() =>
        {
            var preview = _service.InspectTarget(path, token);
            var scan = _service.ScanTarget(preview, token);
            return new ScanBundle(preview, scan);
        }, token);

    private async Task RunBusyAsync(Func<CancellationToken, Task> operation)
    {
        if (IsBusy) return;
        IsBusy = true;
        _setBusy?.Invoke(true);
        _operationCts = new CancellationTokenSource();
        try
        {
            await operation(_operationCts.Token);
        }
        catch (OperationCanceledException)
        {
            ResultText = "操作已取消；已完成的文件删除无法自动撤销。";
            _status(ResultText);
        }
        catch (Exception ex)
        {
            ResultText = $"操作失败：{ex.Message}";
            SetError(ResultText);
            _status(ResultText);
        }
        finally
        {
            _operationCts.Dispose();
            _operationCts = null;
            _setBusy?.Invoke(false);
            IsBusy = false;
        }
    }

    private void ApplyBundle(string path, ScanBundle bundle)
    {
        _preview = bundle.Preview;
        _scan = bundle.Scan;
        QueriedPath = path;
        Lockers.Clear();
        foreach (var locker in bundle.Scan.Lockers) Lockers.Add(locker);
        OnPropertyChanged(nameof(HasLockers));
        OnPropertyChanged(nameof(HasCurrentResults));
        OnPropertyChanged(nameof(HasScope));
        OnPropertyChanged(nameof(ScopeText));

        var summary = bundle.Scan.Lockers.Count > 0
            ? $"在所选范围内发现 {bundle.Scan.Lockers.Count} 个占用进程。"
            : bundle.Scan.IsComplete ? "所选范围内未发现占用进程。" : "占用查询覆盖不完整，不能据此认为目标已解除占用。";
        if (bundle.Preview.MutationBlockReason is not null) summary += $" 删除受保护：{bundle.Preview.MutationBlockReason}";
        if (bundle.Preview.Issues.Count > 0) summary += " 范围读取不完整。";
        if (bundle.Scan.SkippedReparsePoints.Count > 0)
            summary += $" 已跳过 {bundle.Scan.SkippedReparsePoints.Count} 个链接目标，只处理链接本身。";
        if (bundle.Scan.HasLimitedDirectoryCoverage)
            summary += $" Restart Manager 未查询 {bundle.Scan.SkippedDirectories.Count} 个目录句柄；文件夹解锁无法据此确认完整。";
        ResultText = summary;
        var errors = bundle.Preview.Issues.Concat(bundle.Scan.Errors).ToList();
        if (bundle.Scan.HasLimitedDirectoryCoverage)
            errors.Add($"Restart Manager 不支持目录资源查询；未覆盖目录句柄数：{bundle.Scan.SkippedDirectories.Count}。");
        if (bundle.Preview.MutationBlockReason is not null) errors.Add(bundle.Preview.MutationBlockReason);
        SetError(string.Join("\n", errors.Distinct(StringComparer.Ordinal)));
        _status(summary);
        UpdateCommands();
    }

    private static string FormatLockers(IEnumerable<FileLocker> lockers)
        => string.Join("\n", lockers.Select(locker =>
            $"• {locker.ProcessName} (PID {locker.ProcessId}) — {locker.AppTypeText}; {locker.ExecutablePath}\n  占用项：{string.Join("；", locker.LockedPaths)}"));

    private static string FormatActionResults(IEnumerable<(string Name, int Pid, bool Ok, string Message)> results)
        => string.Join("\n", results.Select(item => $"{item.Name} (PID {item.Pid})：{item.Message}"));

    private static string FormatLockCoverageDetails(FileLockScanResult scan)
    {
        var details = scan.Errors.ToList();
        if (scan.HasLimitedDirectoryCoverage)
            details.Add($"Restart Manager 未覆盖 {scan.SkippedDirectories.Count} 个目录句柄；将通过逐项删除报告受占用或无法访问的项目。");
        if (!scan.IsComplete && details.Count == 0)
            details.Add("占用查询覆盖不完整。");
        return string.Join("\n", details.Distinct(StringComparer.Ordinal));
    }

    private static string JoinDetails(params string?[] details)
        => string.Join("\n", details.Where(detail => !string.IsNullOrWhiteSpace(detail)).Distinct(StringComparer.Ordinal));

    private static string FormatDeleteDetails(FileOperationResult result)
    {
        var details = result.Failures.Select(item => $"失败：{item.Path} — {item.Reason}")
            .Concat(result.UnremovedPaths.Select(path => $"仍未删除：{path}"))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (details.Length == 0) return "";
        const int maxItems = 80;
        var shown = details.Take(maxItems).ToList();
        if (details.Length > shown.Count) shown.Add($"…另有 {details.Length - shown.Count} 项未显示。");
        return string.Join("\n", shown);
    }

    private void Cancel() => _operationCts?.Cancel();

    private void CopyPath(FileLocker? locker)
    {
        if (locker is null) return;
        try
        {
            Clipboard.SetText(string.IsNullOrWhiteSpace(locker.ExecutablePath)
                ? $"{locker.ProcessName} (PID {locker.ProcessId})" : locker.ExecutablePath);
            _status("已复制进程路径");
        }
        catch (Exception ex) { SetError("复制失败：" + ex.Message); }
    }

    private void OpenFolder(FileLocker? locker)
    {
        if (locker is null || string.IsNullOrWhiteSpace(locker.ExecutablePath)) return;
        try { Native.RevealInExplorer(locker.ExecutablePath); }
        catch (Exception ex) { _status($"打开失败：{ex.Message}"); }
    }

    private void Clear()
    {
        if (IsBusy) return;
        PathText = "";
        ResultText = "请选择或拖入文件/文件夹，然后查询占用范围。";
        UpdateCommands();
    }

    private void ResetResults()
    {
        _preview = null;
        _scan = null;
        QueriedPath = "";
        Lockers.Clear();
        OnPropertyChanged(nameof(HasLockers));
        OnPropertyChanged(nameof(HasCurrentResults));
        OnPropertyChanged(nameof(HasScope));
        OnPropertyChanged(nameof(ScopeText));
        SetError("");
    }

    private void UpdateCommands()
    {
        BrowseFileCommand.RaiseCanExecuteChanged();
        BrowseFolderCommand.RaiseCanExecuteChanged();
        ScanCommand.RaiseCanExecuteChanged();
        UnlockCommand.RaiseCanExecuteChanged();
        DeleteCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
        ClearCommand.RaiseCanExecuteChanged();
    }

    private static string NormalizeInput(string? path) => (path ?? "").Trim().Trim('"');
    private void SetError(string? message) => ErrorText = message ?? "";

    private sealed record ScanBundle(FileOperationPreview Preview, FileLockScanResult Scan);
}
