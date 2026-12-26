using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Balance.Audio;
using Balance.Models;
using Balance.Services;

namespace Balance.UI;

public partial class MainWindow : Window
{
    private readonly DuckingEngine _engine;
    private readonly ThemeManager _theme;
    private readonly TrayIconService _tray;
    private bool _suppressSliderEvent;
    private bool _suppressPresetEvent;
    private bool _allowClose;

    private Point _dragStartPoint;
    private AudioAppItem? _draggedItem;
    private bool _isDragging;

    public MainWindow(DuckingEngine engine, ThemeManager theme, TrayIconService tray, AppSettings settings)
    {
        InitializeComponent();

        _engine = engine;
        _theme = theme;
        _tray = tray;

        AppsList.ItemsSource = _engine.Apps;
        _engine.Apps.CollectionChanged += Apps_CollectionChanged;
        _engine.StateChanged += () => Dispatcher.BeginInvoke(SyncControlsFromEngine);

        MasterSwitch.IsChecked = settings.IsEnabled;
        UpdateStatusLabel(settings.IsEnabled);

        _suppressSliderEvent = true;
        double pct = Math.Round(Math.Clamp(settings.BackgroundLevel, 0.10, 0.80) * 100);
        BackgroundSlider.Value = pct;
        LevelPercentText.Text = $"{(int)pct}%";
        _suppressSliderEvent = false;

        _suppressPresetEvent = true;
        PresetGaming.IsChecked = settings.ActivePreset == PresetType.Gaming;
        PresetMovie.IsChecked = settings.ActivePreset == PresetType.Movie;
        PresetFocus.IsChecked = settings.ActivePreset == PresetType.Focus;
        _suppressPresetEvent = false;

        UpdateEmptyState();
        SyncControlsFromEngine();
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        _theme.AttachWindow(this);
        if (Environment.OSVersion.Version.Build < 22000)
            RootSurface.CornerRadius = new CornerRadius(12);
    }

    public void SyncEnabledStateFromTray(bool isEnabled)
    {
        MasterSwitch.IsChecked = isEnabled;
        UpdateStatusLabel(isEnabled);
    }

    private void SyncControlsFromEngine()
    {
        bool enabled = _engine.IsEnabled;
        MasterSwitch.IsChecked = enabled;
        UpdateStatusLabel(enabled);

        bool pinned = _engine.IsManualPinned;
        BackToAutoButton.Visibility = pinned ? Visibility.Visible : Visibility.Collapsed;
        ModeHintText.Text = pinned
            ? "PINNED · DRAG OR CTRL+ALT+B TO SWAP"
            : "AUTO · DRAG TO PIN MAIN";
    }

    public void PrepareForQuit()
    {
        _allowClose = true;
        Close();
    }

