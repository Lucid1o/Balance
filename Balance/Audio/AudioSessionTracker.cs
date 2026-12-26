using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using Balance.Models;
using Balance.Services;

namespace Balance.Audio;

internal sealed class TrackedSession : IDisposable
{
    public required string Key { get; init; } // unique session instance id
    public required string ProcessKey { get; init; } // lowercase process name
    public required uint ProcessId { get; init; }
    public required string SessionIdentifier { get; init; }
    public required IAudioSessionControl2 Control { get; init; }
    public required ISimpleAudioVolume Volume { get; init; }
    public IAudioMeterInformation? Meter { get; init; }
    public ProcessLoopbackCapture? Loopback { get; set; }
    public AudioSessionEventsSink? EventsSink { get; set; }
    public LoudnessVad LoudnessMeter { get; } = new();

    public AudioSessionState State { get; set; }
    public float BaseVolume { get; set; } = 1.0f;
    public float CurrentAppliedVolume { get; set; } = 1.0f;
    public bool IsMuted { get; set; }
    public bool IsDucked { get; set; }
    public float DuckFactor { get; set; } = 1.0f;
    public bool CanControlVolume { get; set; } = true;

    public float GetCurrentSessionVolumeSafe()
    {
        try
        {
            if (Volume.GetMasterVolume(out float level) == WasapiConstants.S_OK)
                return Math.Clamp(level, 0f, 1f);
        }
        catch { }
        return CurrentAppliedVolume;
    }

    public bool GetMuteSafe()
    {
        try
        {
            if (Volume.GetMute(out bool muted) == WasapiConstants.S_OK)
            {
                IsMuted = muted;
                return muted;
            }
        }
        catch { }
        return IsMuted;
    }

    public float GetMeterPeakSafe()
    {
        try
        {
            if (Meter is not null && Meter.GetPeakValue(out float peak) == WasapiConstants.S_OK)
                return Math.Clamp(peak, 0f, 1f);
        }
        catch { }
        return 0f;
    }

    public bool ApplyVolume(float targetLevel)
    {
        targetLevel = Math.Clamp(targetLevel, 0f, 1f);
        try
        {
            Guid ctx = WasapiGuids.BalanceEventContext;
            int hr = Volume.SetMasterVolume(targetLevel, ref ctx);
            if (hr == WasapiConstants.S_OK)
            {
                CurrentAppliedVolume = targetLevel;
                CanControlVolume = true;
                return true;
            }
            CanControlVolume = false;
        }
        catch
        {
            CanControlVolume = false;
        }
        return false;
    }

    public void Dispose()
    {
        try
        {
            if (EventsSink is not null)
                Control.UnregisterAudioSessionNotification(EventsSink);
        }
        catch { }

        Loopback?.Dispose();
        Loopback = null;

        ReleaseCom(Meter);
        ReleaseCom(Volume);
        ReleaseCom(Control);
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.FinalReleaseComObject(obj); } catch { }
        }
    }
}

