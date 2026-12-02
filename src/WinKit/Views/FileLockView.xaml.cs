using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using WinKit.Core;
using WinKit.ViewModels;

namespace WinKit.Views;

public partial class FileLockView : UserControl
{
    private HwndSource? _dropSource;

    public FileLockView()
    {
        InitializeComponent();
        // Elevated windows cannot use Explorer's OLE drop target across UIPI; use WM_DROPFILES there.
        AllowDrop = !Native.IsElevated();
        Loaded += (_, _) => UpdateNativeDrop();
        IsVisibleChanged += (_, _) => UpdateNativeDrop();
        Unloaded += (_, _) => DetachNativeDrop();
    }

    private FileLockViewModel? Vm => DataContext as FileLockViewModel;

    private void UpdateNativeDrop()
    {
        if (!IsLoaded || !IsVisible || AllowDrop) { DetachNativeDrop(); return; }
        if (_dropSource is not null) return;
        var window = Window.GetWindow(this);
        if (window is null) return;
        var source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
        if (source is null || Native.AllowDragDropFromLowerIntegrity(source.Handle) != 0) return;
        source.AddHook(OnNativeDrop);
        Native.DragAcceptFiles(source.Handle, true);
        _dropSource = source;
    }

    private void DetachNativeDrop()
    {
        if (_dropSource is null) return;
        Native.DragAcceptFiles(_dropSource.Handle, false);
        _dropSource.RemoveHook(OnNativeDrop);
        _dropSource = null;
    }

    private IntPtr OnNativeDrop(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != 0x0233) return IntPtr.Zero; // WM_DROPFILES
        handled = true;
        var path = Native.ReadFirstDroppedFile(wParam, out var dropPoint);
        if (path is null || !IsVisible || Vm is not { CanChangeTarget: true }) return IntPtr.Zero;
        var window = Window.GetWindow(this);
        if (window is null || _dropSource?.CompositionTarget is not { } target) return IntPtr.Zero;
        var clientPoint = target.TransformFromDevice.Transform(new Point(dropPoint.X, dropPoint.Y));
        var point = window.TranslatePoint(clientPoint, this);
        if (point.X >= 0 && point.Y >= 0 && point.X < ActualWidth && point.Y < ActualHeight)
            Vm.AcceptDroppedPath(path);
        return IntPtr.Zero;
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = Vm is { CanChangeTarget: true } ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Handled = true;
        if (Vm is not { CanChangeTarget: true }) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;
        if (paths.Length != 1)
        {
            Vm.ReportDropRejected("一次只能拖入一个文件或文件夹。");
            return;
        }
        Vm.AcceptDroppedPath(paths[0]);
    }
}