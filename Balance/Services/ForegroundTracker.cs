using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Balance.Services;

/// <summary>
/// Tracks which app window the user is currently using and whether it is fullscreen
/// (used for automatic Video/Game priority above Music when no one is speaking).
/// Keeps the last non-Balance window so clicking Balance's own UI never steals focus from your app.
/// </summary>
internal sealed class ForegroundTracker
{
    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private long _lastPollMs;
    private string _activeProcessKey = string.Empty;
    private uint _activePid;
    private bool _activeIsFullscreen;
    private readonly HashSet<string> _fullscreenProcessKeys = new(StringComparer.OrdinalIgnoreCase);

    public string ActiveProcessKey => _activeProcessKey;
    public uint ActivePid => _activePid;
    public bool ActiveIsFullscreen => _activeIsFullscreen;

    public bool IsProcessFullscreen(string processKey) => _fullscreenProcessKeys.Contains(processKey);

    public void RefreshIfNeeded(long nowMs)
    {
        if (nowMs - _lastPollMs < 180)
            return;
        _lastPollMs = nowMs;

        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
                return;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == _ownPid)
                return; // Keep previous foreground app when user is interacting with Balance.

            string? procKey = null;
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                procKey = AppClassifier.NormalizeKey(proc.ProcessName);
            }
            catch { }

            if (string.IsNullOrEmpty(procKey))
                return;

            _activePid = pid;
            _activeProcessKey = procKey;
            _activeIsFullscreen = CheckIsFullscreen(hwnd);

            if (_activeIsFullscreen)
                _fullscreenProcessKeys.Add(procKey);
            else
                _fullscreenProcessKeys.Remove(procKey);
        }
        catch { }
    }

    private static bool CheckIsFullscreen(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var rect))
            return false;

        // Compare window rect against its monitor bounds.
        IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero)
            return false;

        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info))
            return false;

        int monW = info.rcMonitor.Right - info.rcMonitor.Left;
        int monH = info.rcMonitor.Bottom - info.rcMonitor.Top;
        int winW = rect.Right - rect.Left;
        int winH = rect.Bottom - rect.Top;

        // Fullscreen or borderless fullscreen within 2 px tolerance.
        return winW >= monW - 2 && winH >= monH - 2 &&
               rect.Left <= info.rcMonitor.Left + 2 &&
               rect.Top <= info.rcMonitor.Top + 2;
    }

    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
}
