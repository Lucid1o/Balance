using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Windows;
using Balance.Models;
using Balance.Services;

namespace Balance.Audio;

public sealed class DuckingEngine : IDisposable
{
    private const float SilentRmsFloor = 0.0003f;
    private const float YamnetQuietRmsThreshold = 0.004f;

    private readonly AppSettings _settings;
    private readonly PersistenceService _persistence;
    private readonly AppClassifier _classifier;
    private readonly AudioSessionTracker _tracker;
    private readonly MicrophoneDetector _micDetector;
    private readonly ForegroundTracker _foregroundTracker;
    private readonly YamnetClassifier _yamnet;
    private readonly BrowserBridgeServer _bridge;
    private readonly DiagnosticLogger _logger = new();

    private readonly object _stateLock = new();
    private readonly Dictionary<string, TrackedAppGroup> _appGroups = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, double> _browserTabTargets = new(StringComparer.OrdinalIgnoreCase);

    private readonly float[] _analysisFrame = new float[LoudnessVad.FrameSamples];
    private readonly CancellationTokenSource _cts = new();
    private Thread? _workerThread;
    private Thread? _classifyThread;
    private long _lastUiPushMs;
    private int _lastSnapshotCount;
    private volatile bool _isEnabled;
    private volatile bool _disposed;

    // Automatic main source state
    private string? _currentMainKey;
    private string? _candidateMainKey;
    private long _candidateSinceMs = -1;

    public ObservableCollection<AudioAppItem> Apps { get; } = new();

    public bool IsManualPinned => !string.IsNullOrEmpty(_settings.PinnedMainKey);
    public string? PinnedMainKey => _settings.PinnedMainKey;
    public bool IsModelReady => _yamnet.IsReady;
    public bool IsBridgeRunning => _bridge.IsRunning;

