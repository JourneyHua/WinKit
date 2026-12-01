using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows;
using WinKit.Core;
using WinKit.Services;

namespace WinKit.ViewModels;

public sealed class DuplicateViewModel : ObservableObject, IModule
{
    private readonly DuplicateFinderService _service = new();
    private readonly Action<string> _status;
    private readonly Action<bool>? _setBusy;
    private CancellationTokenSource? _cts;
    private readonly ResettableObservableCollection<DuplicateGroup> _groups;
    private int _rootsVersion;

    private bool _isBusy;
    private bool _includeHidden;
    private string _minSizeText = "1 MB";
    private string _summary = "";
    private string _errorText = "";

    public DuplicateViewModel(Action<string> status, Action<bool>? setBusy = null)
    {
        _status = status;
        _setBusy = setBusy;

        Roots = new ObservableCollection<string>();
        _groups = new ResettableObservableCollection<DuplicateGroup>();
        Groups = _groups;

        ScanCommand = new RelayCommand(() => _ = ScanAsync(), () => !IsBusy && Roots.Count > 0);
        CancelCommand = new RelayCommand(Cancel, () => IsBusy && _cts is { IsCancellationRequested: false });
        AddRootCommand = new RelayCommand(AddRoot, () => !IsBusy);
        RemoveRootCommand = new RelayCommand(p => RemoveRoot(p as string),
            p => !IsBusy && p is string root && Roots.Contains(root));
        ClearRootsCommand = new RelayCommand(ClearRoots, () => !IsBusy && Roots.Count > 0);
        ClearResultsCommand = new RelayCommand(ClearResults, () => !IsBusy && Groups.Count > 0);
        DeleteGroupDuplicatesCommand = new RelayCommand(p => _ = DeleteGroupDuplicatesAsync(p as DuplicateGroup),
            p => DuplicateFinderService.CanAutomaticallyRecycle && !IsBusy && p is DuplicateGroup group && group.Count > 1 && Groups.Contains(group));
        OpenFileFolderCommand = new RelayCommand(p => OpenFileFolder(p as DuplicateFile));
        DeleteFileCommand = new RelayCommand(p => _ = DeleteFileAsync(p as DuplicateFile),
            p => DuplicateFinderService.CanAutomaticallyRecycle && !IsBusy && p is DuplicateFile file && Groups.Any(g => g.Count > 1 && g.Files.Contains(file)));
        SelectCommonRootsCommand = new RelayCommand(AddCommonRoots, () => !IsBusy);

        Groups.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasGroups));
            ClearResultsCommand.RaiseCanExecuteChanged();
            DeleteGroupDuplicatesCommand.RaiseCanExecuteChanged();
            DeleteFileCommand.RaiseCanExecuteChanged();
        };

        Roots.CollectionChanged += (_, _) =>
        {
            _rootsVersion++;
            _groups.ReplaceAll(Array.Empty<DuplicateGroup>());
            SummaryText = "";
            ErrorText = "";
            ScanCommand.RaiseCanExecuteChanged();
        };
    }

    public ObservableCollection<string> Roots { get; }
    public ObservableCollection<DuplicateGroup> Groups { get; }

    public RelayCommand ScanCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand AddRootCommand { get; }
    public RelayCommand RemoveRootCommand { get; }
    public RelayCommand ClearRootsCommand { get; }
    public RelayCommand ClearResultsCommand { get; }
    public RelayCommand DeleteGroupDuplicatesCommand { get; }
    public RelayCommand OpenFileFolderCommand { get; }
    public RelayCommand DeleteFileCommand { get; }
    public RelayCommand SelectCommonRootsCommand { get; }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!Set(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(CanEditScanOptions));
            ScanCommand.RaiseCanExecuteChanged();
            ClearResultsCommand.RaiseCanExecuteChanged();
            DeleteGroupDuplicatesCommand.RaiseCanExecuteChanged();
            DeleteFileCommand.RaiseCanExecuteChanged();
        }
    }

    public bool CanEditScanOptions => !IsBusy;

    public bool IncludeHidden
    {
        get => _includeHidden;
        set { if (!IsBusy && Set(ref _includeHidden, value)) InvalidateScanResults(); }
    }

    public string MinSizeText
    {
        get => _minSizeText;
        set { if (!IsBusy && Set(ref _minSizeText, value)) InvalidateScanResults(); }
    }

    public string SummaryText
    {
        get => _summary;
        private set => Set(ref _summary, value);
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

    public bool HasGroups => Groups.Count > 0;

    public string RecycleSafetyText => DuplicateFinderService.AutomaticRecycleUnavailableReason;

    public void Refresh()
    {
        if (!IsBusy && Roots.Count > 0 && !HasGroups && string.IsNullOrEmpty(SummaryText))
            _ = ScanAsync();
    }

    private void AddCommonRoots()
    {
        if (IsBusy) return;

        var candidates = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            // 「下载」可被移到其它位置，先按已知文件夹 FOLDERID_Downloads 解析。
            Shortcuts.GetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"))
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
        };

        var added = 0;
        foreach (var dir in candidates)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            if (Roots.Contains(dir, StringComparer.OrdinalIgnoreCase)) continue;
            Roots.Add(dir);
            added++;
        }

        _status($"已加入 {added} 个常用目录");
    }

    private void AddRoot()
    {
        if (IsBusy) return;

        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择要扫描重复文件的文件夹",
            Multiselect = false
        };

        if (dialog.ShowDialog() != true || IsBusy) return;
        if (Roots.Contains(dialog.FolderName, StringComparer.OrdinalIgnoreCase)) return;

        Roots.Add(dialog.FolderName);
    }

    private void RemoveRoot(string? root)
    {
        if (IsBusy || string.IsNullOrWhiteSpace(root)) return;
        Roots.Remove(root);
    }

    private void ClearRoots()
    {
        if (IsBusy) return;
        Roots.Clear();
    }

    private static long ParseMinSize(string text, out string? error)
    {
        error = null;
        var raw = (text ?? "").Trim().ToUpperInvariant();
        if (raw.Length == 0) return 1024;

        var units = new (string Suffix, long Factor)[]
        {
            ("GB", 1024L * 1024 * 1024),
            ("MB", 1024L * 1024),
            ("KB", 1024L),
            ("B", 1L)
        };

        foreach (var (suffix, factor) in units)
        {
            if (!raw.EndsWith(suffix, StringComparison.Ordinal)) continue;

            var numberPart = raw[..^suffix.Length].Trim();
            if (!double.TryParse(numberPart, out var value) || !double.IsFinite(value)
                || value < 0 || value * factor >= 9223372036854775808d)
            {
                error = $"无法识别的最小体积：{text}";
                return 1024;
            }

            return (long)(value * factor);
        }

        if (double.TryParse(raw, out var bytes) && double.IsFinite(bytes)
            && bytes >= 0 && bytes < 9223372036854775808d) return (long)bytes;

        error = $"无法识别的最小体积：{text}";
        return 1024;
    }

    private void InvalidateScanResults()
    {
        _rootsVersion++;
        _groups.ReplaceAll(Array.Empty<DuplicateGroup>());
        ErrorText = "";
        SummaryText = "扫描条件已更改，请重新扫描";
    }

    private void ClearResults()
    {
        if (IsBusy || Groups.Count == 0) return;
        _groups.ReplaceAll(Array.Empty<DuplicateGroup>());
        ErrorText = "";
        SummaryText = "结果已清空";
        _status(SummaryText);
    }

    private void Cancel()
    {
        if (!IsBusy || _cts is null || _cts.IsCancellationRequested) return;
        _cts.Cancel();
        CancelCommand.RaiseCanExecuteChanged();
        _status("已请求取消…");
    }

    private async Task ScanAsync()
    {
        if (IsBusy) return;

        if (Roots.Count == 0)
        {
            MessageBox.Show("请先添加至少一个要扫描的文件夹（可以点「加入常用文件夹」快速开始）。",
                "WinKit", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var minSize = ParseMinSize(MinSizeText, out var sizeError);
        if (sizeError is not null)
        {
            MessageBox.Show(sizeError, "WinKit", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var scanRoots = Roots.ToArray();
        var includeHidden = IncludeHidden;
        var rootsVersion = _rootsVersion;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        IsBusy = true;
        ErrorText = "";
        _groups.ReplaceAll(Array.Empty<DuplicateGroup>());
        SummaryText = "正在扫描…";

        try
        {
            var (groups, error) = await Task.Run(
                () => _service.Find(scanRoots, minSize, includeHidden, s => _status(s), token), token);

            if (rootsVersion != _rootsVersion)
            {
                ErrorText = "扫描范围已变化，本次结果已丢弃，请重新扫描";
                SummaryText = "扫描未应用";
                _status(ErrorText);
                return;
            }

            ErrorText = error ?? "";

            _groups.ReplaceAll(groups);

            if (error is not null || token.IsCancellationRequested)
            {
                var cancelled = token.IsCancellationRequested || error == "已取消扫描";
                ErrorText = error ?? "已取消扫描";
                SummaryText = cancelled
                    ? $"扫描已取消，结果不完整（已发现 {groups.Count} 组）"
                    : $"扫描失败：{error}（已发现 {groups.Count} 组，结果不完整）";
                _status(SummaryText);
                return;
            }

            SummaryText = DuplicateFinderService.Summarize(groups);
            _status($"重复文件扫描完成：{groups.Count} 组");
        }
        catch (OperationCanceledException)
        {
            ErrorText = "已取消扫描";
            SummaryText = "扫描已取消，结果不完整";
            _status(SummaryText);
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            SummaryText = $"扫描失败：{ex.Message}";
            _status(SummaryText);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            IsBusy = false;
        }
    }

    private Task DeleteGroupDuplicatesAsync(DuplicateGroup? group)
    {
        if (IsBusy || group is null || group.Files.Count < 2 || !Groups.Contains(group))
            return Task.CompletedTask;

        // 默认保留路径字典序最先列出的那份；与单文件清理使用相同的复核流程。
        return DeleteFilesAsync(group, group.Files.Skip(1), group.Files[0].FullPath);
    }

    private Task DeleteFileAsync(DuplicateFile? file)
    {
        if (IsBusy || file is null) return Task.CompletedTask;
        var group = Groups.FirstOrDefault(g => g.Files.Contains(file));
        var targetPath = DuplicateFinderService.NormalizePath(file.FullPath);
        var keep = group?.Files.FirstOrDefault(f =>
            DuplicateFinderService.NormalizePath(f.FullPath) is { } path &&
            !StringComparer.OrdinalIgnoreCase.Equals(path, targetPath));
        if (group is null || targetPath is null || keep is null)
        {
            ErrorText = "无法确认同组的另一份保留文件，请重新扫描";
            _status(ErrorText);
            return Task.CompletedTask;
        }

        return DeleteFilesAsync(group, new[] { file }, keep.FullPath);
    }

    private Task DeleteFilesAsync(DuplicateGroup group, IEnumerable<DuplicateFile> files, string keepPath)
    {
        ErrorText = DuplicateFinderService.AutomaticRecycleUnavailableReason;
        _status(ErrorText);
        return Task.CompletedTask;
    }

    private void OpenFileFolder(DuplicateFile? file)
    {
        if (file is null) return;

        try
        {
            Native.RevealInExplorer(file.FullPath);
        }
        catch (Exception ex)
        {
            _status($"打开失败：{ex.Message}");
        }
    }

    private sealed class ResettableObservableCollection<T> : ObservableCollection<T>
    {
        public void ReplaceAll(IEnumerable<T> items)
        {
            var replacement = items.ToArray();
            CheckReentrancy();
            Items.Clear();
            foreach (var item in replacement) Items.Add(item);
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }
}
