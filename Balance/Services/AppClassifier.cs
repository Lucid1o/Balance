using Balance.Models;

namespace Balance.Services;

/// <summary>
/// Manages user-chosen category overrides only (by app process key or normalized browser tab title).
/// Zero hard-coded app names — automatic classification comes from live sound (YAMNet over 10 s),
/// microphone usage (calls), and page/window state.
/// </summary>
public sealed class AppClassifier
{
    private readonly AppSettings _settings;
    private readonly PersistenceService _persistence;

    public AppClassifier(AppSettings settings, PersistenceService persistence)
    {
        _settings = settings;
        _persistence = persistence;
    }

    public AppCategory GetUserOverride(string processKey, string? tabTitle = null)
    {
        // For browser tabs, check normalized tab title first (survives tab close/reopen!).
        if (!string.IsNullOrWhiteSpace(tabTitle))
        {
            var titleKey = NormalizeTitleKey(tabTitle);
            if (!string.IsNullOrEmpty(titleKey) &&
                _settings.TitleCategories.TryGetValue(titleKey, out var titleCat) &&
                titleCat != AppCategory.Unknown)
            {
                return titleCat;
            }
        }

        var key = NormalizeKey(processKey);
        if (_settings.UserCategories.TryGetValue(key, out var remembered) && remembered != AppCategory.Unknown)
            return remembered;

        return AppCategory.Unknown;
    }

    public void RememberCategory(string processKey, AppCategory category, string? tabTitle = null)
    {
        bool isBrowserTab = processKey.StartsWith("tab:", StringComparison.OrdinalIgnoreCase);
        if (isBrowserTab && !string.IsNullOrWhiteSpace(tabTitle))
        {
            var titleKey = NormalizeTitleKey(tabTitle);
            if (category == AppCategory.Unknown)
                _settings.TitleCategories.Remove(titleKey);
            else
                _settings.TitleCategories[titleKey] = category;
        }

        var key = NormalizeKey(processKey);
        if (category == AppCategory.Unknown)
            _settings.UserCategories.Remove(key);
        else
            _settings.UserCategories[key] = category;

        _persistence.SaveSettings(_settings);
    }

    public static string NormalizeKey(string processName)
        => processName.Trim().ToLowerInvariant();

    public static string NormalizeTitleKey(string tabTitle)
    {
        return tabTitle
            .Replace(" - YouTube", "", StringComparison.OrdinalIgnoreCase)
            .Replace(" - YouTube Music", "", StringComparison.OrdinalIgnoreCase)
            .Trim()
            .ToLowerInvariant();
    }
}
