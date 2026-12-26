using Balance.Audio;
using Xunit;

namespace Balance.Tests;

public class DuckingPolicyTests
{
    private static DuckSource Src(
        string key,
        SourceRole role,
        bool audible = true,
        float speech = 0f,
        long lastUsed = 0,
        float loudness = -20f,
        long lastAudible = 0,
        float lastAudibleLoudness = -20f) => new()
    {
        Key = key,
        Role = role,
        Audible = audible,
        SpeechProbability = speech,
        LastUsedMs = lastUsed,
        LoudnessDb = loudness,
        LastAudibleLoudnessDb = lastAudibleLoudness,
        LastAudibleMs = lastAudible
    };

    [Fact]
    public void Classify_VideoWithSoundtrackStaysVideo()
    {
        Assert.Equal(SourceRole.VideoGame, DuckingPolicy.ClassifyRole(false, videoElement: true, gameProcess: false, speech: false));
        Assert.Equal(SourceRole.VideoGame, DuckingPolicy.ClassifyRole(false, false, gameProcess: true, speech: false));
        Assert.Equal(SourceRole.VideoGame, DuckingPolicy.ClassifyRole(false, false, false, speech: true));
        Assert.Equal(SourceRole.Call, DuckingPolicy.ClassifyRole(true, true, true, true));
        Assert.Equal(SourceRole.Music, DuckingPolicy.ClassifyRole(false, false, false, false));
    }

    [Fact]
    public void Main_PinBeatsCall_CallBeatsVideo_VideoBeatsMusic()
    {
        var sources = new List<DuckSource>
        {
            Src("music", SourceRole.Music),
            Src("video", SourceRole.VideoGame),
            Src("call", SourceRole.Call)
        };

        Assert.Equal("call", DuckingPolicy.PickWinner(sources, pinnedKey: null, currentMainKey: null, nowMs: 10_000));
        Assert.Equal("pin", DuckingPolicy.PickWinner(
            sources.Append(Src("pin", SourceRole.Music)).ToList(),
            pinnedKey: "pin",
            currentMainKey: "call",
            nowMs: 10_000));

        var noCall = sources.Where(s => s.Key != "call").ToList();
        Assert.Equal("video", DuckingPolicy.PickWinner(noCall, null, null, 10_000));
    }

    [Fact]
    public void Main_TiesBreakBySpeech_ThenLastWindow_ThenCurrent()
    {
        var bySpeech = new List<DuckSource>
        {
            Src("a", SourceRole.VideoGame, speech: 0.2f, lastUsed: 5000),
            Src("b", SourceRole.VideoGame, speech: 0.8f, lastUsed: 1000)
        };
        Assert.Equal("b", DuckingPolicy.PickWinner(bySpeech, null, "a", 10_000));

        var byWindow = new List<DuckSource>
        {
            Src("a", SourceRole.VideoGame, speech: 0.4f, lastUsed: 1000),
            Src("b", SourceRole.VideoGame, speech: 0.4f, lastUsed: 8000)
        };
        Assert.Equal("b", DuckingPolicy.PickWinner(byWindow, null, "a", 10_000));

        var byCurrent = new List<DuckSource>
        {
            Src("a", SourceRole.Music, speech: 0.1f, lastUsed: 4000),
            Src("b", SourceRole.Music, speech: 0.1f, lastUsed: 4000)
        };
        Assert.Equal("a", DuckingPolicy.PickWinner(byCurrent, null, "a", 10_000));
    }

    [Fact]
    public void Switch_WaitsTwoSeconds_CallAndPinAreInstant()
    {
        var sources = new List<DuckSource>
        {
            Src("music", SourceRole.Music),
            Src("video", SourceRole.VideoGame)
        };
        string? current = "music";
        string? candidate = null;
        long since = -1;

        Assert.Equal("music", DuckingPolicy.ResolveMain(sources, null, current, 0, ref candidate, ref since));
        Assert.Equal("video", candidate);
        Assert.Equal("music", DuckingPolicy.ResolveMain(sources, null, current, 1999, ref candidate, ref since));
        Assert.Equal("video", DuckingPolicy.ResolveMain(sources, null, current, 2000, ref candidate, ref since));

        var withCall = sources.Append(Src("call", SourceRole.Call)).ToList();
        candidate = "video";
        since = 0;
        Assert.Equal("call", DuckingPolicy.ResolveMain(withCall, null, "music", 100, ref candidate, ref since));
        Assert.Null(candidate);

        candidate = null;
        since = -1;
        Assert.Equal("music", DuckingPolicy.ResolveMain(sources, "music", "video", 50, ref candidate, ref since));
    }

    [Fact]
    public void Switch_RestartsWaitIfTheLeaderChanges()
    {
        string? candidate = null;
        long since = -1;
        var first = new List<DuckSource>
        {
            Src("music", SourceRole.Music),
            Src("video", SourceRole.VideoGame, lastUsed: 100)
        };
        Assert.Equal("music", DuckingPolicy.ResolveMain(first, null, "music", 0, ref candidate, ref since));

        var other = new List<DuckSource>
        {
            Src("music", SourceRole.Music),
            Src("game", SourceRole.VideoGame, speech: 0.9f, lastUsed: 500)
        };
        Assert.Equal("music", DuckingPolicy.ResolveMain(other, null, "music", 1500, ref candidate, ref since));
        Assert.Equal("game", candidate);
        Assert.Equal(1500, since);
        Assert.Equal("music", DuckingPolicy.ResolveMain(other, null, "music", 3499, ref candidate, ref since));
        Assert.Equal("game", DuckingPolicy.ResolveMain(other, null, "music", 3500, ref candidate, ref since));
    }

