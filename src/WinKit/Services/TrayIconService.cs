using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;

namespace WinKit.Services;

/// <summary>Opt-in notification-area lifetime and new-alert balloons; no separate background process.</summary>
public sealed class TrayIconService : IDisposable
{
    private const uint NimAdd = 0, NimModify = 1, NimDelete = 2;
    private const uint NifMessage = 1, NifIcon = 2, NifTip = 4, NifInfo = 0x10;
    private const uint CallbackMessage = 0x8000 + 0x51;
    private const int WmLButtonUp = 0x0202, WmLButtonDoubleClick = 0x0203;
    private const int WmRButtonUp = 0x0205, WmContextMenu = 0x007B, NinBalloonUserClick = 0x0405;
    private const uint Id = 1;
    private readonly Window _window;
    private readonly Action _show;
    private readonly Action _exit;
    private readonly HwndSource _source;
    private readonly HwndSourceHook _hook;
    private readonly uint _taskbarCreated;
    private ContextMenu? _menu;
    private bool _disposed;
    public bool IsRegistered { get; private set; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public IntPtr Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint TimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public IntPtr BalloonIcon;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", SetLastError = true)]
    private static extern bool ShellNotifyIcon(uint message, ref NotifyIconData data);
    [DllImport("user32.dll", EntryPoint = "LoadIconW", SetLastError = true)]
    private static extern IntPtr LoadIcon(IntPtr instance, IntPtr iconName);
    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    public TrayIconService(Window window, Action show, Action exit)
    {
        _window = window; _show = show; _exit = exit;
        var hwnd = new WindowInteropHelper(window).Handle;
        _source = HwndSource.FromHwnd(hwnd) ?? throw new InvalidOperationException("主窗口消息源不可用");
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        _hook = Hook;
        _source.AddHook(_hook);
        var data = CreateData(hwnd);
        if (!ShellNotifyIcon(NimAdd, ref data))
        {
            _source.RemoveHook(_hook);
            throw new InvalidOperationException("Windows 通知区域拒绝注册图标；窗口将保持可见");
        }
        IsRegistered = true;
        var menu = new ContextMenu { Placement = PlacementMode.MousePoint };
        var open = new MenuItem { Header = "打开 WinKit 系统概览" };
        open.Click += (_, _) => _show();
        var exitItem = new MenuItem { Header = "退出 WinKit" };
        exitItem.Click += (_, _) => _exit();
        menu.Items.Add(open); menu.Items.Add(new Separator()); menu.Items.Add(exitItem);
        _menu = menu;
    }

    private static NotifyIconData CreateData(IntPtr hwnd) => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(), Window = hwnd, Id = Id,
        Flags = NifMessage | NifIcon | NifTip, CallbackMessage = CallbackMessage,
        Icon = LoadIcon(IntPtr.Zero, new IntPtr(32512)),
        Tip = "WinKit 系统概览与异常监测", Info = "", InfoTitle = "", Guid = Guid.Empty
    };

    public bool Notify(AnomalyAlert alert)
    {
        if (_disposed || !IsRegistered) return false;
        var data = CreateData(_source.Handle);
        data.Flags = NifInfo;
        data.InfoTitle = Limit($"WinKit · {alert.SeverityText} · {alert.Title}", 63);
        data.Info = Limit(alert.Detail, 255);
        data.InfoFlags = alert.Severity == AnomalySeverity.Critical ? 3u : alert.Severity == AnomalySeverity.Warning ? 2u : 1u;
        return ShellNotifyIcon(NimModify, ref data);
    }

    private static string Limit(string text, int limit) => text.Length <= limit ? text : text[..(limit - 1)] + "…";

    private IntPtr Hook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_disposed) return IntPtr.Zero;
        if (_taskbarCreated != 0 && (uint)message == _taskbarCreated)
        {
            var data = CreateData(hwnd);
            IsRegistered = ShellNotifyIcon(NimAdd, ref data);
            if (!IsRegistered && !_window.IsVisible)
                _window.Dispatcher.BeginInvoke(_show);
            return IntPtr.Zero;
        }
        if ((uint)message != CallbackMessage) return IntPtr.Zero;
        var code = unchecked((int)lParam.ToInt64());
        if (code is WmLButtonUp or WmLButtonDoubleClick or NinBalloonUserClick)
        {
            _show(); handled = true;
        }
        else if (code is WmRButtonUp or WmContextMenu)
        {
            SetForegroundWindow(hwnd);
            if (_menu is not null) _menu.IsOpen = true;
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        IsRegistered = false;
        if (_menu is not null) _menu.IsOpen = false;
        var data = CreateData(_source.Handle);
        ShellNotifyIcon(NimDelete, ref data);
        _source.RemoveHook(_hook); _menu = null;
    }
}
