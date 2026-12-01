using System.Collections.ObjectModel;
using System.Windows;
using WinKit.Core;
using WinKit.Services;

namespace WinKit.ViewModels;

public sealed class CategoryNode : ObservableObject
{
    private int _count = -1;

    public RegistryCategory Kind { get; init; }
    public string Title { get; init; } = "";
    public string Description { get; init; } = "";

    public int Count
    {
        get => _count;
        set
        {
            if (Set(ref _count, value)) OnPropertyChanged(nameof(CountText));
        }
    }

    public string CountText => _count < 0 ? "" : _count.ToString();
}

public sealed class RegistryAuditViewModel : ObservableObject, IModule
{
    private readonly RegistryAuditService _service;
    private readonly Action<string> _status;
    private readonly Action<bool>? _setBusy;

    private CategoryNode? _selectedCategory;
    private CategoryNode? _loadedCategory;
    private string _searchText = "";
    private bool _onlyInvalid = true;
    private string _noteText = "";
    private string _summaryText = "";
    private bool _isBusy;

    public RegistryAuditViewModel(ChangeJournal journal, Action<string> status, Action<bool>? setBusy = null)
    {
        _service = new RegistryAuditService(journal);
        _status = status;
        _setBusy = setBusy;

        Categories = new ObservableCollection<CategoryNode>
        {
            new() { Kind = RegistryCategory.Startup, Title = "启动项", Description = "Run / RunOnce / Winlogon，指向的文件不存在即标为可疑" },
            new() { Kind = RegistryCategory.ContextMenu, Title = "右键菜单", Description = "各位置域的条目汇总（管理请去右键菜单页）" },
            new() { Kind = RegistryCategory.FileAssoc, Title = "文件关联", Description = ".ext → ProgID → 打开命令" },
            new() { Kind = RegistryCategory.UninstallInfo, Title = "卸载信息", Description = "卸载程序已失效的记录" },
            new() { Kind = RegistryCategory.InvalidClsid, Title = "失效残留", Description = "CLSID 指向的 DLL/EXE 已不存在" },
            new() { Kind = RegistryCategory.Policies, Title = "策略与限制", Description = "Policies 树下的限制项，只展示不代删" },
            new() { Kind = RegistryCategory.PathEnv, Title = "环境变量 / PATH", Description = "PATH 里已不存在的目录" }
        };

        Items = new ObservableCollection<RegistryItem>();
        RefreshCommand = new RelayCommand(() => Load(SelectedCategory), () => !IsBusy && SelectedCategory is not null);
        ScanAllCategoriesCommand = new RelayCommand(() => _ = ScanAllCategoriesAsync(), () => !IsBusy);
        RemoveCommand = new RelayCommand(p => _ = RemoveAsync(p as RegistryItem),
            p => !IsBusy && HasCurrentCategory && p is RegistryItem { CanRemove: true } item && Items.Contains(item));
        RemoveAllCommand = new RelayCommand(() => _ = RemoveAllAsync(), () => !IsBusy && CanRemoveAll);
        CopyPathCommand = new RelayCommand(p => CopyPath(p as RegistryItem));
        CopyDetailCommand = new RelayCommand(p => CopyDetail(p as RegistryItem));
        OpenRegeditCommand = new RelayCommand(p => OpenRegedit(p as RegistryItem));

        _selectedCategory = Categories[0];
    }

    public ObservableCollection<CategoryNode> Categories { get; }

    public ObservableCollection<RegistryItem> Items { get; }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand ScanAllCategoriesCommand { get; }

    public RelayCommand RemoveCommand { get; }

    public RelayCommand RemoveAllCommand { get; }

    public RelayCommand CopyPathCommand { get; }

    public RelayCommand CopyDetailCommand { get; }
    public RelayCommand OpenRegeditCommand { get; }

    private bool HasCurrentCategory => _loadedCategory is not null && ReferenceEquals(_loadedCategory, SelectedCategory);

    public bool CanRemoveAll => HasCurrentCategory && Items.Any(i => i.CanRemove);

    public string RemoveAllText => $"清理全部可疑项（{Items.Count(i => i.CanRemove)}）";

