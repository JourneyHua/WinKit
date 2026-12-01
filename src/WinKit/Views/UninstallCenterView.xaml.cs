using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using WinKit.Core;
using WinKit.ViewModels;

namespace WinKit.Views;

public partial class UninstallCenterView : UserControl
{
    private HwndSource? _dropSource;
    internal bool IsNativeDropEnabled => _dropSource is not null;

    public UninstallCenterView()
    {
        InitializeComponent();
        // 提权后 OLE 无法跨 UIPI；禁用本页的 OLE 注册，让资源管理器使用 WM_DROPFILES。
        AllowDrop = !Native.IsElevated();
        Loaded += (_, _) => UpdateNativeDrop();
        IsVisibleChanged += (_, _) => UpdateNativeDrop();
        Unloaded += (_, _) => DetachNativeDrop();
    }

    private void UpdateNativeDrop()
    {
        if (!IsLoaded || !IsVisible || AllowDrop) { DetachNativeDrop(); return; }
        if (_dropSource is not null) return;
        var window = Window.GetWindow(this);
        if (window is null) return;
        var source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
        if (source is null) return;
        if (Native.AllowDragDropFromLowerIntegrity(source.Handle) != 0)
        {
            ToolTip = "管理员窗口暂时无法接收拖放，请使用粘贴路径或选择文件夹。";
            return;
        }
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
        if (message != 0x0233) return IntPtr.Zero;
        handled = true;
        var path = Native.ReadFirstDroppedFile(wParam, out var dropPoint);
        if (path is null || !IsVisible || Vm is not { CanChangeTarget: true }) return IntPtr.Zero;
        // HDROP 坐标属于顶层窗口客户区；转换 DPI 后只接受实际落在本页的文件。
        var window = Window.GetWindow(this);
        if (window is null || _dropSource?.CompositionTarget is not { } target) return IntPtr.Zero;
        var clientPoint = target.TransformFromDevice.Transform(new Point(dropPoint.X, dropPoint.Y));
        var point = window.TranslatePoint(clientPoint, this);
        if (point.X >= 0 && point.Y >= 0 && point.X < ActualWidth && point.Y < ActualHeight)
            Vm.AcceptPath(path);
        return IntPtr.Zero;
    }

    private UninstallCenterViewModel? Vm => DataContext as UninstallCenterViewModel;

    /// <summary>
    /// 只挂在 Preview 通道上：
    /// - Preview 是隧道：右侧残留表格（DataGrid）自己会处理 DragOver/Drop 做列重排，
    ///   一旦它把事件标成 Handled，冒泡阶段的处理器就收不到了，拖到表格区域会「没反应」。
    /// - 不另挂冒泡：带文件的拖放在隧道阶段已标成 Handled，冒泡处理器不会再被调用；
    ///   子控件处理掉的冒泡事件也传不到这里。
    /// 只在确实带着文件时才介入，避免打断表格自己的拖拽。
    /// </summary>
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

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;

        // 同时拖多个时只取第一个：一次识别一个软件，结果区才不会串台
        Vm?.AcceptPath(paths[0]);
    }
}
