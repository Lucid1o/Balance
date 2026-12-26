using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Balance.Services;

/// <summary>
/// Registers a real Win32 global hotkey (Ctrl+Alt+B) to swap the main audio source from anywhere.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const int HOTKEY_ID = 0x4241; // 'BA'
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_B = 0x42;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly HwndSource _hwndSource;
    private readonly Action _onHotkeyPressed;
    private readonly bool _registered;
    private bool _disposed;

    public bool IsRegistered => _registered;
    public string GestureLabel => "Ctrl+Alt+B";

    public GlobalHotkeyService(Action onHotkeyPressed)
    {
        _onHotkeyPressed = onHotkeyPressed;

        var parameters = new HwndSourceParameters("BalanceHotkeyWindow")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);

        _registered = RegisterHotKey(_hwndSource.Handle, HOTKEY_ID, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_B);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
        {
            _onHotkeyPressed();
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_registered)
        {
            try { UnregisterHotKey(_hwndSource.Handle, HOTKEY_ID); } catch { }
        }
        _hwndSource.RemoveHook(WndProc);
        _hwndSource.Dispose();
    }
}
