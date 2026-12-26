namespace Balance.Models;

public sealed class RestoreState
{
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public List<SavedVolumeEntry> Entries { get; set; } = new();
}

public sealed class SavedVolumeEntry
{
    public uint ProcessId { get; set; }
    public string ProcessName { get; set; } = string.Empty;
    public string SessionIdentifier { get; set; } = string.Empty;
    public float OriginalVolume { get; set; } = 1.0f;
}
