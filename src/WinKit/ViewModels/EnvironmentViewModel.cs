using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using WinKit.Core;
using WinKit.Services;
using WinKit.Views;

namespace WinKit.ViewModels;

public sealed class EnvironmentViewModel : ObservableObject, IModule
{
    private readonly EnvironmentService _service;
    private readonly Action<string> _status;
    private readonly Action<bool>? _setBusy;
    private readonly bool _canEditMachinePath = Native.IsElevated();
    private readonly Func<EnvScope, string> _readPath;
    private readonly Func<List<EnvVarItem>> _readVariables;
    private readonly Dictionary<EnvScope, PathDraft> _pathDrafts = new();
    private bool _displayingPath;

    private sealed class PathDraft
    {
        public PathDraft(string raw, IEnumerable<PathEntry> entries)
        {
            BaselineRaw = LatestRaw = raw;
            Entries = entries.ToList();
            BaselineEntries = Entries.Select(e => e.Raw).ToArray();
        }

        public string BaselineRaw { get; }
        public string LatestRaw { get; set; }
        private string[] BaselineEntries { get; }
        public List<PathEntry> Entries { get; set; }
        public bool IsDirty => HasConflict || !BaselineEntries.SequenceEqual(Entries.Select(e => e.Raw), StringComparer.Ordinal);
        public bool HasConflict => !string.Equals(BaselineRaw, LatestRaw, StringComparison.Ordinal);
    }

    private bool _isBusy;
    private string _searchText = "";
    private string _summary = "";
    private EnvVarItem? _selectedVar;
    private EnvScope _pathScope = EnvScope.User;

    public EnvironmentViewModel(ChangeJournal journal, Action<string> status, Action<bool>? setBusy = null)
        : this(journal, status, setBusy, null, null)
    {
    }

    // 可注入只读快照，供冒烟检查验证草稿生命周期，不触碰真实环境变量。
    internal EnvironmentViewModel(ChangeJournal journal, Action<string> status, Action<bool>? setBusy,
        Func<EnvScope, string>? readPath, Func<List<EnvVarItem>>? readVariables)
    {
        _service = new EnvironmentService(journal);
        _status = status;
        _setBusy = setBusy;
        _readPath = readPath ?? (scope => _service.GetRawPath(scope));
        _readVariables = readVariables ?? (() => _service.LoadAll());

        All = new List<EnvVarItem>();
        Vars = new ObservableCollection<EnvVarItem>();
        PathEntries = new ObservableCollection<PathEntry>();

        RefreshCommand = new RelayCommand(Refresh, () => !IsBusy);
        EditCommand = new RelayCommand(p => Edit(p as EnvVarItem), p => !IsBusy && p is EnvVarItem);
        AddCommand = new RelayCommand(Add, () => !IsBusy);
        DeleteCommand = new RelayCommand(p => Delete(p as EnvVarItem), p => !IsBusy && p is EnvVarItem { IsPath: false });
        CopyCommand = new RelayCommand(p => Copy(p as EnvVarItem));

        ShowUserPathCommand = new RelayCommand(() => SetPathScope(EnvScope.User), () => !IsBusy);
        ShowMachinePathCommand = new RelayCommand(() => SetPathScope(EnvScope.Machine), () => !IsBusy);
        AddPathEntryCommand = new RelayCommand(AddPathEntry, () => CanEditPath);
        RemovePathEntryCommand = new RelayCommand(p => RemovePathEntry(p as PathEntry),
            p => CanEditPath && p is PathEntry entry && PathEntries.Contains(entry));
        MovePathUpCommand = new RelayCommand(p => MovePath(p as PathEntry, -1), p => CanMovePath(p as PathEntry, -1));
        MovePathDownCommand = new RelayCommand(p => MovePath(p as PathEntry, 1), p => CanMovePath(p as PathEntry, 1));
        ApplyPathCommand = new RelayCommand(ApplyPath, () => CanApplyPath);
        DiscardPathCommand = new RelayCommand(ConfirmDiscardPathDraft, () => !IsBusy && HasPathChanges);
        OpenPathEntryCommand = new RelayCommand(p => OpenPathEntry(p as PathEntry));
        PathEntries.CollectionChanged += (_, _) => CapturePathDraft();
    }