    public CategoryNode? SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (!Set(ref _selectedCategory, value)) return;
            OnPropertyChanged(nameof(CanRemoveAll));
            RefreshCommand.RaiseCanExecuteChanged();
            RemoveCommand.RaiseCanExecuteChanged();
            RemoveAllCommand.RaiseCanExecuteChanged();
            Load(value);
        }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (Set(ref _searchText, value)) ApplyFilter();
        }
    }

    public bool OnlyInvalid
    {
        get => _onlyInvalid;
        set
        {
            if (Set(ref _onlyInvalid, value)) ApplyFilter();
        }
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

    public string SummaryText
    {
        get => _summaryText;
        private set => Set(ref _summaryText, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value))
            {
                RefreshCommand.RaiseCanExecuteChanged();
                ScanAllCategoriesCommand.RaiseCanExecuteChanged();
                RemoveCommand.RaiseCanExecuteChanged();
                RemoveAllCommand.RaiseCanExecuteChanged();
            }
        }
    }

    private async Task<T> RunGlobalWriteAsync<T>(Func<Task<T>> action)
    {
        if (!MutationGuard.CanWrite(this))
            throw new InvalidOperationException("当前有其他系统操作正在进行，未执行清理。请稍后重试。");
        _setBusy?.Invoke(true);
        try { return await action(); }
        finally { _setBusy?.Invoke(false); }
    }

    private async Task RunGlobalWriteAsync(Func<Task> action)
    {
        if (!MutationGuard.CanWrite(this))
            throw new InvalidOperationException("当前有其他系统操作正在进行，未执行清理。请稍后重试。");
        _setBusy?.Invoke(true);
        try { await action(); }
        finally { _setBusy?.Invoke(false); }
    }

    private async Task ScanAllCategoriesAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        SetError("");

        try
        {
            var totalInvalid = 0;
            RegistryAuditResult? currentResult = null;
            var activeCat = SelectedCategory ?? Categories[0];

            foreach (var cat in Categories)
            {
                _status($"正在全分类体检：{cat.Title}…");
                var res = await Task.Run(() => _service.Load(cat.Kind));
                var invalidCount = res.Items.Count(i => i.IsInvalid);
                cat.Count = invalidCount;
                totalInvalid += invalidCount;
                if (cat == activeCat)
                {
                    currentResult = res;
                }
            }

            if (currentResult is not null && ReferenceEquals(SelectedCategory, activeCat))
            {
                _loadedCategory = activeCat;
                _all = currentResult.Items;
                NoteText = currentResult.Note ?? "";
                _scannedText = currentResult.Truncated
                    ? $"已扫描 {currentResult.Scanned} 项（超过上限，结果可能不完整）"
                    : $"已扫描 {currentResult.Scanned} 项";
                ApplyFilter();
            }
            else if (!ReferenceEquals(SelectedCategory, activeCat))
            {
                // 体检期间用户切了分类：不能把旧分类的数据灌进新分类的视图
                _pendingCategory = SelectedCategory;
            }

            _status($"全分类体检完成：7 个分类共发现 {totalInvalid} 个可疑项");
        }
        catch (Exception ex)
        {
            SetError($"全分类体检失败：{ex.Message}");
            _status($"全分类体检失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
            FlushPendingCategory();
        }
    }

    private List<RegistryItem> _all = new();
    private string _scannedText = "";
    private CategoryNode? _pendingCategory;

    public void Refresh() => Load(SelectedCategory);

    private void Load(CategoryNode? category)
    {
        if (category is null) return;

        if (IsBusy)
        {
            // 扫描中切换分类：记下来，等当前扫描结束再补扫，不能静默丢弃
            _pendingCategory = category;
            return;
        }

        _ = LoadAsync(category);
    }

    private async Task LoadAsync(CategoryNode category)
    {
        if (IsBusy)
        {
            _pendingCategory = category;
            return;
        }

        IsBusy = true;
        try
        {
            _status($"正在扫描：{category.Title}…");

            // 失效残留/文件关联要遍历上万个 CLSID，必须离开 UI 线程
            var result = await Task.Run(() => _service.Load(category.Kind));

            if (!ReferenceEquals(SelectedCategory, category))
            {
                _pendingCategory = SelectedCategory;
                return;
            }

            _loadedCategory = category;
            _all = result.Items;
            category.Count = result.Items.Count(i => i.IsInvalid);
            NoteText = result.Note ?? "";
            _scannedText = result.Truncated
                ? $"已扫描 {result.Scanned} 项（超过上限，结果可能不完整）"
                : $"已扫描 {result.Scanned} 项";

            ApplyFilter();
            SetError("");
            _status($"{category.Title}：扫描完成");
        }
        catch (Exception ex)
        {
            _status($"扫描失败：{ex.Message}");
            SetError($"扫描「{category.Title}」失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
            FlushPendingCategory();
        }
    }

    private void FlushPendingCategory()
    {
        var pending = _pendingCategory;
        _pendingCategory = null;
        if (pending is not null && !IsBusy) Load(pending);
    }

    private void ApplyFilter()
    {
        Items.Clear();
        var keyword = _searchText.Trim();

        var query = _all
            .Where(i => !_onlyInvalid || i.IsInvalid)
            .Where(i => keyword.Length == 0
                        || i.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                        || i.Detail.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                        || i.KeyPath.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            .OrderBy(i => i.StatusOrder)
            .ThenBy(i => i.Name, StringComparer.CurrentCulture);

        foreach (var item in query) Items.Add(item);
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        if (_loadedCategory is null) return;
        var invalid = _all.Count(i => i.IsInvalid);
        _loadedCategory.Count = invalid;
        SummaryText = $"{_scannedText} · 可疑 {invalid} 项 · 当前显示 {Items.Count} 项";
        OnPropertyChanged(nameof(CanRemoveAll));
        OnPropertyChanged(nameof(RemoveAllText));
        RemoveCommand.RaiseCanExecuteChanged();
        RemoveAllCommand.RaiseCanExecuteChanged();
    }

    private async Task RemoveAllAsync()
    {
        if (IsBusy || !CanRemoveAll) return;
        var targets = Items.Where(i => i.CanRemove).ToList();
        if (targets.Count == 0) return;
        if (targets.Any(i => i.Hive == HiveKind.LocalMachine) && Native.RequireAdmin("批量清理注册表项") is { } adminNeeded)
        {
            SetError(adminNeeded);
            return;
        }
        var categoryTitle = _loadedCategory?.Title ?? "注册表项";
        IsBusy = true;

        try
        {
            var preview = string.Join("\n• ", targets.Take(8).Select(t => t.Name));
            if (targets.Count > 8) preview += $"\n…等共 {targets.Count} 项";

            var result = MessageBox.Show(
                Application.Current.MainWindow,
                $"将一次性清理当前列表中的 {targets.Count} 个可疑项：\n\n• {preview}\n\n" +
                "整批操作会合并保存为 1 份快照，点一次「撤销上一步」即可整批恢复。确定继续吗？",
                "批量清理可疑项", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);

            if (result != MessageBoxResult.OK) return;

            SetError("");
            _status($"正在保存快照并清理 {targets.Count} 项…");
            var removed = await RunGlobalWriteAsync(() => Task.Run(() => _service.RemoveBatch(targets, categoryTitle)));
            await ReloadAfterCleanupAsync();
            _status($"已批量清理 {removed} 项");
        }
        catch (Exception ex)
        {
            SetError($"批量清理失败：{ex.Message}");
            _status("批量清理失败");
        }
        finally
        {
            IsBusy = false;
            FlushPendingCategory();
        }
    }

    private async Task ReloadAfterCleanupAsync()
    {
        // 同键条目共享指纹；先移除旧证据，重扫失败时也不能继续使用过期条目。
        _loadedCategory = null;
        _all.Clear();
        ApplyFilter();
        var category = SelectedCategory;
        if (category is null) return;
        var result = await Task.Run(() => _service.Load(category.Kind));
        if (!ReferenceEquals(SelectedCategory, category))
        {
            _pendingCategory = SelectedCategory;
            return;
        }
        _loadedCategory = category;
        _all = result.Items;
        NoteText = result.Note ?? "";
        _scannedText = result.Truncated
            ? $"已扫描 {result.Scanned} 项（超过上限，结果可能不完整）"
            : $"已扫描 {result.Scanned} 项";
        ApplyFilter();
    }

    private void CopyPath(RegistryItem? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.CopyablePath)) return;
        try
        {
            Clipboard.SetText(item.CopyablePath);
            _status($"已复制路径：{item.CopyablePath}");
        }
        catch (Exception)
        {
            // 剪贴板被占用时忽略
        }
    }

    private void CopyDetail(RegistryItem? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.Detail)) return;
        try
        {
            Clipboard.SetText(item.Detail);
            _status("已复制详情");
        }
        catch (Exception)
        {
            // 剪贴板被占用时忽略
        }
    }

    private void OpenRegedit(RegistryItem? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.CopyablePath)) return;
        if (Native.OpenInRegedit(item.CopyablePath))
            _status($"已在注册表编辑器中定位：{item.Name}");
        else
            _status("无法打开注册表编辑器");
    }

    private async Task RemoveAsync(RegistryItem? item)
    {
        if (IsBusy || item is null || !HasCurrentCategory || !Items.Contains(item)) return;
        if (item.Hive == HiveKind.LocalMachine && Native.RequireAdmin("删除注册表项") is { } adminNeeded)
        {
            SetError(adminNeeded);
            return;
        }
        IsBusy = true;

        try
        {
            if (!item.CanRemove)
            {
                MessageBox.Show(
                    Application.Current.MainWindow,
                    "这一项没有可证明的失效证据，WinKit 不允许删除。\n\n" +
                    "如果你确定要处理，请到 regedit 里手动操作，或先在右键菜单页禁用。",
                    "不允许删除", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var removalText = item.EntryText is not null
                ? $"从 PATH 移除：{item.EntryText}\n同名段共 {RegistryAuditService.CountPathSegments(item)} 处，将一并移除。" +
                  (RegistryAuditService.RemovesWholePathValue(item) ? "\n移除后 PATH 不再包含任何目录段，将删除整个 Path 值。" : "")
                : item.ValueName is null ? "（整个键）" : $"值：{item.ValueName}";
            var result = MessageBox.Show(
                Application.Current.MainWindow,
                $"将删除：\n{item.KeyPath}\n{removalText}\n\n" +
                "删除前会自动保存快照，可用「撤销上一步」恢复。确定继续吗？",
                "清理注册表项", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);

            if (result != MessageBoxResult.OK) return;

            SetError("");
            _status($"正在保存快照并清理「{item.Name}」…");
            await RunGlobalWriteAsync(() => Task.Run(() => _service.Remove(item)));
            await ReloadAfterCleanupAsync();
            _status($"已清理：{item.Name}");
        }
        catch (Exception ex)
        {
            SetError($"删除失败：{ex.Message}");
            _status("删除失败");
        }
        finally
        {
            IsBusy = false;
            FlushPendingCategory();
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