    [Fact]
    public void Gain_HoldsBackgroundAbout15DbDown_CappedBySlider_NeverBoosts()
    {
        float fifteen = MathF.Pow(10f, -15f / 20f);
        float slider = 0.30f;
        float gain = DuckingPolicy.BackgroundGain(-20f, -20f, slider);
        Assert.Equal(fifteen, gain, 3);

        Assert.Equal(0.10f, DuckingPolicy.BackgroundGain(-20f, -20f, 0.10f), 3);

        // Already 30 dB quieter than main: 15 dB rule needs no cut, slider is still the ceiling.
        Assert.Equal(slider, DuckingPolicy.BackgroundGain(-20f, -50f, slider), 3);

        Assert.True(DuckingPolicy.BackgroundGain(-20f, -80f, slider) <= 1f);
        Assert.Equal(1f, DuckingPolicy.BackgroundGain(-20f, -80f, slider));
        Assert.True(gain < 1f);
    }

    [Fact]
    public void Gain_MainStaysAtOriginal_AndSilenceDoesNotLowerEveryone()
    {
        var sources = new List<DuckSource>
        {
            Src("video", SourceRole.VideoGame, loudness: -16f),
            Src("music", SourceRole.Music, loudness: -16f)
        };
        var gains = DuckingPolicy.ComputeGains(sources, "video", 0.80f, nowMs: 1000);
        Assert.Equal(1f, gains["video"]);
        Assert.True(gains["music"] < 1f);
        Assert.Contains(gains.Values, v => v >= 0.999f);

        var silentMain = new List<DuckSource>
        {
            Src("video", SourceRole.VideoGame, audible: false, loudness: -100f, lastAudible: 0),
            Src("music", SourceRole.Music, loudness: -18f, lastAudible: 6000)
        };
        var restored = DuckingPolicy.ComputeGains(silentMain, "video", 0.30f, nowMs: 5000);
        Assert.Equal(1f, restored["video"]);
        Assert.Equal(1f, restored["music"]);

        var noMain = DuckingPolicy.ComputeGains(sources, mainKey: null, 0.30f, nowMs: 1000);
        Assert.All(noMain.Values, v => Assert.Equal(1f, v));
    }

    [Fact]
    public void Gain_HoldsLastMainLoudnessDuringPause_ThenRestoresAtFiveSeconds()
    {
        var sources = new List<DuckSource>
        {
            Src("main", SourceRole.VideoGame, audible: false, loudness: -100f, lastAudible: 0, lastAudibleLoudness: -20f),
            Src("background", SourceRole.Music, loudness: -20f)
        };

        var held = DuckingPolicy.ComputeGains(sources, "main", 0.80f, nowMs: 1000);
        Assert.Equal(MathF.Pow(10f, -15f / 20f), held["background"], 3);

        var restored = DuckingPolicy.ComputeGains(sources, "main", 0.80f, nowMs: 5000);
        Assert.Equal(1f, restored["main"]);
        Assert.Equal(1f, restored["background"]);
    }

    [Fact]
    public void Envelope_Attack150_Release1200_On20MsSteps()
    {
        float ducked = 1f;
        for (int i = 0; i < 7; i++)
            ducked = DuckingPolicy.StepToward(ducked, 0f, DuckingPolicy.RampMs);
        Assert.Equal(1f - 140f / 150f, ducked, 3);
        ducked = DuckingPolicy.StepToward(ducked, 0f, DuckingPolicy.RampMs);
        Assert.Equal(0f, ducked, 3);

        float released = 0f;
        released = DuckingPolicy.StepToward(released, 1f, DuckingPolicy.RampMs);
        Assert.Equal(20f / 1200f, released, 4);
        for (int i = 0; i < 80; i++)
            released = DuckingPolicy.StepToward(released, 1f, DuckingPolicy.RampMs);
        Assert.Equal(1f, released, 3);
    }

    [Fact]
    public void PauseHold_ThreeSeconds_VideoStaysMainForFive()
    {
        var music = Src("music", SourceRole.Music, audible: false, lastAudible: 0);
        Assert.True(DuckingPolicy.InPauseHold(music, nowMs: 2999));
        Assert.False(DuckingPolicy.InPauseHold(music, nowMs: 3000));

        var video = Src("video", SourceRole.VideoGame, audible: false, lastAudible: 0);
        Assert.True(DuckingPolicy.InPauseHold(video, nowMs: 4999));
        Assert.False(DuckingPolicy.InPauseHold(video, nowMs: 5000));

        var sources = new List<DuckSource>
        {
            video,
            Src("song", SourceRole.Music, lastUsed: 10_000)
        };
        Assert.Equal("video", DuckingPolicy.PickWinner(sources, null, "video", nowMs: 4999));
        Assert.Equal("song", DuckingPolicy.PickWinner(sources, null, "video", nowMs: 5000));
    }

    [Fact]
    public void SilentOrPausedMain_RestoresOthersAfterFiveSeconds_AndHides()
    {
        Assert.False(DuckingPolicy.ShouldRestoreOthers(mainAudible: false, lastAudibleMs: 0, nowMs: 4999));
        Assert.True(DuckingPolicy.ShouldRestoreOthers(mainAudible: false, lastAudibleMs: 0, nowMs: 5000));
        Assert.False(DuckingPolicy.ShouldRestoreOthers(mainAudible: true, lastAudibleMs: 0, nowMs: 9000));

        Assert.True(DuckingPolicy.ShouldShow(audible: false, lastAudibleMs: 0, nowMs: 4999));
        Assert.False(DuckingPolicy.ShouldShow(audible: false, lastAudibleMs: 0, nowMs: 5000));
        Assert.True(DuckingPolicy.ShouldShow(audible: true, lastAudibleMs: 0, nowMs: 9000));
    }
}