    public List<EnvVarItem> All { get; }
    public ObservableCollection<EnvVarItem> Vars { get; }
    public ObservableCollection<PathEntry> PathEntries { get; }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand EditCommand { get; }
    public RelayCommand AddCommand { get; }
    public RelayCommand DeleteCommand { get; }
    public RelayCommand CopyCommand { get; }
    public RelayCommand ShowUserPathCommand { get; }
    public RelayCommand ShowMachinePathCommand { get; }
    public RelayCommand AddPathEntryCommand { get; }
    public RelayCommand RemovePathEntryCommand { get; }
    public RelayCommand MovePathUpCommand { get; }
    public RelayCommand MovePathDownCommand { get; }
    public RelayCommand ApplyPathCommand { get; }
    public RelayCommand DiscardPathCommand { get; }
    public RelayCommand OpenPathEntryCommand { get; }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!Set(ref _isBusy, value)) return;
            NotifyPathState();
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

    public string SummaryText
    {
        get => _summary;
        private set => Set(ref _summary, value);
    }

    public EnvVarItem? SelectedVar
    {
        get => _selectedVar;
        set => Set(ref _selectedVar, value);
    }

    public EnvScope PathScope
    {
        get => _pathScope;
        private set
        {
            if (!Set(ref _pathScope, value)) return;
            OnPropertyChanged(nameof(IsUserPath));
            OnPropertyChanged(nameof(IsMachinePath));
        }
    }

    public bool IsUserPath => _pathScope == EnvScope.User;
    public bool IsMachinePath => _pathScope == EnvScope.Machine;

    private PathDraft? CurrentPathDraft => _pathDrafts.GetValueOrDefault(_pathScope);
    private string PathScopeText => IsUserPath ? "用户" : "系统";
    public bool CanEditPath => !IsBusy && CurrentPathDraft is not null && (IsUserPath || _canEditMachinePath);
    public bool HasPathChanges => CurrentPathDraft?.IsDirty == true;
    public bool HasPathConflict => CurrentPathDraft?.HasConflict == true;
    public bool CanApplyPath => CanEditPath && HasPathChanges && !HasPathConflict;
    public bool HasPendingPathDrafts => _pathDrafts.Values.Any(d => d.IsDirty);
    public string PendingPathDraftText => "未应用草稿：" + string.Join("、",
        _pathDrafts.Where(p => p.Value.IsDirty).OrderBy(p => p.Key)
            .Select(p => (p.Key == EnvScope.User ? "用户 PATH" : "系统 PATH")
                + (p.Value.HasConflict ? "（外部已更改）" : "")));
    public string PathDraftStatus => CurrentPathDraft is null ? "PATH 尚未读取。"
        : HasPathConflict ? $"{PathScopeText} PATH 已在外部更改。草稿已保留；请先放弃草稿并读取最新值，再重新编辑。"
        : HasPathChanges ? $"{PathScopeText} PATH 有未应用更改（{PathEntries.Count} 条）。切换作用域或刷新会保留草稿，点击「应用 PATH 更改」后才写入：先去掉每段两端的空白和引号，再去重、去空；保留其余顺序和当前不存在的目录。可用「撤销上一步」恢复。"
        : IsMachinePath && !_canEditMachinePath
            ? $"系统 PATH（{PathEntries.Count} 条）可以查看。要编辑，请以管理员身份重新启动 WinKit。"
            : $"{PathScopeText} PATH（{PathEntries.Count} 条），暂无更改。";

    public void Refresh() => _ = RefreshAsync();

    private async Task RefreshAsync(string? completedStatus = null)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            _status("正在读取环境变量…");
            await ReloadAsync();
            SetError(null);
            _status(completedStatus ?? (HasPendingPathDrafts ? "环境变量已刷新，未应用的 PATH 草稿已保留" : "环境变量已刷新"));
        }
        catch (Exception ex)
        {
            SetError($"读取环境变量失败：{ex.Message}。原有 PATH 草稿已保留。");
        }
        finally { IsBusy = false; }
    }

    private (string Raw, List<PathEntry> Entries) ReadPath(EnvScope scope)
    {
        var raw = _readPath(scope);
        return (raw, _service.ParsePath(raw));
    }

    private async Task ReloadAsync()
    {
        // 一次后台快照：两个作用域任一读取失败时，不触碰现有列表和草稿基线。
        var snapshot = await Task.Run(() => (Variables: _readVariables(), User: ReadPath(EnvScope.User), Machine: ReadPath(EnvScope.Machine)));
        UpdatePathDraft(EnvScope.User, snapshot.User.Raw, snapshot.User.Entries);
        UpdatePathDraft(EnvScope.Machine, snapshot.Machine.Raw, snapshot.Machine.Entries);
        DisplayPathDraft();
        All.Clear();
        All.AddRange(snapshot.Variables);
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        Vars.Clear();
        var keyword = _searchText.Trim().ToLowerInvariant();

        foreach (var item in All)
        {
            if (keyword.Length > 0 && !item.SearchBlob.Contains(keyword)) continue;
            Vars.Add(item);
        }

        SummaryText = $"共 {All.Count} 个变量 · 当前显示 {Vars.Count} 个";
    }

    private async void SetPathScope(EnvScope scope)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var snapshot = await Task.Run(() => ReadPath(scope));
            UpdatePathDraft(scope, snapshot.Raw, snapshot.Entries);
            PathScope = scope;
            DisplayPathDraft();
        }
        catch (Exception ex)
        {
            SetError($"读取 PATH 失败：{ex.Message}。原有草稿已保留。");
        }
        finally
        {
            IsBusy = false;
            // ToggleButton 的点击也可能取消当前选中，始终恢复为实际作用域。
            OnPropertyChanged(nameof(IsUserPath));
            OnPropertyChanged(nameof(IsMachinePath));
        }
    }

    /// <summary>打开仍有草稿的作用域，不因重新读取失败而拦住查看。</summary>
    internal void ReviewPendingPathDrafts()
    {
        if (IsBusy || HasPathChanges) return;
        var other = IsUserPath ? EnvScope.Machine : EnvScope.User;
        if (_pathDrafts.GetValueOrDefault(other) is not { IsDirty: true }) return;
        PathScope = other;
        DisplayPathDraft();
    }

    private void UpdatePathDraft(EnvScope scope, string raw, List<PathEntry> entries)
    {
        if (_pathDrafts.TryGetValue(scope, out var draft) && draft.IsDirty)
            draft.LatestRaw = raw;
        else
            _pathDrafts[scope] = new PathDraft(raw, entries);
    }

    private void DisplayPathDraft()
    {
        _displayingPath = true;
        try
        {
            PathEntries.Clear();
            if (CurrentPathDraft is { } draft)
                foreach (var entry in draft.Entries) PathEntries.Add(entry);
        }
        finally
        {
            _displayingPath = false;
        }
        NotifyPathState();
    }

    private void CapturePathDraft()
    {
        if (_displayingPath || CurrentPathDraft is not { } draft) return;
        draft.Entries = PathEntries.ToList();
        for (var i = 0; i < PathEntries.Count; i++) PathEntries[i].Index = i;
        NotifyPathState();
    }

    private void NotifyPathState()
    {
        OnPropertyChanged(nameof(CanEditPath));
        OnPropertyChanged(nameof(HasPathChanges));
        OnPropertyChanged(nameof(HasPathConflict));
        OnPropertyChanged(nameof(CanApplyPath));
        OnPropertyChanged(nameof(PathDraftStatus));
        OnPropertyChanged(nameof(HasPendingPathDrafts));
        OnPropertyChanged(nameof(PendingPathDraftText));
        ApplyPathCommand.RaiseCanExecuteChanged();
    }

    private async void ConfirmDiscardPathDraft()
    {
        if (IsBusy || !HasPathChanges) return;
        var confirm = MessageBox.Show(Application.Current.MainWindow,
            $"放弃{PathScopeText} PATH 的未应用更改，并读取最新的 PATH？\n\n此操作不会写入环境变量；其它作用域的草稿会保留。",
            "放弃 PATH 草稿", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        if (confirm != MessageBoxResult.OK || IsBusy) return;
        IsBusy = true;
        try
        {
            await DiscardPathDraft();
            _status($"已放弃{PathScopeText} PATH 草稿并读取最新值");
        }
        catch (Exception ex)
        {
            SetError($"读取最新 PATH 失败：{ex.Message}。草稿已保留。");
        }
        finally { IsBusy = false; }
    }

    // 只读重载；确认由调用方负责，也用于无需弹框的草稿冒烟断言。
    internal async Task DiscardPathDraft()
    {
        var scope = _pathScope;
        var snapshot = await Task.Run(() => ReadPath(scope));
        _pathDrafts[scope] = new PathDraft(snapshot.Raw, snapshot.Entries);
        DisplayPathDraft();
        SetError(null);
    }

    internal async Task<bool> ValidatePathBaseline()
    {
        if (CurrentPathDraft is not { IsDirty: true } draft) return false;
        var scope = _pathScope;
        draft.LatestRaw = await Task.Run(() => _readPath(scope));
        NotifyPathState();
        if (!draft.HasConflict) return true;
        SetError($"{PathScopeText} PATH 已在外部更改，未写入。草稿已保留；请先放弃草稿并读取最新值，再重新编辑。");
        return false;
    }

    private void Add()
    {
        if (IsBusy || !MutationGuard.CanWrite(this)) return;
        var name = EnvironmentVariableDialog.Show(Application.Current.MainWindow, async (variableName, value) =>
        {
            if (IsBusy || !MutationGuard.CanWrite(this))
                throw new InvalidOperationException("另一项系统操作正在进行，请稍后再保存。");
            IsBusy = true;
            try
            {
                _setBusy?.Invoke(true);
                try { await Task.Run(() => _service.CreateUserVariable(variableName, value)); }
                finally { _setBusy?.Invoke(false); }
            }
            finally { IsBusy = false; }
        });
        if (name is null) return;
        _ = RefreshAsync($"已新增当前用户变量：{name}（可用「撤销上一步」恢复）");
    }

    private async void Edit(EnvVarItem? item)
    {
        if (item is null || IsBusy || !MutationGuard.CanWrite(this)) return;
        if (item.IsPath)
        {
            SetPathScope(item.Scope);
            return;
        }
        // 用户级变量写在 HKCU，不需要管理员；系统级写在 HKLM，必须提权
        if (item.Scope == EnvScope.Machine && Native.RequireAdmin("修改系统环境变量") is { } adminNeeded)
        {
            SetError(adminNeeded);
            return;
        }

        var value = InputDialog.Prompt(Application.Current.MainWindow, "编辑环境变量",
            $"{item.Name}（{item.ScopeText}）的新值", item.Value);
        if (value is null || value == item.Value || IsBusy || !MutationGuard.CanWrite(this)) return;

        await WriteVariableAsync(() => _service.UpdateVariable(item.Scope, item.Name, value),
            $"已修改{item.ScopeText}变量：{item.Name}");
    }

    private async void Delete(EnvVarItem? item)
    {
        if (item is null || item.IsPath || IsBusy || !MutationGuard.CanWrite(this)) return;
        if (item.Scope == EnvScope.Machine && Native.RequireAdmin("删除系统环境变量") is { } adminNeeded)
        {
            SetError(adminNeeded);
            return;
        }

        if (IsBusy || !MutationGuard.CanWrite(this)) return;
        await WriteVariableAsync(() => _service.DeleteVariable(item.Scope, item.Name), $"已删除：{item.Name}");
    }

    private async Task WriteVariableAsync(Action write, string completed)
    {
        IsBusy = true;
        var wrote = false;
        try
        {
            _setBusy?.Invoke(true);
            await Task.Run(write);
            wrote = true;
            await ReloadAsync();
            SetError(null);
            _status(completed + "（可用「撤销上一步」恢复）");
        }
        catch (Exception ex)
        {
            SetError(wrote ? $"更改已保存，但刷新失败：{ex.Message}。可用「撤销上一步」恢复。" : $"操作失败：{ex.Message}");
        }
        finally
        {
            try { _setBusy?.Invoke(false); }
            finally { IsBusy = false; }
        }
    }

    private void Copy(EnvVarItem? item)
    {
        if (item is null) return;

        try
        {
            Clipboard.SetText(item.Value);
            _status($"已复制 {item.Name} 的值");
        }
        catch (Exception ex)
        {
            SetError("复制失败：" + ex.Message);
        }
    }

    private async void AddPathEntry()
    {
        if (!CanEditPath) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择要加入 PATH 的文件夹",
            Multiselect = false
        };

        if (dialog.ShowDialog(Application.Current.MainWindow) != true || !CanEditPath) return;
        IsBusy = true;
        try
        {
            var exists = await Task.Run(() => Directory.Exists(dialog.FolderName));
            PathEntries.Add(new PathEntry
            {
                Raw = dialog.FolderName,
                Expanded = dialog.FolderName,
                Exists = exists,
                Index = PathEntries.Count
            });
        }
        catch (Exception ex) { SetError($"检查 PATH 目录失败：{ex.Message}"); }
        finally { IsBusy = false; }
    }

    private void RemovePathEntry(PathEntry? entry)
    {
        if (!CanEditPath || entry is null) return;
        PathEntries.Remove(entry);
    }

    private bool CanMovePath(PathEntry? entry, int delta)
    {
        if (!CanEditPath || entry is null) return false;
        var index = PathEntries.IndexOf(entry);
        var target = index + delta;
        return index >= 0 && target >= 0 && target < PathEntries.Count;
    }

    private void MovePath(PathEntry? entry, int delta)
    {
        if (!CanMovePath(entry, delta)) return;
        var index = PathEntries.IndexOf(entry!);
        PathEntries.Move(index, index + delta);
    }

    private async void ApplyPath()
    {
        if (!CanApplyPath || !MutationGuard.CanWrite(this)) return;
        if (_pathScope != EnvScope.User && Native.RequireAdmin("应用系统 PATH") is { } adminNeeded)
        {
            SetError(adminNeeded);
            return;
        }

        var scope = _pathScope;
        var scopeText = PathScopeText;
        var entries = PathEntries.Select(e => e.Raw).ToArray();
        var wrote = false;
        IsBusy = true;
        try
        {
            SetError(null);
            if (!await ValidatePathBaseline() || !MutationGuard.CanWrite(this)) return;
            _setBusy?.Invoke(true);
            await Task.Run(() => _service.SetPath(scope, entries));
            wrote = true;
            await DiscardPathDraft();
            await ReloadAsync();
            _status($"已更新{scopeText} PATH（{PathEntries.Count} 条），新开的进程生效；可用「撤销上一步」恢复");
        }
        catch (Exception ex)
        {
            var message = wrote
                ? $"{scopeText} PATH 已写入，但重新读取失败：{ex.Message}。请刷新核实；可用「撤销上一步」恢复。"
                : $"写入 PATH 失败：{ex.Message}。草稿已保留。";
            SetError(message);
            _status(message);
        }
        finally
        {
            try { _setBusy?.Invoke(false); }
            finally { IsBusy = false; }
        }
    }

    private void OpenPathEntry(PathEntry? entry)
    {
        if (entry is null || !entry.Exists) return;

        try
        {
            if (!Native.OpenPath(entry.Expanded)) SetError($"无法打开：{entry.Expanded}");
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

    public void SetError(string? message) => ErrorText = message ?? "";
}