    public event Action? StateChanged;

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value)
                return;
            _isEnabled = value;
            _settings.IsEnabled = value;
            _persistence.SaveSettings(_settings);

            if (!value)
            {
                lock (_stateLock)
                {
                    RestoreAllInternal();
                }
                _persistence.ClearRestoreState();
            }

            StateChanged?.Invoke();
            PushUiSnapshot();
        }
    }

    public double BackgroundLevel
    {
        get => _settings.BackgroundLevel;
        set
        {
            _settings.BackgroundLevel = Math.Clamp(value, 0.10, 0.80);
            _persistence.SaveSettings(_settings);
        }
    }

    public PresetType ActivePreset => _settings.ActivePreset;

    public DuckingEngine(AppSettings settings, PersistenceService persistence, AppClassifier classifier)
    {
        _settings = settings;
        _persistence = persistence;
        _classifier = classifier;
        _isEnabled = settings.IsEnabled;

        _tracker = new AudioSessionTracker(classifier);
        _micDetector = new MicrophoneDetector();
        _foregroundTracker = new ForegroundTracker();
        _yamnet = new YamnetClassifier();
        _bridge = new BrowserBridgeServer(
            getEnabled: () => _isEnabled,
            getTargetMultipliers: () => _browserTabTargets);
    }

    public void Start()
    {
        if (_workerThread is not null)
            return;

        _bridge.Start();

        _workerThread = new Thread(EngineLoop)
        {
            IsBackground = true,
            Name = "Balance-DuckingEngine"
        };
        _workerThread.SetApartmentState(ApartmentState.MTA);
        _workerThread.Start();

        _classifyThread = new Thread(ClassifyLoop)
        {
            IsBackground = true,
            Name = "Balance-YAMNetClassifier"
        };
        _classifyThread.Start();
    }

    public void ApplyPreset(PresetType preset)
    {
        _settings.ActivePreset = preset;
        if (preset != PresetType.Custom)
            _settings.BackgroundLevel = PresetDefaults.GetBackgroundLevel(preset);

        _persistence.SaveSettings(_settings);
        StateChanged?.Invoke();
        PushUiSnapshot();
    }

    public void SetCustomBackgroundLevel(double level)
    {
        _settings.BackgroundLevel = Math.Clamp(level, 0.10, 0.80);
        _settings.ActivePreset = PresetType.Custom;
        _persistence.SaveSettings(_settings);
    }

    public void SetAppCategory(string processKey, AppCategory category)
    {
        string? tabTitle = null;
        lock (_stateLock)
        {
            if (_appGroups.TryGetValue(processKey, out var group))
            {
                group.UserCategory = category;
                if (group.IsBrowserTab)
                    tabTitle = group.TabState?.Title ?? group.DisplayName;
            }
        }

        _classifier.RememberCategory(processKey, category, tabTitle);
        _logger.LogEvent($"User override: {processKey} (title='{tabTitle ?? ""}') -> {category}");

        StateChanged?.Invoke();
        PushUiSnapshot();
    }

    /// <summary>
    /// Remember user's drag-and-drop choice as the pinned main source (until "Back to Auto").
    /// </summary>
    public void MoveAppPriority(string processKey, int targetIndex)
    {
        lock (_stateLock)
        {
            var visible = GetVisibleOrderedGroupsLocked();
            int currentIndex = visible.FindIndex(g => string.Equals(g.ProcessKey, processKey, StringComparison.OrdinalIgnoreCase));
            if (currentIndex < 0)
                return;

            targetIndex = Math.Clamp(targetIndex, 0, visible.Count - 1);
            var item = visible[currentIndex];
            visible.RemoveAt(currentIndex);
            visible.Insert(targetIndex, item);

            _settings.PriorityOrder = visible.Select(g => g.ProcessKey).ToList();

            // Dragging to top (or reordering any card) pins the new top card as main immediately!
            if (visible.Count > 0)
            {
                _settings.PinnedMainKey = visible[0].ProcessKey;
                _currentMainKey = visible[0].ProcessKey;
                _candidateMainKey = null;
                _candidateSinceMs = -1;
            }
        }

        _persistence.SaveSettings(_settings);
        StateChanged?.Invoke();
        PushUiSnapshot();
    }

    /// <summary>
    /// Clears manual pin and returns to automatic selection (Calls -> Speech -> Active Window -> Video/Game -> Music).
    /// </summary>
    public void ResetToAuto()
    {
        lock (_stateLock)
        {
            _settings.PinnedMainKey = null;
            _settings.PriorityOrder.Clear();
            _candidateMainKey = null;
            _candidateSinceMs = -1;
        }

        _persistence.SaveSettings(_settings);
        StateChanged?.Invoke();
        PushUiSnapshot();
    }

    /// <summary>
    /// Global hotkey: immediately swaps the main source to the next active/visible source.
    /// </summary>
    public void SwapMainSource()
    {
        lock (_stateLock)
        {
            var visible = GetVisibleOrderedGroupsLocked();
            if (visible.Count < 2)
                return;

            int currentIdx = visible.FindIndex(g => string.Equals(g.ProcessKey, _currentMainKey, StringComparison.OrdinalIgnoreCase));
            int nextIdx = (currentIdx + 1) % visible.Count;
            var next = visible[nextIdx];

            _settings.PinnedMainKey = next.ProcessKey;
            _currentMainKey = next.ProcessKey;
            _candidateMainKey = null;
            _candidateSinceMs = -1;

            // Move new main to top of PriorityOrder
            var reordered = new List<string> { next.ProcessKey };
            reordered.AddRange(visible.Where(g => !string.Equals(g.ProcessKey, next.ProcessKey, StringComparison.OrdinalIgnoreCase)).Select(g => g.ProcessKey));
            _settings.PriorityOrder = reordered;
        }

        _persistence.SaveSettings(_settings);
        StateChanged?.Invoke();
        PushUiSnapshot();
    }

    public void RestoreAllAndSave()
    {
        lock (_stateLock)
        {
            RestoreAllInternal();
        }
        foreach (var k in _browserTabTargets.Keys.ToList())
            _browserTabTargets[k] = 1.0;

        _tracker.RestoreAllVolumesSync();
        _persistence.ClearRestoreState();
    }

    private void EngineLoop()
    {
        int coInit = WasapiNative.CoInitializeEx(IntPtr.Zero, WasapiConstants.COINIT_MULTITHREADED);
        bool shouldUninit = coInit == WasapiConstants.S_OK || coInit == WasapiConstants.S_FALSE;

        try
        {
            _tracker.Initialize();
            _micDetector.Initialize();

            var previousState = _persistence.LoadRestoreState();
            if (previousState is not null && previousState.Entries.Count > 0)
            {
                _tracker.RestoreCrashSnapshot(previousState);
                _persistence.ClearRestoreState();
            }

            var token = _cts.Token;
            while (!token.IsCancellationRequested)
            {
                long nowMs = Environment.TickCount64;
                try
                {
                    Tick(nowMs);
                }
                catch
                {
                    // Never allow transient COM errors to kill the loop.
                }

                token.WaitHandle.WaitOne(20);
            }
        }
        finally
        {
            try { RestoreAllAndSave(); } catch { }
            try { _micDetector.Dispose(); } catch { }
            try { _tracker.Dispose(); } catch { }

            if (shouldUninit)
                WasapiNative.CoUninitialize();
        }
    }

    /// <summary>
    /// Dedicated background thread running on-device YAMNet ONNX inference (~0.9 s per active source)
    /// so the 20 ms ducking loop stays completely smooth and responsive.
    /// </summary>
    private void ClassifyLoop()
    {
        // Load ONNX model on the background thread so window launch and bridge startup are instant.
        _yamnet.EnsureInitialized();

        var windowBuffer = new float[YamnetClassifier.RequiredSamples];
        var token = _cts.Token;

        while (!token.IsCancellationRequested)
        {
            if (!_yamnet.IsReady)
            {
                token.WaitHandle.WaitOne(500);
                continue;
            }

            List<(string key, ProcessLoopbackCapture loopback, float gain)> jobs = new();
            long nowMs = Environment.TickCount64;

            lock (_stateLock)
            {
                // Count active browser tabs per browser so we only attribute browser loopback audio
                // to a tab when there is a single audible tab (honest — avoids mislabeling merged tabs!).
                var browserTabCounts = _appGroups.Values
                    .Where(g => g.IsBrowserTab && g.TabState is not null)
                    .GroupBy(g => g.TabState!.Browser, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(grp => grp.Key, grp => grp.Count(), StringComparer.OrdinalIgnoreCase);

                foreach (var g in _appGroups.Values)
                {
                    if (nowMs - g.LastClassifiedMs < 850)
                        continue;

                    ProcessLoopbackCapture? capture = null;
                    float gain = 1.0f;

                    if (!g.IsBrowserTab)
                    {
                        var session = g.Sessions.FirstOrDefault(s => s.Loopback is { IsActive: true });
                        if (session is not null && session.State == AudioSessionState.Active)
                        {
                            if (!session.IsMuted && session.GetCurrentSessionVolumeSafe() >= 0.02f)
                            {
                                capture = session.Loopback;
                                gain = 1f / Math.Clamp(g.CurrentDuckFactor, 0.05f, 1f);
                            }
                        }
                    }
                    else if (g.TabState is not null &&
                             browserTabCounts.TryGetValue(g.TabState.Browser, out int count) &&
                             count == 1 &&
                             _appGroups.TryGetValue(g.TabState.Browser, out var browserGroup))
                    {
                        var session = browserGroup.Sessions.FirstOrDefault(s => s.Loopback is { IsActive: true });
                        if (session is not null && session.State == AudioSessionState.Active)
                        {
                            if (!session.IsMuted && session.GetCurrentSessionVolumeSafe() >= 0.02f)
                            {
                                capture = session.Loopback;
                                gain = 1f / Math.Clamp(g.CurrentDuckFactor, 0.05f, 1f);
                            }
                        }
                    }

                    if (capture is not null)
                        jobs.Add((g.ProcessKey, capture, gain));
                }
            }

            foreach (var (key, loopback, gain) in jobs)
            {
                if (token.IsCancellationRequested)
                    break;

                if (!loopback.TryCopyLatestWindow(windowBuffer, gain))
                    continue;

                var result = _yamnet.Classify(windowBuffer);
                long stamp = Environment.TickCount64;

                lock (_stateLock)
                {
                    if (_appGroups.TryGetValue(key, out var g))
                    {
                        g.LastClassifiedMs = stamp;
                        bool isQuiet = result.Kind == SoundKind.Quiet && g.CorrectedRms < YamnetQuietRmsThreshold;

                        var verdict = RollingSoundEvaluator.Evaluate(
                            g.SoundHistory10s,
                            stamp,
                            result.SpeechScore,
                            result.MusicScore,
                            result.EffectsScore,
                            isQuiet);

                        g.SpeechScoreEma = g.SpeechScoreEma * 0.65f + result.SpeechScore * 0.35f;
                        g.MusicScoreEma = g.MusicScoreEma * 0.65f + result.MusicScore * 0.35f;
                        g.EffectsScoreEma = g.EffectsScoreEma * 0.65f + result.EffectsScore * 0.35f;
                        g.SpeechAvg10s = verdict.SpeechAvg;
                        g.MusicAvg10s = verdict.MusicAvg;
                        g.EffectsAvg10s = verdict.EffectsAvg;
                        g.SpeechMax10s = verdict.SpeechMax;
                        g.SpeechWindows10s = verdict.SpeechWindows;
                        g.EffectsWindows10s = verdict.EffectsWindows;
                        g.TotalWindows10s = verdict.TotalWindows;
                        g.TopSoundClass = result.TopClass;

                        if (verdict.SpeechDetectedThisWindow)
                            g.LastSpeechDetectedMs = stamp;
                        if (verdict.EffectsDetectedThisWindow)
                            g.LastEffectsDetectedMs = stamp;

                        if (verdict.Kind == SoundKind.Quiet)
                            g.SoundKind = SoundKind.Quiet;
                        else if (verdict.Kind != SoundKind.Unknown)
                            g.SoundKind = verdict.Kind;
                        else if (g.IsEffectsRecent(stamp))
                            g.SoundKind = SoundKind.Effects;
                    }
                }
            }

            token.WaitHandle.WaitOne(120);
        }
    }

    private void Tick(long nowMs)
    {
        bool dirtyRestoreSnapshot = false;

        lock (_stateLock)
        {
            _foregroundTracker.RefreshIfNeeded(nowMs);
            _micDetector.RefreshIfNeeded(nowMs);
            _tracker.RefreshIfNeeded(nowMs, _appGroups, _foregroundTracker.ActivePid);

            // Sync Chrome/Edge tabs reported by the Balance extension.
            SyncBrowserTabs(nowMs);

            // Remove empty native app groups.
            var emptyKeys = _appGroups
                .Where(kvp => !kvp.Value.IsBrowserTab && kvp.Value.Sessions.Count == 0)
                .Select(kvp => kvp.Key)
                .ToList();
            foreach (var key in emptyKeys)
            {
                _appGroups.Remove(key);
                dirtyRestoreSnapshot = true;
            }

            // Update live flags (mic, foreground, fullscreen, loudness, attack/release).
            foreach (var g in _appGroups.Values)
            {
                if (g.IsBrowserTab && g.TabState is { } tab)
                {
                    g.IsUsingMic = tab.MicActive;
                    bool wasForeground = g.IsForeground;
                    g.IsForeground = tab.WindowFocused && tab.ActiveInWindow;
                    if (g.IsForeground && (!wasForeground || g.LastUsedMs < 0))
                        g.LastUsedMs = nowMs;
                    g.IsFullscreen = false;
                    g.HasVideoElement = tab.HasVideo || tab.PageKindHint == "video";
                    g.IsUncontrollable = !tab.Controllable;
                    g.HasActiveAudio = tab.Audible || tab.MediaPlaying;

                    // Live caption speech cue on YouTube/HTML5 videos counts as speech (5 s hold!).
                    if (tab.HasCaptionsSpeech)
                    {
                        g.LastSpeechDetectedMs = nowMs;
                        g.SoundKind = SoundKind.Speech;
                    }

                    bool measuredTabAudio = false;
                    if (g.HasActiveAudio &&
                        _appGroups.Values.Count(other =>
                            other.IsBrowserTab &&
                            other.TabState is { } otherTab &&
                            string.Equals(otherTab.Browser, tab.Browser, StringComparison.OrdinalIgnoreCase) &&
                            other.HasActiveAudio) == 1 &&
                        _appGroups.TryGetValue(tab.Browser, out var browserGroup))
                    {
                        var browserSession = browserGroup.Sessions.FirstOrDefault(s => s.Loopback is { IsActive: true });
                        float ownGain = 1f / Math.Clamp(g.CurrentDuckFactor, 0.05f, 1f);
                        if (browserSession?.Loopback is { } capture &&
                            capture.TryCopyRecent(_analysisFrame, LoudnessVad.FrameSamples, ownGain))
                        {
                            var measurement = g.Meter.Measure(_analysisFrame);
                            g.LoudnessDb = measurement.LoudnessDb;
                            g.CorrectedRms = g.LoudnessDb <= -100f
                                ? 0f
                                : MathF.Pow(10f, (g.LoudnessDb + 0.691f) / 20f);
                            g.SpeechProbability = measurement.SpeechProbability;
                            measuredTabAudio = true;
                            g.HasActiveAudio = tab.Audible ||
                                               (tab.MediaPlaying && g.LoudnessDb >= DuckingPolicy.SilentLoudnessDb);
                        }
                    }

                    if (!measuredTabAudio)
                    {
                        float raw = (float)Math.Clamp(tab.Level, 0.0, 1.0);
                        if (raw <= 0.01f && tab.Audible)
                            raw = 0.25f;
                        g.CorrectedRms = raw * 0.25f;
                        g.LoudnessDb = g.CorrectedRms <= SilentRmsFloor
                            ? -100f
                            : -0.691f + 20f * MathF.Log10(g.CorrectedRms);
                        g.SpeechProbability = tab.HasCaptionsSpeech ? 1f : 0f;
                    }
                    else if (tab.HasCaptionsSpeech)
                    {
                        g.SpeechProbability = Math.Max(g.SpeechProbability, 1f);
                    }

                    g.IsPaused = !g.HasActiveAudio;
                    g.IsTriggeringPriority = g.HasActiveAudio || g.IsUsingMic;
                    if (g.HasActiveAudio || g.IsUsingMic)
                    {
                        g.LastAudibleMs = nowMs;
                        if (g.LoudnessDb >= DuckingPolicy.SilentLoudnessDb)
                            g.LastAudibleLoudnessDb = g.LoudnessDb;
                    }
                    float targetMeter = RmsToMeterFraction(g.CorrectedRms);
                    g.DisplayLevel += (targetMeter - g.DisplayLevel) * 0.35f;
                }
                else
                {
                    g.IsUsingMic = g.Sessions.Any(s => _micDetector.IsProcessUsingMic(s.ProcessId, g.ProcessKey));
                    bool wasForeground = g.IsForeground;
                    g.IsForeground = string.Equals(_foregroundTracker.ActiveProcessKey, g.ProcessKey, StringComparison.OrdinalIgnoreCase);
                    if (g.IsForeground && (!wasForeground || g.LastUsedMs < 0))
                        g.LastUsedMs = nowMs;
                    g.IsFullscreen = _foregroundTracker.IsProcessFullscreen(g.ProcessKey);
                    g.IsGameProcess = g.LaunchedGame || g.IsFullscreen || g.UserCategory == AppCategory.Game;
                    g.HasVideoElement = g.UserCategory == AppCategory.Video;
                    g.IsUncontrollable = g.Sessions.Count > 0 && g.Sessions.All(s => !s.CanControlVolume);

                    MeasureGroupLoudness(g, nowMs);
                    if (g.HasActiveAudio || g.IsUsingMic)
                    {
                        g.LastAudibleMs = nowMs;
                        if (g.LoudnessDb >= DuckingPolicy.SilentLoudnessDb)
                            g.LastAudibleLoudnessDb = g.LoudnessDb;
                    }
                }
            }

            // Determine visible sources (hide merged browser process card when extension is controlling its tabs).
            var visible = GetVisibleOrderedGroupsLocked();

            // Select main source (one main, rest lowered!).
            string? selectedMainKey = PickMainSource(visible, nowMs, out string mainReasonTag);
            _currentMainKey = selectedMainKey;

            // Log diagnostic snapshot once per second (%LOCALAPPDATA%\Balance\balance-debug.log).
            _logger.LogSnapshotIfDue(nowMs, visible.Select(g =>
            {
                var source = ToDuckSource(g, nowMs);
                long speechHoldRem = g.LastSpeechDetectedMs >= 0
                    ? Math.Max(0, RollingSoundEvaluator.SpeechHoldMs - (nowMs - g.LastSpeechDetectedMs))
                    : 0;
                return $"{g.ProcessKey} ('{g.DisplayName}') cat={g.EffectiveCategory} user={g.UserCategory} sound={g.SoundKind} " +
                       $"tier={DuckingPolicy.RoleRank(source.Role)}({source.Role}) S10={g.SpeechAvg10s:F2}/max{g.SpeechMax10s:F2} M10={g.MusicAvg10s:F2} E10={g.EffectsAvg10s:F2} " +
                       $"spWin={g.SpeechWindows10s}/{g.TotalWindows10s} spHold={speechHoldRem}ms fg={g.IsForeground} " +
                       $"hint={g.TabState?.PageKindHint ?? "-"} genre='{g.TabState?.PageGenre ?? "-"}' " +
                       $"main={g.IsMain} duck={g.CurrentDuckFactor:F2} reason='{g.ReasonText}'";
            }));

            var duckSources = visible.Select(g => ToDuckSource(g, nowMs)).ToList();
            var gainTargets = DuckingPolicy.ComputeGains(
                duckSources,
                selectedMainKey,
                (float)_settings.BackgroundLevel,
                nowMs);

            foreach (var g in _appGroups.Values)
            {
                if (g.IsSuppressedByExtension)
                {
                    // Do NOT double-duck the whole browser process while individual tabs are controlled!
                    g.CurrentDuckFactor = 1.0f;
                    g.TargetDuckFactor = 1.0f;
                    g.IsDucked = false;
                    g.IsMain = false;
                    foreach (var s in g.Sessions)
                    {
                        s.IsDucked = false;
                        s.DuckFactor = 1.0f;
                        if (Math.Abs(s.CurrentAppliedVolume - s.BaseVolume) > 0.005f)
                            s.ApplyVolume(s.BaseVolume);
                    }
                    continue;
                }

                bool isMain = selectedMainKey is not null &&
                              string.Equals(g.ProcessKey, selectedMainKey, StringComparison.OrdinalIgnoreCase);
                g.IsMain = isMain;

                float desiredFactor = _isEnabled && gainTargets.TryGetValue(g.ProcessKey, out float gain)
                    ? gain
                    : 1f;
                bool shouldDuck = desiredFactor < 0.999f;
                if (Math.Abs(desiredFactor - g.TargetDuckFactor) > 0.004f)
                {
                    g.TargetDuckFactor = desiredFactor;
                    g.LastRampMs = -1;
                }

                float rampElapsed = g.LastRampMs < 0 ? DuckingPolicy.RampMs : Math.Clamp(nowMs - g.LastRampMs, 0, 100);
                g.CurrentDuckFactor = DuckingPolicy.StepToward(g.CurrentDuckFactor, desiredFactor, rampElapsed);
                g.LastRampMs = nowMs;

                bool nowDucked = g.CurrentDuckFactor < 0.99f && !g.IsUncontrollable;
                if (nowDucked != g.IsDucked)
                {
                    g.IsDucked = nowDucked;
                    if (!g.IsBrowserTab)
                        dirtyRestoreSnapshot = true;
                }

                // Short honest reason shown right on each card.
                g.ReasonText = BuildReasonText(g, isMain, shouldDuck, mainReasonTag, visible.Count);

                if (g.IsBrowserTab && g.TabState is not null)
                {
                    double mult = _isEnabled ? g.CurrentDuckFactor : 1.0;
                    _browserTabTargets[g.ProcessKey] = mult;
                    g.TabState.TargetMultiplier = mult;
                }
                else
                {
                    foreach (var s in g.Sessions)
                    {
                        s.IsDucked = nowDucked;
                        s.DuckFactor = g.CurrentDuckFactor;
                        float desiredVol = Math.Clamp(s.BaseVolume * g.CurrentDuckFactor, 0f, 1f);
                        if (Math.Abs(desiredVol - s.CurrentAppliedVolume) > 0.002f)
                            s.ApplyVolume(desiredVol);
                    }
                }
            }
        }

        if (dirtyRestoreSnapshot)
        {
            var snapshot = _tracker.GetDuckedSnapshot();
            if (snapshot.Count != _lastSnapshotCount || snapshot.Count > 0)
            {
                _persistence.SaveRestoreState(snapshot);
                _lastSnapshotCount = snapshot.Count;
            }
        }

        if (nowMs - _lastUiPushMs >= 33)
        {
            _lastUiPushMs = nowMs;
            PushUiSnapshot();
        }
    }

    private void SyncBrowserTabs(long nowMs)
    {
        var activeTabs = _bridge.GetActiveTabs(nowMs);
        var activeTabKeys = new HashSet<string>(activeTabs.Select(t => t.Key), StringComparer.OrdinalIgnoreCase);
        var browsersWithTabs = new HashSet<string>(activeTabs.Select(t => t.Browser), StringComparer.OrdinalIgnoreCase);

        // Remove stale browser tab groups
        var stale = _appGroups.Where(kvp => kvp.Value.IsBrowserTab && !activeTabKeys.Contains(kvp.Key))
            .Select(kvp => kvp.Key)
            .ToList();
        foreach (var k in stale)
        {
            _appGroups.Remove(k);
            _browserTabTargets.TryRemove(k, out _);
        }

        // Suppress merged browser process card when extension is controlling its tabs individually.
        foreach (var g in _appGroups.Values)
        {
            if (!g.IsBrowserTab)
                g.IsSuppressedByExtension = browsersWithTabs.Contains(g.ProcessKey);
        }

        // Add/update tab groups
        foreach (var tab in activeTabs)
        {
            if (!_appGroups.TryGetValue(tab.Key, out var group))
            {
                group = new TrackedAppGroup
                {
                    ProcessKey = tab.Key,
                    DisplayName = ShortenTabTitle(tab.Title),
                    IsBrowserTab = true,
                    TabState = tab,
                    UserCategory = _classifier.GetUserOverride(tab.Key, tab.Title)
                };
                _appGroups[tab.Key] = group;
            }
            else
            {
                bool titleChanged = !string.Equals(group.TabState?.Title, tab.Title, StringComparison.Ordinal);
                group.TabState = tab;
                group.DisplayName = ShortenTabTitle(tab.Title);
                if (titleChanged)
                    group.UserCategory = _classifier.GetUserOverride(tab.Key, tab.Title);
            }

            string faviconKey = tab.FavIconUrl ?? string.Empty;
            if (!string.Equals(group.IconSourceKey, faviconKey, StringComparison.OrdinalIgnoreCase))
            {
                group.IconSourceKey = faviconKey;
                group.Icon = null;
            }
            if (!string.IsNullOrEmpty(faviconKey))
                group.Icon = IconExtractor.GetFavicon(faviconKey) ?? group.Icon;
        }
    }

    private string? PickMainSource(List<TrackedAppGroup> visible, long nowMs, out string reasonTag)
    {
        reasonTag = "auto";
        if (visible.Count == 0)
            return null;

        if (!_isEnabled)
        {
            reasonTag = "paused";
            return null;
        }

        var sources = visible.Select(g => ToDuckSource(g, nowMs)).ToList();
        string? selected = DuckingPolicy.ResolveMain(
            sources,
            _settings.PinnedMainKey,
            _currentMainKey,
            nowMs,
            ref _candidateMainKey,
            ref _candidateSinceMs);
        var chosen = visible.FirstOrDefault(g =>
            string.Equals(g.ProcessKey, selected, StringComparison.OrdinalIgnoreCase));
        if (chosen is null)
            return null;

        if (string.Equals(chosen.ProcessKey, _settings.PinnedMainKey, StringComparison.OrdinalIgnoreCase))
            reasonTag = "pinned";
        else if (chosen.IsUsingMic)
            reasonTag = "call";
        else if (chosen.SpeechProbability >= 0.35f || chosen.SoundKind == SoundKind.Speech)
            reasonTag = "speech";
        else if (chosen.IsGameProcess)
            reasonTag = "game";
        else if (chosen.HasVideoElement)
            reasonTag = "video";
        else
            reasonTag = chosen.IsForeground ? "window" : "music";
        return selected;
    }

    private static DuckSource ToDuckSource(TrackedAppGroup group, long nowMs)
    {
        bool speech = group.SpeechProbability >= 0.35f ||
                      group.SoundKind == SoundKind.Speech ||
                      group.IsSpeechHoldActive(nowMs, RollingSoundEvaluator.SpeechHoldMs);
        if (group.IsBrowserTab && group.TabState?.HasCaptionsSpeech == true)
            speech = true;
        float speechProbability = Math.Max(group.SpeechProbability, group.SpeechAvg10s);
        if (group.IsBrowserTab && group.TabState?.HasCaptionsSpeech == true)
            speechProbability = 1f;

        return new DuckSource
        {
            Key = group.ProcessKey,
            Role = DuckingPolicy.ClassifyRole(
                group.IsUsingMic,
                group.HasVideoElement,
                group.IsGameProcess,
                speech),
            SpeechProbability = speechProbability,
            LastUsedMs = group.LastUsedMs,
            LoudnessDb = group.LoudnessDb,
            LastAudibleLoudnessDb = group.LastAudibleLoudnessDb,
            Audible = group.HasActiveAudio || group.IsUsingMic,
            LastAudibleMs = group.LastAudibleMs
        };
    }

    private string BuildReasonText(TrackedAppGroup g, bool isMain, bool shouldDuck, string mainReasonTag, int visibleCount)
    {
        if (g.IsUncontrollable)
            return g.IsBrowserTab
                ? g.TabState?.UncontrollableReason ?? "Can't control this tab"
                : "Can't control volume";

        if (!_isEnabled)
            return "Paused · original volume";

        if (visibleCount <= 1)
            return g.IsUsingMic
                ? "Main · Mic active (Call)"
                : g.SoundKind switch
                {
                    SoundKind.Speech => "Main · Speech detected",
                    SoundKind.Music => "Main · Music detected",
                    SoundKind.Effects => "Main · Game / effects detected",
                    _ => "Only active source"
                };

        if (isMain)
        {
            return mainReasonTag switch
            {
                "call" => "Main · On a call (mic active)",
                "speech" => "Main · Speech detected",
                "window" => g.IsBrowserTab ? "Main · Active browser tab" : "Main · Window you're using",
                "pinned" => "Main · Pinned by you",
                "game" => "Main · Game above music",
                "video" => "Main · Video above music",
                _ => "Main source"
            };
        }

        if (shouldDuck)
        {
            return mainReasonTag switch
            {
                "call" => "Lowered · Under call",
                "speech" => "Lowered · Under speech",
                "window" => "Lowered · Background window",
                "pinned" => "Lowered · Below pinned main",
                "game" or "video" => g.EffectiveCategory == AppCategory.Music
                    ? "Lowered · Music under video/game"
                    : "Lowered · Behind main source",
                _ => "Lowered · Behind main source"
            };
        }

        return "Full volume";
    }

    private void MeasureGroupLoudness(TrackedAppGroup group, long nowMs)
    {
        if (group.LastMeasuredMs >= 0 && nowMs - group.LastMeasuredMs < DuckingPolicy.MeasureIntervalMs)
            return;
        group.LastMeasuredMs = nowMs;

        float maxCorrectedRms = 0f;
        float maxLoudnessDb = -100f;
        float maxSpeechProbability = 0f;
        foreach (var s in group.Sessions)
        {
            bool isMuted = s.GetMuteSafe();
            if (isMuted)
                continue;

            float ownDuckGain = 1f / Math.Clamp(group.CurrentDuckFactor, 0.05f, 1f);
            float corrected;
            float loudnessDb;
            float speechProbability = 0f;
             bool measuredFrame = s.Loopback is { IsActive: true } &&
                                  s.Loopback.TryCopyRecent(_analysisFrame, LoudnessVad.FrameSamples, ownDuckGain);
             if (measuredFrame)
             {
                 var measurement = s.LoudnessMeter.Measure(_analysisFrame);
                 loudnessDb = measurement.LoudnessDb;
                 speechProbability = measurement.SpeechProbability;
                 corrected = loudnessDb <= -100f
                     ? 0f
                     : MathF.Pow(10f, (loudnessDb + 0.691f) / 20f);
             }
             else
             {
                 float rawLevel = s.Loopback is { IsActive: true }
                     ? s.Loopback.LatestRms
                     : s.GetMeterPeakSafe();
                 corrected = Math.Min(1f, rawLevel * ownDuckGain);
                 loudnessDb = corrected <= SilentRmsFloor
                     ? -100f
                     : -0.691f + 20f * MathF.Log10(corrected);
             }
            if (corrected > maxCorrectedRms)
                maxCorrectedRms = corrected;
            if (loudnessDb > maxLoudnessDb)
                maxLoudnessDb = loudnessDb;
            if (speechProbability > maxSpeechProbability)
                maxSpeechProbability = speechProbability;
        }

        group.CorrectedRms = maxCorrectedRms;
        group.LoudnessDb = maxLoudnessDb;
        group.SpeechProbability = maxSpeechProbability;
        group.HasActiveAudio = maxLoudnessDb >= DuckingPolicy.SilentLoudnessDb;
        group.IsPaused = !group.HasActiveAudio;
        group.IsTriggeringPriority = group.HasActiveAudio || group.IsUsingMic;

        float targetMeter = RmsToMeterFraction(maxCorrectedRms);
        float alpha = targetMeter > group.DisplayLevel ? 0.55f : 0.22f;
        group.DisplayLevel += (targetMeter - group.DisplayLevel) * alpha;
        if (group.DisplayLevel < 0.005f)
            group.DisplayLevel = 0f;
    }

    private void RestoreAllInternal()
    {
        foreach (var g in _appGroups.Values)
        {
            g.CurrentDuckFactor = 1.0f;
            g.TargetDuckFactor = 1.0f;
            g.FadeStartMs = -1;
            g.LastRampMs = -1;
            g.IsDucked = false;
            g.IsMain = false;
            g.IsTriggeringPriority = false;
            g.IsAboveStart = false;
            g.AboveStartSinceMs = -1;
            g.QuietSinceMs = -1;

            if (g.IsBrowserTab)
            {
                _browserTabTargets[g.ProcessKey] = 1.0;
                if (g.TabState is not null)
                    g.TabState.TargetMultiplier = 1.0;
            }
            else
            {
                foreach (var s in g.Sessions)
                {
                    s.IsDucked = false;
                    s.DuckFactor = 1.0f;
                    s.ApplyVolume(s.BaseVolume);
                }
            }
        }
    }

    private List<TrackedAppGroup> GetVisibleOrderedGroupsLocked()
    {
        var orderMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _settings.PriorityOrder.Count; i++)
            orderMap[_settings.PriorityOrder[i]] = i;

        long nowMs = Environment.TickCount64;
        return _appGroups.Values
            .Where(g => !g.IsSuppressedByExtension)
            .Where(g => DuckingPolicy.ShouldShow(
                g.HasActiveAudio || g.IsUsingMic,
                g.LastAudibleMs,
                nowMs))
            .OrderByDescending(g => g.IsMain)
            .ThenBy(g => orderMap.TryGetValue(g.ProcessKey, out int idx) ? idx : 10000)
            .ThenBy(g => DuckingPolicy.RoleRank(ToDuckSource(g, nowMs).Role))
            .ThenBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void PushUiSnapshot()
    {
        List<AppSnapshot> snapshots;
        lock (_stateLock)
        {
            var ordered = GetVisibleOrderedGroupsLocked();
            snapshots = new List<AppSnapshot>(ordered.Count);

            for (int i = 0; i < ordered.Count; i++)
            {
                var g = ordered[i];
                bool loopbackActive = g.Sessions.Any(s => s.Loopback is { IsActive: true });
                bool allMuted = !g.IsBrowserTab && g.Sessions.Count > 0 && g.Sessions.All(s => s.IsMuted);
                var effCat = g.EffectiveCategory;

                string badge = g.UserCategory != AppCategory.Unknown
                    ? g.UserCategory.ToDisplayName()
                    : g.IsUsingMic
                        ? "Call"
                        : g.SoundKind switch
                        {
                            SoundKind.Speech => "Speech",
                            SoundKind.Music => "Music",
                            SoundKind.Effects => g.IsFullscreen ? "Game" : "Effects",
                            _ => effCat != AppCategory.Unknown ? effCat.ToDisplayName() : "Auto"
                        };

                bool isPinnedHere = !string.IsNullOrEmpty(_settings.PinnedMainKey) &&
                                    string.Equals(g.ProcessKey, _settings.PinnedMainKey, StringComparison.OrdinalIgnoreCase);

                bool currentlyMusic = effCat == AppCategory.Music || badge == "Music";
                string toggleLabel = currentlyMusic ? "This is video" : "This is music";
                string toggleTarget = currentlyMusic ? "Video" : "Music";

                snapshots.Add(new AppSnapshot(
                    g.ProcessKey,
                    g.DisplayName,
                    g.Icon,
                    effCat,
                    g.SoundKind,
                    badge,
                    g.ReasonText,
                    toggleLabel,
                    toggleTarget,
                    g.IsMain,
                    isPinnedHere,
                    g.IsUsingMic,
                    g.IsUncontrollable,
                    g.IsBrowserTab,
                    g.DisplayLevel,
                    g.IsDucked,
                    g.CurrentDuckFactor * 100.0,
                    g.IsTriggeringPriority,
                    loopbackActive,
                    allMuted,
                    i));
            }
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
            return;

        dispatcher.BeginInvoke(() =>
        {
            var keys = new HashSet<string>(snapshots.Select(s => s.ProcessKey), StringComparer.OrdinalIgnoreCase);
            for (int i = Apps.Count - 1; i >= 0; i--)
            {
                if (!keys.Contains(Apps[i].ProcessKey))
                    Apps.RemoveAt(i);
            }

            for (int i = 0; i < snapshots.Count; i++)
            {
                var snap = snapshots[i];
                int existingIdx = -1;
                for (int j = 0; j < Apps.Count; j++)
                {
                    if (string.Equals(Apps[j].ProcessKey, snap.ProcessKey, StringComparison.OrdinalIgnoreCase))
                    {
                        existingIdx = j;
                        break;
                    }
                }

                AudioAppItem item;
                if (existingIdx < 0)
                {
                    item = new AudioAppItem
                    {
                        ProcessKey = snap.ProcessKey,
                        DisplayName = snap.DisplayName,
                        Icon = snap.Icon,
                        Category = snap.Category
                    };
                    Apps.Insert(Math.Min(i, Apps.Count), item);
                }
                else
                {
                    item = Apps[existingIdx];
                    if (existingIdx != i)
                        Apps.Move(existingIdx, i);
                }

                item.Icon = snap.Icon;

                item.DisplayName = snap.DisplayName;
                item.Category = snap.Category;
                item.SoundKind = snap.SoundKind;
                item.BadgeText = snap.BadgeText;
                item.ReasonText = snap.ReasonText;
                item.QuickToggleLabel = snap.QuickToggleLabel;
                item.QuickToggleTarget = snap.QuickToggleTarget;
                item.IsMain = snap.IsMain;
                item.IsManualPinned = snap.IsManualPinned;
                item.IsUsingMic = snap.IsUsingMic;
                item.IsUncontrollable = snap.IsUncontrollable;
                item.IsBrowserTab = snap.IsBrowserTab;
                item.Level = snap.Level;
                item.IsDucked = snap.IsDucked;
                item.DuckPercent = snap.DuckPercent;
                item.IsActiveSound = snap.IsActiveSound;
                item.IsLoopbackActive = snap.IsLoopbackActive;
                item.IsMuted = snap.IsMuted;
                item.PriorityIndex = snap.PriorityIndex;
            }
        });
    }

    private static string ShortenTabTitle(string title)
    {
        var t = title.Replace(" - YouTube", "", StringComparison.OrdinalIgnoreCase).Trim();
        return t.Length == 0 ? "Browser Tab" : t;
    }

    private static float RmsToMeterFraction(float rms)
    {
        if (rms <= 0.0005f)
            return 0f;
        float db = 20f * MathF.Log10(rms);
        return Math.Clamp((db + 54f) / 50f, 0f, 1f);
    }

    private static float EaseOutCubic(float t)
    {
        float inv = 1f - t;
        return 1f - inv * inv * inv;
    }

    private static float EaseInOutCubic(float t)
        => t < 0.5f ? 4f * t * t * t : 1f - MathF.Pow(-2f * t + 2f, 3f) / 2f;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try { _cts.Cancel(); } catch { }
        try { _classifyThread?.Join(600); } catch { }
        try { _workerThread?.Join(800); } catch { }
        try { _bridge.Dispose(); } catch { }
        try { _yamnet.Dispose(); } catch { }
        _cts.Dispose();
    }

    private sealed record AppSnapshot(
        string ProcessKey,
        string DisplayName,
        System.Windows.Media.ImageSource? Icon,
        AppCategory Category,
        SoundKind SoundKind,
        string BadgeText,
        string ReasonText,
        string QuickToggleLabel,
        string QuickToggleTarget,
        bool IsMain,
        bool IsManualPinned,
        bool IsUsingMic,
        bool IsUncontrollable,
        bool IsBrowserTab,
        double Level,
        bool IsDucked,
        double DuckPercent,
        bool IsActiveSound,
        bool IsLoopbackActive,
        bool IsMuted,
        int PriorityIndex);
}
