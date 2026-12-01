using System.Collections.ObjectModel;
using System.Windows;
using WinKit.Core;
using WinKit.Services;

namespace WinKit.ViewModels;

/// <summary>
/// 系统还原点管理：列出、创建、删除、恢复，以及开关系统保护。
/// 修改和恢复动作需要管理员权限，主程序普通权限启动后可按需提升；
/// 且「恢复到某个还原点」会立刻重启机器，所以那一步必须用户二次确认。
/// </summary>
public sealed class SystemRestoreViewModel : ObservableObject, IModule
{
    private readonly SystemRestoreService _service = new();
    private readonly Func<RestoreStateSnapshot> _load;
    private readonly Action<string> _status;
    private readonly Action<bool>? _setBusy;

    private bool _isBusy;
    private string _summary = "尚未读取还原点，请点击刷新";
    private string _errorText = "";
    private string _newDescription = "";
    private RestoreStateSnapshot? _snapshot;
    private bool _protectionEnabled;
    private bool _protectionStateKnown;
    private bool _pointsStateKnown;
    private int _frequencyMinutes = -1;
    private RestorePointItem? _selectedPoint;

    public SystemRestoreViewModel(Action<string> status, Action<bool>? setBusy = null)
        : this(status, setBusy, null) { }

    private SystemRestoreViewModel(Action<string> status, Action<bool>? setBusy,
        Func<RestoreStateSnapshot>? load)
    {
        _load = load ?? _service.Load;
        _status = status;
        _setBusy = setBusy;

        Points = new ObservableCollection<RestorePointItem>();

        RefreshCommand = new RelayCommand(() => _ = RefreshAsync(), () => !IsBusy);
        CreateCommand = new RelayCommand(() => _ = CreateAsync(), () => CanCreatePoint);
        DeleteCommand = new RelayCommand(p => _ = DeleteAsync(p as RestorePointItem), p => CanUsePoint(p as RestorePointItem));
        RestoreToCommand = new RelayCommand(p => _ = RestoreToAsync(p as RestorePointItem), p => CanUsePoint(p as RestorePointItem));
        EnableProtectionCommand = new RelayCommand(() => _ = SetProtectionAsync(true),
            () => !IsBusy && ProtectionStateKnown && !_protectionEnabled);
        DisableProtectionCommand = new RelayCommand(() => _ = SetProtectionAsync(false),
            () => !IsBusy && ProtectionStateKnown && _protectionEnabled);
        OpenSystemPropertiesCommand = new RelayCommand(OpenSystemProperties);
        CopyCommand = new RelayCommand(p => Copy(p as RestorePointItem));
    }

