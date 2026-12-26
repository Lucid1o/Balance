using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace Balance.Models;

public sealed class AudioAppItem : INotifyPropertyChanged
{
    private string _displayName = string.Empty;
    private ImageSource? _icon;
    private AppCategory _category = AppCategory.Unknown;
    private SoundKind _soundKind = SoundKind.Unknown;
    private string _badgeText = "Auto";
    private string _reasonText = string.Empty;
    private string _quickToggleLabel = "This is music";
    private string _quickToggleTarget = "Music";
    private bool _isMain;
    private bool _isManualPinned;
    private bool _isUsingMic;
    private bool _isUncontrollable;
    private bool _isBrowserTab;
    private double _level;
    private bool _isDucked;
    private double _duckPercent = 100;
    private bool _isActiveSound;
    private bool _isLoopbackActive;
    private bool _isMuted;
    private int _priorityIndex;
    private bool _isSelected;
    private bool _isDragTargetAbove;
    private bool _isDragTargetBelow;

    public required string ProcessKey { get; init; }

    public string DisplayName
    {
        get => _displayName;
        set
        {
            if (SetField(ref _displayName, value))
                OnPropertyChanged(nameof(Initial));
        }
    }

    public string Initial => string.IsNullOrWhiteSpace(DisplayName)
        ? "?"
        : DisplayName.Trim()[0].ToString().ToUpperInvariant();

    public ImageSource? Icon
    {
        get => _icon;
        set => SetField(ref _icon, value);
    }

    public AppCategory Category
    {
        get => _category;
        set
        {
            if (SetField(ref _category, value))
            {
                OnPropertyChanged(nameof(CategoryLabel));
            }
        }
    }

    public string CategoryLabel => Category == AppCategory.Unknown ? "Auto" : Category.ToDisplayName();

    public SoundKind SoundKind
    {
        get => _soundKind;
        set => SetField(ref _soundKind, value);
    }

    public string BadgeText
    {
        get => _badgeText;
        set => SetField(ref _badgeText, value);
    }

    public string ReasonText
    {
        get => _reasonText;
        set => SetField(ref _reasonText, value);
    }

    public string QuickToggleLabel
    {
        get => _quickToggleLabel;
        set => SetField(ref _quickToggleLabel, value);
    }

    public string QuickToggleTarget
    {
        get => _quickToggleTarget;
        set => SetField(ref _quickToggleTarget, value);
    }

    public bool IsMain
    {
        get => _isMain;
        set => SetField(ref _isMain, value);
    }

    public bool IsManualPinned
    {
        get => _isManualPinned;
        set => SetField(ref _isManualPinned, value);
    }

    public bool IsUsingMic
    {
        get => _isUsingMic;
        set => SetField(ref _isUsingMic, value);
    }

    public bool IsUncontrollable
    {
        get => _isUncontrollable;
        set => SetField(ref _isUncontrollable, value);
    }

    public bool IsBrowserTab
    {
        get => _isBrowserTab;
        set => SetField(ref _isBrowserTab, value);
    }

    /// <summary>
    /// Normalized display meter level (0.0 to 1.0), volume-corrected.
    /// </summary>
    public double Level
    {
        get => _level;
        set => SetField(ref _level, Math.Clamp(value, 0.0, 1.0));
    }

    public bool IsDucked
    {
        get => _isDucked;
        set
        {
            if (SetField(ref _isDucked, value))
                OnPropertyChanged(nameof(DuckedTooltip));
        }
    }

    public double DuckPercent
    {
        get => _duckPercent;
        set
        {
            if (SetField(ref _duckPercent, Math.Clamp(value, 1, 100)))
                OnPropertyChanged(nameof(DuckedTooltip));
        }
    }

    public string DuckedTooltip => IsDucked
        ? $"Lowered to {Math.Round(DuckPercent)}% of original volume"
        : string.Empty;

    public bool IsActiveSound
    {
        get => _isActiveSound;
        set => SetField(ref _isActiveSound, value);
    }

    public bool IsLoopbackActive
    {
        get => _isLoopbackActive;
        set
        {
            if (SetField(ref _isLoopbackActive, value))
                OnPropertyChanged(nameof(CaptureModeTooltip));
        }
    }

    public string CaptureModeTooltip => IsBrowserTab
        ? "Controlled separately via the Balance browser extension"
        : IsLoopbackActive
            ? "Measured via WASAPI process loopback + on-device YAMNet (no recording saved)"
            : "Measured via Windows session meter (fallback)";

    public bool IsMuted
    {
        get => _isMuted;
        set => SetField(ref _isMuted, value);
    }

    public int PriorityIndex
    {
        get => _priorityIndex;
        set => SetField(ref _priorityIndex, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetField(ref _isSelected, value);
    }

    public bool IsDragTargetAbove
    {
        get => _isDragTargetAbove;
        set => SetField(ref _isDragTargetAbove, value);
    }

    public bool IsDragTargetBelow
    {
        get => _isDragTargetBelow;
        set => SetField(ref _isDragTargetBelow, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
