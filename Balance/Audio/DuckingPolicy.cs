namespace Balance.Audio;

/// <summary>
/// Call beats video/game beats music. A soundtrack does not change that order.
/// </summary>
public enum SourceRole
{
    Call = 0,
    VideoGame = 1,
    Music = 2
}

public sealed class DuckSource
{
    public required string Key { get; init; }
    public SourceRole Role { get; init; }
    public float SpeechProbability { get; init; }
    public long LastUsedMs { get; init; } = -1;
    public float LoudnessDb { get; init; } = -100f;
    public float LastAudibleLoudnessDb { get; init; } = -100f;
    public bool Audible { get; init; }
    public long LastAudibleMs { get; init; } = -1;
}

/// <summary>
/// Pure ducking decisions (main source, gain, envelope, silence). No WASAPI or UI.
/// </summary>
public static class DuckingPolicy
{
    public const int MeasureIntervalMs = 100;
    public const int SwitchDelayMs = 2000;
    public const int PauseHoldMs = 3000;
    public const int VideoMainHoldMs = 5000;
    public const int SilenceRestoreMs = 5000;
    public const int HideSilenceMs = 5000;
    public const float AttackMs = 150f;
    public const float ReleaseMs = 1200f;
    public const float RampMs = 20f;
    public const float BackgroundOffsetDb = 15f;
    public const float SilentLoudnessDb = -60f;

    public static SourceRole ClassifyRole(bool micInUse, bool videoElement, bool gameProcess, bool speech)
    {
        if (micInUse)
            return SourceRole.Call;
        // Video element, game process, or speech stays Video/Game even when the soundtrack scores as music.
        if (videoElement || gameProcess || speech)
            return SourceRole.VideoGame;
        return SourceRole.Music;
    }

    public static int RoleRank(SourceRole role) => (int)role;

    /// <summary>
    /// manual pin &gt; call &gt; video/game &gt; music.
    /// Ties: higher speech, then the window used most recently, then the current main.
    /// </summary>
    public static string? PickWinner(IReadOnlyList<DuckSource> sources, string? pinnedKey, string? currentMainKey, long nowMs)
    {
        if (!string.IsNullOrEmpty(pinnedKey))
        {
            var pinned = Find(sources, pinnedKey);
            if (pinned is not null && IsWithinSilenceWindow(pinned, nowMs))
                return pinned.Key;
        }

        var eligible = new List<DuckSource>();
        foreach (var s in sources)
        {
            if (s.Audible)
            {
                eligible.Add(s);
                continue;
            }

            if (currentMainKey is not null &&
                string.Equals(s.Key, currentMainKey, StringComparison.OrdinalIgnoreCase) &&
                InPauseHold(s, nowMs))
            {
                eligible.Add(s);
            }
        }

        if (eligible.Count == 0)
            return null;

        eligible.Sort((a, b) => CompareMain(a, b, currentMainKey));
        return eligible[0].Key;
    }

    /// <summary>
    /// Switch only after <paramref name="desired"/> has won for 2 s. Calls and a manual pin switch immediately.
    /// </summary>
    public static string? ResolveMain(
        IReadOnlyList<DuckSource> sources,
        string? pinnedKey,
        string? currentMainKey,
        long nowMs,
        ref string? candidateKey,
        ref long candidateSinceMs)
    {
        string? desired = PickWinner(sources, pinnedKey, currentMainKey, nowMs);
        if (desired is null)
        {
            candidateKey = null;
            candidateSinceMs = -1;
            return null;
        }

        if (currentMainKey is null ||
            string.Equals(desired, currentMainKey, StringComparison.OrdinalIgnoreCase))
        {
            candidateKey = null;
            candidateSinceMs = -1;
            return desired;
        }

        var desiredSource = Find(sources, desired);
        bool instant = desiredSource?.Role == SourceRole.Call ||
                       (!string.IsNullOrEmpty(pinnedKey) &&
                        string.Equals(desired, pinnedKey, StringComparison.OrdinalIgnoreCase));
        if (instant)
        {
            candidateKey = null;
            candidateSinceMs = -1;
            return desired;
        }

        if (!string.Equals(candidateKey, desired, StringComparison.OrdinalIgnoreCase))
        {
            candidateKey = desired;
            candidateSinceMs = nowMs;
            return currentMainKey;
        }

        if (nowMs - candidateSinceMs >= SwitchDelayMs)
        {
            candidateKey = null;
            candidateSinceMs = -1;
            return desired;
        }

        return currentMainKey;
    }

