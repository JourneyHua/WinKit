using System.Collections.ObjectModel;
using System.Windows;
using WinKit.Core;
using WinKit.Services;

namespace WinKit.ViewModels;

public sealed class ThisPcViewModel : ObservableObject, IModule
{
    private readonly ThisPcService _service;
    private readonly Action<string> _status;
    private bool _isLoading;
    private bool _isWriting;
    private readonly Action<bool>? _setBusy;
    private string _errorText = "";

    public ThisPcViewModel(ChangeJournal journal, Action<string> status, Action<bool>? setBusy = null)
    {
        _service = new ThisPcService(journal);
        _status = status;
        _setBusy = setBusy;

        Folders = new ObservableCollection<ThisPcItem>();
        Nodes = new ObservableCollection<ThisPcItem>();
        Drives = new ObservableCollection<ThisPcItem>();
        RefreshCommand = new RelayCommand(Refresh);
        CopyPathCommand = new RelayCommand(p => CopyPath(p as ThisPcItem));
    }

    public ObservableCollection<ThisPcItem> Folders { get; }
    public ObservableCollection<ThisPcItem> Nodes { get; }
    public ObservableCollection<ThisPcItem> Drives { get; }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand CopyPathCommand { get; }

    private void CopyPath(ThisPcItem? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.SourcePath)) return;
        try
        {
            Clipboard.SetText(item.SourcePath);
            _status($"已复制注册表路径：{item.SourcePath}");
        }
        catch (Exception ex)
        {
            SetError("复制失败：" + ex.Message);
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set { if (Set(ref _isLoading, value)) OnPropertyChanged(nameof(IsBusy)); }
    }

    public bool IsBusy => IsLoading || _isWriting;

    public void Refresh() => _ = RefreshAsync();

    private async Task RefreshAsync()
    {
        if (IsLoading || _isWriting) return;
        IsLoading = true;

        try
        {
            // 节点名称要读 COM 登记和资源字符串，网络盘就绪检查可能卡住，全部放后台读完再一次换到界面
            var (folders, nodes, drives) = await ShellReadWorker.RunAsync(
                () => (_service.LoadFolders(), _service.LoadNodes(), _service.LoadDrives()));
            Replace(Folders, folders, OnFolderToggled);
            Replace(Nodes, nodes, OnNodeToggled);
            Replace(Drives, drives, OnDriveToggled);
            SetError(null);
        }
        catch (Exception ex)
        {
            SetError("加载此电脑设置失败：" + ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private static void Replace(ObservableCollection<ThisPcItem> target, List<ThisPcItem> items, Action<ThisPcItem, bool> handler)
    {
        target.Clear();
        foreach (var item in items)
        {
            item.VisibilityRequested = handler;
            target.Add(item);
        }
    }

    private async void OnFolderToggled(ThisPcItem item, bool visible)
    {
        if (!EnsureCanMutate(item, visible)) return;
        var folderId = item.Id.Replace("folder:", "");
        await WriteAsync(item, visible, () => _service.SetFolderVisible(folderId, visible),
            $"{(visible ? "已显示" : "已隐藏")}：{item.Title}");
    }

    private async void OnNodeToggled(ThisPcItem item, bool visible)
    {
        if (!EnsureCanMutate(item, visible)) return;
        var clsid = item.Id.Replace("node:", "");
        await WriteAsync(item, visible, () => _service.SetNodeVisible(clsid, visible),
            $"{(visible ? "已显示" : "已隐藏")}：{item.Title}");
    }

    private async void OnDriveToggled(ThisPcItem item, bool visible)
    {
        if (!EnsureCanMutate(item, visible)) return;
        var letter = item.Id.Replace("drive:", "")[0];
        await WriteAsync(item, visible, () => _service.SetDriveVisible(letter, visible),
            $"{(visible ? "已显示" : "已隐藏")}驱动器 {letter}:");
    }

    /// <summary>
    /// 勾选框先变，写注册表和通知资源管理器放后台；写 HKLM 先查管理员权限，失败回滚勾选并在页内错误条说明。
    /// </summary>
    private async Task WriteAsync(ThisPcItem item, bool visible, Action write, string done)
    {
        if (item.NeedsAdmin && Native.RequireAdmin($"{(visible ? "显示" : "隐藏")}「{item.Title}」") is { } adminNeeded)
        {
            Rollback(item, visible);
            SetError(adminNeeded);
            return;
        }

        _isWriting = true;
        OnPropertyChanged(nameof(IsBusy));
        try
        {
            _setBusy?.Invoke(true);
            await Task.Run(write);
            SetError(null);
            _status(done + "（可用「撤销上一步」恢复）");
        }
        catch (Exception ex)
        {
            Rollback(item, visible);
            SetError($"操作失败：{ex.Message}");
        }
        finally
        {
            _isWriting = false;
            OnPropertyChanged(nameof(IsBusy));
            _setBusy?.Invoke(false);
        }
    }

    private bool EnsureCanMutate(ThisPcItem item, bool attempted)
    {
        if (!IsLoading && !_isWriting && MutationGuard.CanWrite(this)) return true;
        Rollback(item, attempted);
        _status("正在执行其他操作，请稍候再修改此电脑设置。");
        return false;
    }

    /// <summary>
    /// 回滚勾选状态。必须先摘掉回调：IsVisible 的 setter 会再次触发 VisibilityRequested，
    /// 若反向写入也失败就会无限互递归，StackOverflow 会直接杀掉进程。
    /// </summary>
    private static void Rollback(ThisPcItem item, bool attempted)
    {
        var handler = item.VisibilityRequested;
        item.VisibilityRequested = null;
        item.IsVisible = !attempted;
        item.VisibilityRequested = handler;
    }

    /// <summary>页面级错误：加载、切换或复制失败时由 ErrorBar 展示，成功的结果仍走状态栏。</summary>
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
