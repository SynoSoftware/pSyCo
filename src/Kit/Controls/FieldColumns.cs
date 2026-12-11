using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace Kit.Controls;

/// <summary>
/// Two areas side by side that stack into one column below
/// <see cref="MinimumWidth"/>. The minimum grows with the Windows text size,
/// so larger text never squeezes a column.
/// </summary>
public sealed partial class FieldColumns : Grid
{
    // Shared by every instance, because a list can build columns for each row.
    private static readonly UISettings Display = new();
    private readonly ContentPresenter _primary = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly ContentPresenter _secondary = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };

    /// <summary>The narrowest width that holds both columns at 100% Windows text size.</summary>
    public double MinimumWidth { get; set; } = 760;

    /// <summary>The gap between the two areas, beside each other or stacked.</summary>
    public double Spacing { get; set; } = 12;

    /// <summary>
    /// The primary column's width while the columns sit side by side. Set it
    /// and <see cref="SecondaryWidth"/> in code: XAML text becomes a
    /// <see cref="GridLength"/> only for a dependency property.
    /// </summary>
    public GridLength PrimaryWidth { get; set; } = new(1, GridUnitType.Star);

    public GridLength SecondaryWidth { get; set; } = new(1, GridUnitType.Star);

    public UIElement? Primary
    {
        get => _primary.Content as UIElement;
        set => _primary.Content = value;
    }

    public UIElement? Secondary
    {
        get => _secondary.Content as UIElement;
        set => _secondary.Content = value;
    }

    public FieldColumns()
    {
        ColumnDefinitions.Add(new ColumnDefinition());
        ColumnDefinitions.Add(new ColumnDefinition());
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Children.Add(_primary);
        Children.Add(_secondary);
        Loaded += (_, _) => Display.TextScaleFactorChanged += OnTextScale;
        Unloaded += (_, _) => Display.TextScaleFactorChanged -= OnTextScale;
    }

    // UISettings raises its events off the UI thread.
    private void OnTextScale(UISettings sender, object args) => DispatcherQueue.TryEnqueue(InvalidateMeasure);

    protected override Size MeasureOverride(Size availableSize)
    {
        var wide = availableSize.Width >= MinimumWidth * Display.TextScaleFactor;
        var secondary = _secondary.Content is not null;
        var beside = wide && secondary;
        ColumnSpacing = beside ? Spacing : 0;
        RowSpacing = !wide && secondary ? Spacing : 0;
        ColumnDefinitions[0].Width = beside ? PrimaryWidth : new GridLength(1, GridUnitType.Star);
        ColumnDefinitions[1].Width = beside ? SecondaryWidth : new GridLength(0);
        _secondary.Visibility = secondary ? Visibility.Visible : Visibility.Collapsed;
        SetColumn(_secondary, wide ? 1 : 0);
        SetRow(_secondary, wide ? 0 : 1);
        return base.MeasureOverride(availableSize);
    }
}
