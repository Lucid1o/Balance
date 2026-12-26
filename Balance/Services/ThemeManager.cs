using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace Balance.Services;

public sealed class ThemeManager : IDisposable
{
    private const int DWMWA_USE_IMMUTABLE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMWCP_ROUND = 2;
    private const int DWMSBT_TRANSIENTWINDOW = 3; // Acrylic frosted glass
    private const int DWMSBT_MAINWINDOW = 2;      // Mica fallback

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int Left, Right, Top, Bottom;
    }

    private Window? _window;
    private bool _isDark;
    private bool _disposed;

    public bool IsDarkMode => _isDark;

    public event Action<bool>? ThemeChanged;

    public ThemeManager()
    {
        _isDark = ReadSystemDarkMode();
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    public void AttachWindow(Window window)
    {
        _window = window;
        ApplyResources(_isDark);
        ApplyWindowChrome();
    }

    public void ApplyWindowChrome()
    {
        if (_window is null)
            return;

        var hwnd = new WindowInteropHelper(_window).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        bool isWin11 = Environment.OSVersion.Version.Build >= 22000;

        int darkFlag = _isDark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMUTABLE_DARK_MODE, ref darkFlag, sizeof(int));

        if (isWin11)
        {
            // Ensure WPF composition surface is transparent so Win11 Acrylic shows cleanly behind our tint.
            if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } target)
                target.BackgroundColor = Colors.Transparent;

            int cornerPref = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

            // Extend glass frame into full client area for native Acrylic backdrop translucency.
            var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);

            int backdrop = DWMSBT_TRANSIENTWINDOW;
            int hr = DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
            if (hr != 0)
            {
                backdrop = DWMSBT_MAINWINDOW;
                DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
            }
        }
    }

    public static bool ReadSystemDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int value)
                return value == 0;
        }
        catch
        {
            // Fallback to dark mode if registry key cannot be read.
        }
        return true;
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General && e.Category != UserPreferenceCategory.Color)
            return;

        var nowDark = ReadSystemDarkMode();
        if (nowDark == _isDark)
            return;

        _isDark = nowDark;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            ApplyResources(_isDark);
            ApplyWindowChrome();
            ThemeChanged?.Invoke(_isDark);
        });
    }

    private static void ApplyResources(bool dark)
    {
        var res = Application.Current?.Resources;
        if (res is null)
            return;

        bool isWin11 = Environment.OSVersion.Version.Build >= 22000;

        if (dark)
        {
            // Calm frosted charcoal glass (translucent on Win11 Acrylic, solid fallback on Win10)
            SetBrush(res, "WindowTintBrush", isWin11 ? "#B81A1A1E" : "#FF1C1C1E");
            SetBrush(res, "WindowBorderBrush", "#2BFFFFFF");
            SetBrush(res, "CardSurfaceBrush", "#B32A2A2F");
            SetBrush(res, "CardHoverBrush", "#CC34343B");
            SetBrush(res, "CardBorderBrush", "#1FFFFFFF");
            SetBrush(res, "DividerBrush", "#1AFFFFFF");
            SetBrush(res, "TextPrimaryBrush", "#F5F5F7");
            SetBrush(res, "TextSecondaryBrush", "#AEAEB2");
            SetBrush(res, "TextTertiaryBrush", "#8E8E93");
            SetBrush(res, "AccentBrush", "#0A84FF");
            SetBrush(res, "AccentHoverBrush", "#3399FF");
            SetBrush(res, "AccentSubtleBrush", "#290A84FF");
            SetBrush(res, "AccentTextBrush", "#FFFFFF");
            SetBrush(res, "ControlTrackBrush", "#38FFFFFF");
            SetBrush(res, "SegmentTrackBrush", "#1EFFFFFF");
            SetBrush(res, "SegmentThumbBrush", "#E63C3C43");
            SetBrush(res, "MeterTrackBrush", "#1FFFFFFF");
            SetBrush(res, "BadgeSurfaceBrush", "#24FFFFFF");
            SetBrush(res, "DuckedBadgeBrush", "#2E0A84FF");
            SetBrush(res, "DuckedBadgeTextBrush", "#64B2FF");
            SetBrush(res, "PromptSurfaceBrush", "#240A84FF");
            SetBrush(res, "PromptBorderBrush", "#550A84FF");
            SetBrush(res, "ThumbBrush", "#FFFFFF");
            SetBrush(res, "ScrollbarThumbBrush", "#3DFFFFFF");
            SetBrush(res, "MenuSurfaceBrush", "#F2252529");
            SetBrush(res, "MenuBorderBrush", "#2FFFFFFF");
            SetBrush(res, "ShadowColorBrush", "#4D000000");
        }
        else
        {
            // Calm frosted daylight porcelain
            SetBrush(res, "WindowTintBrush", isWin11 ? "#B8F5F5F7" : "#FFF5F5F7");
            SetBrush(res, "WindowBorderBrush", "#26000000");
            SetBrush(res, "CardSurfaceBrush", "#D4FFFFFF");
            SetBrush(res, "CardHoverBrush", "#EEFFFFFF");
            SetBrush(res, "CardBorderBrush", "#14000000");
            SetBrush(res, "DividerBrush", "#14000000");
            SetBrush(res, "TextPrimaryBrush", "#1D1D1F");
            SetBrush(res, "TextSecondaryBrush", "#636366");
            SetBrush(res, "TextTertiaryBrush", "#8E8E93");
            SetBrush(res, "AccentBrush", "#007AFF");
            SetBrush(res, "AccentHoverBrush", "#0066D6");
            SetBrush(res, "AccentSubtleBrush", "#1C007AFF");
            SetBrush(res, "AccentTextBrush", "#FFFFFF");
            SetBrush(res, "ControlTrackBrush", "#28000000");
            SetBrush(res, "SegmentTrackBrush", "#12000000");
            SetBrush(res, "SegmentThumbBrush", "#FFFFFF");
            SetBrush(res, "MeterTrackBrush", "#14000000");
            SetBrush(res, "BadgeSurfaceBrush", "#0D000000");
            SetBrush(res, "DuckedBadgeBrush", "#1E007AFF");
            SetBrush(res, "DuckedBadgeTextBrush", "#0062CC");
            SetBrush(res, "PromptSurfaceBrush", "#14007AFF");
            SetBrush(res, "PromptBorderBrush", "#44007AFF");
            SetBrush(res, "ThumbBrush", "#FFFFFF");
            SetBrush(res, "ScrollbarThumbBrush", "#33000000");
            SetBrush(res, "MenuSurfaceBrush", "#F7FFFFFF");
            SetBrush(res, "MenuBorderBrush", "#1A000000");
            SetBrush(res, "ShadowColorBrush", "#1F000000");
        }
    }

    private static void SetBrush(ResourceDictionary res, string key, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        res[key] = brush;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
    }
}