internal sealed class TrackedAppGroup
{
    public required string ProcessKey { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string? ExecutablePath { get; set; }
    public string? IconSourceKey { get; set; }
    public ImageSource? Icon { get; set; }
    public bool LaunchedGame { get; set; }
    public AppCategory UserCategory { get; set; } = AppCategory.Unknown;
    public List<TrackedSession> Sessions { get; } = new();

    // Browser extension tab fields (when representing an individual Chrome/Edge tab)
    public bool IsBrowserTab { get; set; }
    public BrowserTabState? TabState { get; set; }
    public bool IsSuppressedByExtension { get; set; }

    // Live signals (no hard-coded app names)
    public SoundKind SoundKind { get; set; } = SoundKind.Unknown;
    public float SpeechScoreEma { get; set; }
    public float MusicScoreEma { get; set; }
    public float EffectsScoreEma { get; set; }
    public float SpeechAvg10s { get; set; }
    public float MusicAvg10s { get; set; }
    public float EffectsAvg10s { get; set; }
    public float SpeechMax10s { get; set; }
    public int SpeechWindows10s { get; set; }
    public int EffectsWindows10s { get; set; }
    public int TotalWindows10s { get; set; }
    public Queue<(long TsMs, float Speech, float Music, float Effects, bool Quiet)> SoundHistory10s { get; } = new();
    public long LastSpeechDetectedMs { get; set; } = -1;
    public long LastEffectsDetectedMs { get; set; } = -1;
    public string TopSoundClass { get; set; } = string.Empty;
    public long LastClassifiedMs { get; set; }
    public bool IsUsingMic { get; set; }
    public bool IsForeground { get; set; }
    public bool IsFullscreen { get; set; }
    public bool IsUncontrollable { get; set; }
    public string ReasonText { get; set; } = "Listening...";
    public bool IsMain { get; set; }

    public bool IsSpeechHoldActive(long nowMs, int holdMs = 5000)
        => LastSpeechDetectedMs >= 0 && nowMs - LastSpeechDetectedMs <= holdMs;

    public bool IsEffectsRecent(long nowMs, int holdMs = 6000)
        => LastEffectsDetectedMs >= 0 && nowMs - LastEffectsDetectedMs <= holdMs;

    // Engine DSP state
    public float CorrectedRms { get; set; }
    public float LoudnessDb { get; set; } = -100f;
    public float LastAudibleLoudnessDb { get; set; } = -100f;
    public float SpeechProbability { get; set; }
    public long LastMeasuredMs { get; set; }
    public long LastRampMs { get; set; } = -1;
    public long LastAudibleMs { get; set; } = -1;
    public long LastUsedMs { get; set; } = -1;
    public bool IsPaused { get; set; }
    public bool HasVideoElement { get; set; }
    public bool IsGameProcess { get; set; }
    public LoudnessVad Meter { get; } = new();
    public float DisplayLevel { get; set; }
    public bool IsAboveStart { get; set; }
    public bool IsTriggeringPriority { get; set; }
    public long AboveStartSinceMs { get; set; } = -1;
    public long QuietSinceMs { get; set; } = -1;

    // Ducking envelope state
    public float CurrentDuckFactor { get; set; } = 1.0f;
    public float TargetDuckFactor { get; set; } = 1.0f;
    public float FadeStartFactor { get; set; } = 1.0f;
    public long FadeStartMs { get; set; } = -1;
    public int FadeDurationMs { get; set; }
    public bool IsDucked { get; set; }
    public bool HasActiveAudio { get; set; }

    public AppCategory EffectiveCategory
    {
        get
        {
            if (UserCategory != AppCategory.Unknown)
                return UserCategory;
            if (IsUsingMic || (IsBrowserTab && TabState?.MicActive == true))
                return AppCategory.Call;
            if (IsFullscreen)
                return AppCategory.Game;
            if (IsBrowserTab && TabState is { } tab)
            {
                if (tab.HasVideo || tab.PageKindHint == "video" || tab.HasCaptionsSpeech)
                    return AppCategory.Video;
                if (tab.PageKindHint == "music")
                    return AppCategory.Music;
            }
            if (SoundKind == SoundKind.Speech)
                return AppCategory.Video;
            if (SoundKind == SoundKind.Effects)
                return AppCategory.Game;
            if (SoundKind == SoundKind.Music)
                return AppCategory.Music;
            return AppCategory.Unknown;
        }
    }
}

[ComVisible(true)]
internal sealed class AudioSessionEventsSink : IAudioSessionEvents, IAgileObject
{
    private readonly Action<float, bool, Guid> _onVolumeChanged;
    private readonly Action<AudioSessionState> _onStateChanged;
    private readonly Action _onDisconnected;

    public AudioSessionEventsSink(
        Action<float, bool, Guid> onVolumeChanged,
        Action<AudioSessionState> onStateChanged,
        Action onDisconnected)
    {
        _onVolumeChanged = onVolumeChanged;
        _onStateChanged = onStateChanged;
        _onDisconnected = onDisconnected;
    }

