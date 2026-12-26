using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using Balance.Audio;

namespace Balance.Services;

public sealed class BrowserTabState
{
    public required string Key { get; init; } // e.g. "tab:chrome:123"
    public string Browser { get; set; } = "chrome";
    public int TabId { get; set; }
    public int WindowId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string? FavIconUrl { get; set; }
    public bool Audible { get; set; }
    public bool ActiveInWindow { get; set; }
    public bool WindowFocused { get; set; }
    public bool HasVideo { get; set; }
    public bool MediaPlaying { get; set; }
    public bool HasSpeechHint { get; set; }
    public string PageKindHint { get; set; } = string.Empty; // "music" | "video" | ""
    public string PageGenre { get; set; } = string.Empty;
    public bool HasCaptionsSpeech { get; set; }
    public bool MicActive { get; set; }
    public bool Controllable { get; set; } = true;
    public string? UncontrollableReason { get; set; }
    public double Level { get; set; }
    public long LastSeenMs { get; set; }
    public long LastAudibleMs { get; set; } = -1;

    // Written by DuckingEngine, read by HTTP response to extension
    public double TargetMultiplier { get; set; } = 1.0;
}

/// <summary>
/// Localhost-only HTTP bridge (http://127.0.0.1:47291/) for the Balance Chrome/Edge extension.
/// Allows separate per-tab / per-window tracking and volume control with zero external network traffic.
/// </summary>
public sealed class BrowserBridgeServer : IDisposable
{
    public const string BaseUrl = "http://127.0.0.1:47291/";

    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, BrowserTabState> _tabs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _browserHeartbeats = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<bool> _getEnabled;
    private readonly Func<IReadOnlyDictionary<string, double>> _getTargetMultipliers;
    private Thread? _serverThread;
    private bool _disposed;

    public bool IsRunning { get; private set; }

    public BrowserBridgeServer(
        Func<bool> getEnabled,
        Func<IReadOnlyDictionary<string, double>> getTargetMultipliers)
    {
        _getEnabled = getEnabled;
        _getTargetMultipliers = getTargetMultipliers;
    }

    public void Start()
    {
        if (_serverThread is not null)
            return;

        try
        {
            _listener.Prefixes.Add(BaseUrl);
            _listener.Start();
            IsRunning = true;

            _serverThread = new Thread(ListenLoop)
            {
                IsBackground = true,
                Name = "Balance-BrowserBridge"
            };
            _serverThread.Start();
        }
        catch
        {
            IsRunning = false;
        }
    }

    public bool IsBrowserConnected(string browserProcessKey, long nowMs)
    {
        if (_browserHeartbeats.TryGetValue(browserProcessKey, out long lastSeen))
            return nowMs - lastSeen <= 3000;
        return false;
    }

    public IReadOnlyList<BrowserTabState> GetActiveTabs(long nowMs)
    {
        var result = new List<BrowserTabState>();
        foreach (var kvp in _tabs)
        {
            if (nowMs - kvp.Value.LastSeenMs > 3000)
            {
                _tabs.TryRemove(kvp.Key, out _);
                continue;
            }
            if (kvp.Value.Audible ||
                kvp.Value.MediaPlaying ||
                (kvp.Value.LastAudibleMs >= 0 && nowMs - kvp.Value.LastAudibleMs < DuckingPolicy.HideSilenceMs))
                result.Add(kvp.Value);
        }
        return result;
    }

