using System.Windows;
using System.Windows.Controls;
using WinKit.ViewModels;

namespace WinKit.Views;

public partial class UninstallCenterView : UserControl
{
    public UninstallCenterView() => InitializeComponent();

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