    public int OnDisplayNameChanged(string newDisplayName, ref Guid eventContext) => WasapiConstants.S_OK;
    public int OnIconPathChanged(string newIconPath, ref Guid eventContext) => WasapiConstants.S_OK;

    public int OnSimpleVolumeChanged(float newVolume, bool newMute, ref Guid eventContext)
    {
        _onVolumeChanged(newVolume, newMute, eventContext);
        return WasapiConstants.S_OK;
    }

    public int OnChannelVolumeChanged(uint channelCount, IntPtr newChannelVolumeArray, uint changedChannel, ref Guid eventContext)
        => WasapiConstants.S_OK;

    public int OnGroupingParamChanged(ref Guid newGroupingParam, ref Guid eventContext) => WasapiConstants.S_OK;

    public int OnStateChanged(AudioSessionState newState)
    {
        _onStateChanged(newState);
        return WasapiConstants.S_OK;
    }

    public int OnSessionDisconnected(AudioSessionDisconnectReason disconnectReason)
    {
        _onDisconnected();
        return WasapiConstants.S_OK;
    }
}

[ComVisible(true)]
internal sealed class EndpointNotificationClient : IMMNotificationClient, IAgileObject
{
    private readonly Action _onDefaultOutputChanged;

    public EndpointNotificationClient(Action onDefaultOutputChanged)
    {
        _onDefaultOutputChanged = onDefaultOutputChanged;
    }

    public int OnDeviceStateChanged(string pwstrDeviceId, uint dwNewState) => WasapiConstants.S_OK;
    public int OnDeviceAdded(string pwstrDeviceId) => WasapiConstants.S_OK;
    public int OnDeviceRemoved(string pwstrDeviceId) => WasapiConstants.S_OK;

    public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? pwstrDefaultDeviceId)
    {
        if (flow == EDataFlow.eRender && role == ERole.eMultimedia)
            _onDefaultOutputChanged();
        return WasapiConstants.S_OK;
    }

    public int OnPropertyValueChanged(string pwstrDeviceId, IntPtr key) => WasapiConstants.S_OK;
}

internal sealed class AudioSessionTracker : IDisposable
{
    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private readonly object _lock = new();
    private readonly AppClassifier _classifier;
    private readonly Dictionary<string, TrackedSession> _sessions = new(StringComparer.OrdinalIgnoreCase);

    private IMMDeviceEnumerator? _enumerator;
    private EndpointNotificationClient? _endpointClient;
    private IAudioSessionManager2? _sessionManager;
    private volatile bool _endpointDirty = true;
    private string? _currentDeviceName;
    private long _lastRefreshMs;

    public string? CurrentDeviceName => _currentDeviceName;

    public AudioSessionTracker(AppClassifier classifier)
    {
        _classifier = classifier;
    }

    public void Initialize()
    {
        try
        {
            _enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            _endpointClient = new EndpointNotificationClient(() => _endpointDirty = true);
            _enumerator.RegisterEndpointNotificationCallback(_endpointClient);
            RebuildSessionManager();
        }
        catch
        {
            // Will retry on next refresh tick.
        }
    }

    public void RestoreCrashSnapshot(RestoreState snapshot)
    {
        if (snapshot.Entries.Count == 0)
            return;

        EnsureInitialized();
        var list = EnumerateCurrentRawSessions();
        foreach (var (control2, volume, pid, procName, sessionId) in list)
        {
            try
            {
                var match = snapshot.Entries.FirstOrDefault(e =>
                    (!string.IsNullOrEmpty(e.SessionIdentifier) &&
                     string.Equals(e.SessionIdentifier, sessionId, StringComparison.OrdinalIgnoreCase)) ||
                    (e.ProcessId == pid && string.Equals(e.ProcessName, procName, StringComparison.OrdinalIgnoreCase)) ||
                    string.Equals(e.ProcessName, procName, StringComparison.OrdinalIgnoreCase));

                if (match is not null)
                {
                    Guid ctx = WasapiGuids.BalanceEventContext;
                    volume.SetMasterVolume(Math.Clamp(match.OriginalVolume, 0f, 1f), ref ctx);
                }
            }
            catch { }
            finally
            {
                ReleaseCom(volume);
                ReleaseCom(control2);
            }
        }
    }

