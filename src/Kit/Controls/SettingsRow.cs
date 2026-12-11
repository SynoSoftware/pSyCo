using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Kit.Controls;

/// <summary>
/// One setting in a <see cref="Section"/>: <see cref="Header"/> at the left,
/// the setting's control as content at the right. Kit.xaml holds the template.
/// </summary>
public sealed partial class SettingsRow : ContentControl
{
    public static readonly DependencyProperty HeaderProperty = Text(nameof(Header));
    public static readonly DependencyProperty DescriptionProperty = Text(nameof(Description));
    public static readonly DependencyProperty SummaryProperty = Text(nameof(Summary));
    public static readonly DependencyProperty UnitProperty = Text(nameof(Unit));
    public static readonly DependencyProperty IconProperty = Element(nameof(Icon));
    public static readonly DependencyProperty DetailProperty = Element(nameof(Detail));

    public string Header
    {
        get => (string)GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }

    /// <summary>Text under the header that wraps. Keep it short enough that it rarely does.</summary>
    public string Description
    {
        get => (string)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    /// <summary>
    /// A value under the header, shown when there is no description. It stays
    /// on one line, because a value that changes must not change the row's
    /// height.
    /// </summary>
    public string Summary
    {
        get => (string)GetValue(SummaryProperty);
        set => SetValue(SummaryProperty, value);
    }

    /// <summary>A unit after the control, such as "days".</summary>
    public string Unit
    {
        get => (string)GetValue(UnitProperty);
        set => SetValue(UnitProperty, value);
    }

    /// <summary>
    /// A <see cref="FontIcon"/> before the header. The row sizes it: 20 beside
    /// the header alone, the badge beside the header and a second line.
    /// </summary>
    public object? Icon
    {
        get => GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    /// <summary>A control as wide as the row, under the header and the setting's control.</summary>
    public object? Detail
    {
        get => GetValue(DetailProperty);
        set => SetValue(DetailProperty, value);
    }

    private static DependencyProperty Text(string name) =>
        DependencyProperty.Register(
            name,
            typeof(string),
            typeof(SettingsRow),
            new PropertyMetadata(string.Empty, (row, _) => ((SettingsRow)row).Update())
        );

    private static DependencyProperty Element(string name) =>
        DependencyProperty.Register(
            name,
            typeof(object),
            typeof(SettingsRow),
            new PropertyMetadata(null, (row, _) => ((SettingsRow)row).Update())
        );

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        Update();
    }

    protected override void OnContentChanged(object oldContent, object newContent)
    {
        base.OnContentChanged(oldContent, newContent);
        Update();
    }

    private void Update()
    {
        AutomationProperties.SetName(this, Header);
        var wraps = Description.Length > 0;
        var caption = wraps ? Description : Summary;
        var hasPrimary = Header.Length > 0 || caption.Length > 0 || Content is not null || Unit.Length > 0;
        if (GetTemplateChild("RowRoot") is Grid root)
        {
            root.MinHeight = caption.Length > 0 ? 64 : 52;
            root.RowDefinitions[0].Height = hasPrimary ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
            root.RowDefinitions[0].MinHeight = hasPrimary ? 32 : 0;
        }
        if (GetTemplateChild("DetailPresenter") is ContentPresenter detail)
            detail.Margin = new Thickness(0, hasPrimary ? 8 : 0, 0, 0);
        Show("DescriptionLabel", wraps);
        Show("SummaryLabel", !wraps && Summary.Length > 0);
        Show("IconPresenter", Icon is not null);
        // An icon before one line is 20; before two lines it is their badge.
        if (Icon is FontIcon icon)
            icon.FontSize = (double)Application.Current.Resources[caption.Length > 0 ? "SettingsBadgeIconSize" : "HeaderIconSize"];
        Show("UnitLabel", Unit.Length > 0);
        Show("DetailPresenter", Detail is not null);
        // The control is named by the row's header, unless the page named it.
        if (Content is UIElement control)
        {
            if (control.ReadLocalValue(AutomationProperties.NameProperty) == DependencyProperty.UnsetValue)
                AutomationProperties.SetName(control, Header);
            AutomationProperties.SetHelpText(
                control,
                string.Join(" ", new[] { caption, Unit }.Where(text => text.Length > 0))
            );
        }
    }

    private void Show(string part, bool visible)
    {
        if (GetTemplateChild(part) is UIElement element)
            element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }
}
