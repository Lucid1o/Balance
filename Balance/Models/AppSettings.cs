namespace Balance.Models;

public sealed class AppSettings
{
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// Target fraction of original volume when ducked (0.10 to 0.80). Default 0.30 (30%).
    /// Existing saved values are never overwritten.
    /// </summary>
    public double BackgroundLevel { get; set; } = 0.30;

    public PresetType ActivePreset { get; set; } = PresetType.Gaming;

    /// <summary>
    /// Optional manual category overrides chosen by the user (keyed by lowercase process key).
    /// No hard-coded app names are stored here.
    /// </summary>
    public Dictionary<string, AppCategory> UserCategories { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Remembered "This is music / This is video" corrections keyed by normalized browser tab title.
    /// </summary>
    public Dictionary<string, AppCategory> TitleCategories { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Custom drag-and-drop priority order (top = highest priority), keyed by lowercase process/tab key.
    /// </summary>
    public List<string> PriorityOrder { get; set; } = new();

    /// <summary>
    /// When set, user manually dragged/pinned this source as main (persisted until "Back to Auto").
    /// </summary>
    public string? PinnedMainKey { get; set; }

    /// <summary>
    /// Global hotkey hint label (registered via Win32 RegisterHotKey).
    /// </summary>
    public string HotkeyLabel { get; set; } = "Ctrl+Alt+B";
}