    public void RefreshIfNeeded(long nowMs, Dictionary<string, TrackedAppGroup> appGroups, uint foregroundPid = 0)
    {
        if (_endpointDirty)
        {
            _endpointDirty = false;
            RebuildSessionManager();
            _lastRefreshMs = 0;
        }

        if (nowMs - _lastRefreshMs < 600)
            return;
        _lastRefreshMs = nowMs;

        EnsureInitialized();
        if (_sessionManager is null)
            return;

        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            if (_sessionManager.GetSessionEnumerator(out var enumerator) != WasapiConstants.S_OK || enumerator is null)
                return;

            try
            {
                if (enumerator.GetCount(out int count) != WasapiConstants.S_OK)
                    return;

                for (int i = 0; i < count; i++)
                {
                    if (enumerator.GetSession(i, out var sessionControl) != WasapiConstants.S_OK || sessionControl is null)
                        continue;

                    if (sessionControl is not IAudioSessionControl2 control2 ||
                        sessionControl is not ISimpleAudioVolume volume)
                    {
                        ReleaseCom(sessionControl);
                        continue;
                    }

                    try
                    {
                        if (control2.IsSystemSoundsSession() == WasapiConstants.S_OK)
                        {
                            ReleaseCom(sessionControl);
                            continue;
                        }

                        if (control2.GetProcessId(out uint pid) != WasapiConstants.S_OK || pid == 0 || pid == _ownPid)
                        {
                            ReleaseCom(sessionControl);
                            continue;
                        }

                        control2.GetState(out var state);
                        if (state == AudioSessionState.Expired)
                        {
                            ReleaseCom(sessionControl);
                            continue;
                        }

                        control2.GetSessionInstanceIdentifier(out string? instanceId);
                        control2.GetSessionIdentifier(out string? sessionId);
                        string key = !string.IsNullOrEmpty(instanceId) ? instanceId : $"{pid}:{sessionId}:{i}";

                        seenKeys.Add(key);

                        lock (_lock)
                        {
                            if (_sessions.TryGetValue(key, out var existing))
                            {
                                existing.State = state;
                                ReleaseCom(sessionControl);
                                continue;
                            }
                        }

                        // Resolve process metadata
                        var (procName, exePath, friendlyName) = GetProcessInfo(pid);
                        if (string.IsNullOrWhiteSpace(procName))
                        {
                            ReleaseCom(sessionControl);
                            continue;
                        }

                        var processKey = AppClassifier.NormalizeKey(procName);
                        if (processKey is "idle" or "system" or "audiodg")
                        {
                            ReleaseCom(sessionControl);
                            continue;
                        }

                        volume.GetMasterVolume(out float masterVol);
                        volume.GetMute(out bool isMuted);

                        var meter = sessionControl as IAudioMeterInformation;
                        var tracked = new TrackedSession
                        {
                            Key = key,
                            ProcessKey = processKey,
                            ProcessId = pid,
                            SessionIdentifier = sessionId ?? string.Empty,
                            Control = control2,
                            Volume = volume,
                            Meter = meter,
                            State = state,
                            BaseVolume = Math.Clamp(masterVol, 0f, 1f),
                            CurrentAppliedVolume = Math.Clamp(masterVol, 0f, 1f),
                            IsMuted = isMuted
                        };

                        var sink = new AudioSessionEventsSink(
                            onVolumeChanged: (newVol, newMute, ctx) =>
                            {
                                tracked.IsMuted = newMute;
                                if (ctx == WasapiGuids.BalanceEventContext)
                                    return;

                                // Manual volume change by the user (or app itself).
                                // Update BaseVolume accurately so restore returns to the new intended level.
                                tracked.CurrentAppliedVolume = Math.Clamp(newVol, 0f, 1f);
                                if (tracked.IsDucked && tracked.DuckFactor > 0.05f)
                                {
                                    tracked.BaseVolume = Math.Clamp(newVol / tracked.DuckFactor, 0f, 1f);
                                }
                                else
                                {
                                    tracked.BaseVolume = Math.Clamp(newVol, 0f, 1f);
                                }
                            },
                            onStateChanged: newState => tracked.State = newState,
                            onDisconnected: () => tracked.State = AudioSessionState.Expired);

                        tracked.EventsSink = sink;
                        control2.RegisterAudioSessionNotification(sink);

                        // Start real WASAPI process loopback capture for this process.
                        var loopback = new ProcessLoopbackCapture(pid);
                        loopback.Start();
                        tracked.Loopback = loopback;

                        lock (_lock)
                        {
                            _sessions[key] = tracked;
                        }

                        if (!appGroups.TryGetValue(processKey, out var group))
                        {
                            group = new TrackedAppGroup
                            {
                                ProcessKey = processKey,
                                DisplayName = friendlyName,
                                UserCategory = _classifier.GetUserOverride(processKey)
                            };
                            ApplyIdentity(group, exePath, friendlyName);
                            appGroups[processKey] = group;
                        }
                        else
                        {
                            ApplyIdentity(group, exePath, friendlyName);
                        }

                        group.Sessions.Add(tracked);
                    }
                    catch
                    {
                        ReleaseCom(sessionControl);
                    }
                }
            }
            finally
            {
                ReleaseCom(enumerator);
            }
        }
        catch
        {
            _endpointDirty = true;
        }