    public ObservableCollection<RestorePointItem> Points { get; }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand CreateCommand { get; }
    public RelayCommand DeleteCommand { get; }
    public RelayCommand RestoreToCommand { get; }
    public RelayCommand EnableProtectionCommand { get; }
    public RelayCommand DisableProtectionCommand { get; }
    public RelayCommand OpenSystemPropertiesCommand { get; }
    public RelayCommand CopyCommand { get; }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!Set(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(CanCreatePoint));
            RefreshCommand.RaiseCanExecuteChanged();
            CreateCommand.RaiseCanExecuteChanged();
            DeleteCommand.RaiseCanExecuteChanged();
            RestoreToCommand.RaiseCanExecuteChanged();
            EnableProtectionCommand.RaiseCanExecuteChanged();
            DisableProtectionCommand.RaiseCanExecuteChanged();
        }
    }

    private async Task<T> RunGlobalWriteAsync<T>(Func<Task<T>> action)
    {
        if (!MutationGuard.CanWrite(this))
            throw new InvalidOperationException("其他系统操作正在进行，请等待完成后重试");
        _setBusy?.Invoke(true);
        try { return await action(); }
        finally { _setBusy?.Invoke(false); }
    }

    public string SummaryText
    {
        get => _summary;
        private set => Set(ref _summary, value);
    }

    public string ProtectionText
    {
        get
        {
            var policy = _snapshot?.PolicyKnown != true ? "策略未知"
                : _snapshot.PolicyDisabled is null ? "策略未配置" : _snapshot.PolicyDisabled.Value ? "策略已禁用" : "策略未禁止";
            var setting = _snapshot?.ConfigurationKnown != true ? "全局配置未知"
                : _snapshot.ConfigurationDisabled is null ? "全局 DisableSR 未配置" : $"全局 DisableSR={(_snapshot.ConfigurationDisabled.Value ? 1 : 0)}";
            var volume = ProtectionStateKnown ? (_protectionEnabled ? "已开启" : "未开启") : "状态未知，请在系统保护设置核对";
            return $"{policy}；{setting}；{_snapshot?.VolumeRoot ?? "系统卷"}保护：{volume}";
        }
    }

    public string FrequencyText => _snapshot?.ConfigurationKnown != true ? "创建频率：未知" : _frequencyMinutes switch
    {
        < 0 => "创建频率：系统默认（24 小时一次）",
        0 => "创建频率：不限制",
        _ => $"创建频率：每 {_frequencyMinutes} 分钟最多一次"
    };

    public bool HasPoints => Points.Count > 0;

    /// <summary>
    /// 系统保护是否开启。界面上是通过 ProtectionText 显示的，这个布尔值给自动化断言用：
    /// 「没有还原点」和「系统保护没开所以本来就没有还原点」是两件事，得能分清。
    /// </summary>
    public bool ProtectionEnabled => ProtectionStateKnown && _protectionEnabled;

    public bool ProtectionStateKnown => _protectionStateKnown;

    public bool PointsStateKnown => _pointsStateKnown;

    // 创建由 Windows 最终验证；查询成功且未被策略/全局配置禁止时允许尝试，不把它解释为每卷已开启。
    public bool CanCreatePoint => !IsBusy && PointsStateKnown && _snapshot is { PolicyKnown: true, ConfigurationKnown: true }
        && _snapshot.PolicyDisabled != true && _snapshot.ConfigurationDisabled != true
        && (!ProtectionStateKnown || _protectionEnabled);

    private bool CanUsePoint(RestorePointItem? point)
        => !IsBusy && PointsStateKnown && point is not null && Points.Contains(point);

    public bool ShowEmptyState => !IsBusy && PointsStateKnown && Points.Count == 0;

    /// <summary>新建还原点的说明文字，默认带时间戳，方便事后认出来。</summary>
    public string NewDescription
    {
        get => string.IsNullOrWhiteSpace(_newDescription) ? $"WinKit 手动创建 {DateTime.Now:yyyy-MM-dd HH:mm}" : _newDescription;
        set => Set(ref _newDescription, value);
    }

    public RestorePointItem? SelectedPoint
    {
        get => _selectedPoint;
        set => Set(ref _selectedPoint, value);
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

    public void SetError(string? message) => ErrorText = message ?? "";

    public void Refresh() => _ = RefreshAsync();

    private Task RefreshAsync() => RefreshAsync(preserveError: false);

    private async Task RefreshAsync(bool preserveError)
    {
        if (IsBusy) return;
        var operationError = preserveError ? ErrorText : "";
        IsBusy = true;

        try
        {
            _status("正在读取系统还原点…");
            var snapshot = await Task.Run(_load);
            _snapshot = snapshot;
            _protectionStateKnown = snapshot.VolumeProtectionEnabled.HasValue;
            _protectionEnabled = snapshot.VolumeProtectionEnabled == true;
            _pointsStateKnown = snapshot.PointsKnown;
            _frequencyMinutes = snapshot.FrequencyMinutes;
            if (snapshot.PointsKnown)
            {
                Points.Clear();
                foreach (var point in snapshot.Points) Points.Add(point);
                SelectedPoint = null;
            }
            ErrorText = MergeErrors(operationError, snapshot.Error);
            if (!snapshot.PointsKnown)
            {
                SummaryText = Points.Count > 0
                    ? $"无法读取还原点；下方保留上次读取的 {Points.Count} 个还原点，请刷新后再操作"
                    : "未能读取还原点；请刷新或打开系统保护设置查看";
            }
            else
            {
                var latest = Points.FirstOrDefault();
                SummaryText = Points.Count > 0
                    ? $"已读取 {Points.Count} 个还原点，最近一个：{latest?.CreatedAt} {latest?.Description}"
                    : "已确认当前还原点列表为空；这不能证明任何卷的系统保护已开启或关闭";
                if (!_protectionStateKnown) SummaryText += "；每卷保护状态未知，创建时由 Windows 验证";
            }

            _status(HasError ? ErrorText : $"系统还原：{Points.Count} 个还原点");
        }
        catch (Exception ex)
        {
            _snapshot = RestoreStateSnapshot.Failed(ex.Message);
            _protectionStateKnown = false;
            _pointsStateKnown = false;
            ErrorText = MergeErrors(operationError, $"读取还原点失败：{ex.Message}");
            SummaryText = Points.Count > 0
                ? $"无法读取当前状态；下方保留上次读取的 {Points.Count} 个还原点，请刷新后再操作"
                : "未能读取还原点与系统保护状态；请刷新或打开系统保护设置查看";
            _status(ErrorText);
        }
        finally
        {
            OnPropertyChanged(nameof(ProtectionText));
            OnPropertyChanged(nameof(ProtectionEnabled));
            OnPropertyChanged(nameof(ProtectionStateKnown));
            OnPropertyChanged(nameof(PointsStateKnown));
            OnPropertyChanged(nameof(FrequencyText));
            OnPropertyChanged(nameof(HasPoints));
            IsBusy = false;
        }
    }

    private static string MergeErrors(string? operationError, string? refreshError)
        => string.Join("\n", new[] { operationError, refreshError }
            .Where(text => !string.IsNullOrWhiteSpace(text)).Distinct(StringComparer.Ordinal));

    private async Task CreateAsync()
    {
        if (IsBusy) return;
        if (!CanCreatePoint)
        {
            SetError("还原点、策略或配置读取失败，或系统还原已被禁止；请刷新或打开系统保护设置确认");
            return;
        }
        if (Native.RequireAdmin("创建还原点") is { } adminNeeded)
        {
            SetError(adminNeeded);
            return;
        }

        if (ProtectionStateKnown && !_protectionEnabled)
        {
            SetError("该卷系统保护未开启：请打开系统保护设置确认");
            return;
        }

        var description = NewDescription.Trim();
        IsBusy = true;

        try
        {
            _status($"正在创建还原点：{description}…");
            var (ok, message) = await RunGlobalWriteAsync(() => Task.Run(() => _service.Create(description)));

            if (ok)
            {
                _status(message);
                SetError("");
                _newDescription = "";
                OnPropertyChanged(nameof(NewDescription));
            }
            else
            {
                // 系统默认 24 小时内只允许建一个，这个失败消息要原样给用户看
                SetError($"创建还原点失败：{message}");
                _status("创建还原点失败");
            }
        }
        catch (Exception ex)
        {
            SetError($"创建还原点失败：{ex.Message}");
            _status(ErrorText);
        }
        finally
        {
            IsBusy = false;
        }

        await RefreshAsync(preserveError: true);
    }

    private async Task DeleteAsync(RestorePointItem? point)
    {
        if (point is null || !CanUsePoint(point)) return;
        if (Native.RequireAdmin("删除还原点") is { } adminNeeded)
        {
            SetError(adminNeeded);
            return;
        }

        var confirm = MessageBox.Show(
            $"确定删除这个还原点吗？\n\n#{point.SequenceNumber} · {point.CreatedAt}\n{point.Description}\n\n" +
            "删除后无法恢复，系统再也回不到这个时间点了。",
            "删除还原点",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning, MessageBoxResult.Cancel);

        if (confirm != MessageBoxResult.OK) return;

        IsBusy = true;
        try
        {
            var (ok, message) = await RunGlobalWriteAsync(() => Task.Run(() => _service.Delete(point)));

            if (ok)
            {
                _status(message);
                SetError("");
            }
            else
            {
                SetError(message);
                _status("删除还原点失败");
            }
        }
        catch (Exception ex)
        {
            SetError($"删除还原点失败：{ex.Message}");
            _status(ErrorText);
        }
        finally
        {
            IsBusy = false;
        }

        await RefreshAsync(preserveError: true);
    }

    private async Task RestoreToAsync(RestorePointItem? point)
    {
        if (point is null || !CanUsePoint(point)) return;
        if (Native.RequireAdmin("恢复系统到还原点") is { } adminNeeded)
        {
            SetError(adminNeeded);
            return;
        }

        var confirm = MessageBox.Show(
            $"要把系统恢复到下面这个还原点吗？\n\n#{point.SequenceNumber} · {point.CreatedAt}\n{point.Description}\n\n" +
            "注意：\n" +
            "· 请先保存所有工作；确认后系统会立即重启并开始还原；\n" +
            "· 还原只影响系统设置与程序，个人文件（文档、照片）不会被回退；\n" +
            "· 还原过程可能持续十几分钟，中途不要断电。",
            "恢复到还原点",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning, MessageBoxResult.Cancel);

        if (confirm != MessageBoxResult.OK) return;

        IsBusy = true;
        try
        {
            var (ok, message) = await RunGlobalWriteAsync(() => Task.Run(() => _service.RestoreTo(point)));

            if (ok)
            {
                _status(message);
                MessageBox.Show("已发起系统还原，机器马上会重启。", "系统还原",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                SetError($"发起系统还原失败：{message}");
                _status("发起系统还原失败");
            }
        }
        catch (Exception ex)
        {
            SetError($"发起系统还原失败：{ex.Message}");
            _status(ErrorText);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task SetProtectionAsync(bool enable)
    {
        if (IsBusy) return;
        if (!ProtectionStateKnown)
        {
            SetError("系统保护状态未知，请刷新或打开系统保护设置确认后再更改");
            return;
        }
        if (_protectionEnabled == enable) return;
        if (Native.RequireAdmin(enable ? "开启系统保护" : "关闭系统保护") is { } adminNeeded)
        {
            SetError(adminNeeded);
            return;
        }

        if (!enable)
        {
            var confirm = MessageBox.Show(
                "关闭系统保护会删除该驱动器上已有的全部还原点，并停止后续自动创建。\n\n确定关闭吗？",
                "关闭系统保护",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Warning, MessageBoxResult.Cancel);

            if (confirm != MessageBoxResult.OK) return;
        }

        // 确认框期间可能已开始其他操作，真正写入前复查。
        if (IsBusy) return;

        IsBusy = true;
        try
        {
            var (ok, message) = await RunGlobalWriteAsync(() => Task.Run(() => _service.SetProtection(enable)));

            if (ok)
            {
                _status(message);
                SetError("");
            }
            else
            {
                SetError(message);
                _status(enable ? "开启系统保护失败" : "关闭系统保护失败");
            }
        }
        catch (Exception ex)
        {
            SetError($"更改系统保护失败：{ex.Message}");
            _status(ErrorText);
        }
        finally
        {
            IsBusy = false;
        }

        await RefreshAsync(preserveError: true);
    }

    private void OpenSystemProperties()
    {
        if (!Native.OpenPath(@"SystemPropertiesProtection.exe"))
            _status("打开系统保护设置失败：找不到 SystemPropertiesProtection.exe");
    }

    private void Copy(RestorePointItem? point)
    {
        if (point is null) return;

        var text = $"#{point.SequenceNumber} · {point.CreatedAt} · {point.TypeText}\n{point.Description}";

        try
        {
            Clipboard.SetText(text);
            _status("已复制还原点信息");
        }
        catch (Exception ex)
        {
            SetError("复制失败：" + ex.Message);
        }
    }
}