    public static bool InPauseHold(DuckSource main, long nowMs)
    {
        if (main.Audible || main.LastAudibleMs < 0)
            return false;
        long silent = nowMs - main.LastAudibleMs;
        int limit = main.Role == SourceRole.VideoGame ? VideoMainHoldMs : PauseHoldMs;
        return silent < limit;
    }

    public static bool ShouldRestoreOthers(bool mainAudible, long lastAudibleMs, long nowMs)
    {
        if (mainAudible)
            return false;
        if (lastAudibleMs < 0)
            return true;
        return nowMs - lastAudibleMs >= SilenceRestoreMs;
    }

    public static bool ShouldShow(bool audible, long lastAudibleMs, long nowMs)
    {
        if (audible)
            return true;
        if (lastAudibleMs < 0)
            return false;
        return nowMs - lastAudibleMs < HideSilenceMs;
    }

    /// <summary>
    /// Background stays about 15 dB under the main. The slider is the loudest allowed fraction of the original.
    /// Never boost above the original (1.0).
    /// </summary>
    public static float BackgroundGain(float mainLoudnessDb, float backgroundLoudnessDb, float sliderMax)
    {
        sliderMax = Math.Clamp(sliderMax, 0.10f, 0.80f);
        if (mainLoudnessDb < SilentLoudnessDb || backgroundLoudnessDb < SilentLoudnessDb)
            return 1f;

        float tooHotDb = backgroundLoudnessDb - (mainLoudnessDb - BackgroundOffsetDb);
        float relative = tooHotDb <= 0f ? 1f : MathF.Pow(10f, -tooHotDb / 20f);
        return Math.Clamp(Math.Min(relative, sliderMax), 0f, 1f);
    }

    public static Dictionary<string, float> ComputeGains(
        IReadOnlyList<DuckSource> sources,
        string? mainKey,
        float sliderMax,
        long nowMs)
    {
        var result = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        if (sources.Count == 0)
            return result;

        var main = mainKey is null ? null : Find(sources, mainKey);
        bool restore = main is null || ShouldRestoreOthers(main.Audible, main.LastAudibleMs, nowMs);
        if (restore || sources.Count < 2)
        {
            foreach (var s in sources)
                result[s.Key] = 1f;
            return result;
        }

        foreach (var s in sources)
        {
            if (string.Equals(s.Key, main!.Key, StringComparison.OrdinalIgnoreCase))
                result[s.Key] = 1f;
            else
            {
                float mainLoudness = main.Audible ? main.LoudnessDb : main.LastAudibleLoudnessDb;
                result[s.Key] = BackgroundGain(mainLoudness, s.LoudnessDb, sliderMax);
            }
        }

        // Never lower every source. The main stays at its original volume.
        if (result.Values.All(v => v < 0.999f))
            result[main!.Key] = 1f;

        return result;
    }

    /// <summary>
    /// One ramp step. Attack covers a full-scale drop in 150 ms; release covers a full-scale rise in 1.2 s.
    /// </summary>
    public static float StepToward(float current, float target, float elapsedMs)
    {
        if (elapsedMs <= 0f)
            return current;
        float delta = target - current;
        if (Math.Abs(delta) < 0.0001f)
            return target;

        float dur = delta < 0f ? AttackMs : ReleaseMs;
        float maxStep = elapsedMs / dur;
        if (Math.Abs(delta) <= maxStep)
            return target;
        return current + MathF.Sign(delta) * maxStep;
    }

    private static bool IsWithinSilenceWindow(DuckSource s, long nowMs)
    {
        if (s.Audible)
            return true;
        if (s.LastAudibleMs < 0)
            return false;
        return nowMs - s.LastAudibleMs < SilenceRestoreMs;
    }

    private static int CompareMain(DuckSource a, DuckSource b, string? currentMainKey)
    {
        int role = RoleRank(a.Role).CompareTo(RoleRank(b.Role));
        if (role != 0)
            return role;

        if (a.SpeechProbability != b.SpeechProbability)
            return b.SpeechProbability.CompareTo(a.SpeechProbability);

        if (a.LastUsedMs != b.LastUsedMs)
            return b.LastUsedMs.CompareTo(a.LastUsedMs);

        bool aCur = string.Equals(a.Key, currentMainKey, StringComparison.OrdinalIgnoreCase);
        bool bCur = string.Equals(b.Key, currentMainKey, StringComparison.OrdinalIgnoreCase);
        if (aCur != bCur)
            return aCur ? -1 : 1;

        return string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase);
    }

    private static DuckSource? Find(IReadOnlyList<DuckSource> sources, string key)
    {
        for (int i = 0; i < sources.Count; i++)
        {
            if (string.Equals(sources[i].Key, key, StringComparison.OrdinalIgnoreCase))
                return sources[i];
        }
        return null;
    }
}