    private void Apps_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        UpdateEmptyState();
    }

    private void UpdateEmptyState()
    {
        bool hasApps = _engine.Apps.Count > 0;
        EmptyState.Visibility = hasApps ? Visibility.Collapsed : Visibility.Visible;
        AppsScroll.Visibility = hasApps ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateStatusLabel(bool isEnabled)
    {
        StatusText.Text = isEnabled
            ? "Active · Swap: Ctrl+Alt+B"
            : "Paused · volumes restored";

        if (PauseButton is not null)
            PauseButton.Content = isEnabled ? "Pause Balance" : "Resume Balance";
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed &&
            FindAncestor<ToggleButton>(e.OriginalSource as DependencyObject) is null &&
            FindAncestor<Button>(e.OriginalSource as DependencyObject) is null)
        {
            DragMove();
        }
    }

    private void MinimizeToTray_Click(object sender, RoutedEventArgs e) => Hide();

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        _allowClose = true;
        Application.Current.Shutdown();
    }

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowClose)
        {
            _allowClose = true;
            _engine.RestoreAllAndSave();
        }
    }

    private void MasterSwitch_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = MasterSwitch.IsChecked == true;
        _engine.IsEnabled = enabled;
        UpdateStatusLabel(enabled);
        _tray.UpdateState(enabled);
    }

    private void PauseButton_Click(object sender, RoutedEventArgs e)
    {
        bool next = !_engine.IsEnabled;
        _engine.IsEnabled = next;
        MasterSwitch.IsChecked = next;
        UpdateStatusLabel(next);
        _tray.UpdateState(next);
    }

    private void BackToAuto_Click(object sender, RoutedEventArgs e)
    {
        _engine.ResetToAuto();
        SyncControlsFromEngine();
    }

    private void QuickToggleVideoMusic_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AudioAppItem item, Tag: string target } &&
            Enum.TryParse<AppCategory>(target, out var category))
        {
            _engine.SetAppCategory(item.ProcessKey, category);
            SyncControlsFromEngine();
        }
    }

    private void BackgroundSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSliderEvent || !IsLoaded || _engine is null || LevelPercentText is null)
            return;

        double pct = Math.Round(e.NewValue);
        LevelPercentText.Text = $"{(int)pct}%";
        _engine.SetCustomBackgroundLevel(pct / 100.0);

        _suppressPresetEvent = true;
        if (PresetGaming is not null) PresetGaming.IsChecked = false;
        if (PresetMovie is not null) PresetMovie.IsChecked = false;
        if (PresetFocus is not null) PresetFocus.IsChecked = false;
        _suppressPresetEvent = false;
    }

    private void Preset_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressPresetEvent || !IsLoaded || _engine is null)
            return;

        PresetType preset = sender switch
        {
            RadioButton r when r == PresetGaming => PresetType.Gaming,
            RadioButton r when r == PresetMovie => PresetType.Movie,
            RadioButton r when r == PresetFocus => PresetType.Focus,
            _ => PresetType.Custom
        };

        if (preset == PresetType.Custom)
            return;

        _engine.ApplyPreset(preset);

        _suppressSliderEvent = true;
        double pct = Math.Round(PresetDefaults.GetBackgroundLevel(preset) * 100);
        BackgroundSlider.Value = pct;
        LevelPercentText.Text = $"{(int)pct}%";
        _suppressSliderEvent = false;
    }

    private void CategoryBadge_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AudioAppItem item } button)
            return;

        var menu = new ContextMenu
        {
            PlacementTarget = button,
            Placement = PlacementMode.Bottom,
            HasDropShadow = true
        };
        if (Application.Current.Resources["BalanceContextMenuStyle"] is Style style)
            menu.Style = style;

        var autoItem = new MenuItem { Header = "Auto (detect by sound)" };
        autoItem.Click += (_, _) => _engine.SetAppCategory(item.ProcessKey, AppCategory.Unknown);
        menu.Items.Add(autoItem);
        menu.Items.Add(new Separator());

        foreach (var cat in new[] { AppCategory.Call, AppCategory.Game, AppCategory.Video, AppCategory.Music })
        {
            var mi = new MenuItem { Header = cat.ToDisplayName() };
            var selected = cat;
            mi.Click += (_, _) => _engine.SetAppCategory(item.ProcessKey, selected);
            menu.Items.Add(mi);
        }

        menu.IsOpen = true;
    }

    #region Drag-and-Drop & Keyboard Priority Reordering

    private void AppCard_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<Button>(e.OriginalSource as DependencyObject) is not null)
            return;

        if (sender is FrameworkElement { DataContext: AudioAppItem item })
        {
            _dragStartPoint = e.GetPosition(null);
            _draggedItem = item;
            _isDragging = false;
        }
    }

    private void AppCard_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_draggedItem is null || e.LeftButton != MouseButtonState.Pressed || _isDragging)
            return;

        Point current = e.GetPosition(null);
        Vector diff = _dragStartPoint - current;
        if (Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance &&
            Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance)
        {
            return;
        }

        _isDragging = true;
        try
        {
            var data = new DataObject("BalanceAppKey", _draggedItem.ProcessKey);
            DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Move);
        }
        finally
        {
            ClearDragIndicators();
            _draggedItem = null;
            _isDragging = false;
        }
    }

    private void AppsList_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent("BalanceAppKey"))
        {
            e.Effects = DragDropEffects.None;
            return;
        }

        e.Effects = DragDropEffects.Move;
        e.Handled = true;

        var (targetIndex, insertAfter) = ResolveDropSlot(e.GetPosition(AppsList));
        ClearDragIndicators();

        if (targetIndex >= 0 && targetIndex < _engine.Apps.Count)
        {
            if (insertAfter)
                _engine.Apps[targetIndex].IsDragTargetBelow = true;
            else
                _engine.Apps[targetIndex].IsDragTargetAbove = true;
        }
    }

    private void AppsList_Drop(object sender, DragEventArgs e)
    {
        ClearDragIndicators();
        if (!e.Data.GetDataPresent("BalanceAppKey") ||
            e.Data.GetData("BalanceAppKey") is not string processKey)
        {
            return;
        }

        var (targetIndex, insertAfter) = ResolveDropSlot(e.GetPosition(AppsList));
        if (targetIndex < 0)
            return;

        int currentIndex = -1;
        for (int i = 0; i < _engine.Apps.Count; i++)
        {
            if (string.Equals(_engine.Apps[i].ProcessKey, processKey, StringComparison.OrdinalIgnoreCase))
            {
                currentIndex = i;
                break;
            }
        }

        if (currentIndex < 0)
            return;

        int destination = insertAfter ? targetIndex + 1 : targetIndex;
        if (currentIndex < destination)
            destination--;

        _engine.MoveAppPriority(processKey, destination);
        SyncControlsFromEngine();
        e.Handled = true;
    }

    private (int index, bool insertAfter) ResolveDropSlot(Point posInList)
    {
        for (int i = 0; i < _engine.Apps.Count; i++)
        {
            if (AppsList.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container)
                continue;

            Point topLeft = container.TranslatePoint(new Point(0, 0), AppsList);
            double bottom = topLeft.Y + container.ActualHeight;
            if (posInList.Y <= bottom)
            {
                double mid = topLeft.Y + container.ActualHeight * 0.5;
                return (i, posInList.Y > mid);
            }
        }

        return (_engine.Apps.Count - 1, true);
    }

    private void ClearDragIndicators()
    {
        foreach (var app in _engine.Apps)
        {
            app.IsDragTargetAbove = false;
            app.IsDragTargetBelow = false;
        }
    }

    private void AppCard_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AudioAppItem item })
            return;

        if (Keyboard.Modifiers == ModifierKeys.Alt && e.Key == Key.Up)
        {
            _engine.MoveAppPriority(item.ProcessKey, Math.Max(0, item.PriorityIndex - 1));
            SyncControlsFromEngine();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Alt && e.Key == Key.Down)
        {
            _engine.MoveAppPriority(item.ProcessKey, Math.Min(_engine.Apps.Count - 1, item.PriorityIndex + 1));
            SyncControlsFromEngine();
            e.Handled = true;
        }
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
                return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    #endregion
}
