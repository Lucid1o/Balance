namespace Balance.Models;

public enum PresetType
{
    Gaming,
    Movie,
    Focus,
    Custom
}

public static class PresetDefaults
{
    public static double GetBackgroundLevel(PresetType preset) => preset switch
    {
        PresetType.Gaming => 0.30,
        PresetType.Movie => 0.20,
        PresetType.Focus => 0.50,
        _ => 0.30
    };
}