        // Remove gone or expired sessions.
        List<TrackedSession> toRemove = new();
        lock (_lock)
        {
            foreach (var kvp in _sessions)
            {
                if (!seenKeys.Contains(kvp.Key) || kvp.Value.State == AudioSessionState.Expired)
                    toRemove.Add(kvp.Value);
            }

            foreach (var s in toRemove)
                _sessions.Remove(s.Key);
        }

        foreach (var s in toRemove)
        {
            foreach (var group in appGroups.Values)
                group.Sessions.Remove(s);
            s.Dispose();
        }

        AdoptLauncherGames(appGroups, foregroundPid);

        foreach (var group in appGroups.Values)
        {
            if (group.IsBrowserTab || group.Icon is not null || group.Sessions.Count == 0)
                continue;
            var info = GetProcessInfo(group.Sessions[0].ProcessId);
            ApplyIdentity(group, info.exePath, info.friendlyName);
        }
    }

    public List<SavedVolumeEntry> GetDuckedSnapshot()
    {
        var entries = new List<SavedVolumeEntry>();
        lock (_lock)
        {
            foreach (var s in _sessions.Values)
            {
                if (s.IsDucked)
                {
                    entries.Add(new SavedVolumeEntry
                    {
                        ProcessId = s.ProcessId,
                        ProcessName = s.ProcessKey,
                        SessionIdentifier = s.SessionIdentifier,
                        OriginalVolume = s.BaseVolume
                    });
                }
            }
        }
        return entries;
    }

    public void RestoreAllVolumesSync()
    {
        List<TrackedSession> snapshot;
        lock (_lock)
        {
            snapshot = _sessions.Values.ToList();
        }

        foreach (var s in snapshot)
        {
            if (s.IsDucked || Math.Abs(s.CurrentAppliedVolume - s.BaseVolume) > 0.005f)
            {
                s.ApplyVolume(s.BaseVolume);
                s.IsDucked = false;
                s.DuckFactor = 1.0f;
            }
        }
    }

    private void EnsureInitialized()
    {
        if (_enumerator is null)
            Initialize();
        else if (_sessionManager is null)
            RebuildSessionManager();
    }

    private void RebuildSessionManager()
    {
        // Restore volumes before detaching from old endpoint.
        RestoreAllVolumesSync();

        lock (_lock)
        {
            foreach (var s in _sessions.Values)
                s.Dispose();
            _sessions.Clear();
        }

        ReleaseCom(_sessionManager);
        _sessionManager = null;
        _currentDeviceName = null;

        if (_enumerator is null)
            return;

        try
        {
            int hr = _enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out var device);
            if (hr != WasapiConstants.S_OK || device is null)
                return;

            try
            {
                var iid = WasapiGuids.IID_IAudioSessionManager2;
                hr = device.Activate(iid, WasapiConstants.CLSCTX_ALL, IntPtr.Zero, out var mgrObj);
                if (hr == WasapiConstants.S_OK && mgrObj is IAudioSessionManager2 mgr)
                {
                    _sessionManager = mgr;
                }
            }
            finally
            {
                ReleaseCom(device);
            }
        }
        catch
        {
            _sessionManager = null;
        }
    }

    private List<(IAudioSessionControl2 control2, ISimpleAudioVolume volume, uint pid, string procName, string sessionId)> EnumerateCurrentRawSessions()
    {
        var result = new List<(IAudioSessionControl2, ISimpleAudioVolume, uint, string, string)>();
        if (_sessionManager is null)
            return result;

        try
        {
            if (_sessionManager.GetSessionEnumerator(out var enumerator) != WasapiConstants.S_OK || enumerator is null)
                return result;

            try
            {
                if (enumerator.GetCount(out int count) != WasapiConstants.S_OK)
                    return result;

                for (int i = 0; i < count; i++)
                {
                    if (enumerator.GetSession(i, out var ctrl) != WasapiConstants.S_OK || ctrl is null)
                        continue;

                    if (ctrl is IAudioSessionControl2 c2 && ctrl is ISimpleAudioVolume vol)
                    {
                        if (c2.GetProcessId(out uint pid) == WasapiConstants.S_OK && pid != 0 && pid != _ownPid)
                        {
                            c2.GetSessionIdentifier(out string? sid);
                            var (procName, _, _) = GetProcessInfo(pid);
                            if (!string.IsNullOrEmpty(procName))
                            {
                                result.Add((c2, vol, pid, AppClassifier.NormalizeKey(procName), sid ?? string.Empty));
                                continue;
                            }
                        }
                    }

                    ReleaseCom(ctrl);
                }
            }
            finally
            {
                ReleaseCom(enumerator);
            }
        }
        catch { }

        return result;
    }

    public void AdoptLauncherGames(Dictionary<string, TrackedAppGroup> appGroups, uint foregroundPid)
    {
        foreach (var key in appGroups.Keys.ToList())
        {
            if (!appGroups.TryGetValue(key, out var group) || group.IsBrowserTab || group.Sessions.Count == 0)
                continue;

            uint pid = group.Sessions[0].ProcessId;
            bool sessionIsSteam = group.Sessions.Any(s => IsSteamFamily(s.ProcessKey)) || IsSteamFamily(key);
            if (!sessionIsSteam && !group.LaunchedGame)
                continue;

            var game = FindGameChild(pid, foregroundPid);
            if (game is null)
            {
                if (!group.LaunchedGame)
                    continue;

                var sessionInfo = GetProcessInfo(pid);
                string sessionKey = AppClassifier.NormalizeKey(sessionInfo.processName);
                if (string.IsNullOrEmpty(sessionKey))
                    continue;
                group.LaunchedGame = false;
                MoveGroup(appGroups, group, key, sessionKey, sessionInfo.exePath, sessionInfo.friendlyName);
                continue;
            }

            group.LaunchedGame = true;
            string gameKey = AppClassifier.NormalizeKey(game.Value.name);
            MoveGroup(appGroups, group, key, gameKey, game.Value.exe, game.Value.friendly);
        }
    }

    private static void ApplyIdentity(TrackedAppGroup group, string? exePath, string? friendly)
    {
        if (!string.IsNullOrWhiteSpace(friendly) &&
            (string.IsNullOrWhiteSpace(group.DisplayName) || group.LaunchedGame))
            group.DisplayName = friendly;

        if (string.IsNullOrWhiteSpace(exePath))
            return;

        string iconKey = exePath;
        if (File.Exists(exePath))
        {
            var executable = new FileInfo(exePath);
            iconKey = $"{exePath}|{executable.Length}|{executable.LastWriteTimeUtc.Ticks}";
        }
        if (string.Equals(group.IconSourceKey, iconKey, StringComparison.OrdinalIgnoreCase))
            return;

        group.ExecutablePath = exePath;
        var icon = IconExtractor.GetAppIcon(exePath);
        group.Icon = icon;
        group.IconSourceKey = iconKey;
        if (!string.IsNullOrWhiteSpace(friendly))
            group.DisplayName = friendly;
    }

    private static void MoveGroup(
        Dictionary<string, TrackedAppGroup> appGroups,
        TrackedAppGroup group,
        string oldKey,
        string newKey,
        string? exePath,
        string friendly)
    {
        ApplyIdentity(group, exePath, friendly);
        if (string.IsNullOrEmpty(newKey) || string.Equals(oldKey, newKey, StringComparison.OrdinalIgnoreCase))
            return;

        appGroups.Remove(oldKey);
        group.ProcessKey = newKey;
        if (appGroups.TryGetValue(newKey, out var dest) && !ReferenceEquals(dest, group))
        {
            foreach (var session in group.Sessions)
            {
                if (!dest.Sessions.Contains(session))
                    dest.Sessions.Add(session);
            }
            dest.LaunchedGame = group.LaunchedGame;
            if (dest.Icon is null && group.Icon is not null)
            {
                dest.Icon = group.Icon;
                dest.IconSourceKey = group.IconSourceKey;
                dest.ExecutablePath = group.ExecutablePath;
            }
            if (!string.IsNullOrWhiteSpace(friendly))
                dest.DisplayName = friendly;
        }
        else
        {
            appGroups[newKey] = group;
        }
    }

    private static bool IsSteamFamily(string? processKey)
    {
        if (string.IsNullOrEmpty(processKey))
            return false;
        return processKey.Equals("steam", StringComparison.OrdinalIgnoreCase) ||
               processKey.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase) ||
               processKey.Equals("steamservice", StringComparison.OrdinalIgnoreCase) ||
               processKey.Equals("gameoverlayui", StringComparison.OrdinalIgnoreCase) ||
               processKey.Equals("steamerrorreporter", StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct GameProcess(string name, string? exe, string friendly);

    private static GameProcess? FindGameChild(uint rootPid, uint foregroundPid)
    {
        var parentOf = new Dictionary<uint, uint>();
        var nameOf = new Dictionary<uint, string>();
        if (!TrySnapshotProcesses(parentOf, nameOf))
            return null;

        var children = new Dictionary<uint, List<uint>>();
        foreach (var (pid, parent) in parentOf)
        {
            if (!children.TryGetValue(parent, out var list))
            {
                list = new List<uint>();
                children[parent] = list;
            }
            list.Add(pid);
        }

        var queue = new Queue<uint>();
        var seen = new HashSet<uint> { rootPid };
        queue.Enqueue(rootPid);
        GameProcess? fallback = null;
        GameProcess? foreground = null;

        while (queue.Count > 0)
        {
            uint current = queue.Dequeue();
            if (!children.TryGetValue(current, out var kids))
                continue;
            foreach (uint child in kids)
            {
                if (!seen.Add(child))
                    continue;
                queue.Enqueue(child);
                if (!nameOf.TryGetValue(child, out var exeName))
                    continue;
                string key = AppClassifier.NormalizeKey(Path.GetFileNameWithoutExtension(exeName));
                if (IsSteamFamily(key))
                    continue;

                var info = GetProcessInfo(child);
                if (string.IsNullOrEmpty(info.processName))
                    continue;
                var candidate = new GameProcess(info.processName, info.exePath, info.friendlyName);
                fallback ??= candidate;
                if (foregroundPid != 0 && child == foregroundPid)
                    foreground = candidate;
            }
        }

        return foreground ?? fallback;
    }

    private static bool TrySnapshotProcesses(Dictionary<uint, uint> parentOf, Dictionary<uint, string> nameOf)
    {
        IntPtr snap = CreateToolhelp32Snapshot(0x00000002, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1))
            return false;

        try
        {
            var entry = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            if (!Process32First(snap, ref entry))
                return false;
            do
            {
                parentOf[entry.th32ProcessID] = entry.th32ParentProcessID;
                nameOf[entry.th32ProcessID] = entry.szExeFile;
            }
            while (Process32Next(snap, ref entry));
            return true;
        }
        finally
        {
            CloseHandle(snap);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, int flags, char[] buffer, ref int size);

    private static string? QueryImagePath(uint pid)
    {
        IntPtr handle = OpenProcess(0x1000, false, pid);
        if (handle == IntPtr.Zero)
            return null;
        try
        {
            var buffer = new char[1024];
            int size = buffer.Length;
            if (!QueryFullProcessImageName(handle, 0, buffer, ref size) || size <= 0)
                return null;
            return new string(buffer, 0, size);
        }
        catch
        {
            return null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static (string processName, string? exePath, string friendlyName) GetProcessInfo(uint pid)
    {
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            string procName = proc.ProcessName;
            string? exePath = null;
            string friendly = CleanDisplayName(procName);

            try
            {
                exePath = proc.MainModule?.FileName;
            }
            catch
            {
                exePath = null;
            }

            if (string.IsNullOrEmpty(exePath))
                exePath = QueryImagePath(pid);

            try
            {
                if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                {
                    var fvi = FileVersionInfo.GetVersionInfo(exePath);
                    if (!string.IsNullOrWhiteSpace(fvi.FileDescription) && fvi.FileDescription.Length <= 42)
                    {
                        friendly = fvi.FileDescription.Trim();
                    }
                    else if (!string.IsNullOrWhiteSpace(fvi.ProductName) && fvi.ProductName.Length <= 32)
                    {
                        friendly = fvi.ProductName.Trim();
                    }
                }
            }
            catch
            {
                // Protected / elevated process MainModule may be inaccessible — keep process name.
            }

            return (procName, exePath, friendly);
        }
        catch
        {
            return (string.Empty, null, string.Empty);
        }
    }

    private static string CleanDisplayName(string processName)
    {
        var name = processName
            .Replace("-Win64-Shipping", "", StringComparison.OrdinalIgnoreCase)
            .Replace("_x64", "", StringComparison.OrdinalIgnoreCase)
            .Replace("_dx11", "", StringComparison.OrdinalIgnoreCase)
            .Replace("_", " ")
            .Trim();

        if (name.Length == 0)
            return processName;

        // Nice title casing for common lowercase process names like "spotify" or "discord".
        if (name == name.ToLowerInvariant() && name.Length > 1)
            return char.ToUpperInvariant(name[0]) + name[1..];

        return name;
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.FinalReleaseComObject(obj); } catch { }
        }
    }

    public void Dispose()
    {
        RestoreAllVolumesSync();

        lock (_lock)
        {
            foreach (var s in _sessions.Values)
                s.Dispose();
            _sessions.Clear();
        }

        if (_enumerator is not null && _endpointClient is not null)
        {
            try { _enumerator.UnregisterEndpointNotificationCallback(_endpointClient); } catch { }
        }

        ReleaseCom(_sessionManager);
        ReleaseCom(_enumerator);
        _sessionManager = null;
        _enumerator = null;
    }
}
