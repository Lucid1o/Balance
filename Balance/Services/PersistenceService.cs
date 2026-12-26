using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Balance.Models;

namespace Balance.Services;

public sealed class PersistenceService
{
    private readonly string _dataDir;
    private readonly string _settingsPath;
    private readonly string _restorePath;
    private readonly object _restoreLock = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public PersistenceService()
    {
        _dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Balance");
        _settingsPath = Path.Combine(_dataDir, "settings.json");
        _restorePath = Path.Combine(_dataDir, "restore-state.json");
        Directory.CreateDirectory(_dataDir);
    }

    public AppSettings LoadSettings()
    {
        try
        {
            if (!File.Exists(_settingsPath))
                return new AppSettings();

            var json = File.ReadAllText(_settingsPath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (settings is null)
                return new AppSettings();

            settings.BackgroundLevel = Math.Clamp(settings.BackgroundLevel, 0.10, 0.80);
            settings.UserCategories = new Dictionary<string, AppCategory>(
                settings.UserCategories ?? new(),
                StringComparer.OrdinalIgnoreCase);
            settings.TitleCategories = new Dictionary<string, AppCategory>(
                settings.TitleCategories ?? new(),
                StringComparer.OrdinalIgnoreCase);
            settings.PriorityOrder ??= new List<string>();
            return settings;
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void SaveSettings(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            AtomicWrite(_settingsPath, json);
        }
        catch
        {
            // Keep app running even if disk write transiently fails.
        }
    }

    public RestoreState? LoadRestoreState()
    {
        lock (_restoreLock)
        {
            try
            {
                if (!File.Exists(_restorePath))
                    return null;

                var json = File.ReadAllText(_restorePath);
                return JsonSerializer.Deserialize<RestoreState>(json, JsonOptions);
            }
            catch
            {
                return null;
            }
        }
    }

    public void SaveRestoreState(IReadOnlyCollection<SavedVolumeEntry> entries)
    {
        lock (_restoreLock)
        {
            try
            {
                if (entries.Count == 0)
                {
                    if (File.Exists(_restorePath))
                        File.Delete(_restorePath);
                    return;
                }

                Directory.CreateDirectory(_dataDir);
                var state = new RestoreState
                {
                    UpdatedUtc = DateTime.UtcNow,
                    Entries = entries.ToList()
                };
                var json = JsonSerializer.Serialize(state, JsonOptions);
                AtomicWrite(_restorePath, json);
            }
            catch
            {
                // Best-effort crash safety snapshot.
            }
        }
    }

    public void ClearRestoreState()
    {
        lock (_restoreLock)
        {
            try
            {
                if (File.Exists(_restorePath))
                    File.Delete(_restorePath);
            }
            catch
            {
                // Ignore cleanup failure.
            }
        }
    }

    private static void AtomicWrite(string targetPath, string contents)
    {
        var tempPath = targetPath + ".tmp";
        File.WriteAllText(tempPath, contents);
        File.Move(tempPath, targetPath, overwrite: true);
    }
}
