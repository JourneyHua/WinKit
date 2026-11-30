using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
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
    private readonly SafeIconHandle _icon;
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
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconFromResourceEx(byte[] bits, uint size, bool icon, uint version, int width, int height, uint flags);
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    // CreateIconFromResourceEx returns a private HICON. Keep it alive for shell
    // re-registration after Explorer restarts, and release it after NIM_DELETE.
    private sealed class SafeIconHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeIconHandle(IntPtr icon) : base(true) => SetHandle(icon);
        protected override bool ReleaseHandle() => DestroyIcon(handle);
    }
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
        var menu = new ContextMenu { Placement = PlacementMode.MousePoint };
        var open = new MenuItem { Header = "打开 WinKit 系统概览" };
        open.Click += (_, _) => _show();
        var exitItem = new MenuItem { Header = "退出 WinKit" };
        exitItem.Click += (_, _) => _exit();
        menu.Items.Add(open); menu.Items.Add(new Separator()); menu.Items.Add(exitItem);
        _menu = menu;
        _icon = LoadApplicationIcon(hwnd);
        try
        {
            _source.AddHook(_hook);
            var data = CreateData(hwnd);
            if (!ShellNotifyIcon(NimAdd, ref data))
                throw new InvalidOperationException("Windows 通知区域拒绝注册图标；窗口将保持可见");
            IsRegistered = true;
        }
        catch
        {
            _icon.Dispose();
            _source.RemoveHook(_hook);
            throw;
        }
    }

    private static SafeIconHandle LoadApplicationIcon(IntPtr hwnd)
    {
        var uri = new Uri("pack://application:,,,/WinKit;component/Assets/WinKit.ico", UriKind.Absolute);
        using var stream = Application.GetResourceStream(uri)?.Stream
            ?? throw new InvalidOperationException("WinKit 应用图标资源不可用");
        using var reader = new BinaryReader(stream);
        if (reader.ReadUInt16() != 0 || reader.ReadUInt16() != 1)
            throw new InvalidDataException("WinKit 应用图标格式无效");

        var dpi = GetDpiForWindow(hwnd);
        // SM_CXSMICON follows the window's current display scaling (16/20/24/...px).
        var desiredSize = Math.Clamp(GetSystemMetricsForDpi(49, dpi == 0 ? 96u : dpi), 16, 256);
        var count = reader.ReadUInt16();
        var bestSize = int.MaxValue;
        uint bestLength = 0, bestOffset = 0;
        for (var i = 0; i < count; i++)
        {
            var width = reader.ReadByte();
            reader.ReadByte(); // Height; generated icon frames are square.
            reader.ReadUInt16(); // Color count and reserved byte.
            reader.ReadUInt16(); // Planes.
            reader.ReadUInt16(); // Bit depth.
            var length = reader.ReadUInt32();
            var offset = reader.ReadUInt32();
            var size = width == 0 ? 256 : width;
            if (size >= desiredSize && size < bestSize)
            {
                bestSize = size; bestLength = length; bestOffset = offset;
            }
        }
        if (bestLength == 0 || bestLength > int.MaxValue || bestOffset + (long)bestLength > stream.Length)
            throw new InvalidDataException("WinKit 应用图标缺少合适的尺寸");
        stream.Position = bestOffset;
        var bits = reader.ReadBytes((int)bestLength);
        var icon = CreateIconFromResourceEx(bits, bestLength, true, 0x00030000, desiredSize, desiredSize, 0);
        if (icon == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法创建 WinKit 通知区域图标");
        return new SafeIconHandle(icon);
    }

    private NotifyIconData CreateData(IntPtr hwnd) => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(), Window = hwnd, Id = Id,
        Flags = NifMessage | NifIcon | NifTip, CallbackMessage = CallbackMessage,
        Icon = _icon.DangerousGetHandle(),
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
        try
        {
            var data = CreateData(_source.Handle);
            ShellNotifyIcon(NimDelete, ref data);
        }
        finally
        {
            _icon.Dispose();
            _source.RemoveHook(_hook); _menu = null;
        }
    }
}
