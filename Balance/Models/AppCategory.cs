namespace Balance.Models;

public enum AppCategory
{
    Call = 0,
    Game = 1,
    Video = 2,
    Music = 3,
    Unknown = 4
}

public enum SoundKind
{
    Unknown = 0,
    Quiet = 1,
    Speech = 2,
    Effects = 3,
    Music = 4
}

public static class AppCategoryExtensions
{
    public static string ToDisplayName(this AppCategory category) => category switch
    {
        AppCategory.Call => "Call",
        AppCategory.Game => "Game",
        AppCategory.Video => "Video",
        AppCategory.Music => "Music",
        _ => "Auto"
    };

    public static string ToDisplayName(this SoundKind kind) => kind switch
    {
        SoundKind.Speech => "Speech",
        SoundKind.Effects => "Effects",
        SoundKind.Music => "Music",
        SoundKind.Quiet => "Quiet",
        _ => "Listening"
    };

    /// <summary>
    /// Fallback rank when no one is speaking and no window focus decides:
    /// Call (0) &gt; Game / Video (1-2) &gt; Music (3).
    /// </summary>
    public static int DefaultRank(this AppCategory category, PresetType preset) => (category, preset) switch
    {
        (AppCategory.Call, _) => 0,
        (AppCategory.Game, PresetType.Gaming) => 1,
        (AppCategory.Video, PresetType.Gaming) => 2,
        (AppCategory.Video, PresetType.Movie) => 1,
        (AppCategory.Game, PresetType.Movie) => 2,
        (AppCategory.Video, PresetType.Focus) => 1,
        (AppCategory.Game, PresetType.Focus) => 2,
        (AppCategory.Game, _) => 1,
        (AppCategory.Video, _) => 1,
        (AppCategory.Music, _) => 3,
        _ => 2
    };
}
