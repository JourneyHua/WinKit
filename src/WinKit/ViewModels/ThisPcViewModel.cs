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

    public ThisPcViewModel(ChangeJournal journal, Action<string> status)
    {
        _service = new ThisPcService(journal);
        _status = status;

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
        if (item is null || string.IsNullOrWhiteSpace(item.Detail)) return;
        try
        {
            Clipboard.SetText(item.Detail);
            _status($"已复制路径：{item.Detail}");
        }
        catch (Exception ex)
        {
            _status("复制失败：" + ex.Message);
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set => Set(ref _isLoading, value);
    }

    public void Refresh()
    {
        if (IsLoading) return;
        IsLoading = true;

        try
        {
            Folders.Clear();
            foreach (var item in _service.LoadFolders())
            {
                item.VisibilityRequested = OnFolderToggled;
                Folders.Add(item);
            }

            Nodes.Clear();
            foreach (var item in _service.LoadNodes())
            {
                item.VisibilityRequested = OnNodeToggled;
                Nodes.Add(item);
            }

            Drives.Clear();
            foreach (var item in _service.LoadDrives())
            {
                item.VisibilityRequested = OnDriveToggled;
                Drives.Add(item);
            }
        }
        catch (Exception ex)
        {
            _status("加载此电脑设置失败：" + ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void OnFolderToggled(ThisPcItem item, bool visible)
    {
        if (!EnsureCanMutate(item, visible)) return;
        var guid = item.Id.Replace("folder:", "");
        try
        {
            _service.SetFolderVisible(guid, visible);
            _status($"{(visible ? "已显示" : "已隐藏")}：{item.Title}");
        }
        catch (Exception ex)
        {
            Rollback(item, visible);
            MessageBox.Show($"操作失败：{ex.Message}", "WinKit", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnNodeToggled(ThisPcItem item, bool visible)
    {
        if (!EnsureCanMutate(item, visible)) return;
        var clsid = item.Id.Replace("node:", "");
        try
        {
            _service.SetNodeVisible(clsid, visible);
            _status($"{(visible ? "已显示" : "已隐藏")}：{item.Title}");
        }
        catch (Exception ex)
        {
            Rollback(item, visible);
            MessageBox.Show($"操作失败：{ex.Message}", "WinKit", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnDriveToggled(ThisPcItem item, bool visible)
    {
        if (!EnsureCanMutate(item, visible)) return;
        var letter = item.Id.Replace("drive:", "")[0];
        try
        {
            _service.SetDriveVisible(letter, visible);
            _status($"{(visible ? "已显示" : "已隐藏")}驱动器 {letter}:");
        }
        catch (Exception ex)
        {
            Rollback(item, visible);
            MessageBox.Show($"操作失败：{ex.Message}", "WinKit", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private bool EnsureCanMutate(ThisPcItem item, bool attempted)
    {
        if (!IsLoading && MutationGuard.CanWrite(this)) return true;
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
}
