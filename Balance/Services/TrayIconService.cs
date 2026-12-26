using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;

namespace Balance.Services;

/// <summary>
/// Pure Win32 Shell_NotifyIconW tray icon with a themed WPF ContextMenu.
/// Zero WinForms dependency.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const uint WM_USER = 0x0400;
    private const uint WM_TRAYICON = WM_USER + 100;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_CONTEXTMENU = 0x007B;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const uint TRAY_ID = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private readonly HwndSource _hwndSource;
    private readonly Action _onOpen;
    private readonly Action _onToggleEnabled;
    private readonly Action _onQuit;

    private IntPtr _iconActive;
    private IntPtr _iconPaused;
    private bool _isEnabled = true;
    private bool _disposed;
    private ContextMenu? _menu;
    private MenuItem? _toggleItem;

    public TrayIconService(Action onOpen, Action onToggleEnabled, Action onQuit)
    {
        _onOpen = onOpen;
        _onToggleEnabled = onToggleEnabled;
        _onQuit = onQuit;

        var parameters = new HwndSourceParameters("BalanceTrayMessageWindow")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);

        _iconActive = IconExtractor.CreateTrayIconHandle(true);
        _iconPaused = IconExtractor.CreateTrayIconHandle(false);

        BuildMenu();
        AddTrayIcon();
    }

    public void UpdateState(bool isEnabled)
    {
        if (_disposed)
            return;

        _isEnabled = isEnabled;
        if (_toggleItem is not null)
        {
            _toggleItem.Header = isEnabled ? "Pause Balance" : "Turn Balance On";
        }

        var data = CreateData();
        data.uFlags = NIF_ICON | NIF_TIP;
        data.hIcon = isEnabled ? _iconActive : _iconPaused;
        data.szTip = isEnabled ? "Balance — Active" : "Balance — Paused";
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    private void BuildMenu()
    {
        var openItem = new MenuItem { Header = "Open Balance" };
        openItem.Click += (_, _) => _onOpen();

        _toggleItem = new MenuItem { Header = "Pause Balance" };
        _toggleItem.Click += (_, _) => _onToggleEnabled();

        var quitItem = new MenuItem { Header = "Quit" };
        quitItem.Click += (_, _) => _onQuit();

        _menu = new ContextMenu
        {
            Placement = PlacementMode.MousePoint,
            HasDropShadow = true
        };
        _menu.Items.Add(openItem);
        _menu.Items.Add(_toggleItem);
        _menu.Items.Add(new Separator());
        _menu.Items.Add(quitItem);
    }

    private void AddTrayIcon()
    {
        var data = CreateData();
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        data.uCallbackMessage = WM_TRAYICON;
        data.hIcon = _isEnabled ? _iconActive : _iconPaused;
        data.szTip = _isEnabled ? "Balance — Active" : "Balance — Paused";
        Shell_NotifyIcon(NIM_ADD, ref data);
    }

    private NOTIFYICONDATA CreateData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _hwndSource.Handle,
        uID = TRAY_ID
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_TRAYICON)
        {
            uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
            {
                _onOpen();
                handled = true;
            }
            else if (mouseMsg is WM_RBUTTONUP or WM_CONTEXTMENU)
            {
                ShowContextMenu();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        if (_menu is null)
            return;

        // Re-apply dynamic theme style right before opening.
        if (Application.Current?.Resources["BalanceContextMenuStyle"] is Style style)
            _menu.Style = style;

        SetForegroundWindow(_hwndSource.Handle);
        if (GetCursorPos(out var pt))
        {
            double dpiScale = 1.0;
            try
            {
                uint dpi = GetDpiForWindow(_hwndSource.Handle);
                if (dpi > 0)
                    dpiScale = dpi / 96.0;
            }
            catch { }

            _menu.Placement = PlacementMode.AbsolutePoint;
            _menu.HorizontalOffset = pt.X / dpiScale;
            _menu.VerticalOffset = pt.Y / dpiScale;
        }
        _menu.IsOpen = true;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        var data = CreateData();
        Shell_NotifyIcon(NIM_DELETE, ref data);

        _hwndSource.RemoveHook(WndProc);
        _hwndSource.Dispose();

        IconExtractor.FreeIconHandle(_iconActive);
        IconExtractor.FreeIconHandle(_iconPaused);
        _iconActive = IntPtr.Zero;
        _iconPaused = IntPtr.Zero;
    }
}
