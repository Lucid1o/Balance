using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Balance.Services;

public static class IconExtractor
{
    private static readonly ConcurrentDictionary<string, ImageSource> Cache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, DateTime> CacheTimes = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, DateTime> FaviconRetryAfter = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> FaviconPending = new(StringComparer.Ordinal);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(2) };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(
        string pszPath,
        uint dwFileAttributes,
        out SHFILEINFO psfi,
        uint cbSizeFileInfo,
        uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static ImageSource? GetAppIcon(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return null;

        if (!File.Exists(executablePath))
            return null;

        string cacheKey = executablePath;
        var fileInfo = new FileInfo(executablePath);
        if (fileInfo.Exists)
            cacheKey = $"{executablePath}|{fileInfo.Length}|{fileInfo.LastWriteTimeUtc.Ticks}";
        if (Cache.TryGetValue(cacheKey, out var cached))
            return cached;

        var created = ExtractExeIcon(executablePath);
        if (created is null)
            return null;

        Cache[cacheKey] = created;
        return created;
    }

    /// <summary>
    /// Tab favicon. Returns null until the download finishes (the card then shows the letter fallback).
    /// A changed URL is a different cache key, so an old icon is never reused.
    /// </summary>
    public static ImageSource? GetFavicon(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return null;

        string key = "fav:" + url;
        if (Cache.TryGetValue(key, out var cached) &&
            CacheTimes.TryGetValue(key, out var cachedAt) &&
            DateTime.UtcNow - cachedAt < TimeSpan.FromMinutes(5))
            return cached;
        Cache.TryRemove(key, out _);
        CacheTimes.TryRemove(key, out _);
        if (FaviconRetryAfter.TryGetValue(key, out var retryAfter))
        {
            if (DateTime.UtcNow < retryAfter)
                return null;
            FaviconRetryAfter.TryRemove(key, out _);
        }

        if (!FaviconPending.TryAdd(key, 1))
            return null;

        ThreadPool.QueueUserWorkItem(state =>
        {
            try
            {
                byte[] bytes = Http.GetByteArrayAsync(uri).GetAwaiter().GetResult();
                using var stream = new MemoryStream(bytes);
                var frame = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                frame.Freeze();
                Cache[key] = frame;
                CacheTimes[key] = DateTime.UtcNow;
                FaviconRetryAfter.TryRemove(key, out _);
            }
            catch
            {
                FaviconRetryAfter[key] = DateTime.UtcNow.AddSeconds(30);
            }
            finally
            {
                FaviconPending.TryRemove(key, out _);
            }
        });

        return null;
    }

    private static ImageSource? ExtractExeIcon(string path)
    {
        IntPtr hIcon = IntPtr.Zero;
        try
        {
            var result = SHGetFileInfo(
                path,
                0,
                out var shfi,
                (uint)Marshal.SizeOf<SHFILEINFO>(),
                SHGFI_ICON | SHGFI_LARGEICON);

            if (result == IntPtr.Zero || shfi.hIcon == IntPtr.Zero)
                return null;

            hIcon = shfi.hIcon;
            var source = Imaging.CreateBitmapSourceFromHIcon(
                hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hIcon != IntPtr.Zero)
                DestroyIcon(hIcon);
        }
    }

    /// <summary>
    /// Creates a crisp 32x32 ARGB HICON for the Balance tray icon (two balanced vertical bars).
    /// Call DestroyIcon when done.
    /// </summary>
    public static IntPtr CreateTrayIconHandle(bool isActive)
    {
        const int size = 32;
        byte[] bgra = new byte[size * size * 4];

        // Accent blue (#0A84FF) when active, calm muted slate (#8E8E93) when paused.
        byte r = isActive ? (byte)0x0A : (byte)0x8E;
        byte g = isActive ? (byte)0x84 : (byte)0x8E;
        byte b = isActive ? (byte)0xFF : (byte)0x93;

        // Draw subtle rounded square container + two crisp balanced bars (white inside).
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float alpha = RoundedRectAlpha(x + 0.5f, y + 0.5f, 1f, 1f, 30f, 30f, 8f);
                if (alpha <= 0f)
                    continue;

                // Left taller bar and right balanced bar
                float bar1 = RoundedRectAlpha(x + 0.5f, y + 0.5f, 8.5f, 7.5f, 5.5f, 17f, 2.75f);
                float bar2 = RoundedRectAlpha(x + 0.5f, y + 0.5f, 18f, 12.5f, 5.5f, 12f, 2.75f);
                float barAlpha = Math.Clamp(Math.Max(bar1, bar2), 0f, 1f);

                // Blend white bars onto colored rounded background
                byte outR = (byte)Math.Round(r * (1f - barAlpha) + 255f * barAlpha);
                byte outG = (byte)Math.Round(g * (1f - barAlpha) + 255f * barAlpha);
                byte outB = (byte)Math.Round(b * (1f - barAlpha) + 255f * barAlpha);
                byte outA = (byte)Math.Round(alpha * 255f);

                int idx = (y * size + x) * 4;
                bgra[idx + 0] = outB;
                bgra[idx + 1] = outG;
                bgra[idx + 2] = outR;
                bgra[idx + 3] = outA;
            }
        }

        return CreateIconFromBgra(size, size, bgra);
    }

    private static float RoundedRectAlpha(float px, float py, float rx, float ry, float rw, float rh, float radius)
    {
        float cx = rx + rw * 0.5f;
        float cy = ry + rh * 0.5f;
        float dx = Math.Abs(px - cx) - (rw * 0.5f - radius);
        float dy = Math.Abs(py - cy) - (rh * 0.5f - radius);
        float ox = Math.Max(dx, 0f);
        float oy = Math.Max(dy, 0f);
        float dist = MathF.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(dx, dy), 0f) - radius;
        return Math.Clamp(0.5f - dist, 0f, 1f);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, IntPtr lpBits);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconIndirect(ref ICONINFO piconinfo);

    private static IntPtr CreateIconFromBgra(int width, int height, byte[] bgra)
    {
        var bmi = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height, // top-down DIB
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0 // BI_RGB
        };

        IntPtr hColor = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (hColor == IntPtr.Zero)
            return IntPtr.Zero;

        Marshal.Copy(bgra, 0, bits, bgra.Length);

        IntPtr hMask = CreateBitmap(width, height, 1, 1, IntPtr.Zero);
        var iconInfo = new ICONINFO
        {
            fIcon = true,
            hbmColor = hColor,
            hbmMask = hMask
        };

        IntPtr hIcon = CreateIconIndirect(ref iconInfo);
        DeleteObject(hColor);
        if (hMask != IntPtr.Zero)
            DeleteObject(hMask);

        return hIcon;
    }

    public static void FreeIconHandle(IntPtr handle)
    {
        if (handle != IntPtr.Zero)
            DestroyIcon(handle);
    }
}