    private void ListenLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var ctx = _listener.GetContext();
                ThreadPool.QueueUserWorkItem(_ => HandleRequest(ctx));
            }
            catch
            {
                if (_cts.IsCancellationRequested)
                    break;
            }
        }
    }

    private void HandleRequest(HttpListenerContext ctx)
    {
        var res = ctx.Response;
        try
        {
            // Allow extension origins on localhost only.
            res.Headers["Access-Control-Allow-Origin"] = "*";
            res.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
            res.Headers["Access-Control-Allow-Headers"] = "Content-Type";
            res.Headers["Access-Control-Allow-Private-Network"] = "true";

            if (ctx.Request.HttpMethod == "OPTIONS")
            {
                res.StatusCode = 204;
                return;
            }

            string path = ctx.Request.Url?.AbsolutePath ?? "/";

            if (path == "/api/status" && ctx.Request.HttpMethod == "GET")
            {
                WriteJson(res, 200, new
                {
                    ok = true,
                    enabled = _getEnabled(),
                    tabCount = _tabs.Count
                });
                return;
            }

            if (path == "/api/tabs" && ctx.Request.HttpMethod == "POST")
            {
                using var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding);
                string body = reader.ReadToEnd();
                var payload = JsonSerializer.Deserialize<TabsPayload>(body, JsonOpts);

                long nowMs = Environment.TickCount64;
                string browser = NormalizeBrowser(payload?.Browser);
                _browserHeartbeats[browser] = nowMs;

                var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (payload?.Tabs is not null)
                {
                    foreach (var t in payload.Tabs)
                    {
                        string key = $"tab:{browser}:{t.TabId}";
                        seenKeys.Add(key);

                        var state = _tabs.AddOrUpdate(
                            key,
                            _ => new BrowserTabState
                            {
                                Key = key,
                                Browser = browser,
                                TabId = t.TabId,
                                WindowId = t.WindowId,
                                Title = string.IsNullOrWhiteSpace(t.Title) ? "Browser Tab" : t.Title.Trim(),
                                Url = t.Url ?? string.Empty,
                                FavIconUrl = t.FavIconUrl,
                                Audible = t.Audible,
                                ActiveInWindow = t.Active,
                                WindowFocused = t.WindowFocused,
                                HasVideo = t.HasVideo,
                                MediaPlaying = t.MediaPlaying,
                                PageKindHint = (t.PageKindHint ?? string.Empty).Trim().ToLowerInvariant(),
                                PageGenre = t.PageGenre ?? string.Empty,
                                HasCaptionsSpeech = t.HasCaptionsSpeech,
                                MicActive = t.MicActive,
                                Controllable = t.Controllable,
                                UncontrollableReason = t.UncontrollableReason,
                                Level = t.Level,
                                LastSeenMs = nowMs,
                                LastAudibleMs = t.Audible || t.MediaPlaying ? nowMs : -1
                            },
                            (_, existing) =>
                            {
                                existing.Browser = browser;
                                existing.WindowId = t.WindowId;
                                existing.Title = string.IsNullOrWhiteSpace(t.Title) ? "Browser Tab" : t.Title.Trim();
                                existing.Url = t.Url ?? string.Empty;
                                existing.FavIconUrl = t.FavIconUrl;
                                existing.Audible = t.Audible;
                                existing.ActiveInWindow = t.Active;
                                existing.WindowFocused = t.WindowFocused;
                                existing.HasVideo = t.HasVideo;
                                existing.MediaPlaying = t.MediaPlaying;
                                existing.PageKindHint = (t.PageKindHint ?? string.Empty).Trim().ToLowerInvariant();
                                existing.PageGenre = t.PageGenre ?? string.Empty;
                                existing.HasCaptionsSpeech = t.HasCaptionsSpeech;
                                existing.MicActive = t.MicActive;
                                existing.Controllable = t.Controllable;
                                existing.UncontrollableReason = t.UncontrollableReason;
                                existing.Level = t.Level;
                                existing.LastSeenMs = nowMs;
                                if (t.Audible || t.MediaPlaying)
                                    existing.LastAudibleMs = nowMs;
                                return existing;
                            });
                    }
                }

                // Drop closed/silent tabs reported gone by this browser.
                foreach (var kvp in _tabs)
                {
                    if (string.Equals(kvp.Value.Browser, browser, StringComparison.OrdinalIgnoreCase) &&
                        !seenKeys.Contains(kvp.Key))
                    {
                        _tabs.TryRemove(kvp.Key, out _);
                    }
                }

                var targets = _getTargetMultipliers();
                var tabVolumes = new Dictionary<string, double>();
                foreach (var kvp in _tabs)
                {
                    if (!string.Equals(kvp.Value.Browser, browser, StringComparison.OrdinalIgnoreCase))
                        continue;

                    double mult = targets.TryGetValue(kvp.Key, out double m) ? m : 1.0;
                    tabVolumes[kvp.Value.TabId.ToString()] = Math.Clamp(mult, 0.0, 1.0);
                }

                WriteJson(res, 200, new
                {
                    ok = true,
                    enabled = _getEnabled(),
                    volumes = tabVolumes
                });
                return;
            }

            WriteJson(res, 404, new { ok = false, error = "Not found" });
        }
        catch
        {
            try { res.StatusCode = 500; } catch { }
        }
        finally
        {
            try { res.OutputStream.Close(); } catch { }
            try { res.Close(); } catch { }
        }
    }

    private static string NormalizeBrowser(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "chrome";
        var s = raw.Trim().ToLowerInvariant();
        if (s.Contains("edge")) return "msedge";
        if (s.Contains("brave")) return "brave";
        if (s.Contains("opera")) return "opera";
        if (s.Contains("vivaldi")) return "vivaldi";
        return "chrome";
    }

    private static void WriteJson(HttpListenerResponse res, int status, object data)
    {
        res.StatusCode = status;
        res.ContentType = "application/json; charset=utf-8";
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data, JsonOpts));
        res.ContentLength64 = bytes.Length;
        res.OutputStream.Write(bytes, 0, bytes.Length);
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private sealed class TabsPayload
    {
        public string? Browser { get; set; }
        public List<TabItemPayload>? Tabs { get; set; }
    }

    private sealed class TabItemPayload
    {
        public int TabId { get; set; }
        public int WindowId { get; set; }
        public string? Title { get; set; }
        public string? Url { get; set; }
        public string? FavIconUrl { get; set; }
        public bool Audible { get; set; }
        public bool Active { get; set; }
        public bool WindowFocused { get; set; }
        public bool HasVideo { get; set; }
        public bool MediaPlaying { get; set; }
        public string? PageKindHint { get; set; }
        public string? PageGenre { get; set; }
        public bool HasCaptionsSpeech { get; set; }
        public bool MicActive { get; set; }
        public bool Controllable { get; set; } = true;
        public string? UncontrollableReason { get; set; }
        public double Level { get; set; }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        _cts.Dispose();
    }
}
