using Microsoft.UI.Xaml.Controls;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

/// <summary>
/// The drive health task on the Drives and service page of Settings, which creates it each time the page shows. The
/// drives are read while it is loaded; the model outlives it.
/// </summary>
public sealed partial class DriveHealthView : UserControl
{
    internal DriveHealthView(DriveHealth model)
    {
        Model = model;
        InitializeComponent();
        Loaded += (_, _) =>
        {
            Model.SetViewing(true);
            Strings.Changed += ApplyText;
            ApplyText();
        };
        Unloaded += (_, _) =>
        {
            Model.SetViewing(false);
            Strings.Changed -= ApplyText;
            Bindings.StopTracking();
        };
        ApplyText();
    }

    internal DriveHealth Model { get; }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    /// <summary>Sets the table's column names and its own text in the current language.</summary>
    private void ApplyText()
    {
        DrivesTable.Strings = Strings.Table;
        DriveColumn.DisplayName = Strings.Get("index", "column_drive");
        LettersColumn.DisplayName = Strings.Get("drive_health", "column_letters");
        UsedColumn.DisplayName = Strings.Get("drive_health", "column_used");
        WrittenColumn.DisplayName = Strings.Get("drive_health", "column_written");
    }

    internal static string RatingGlyph(bool isPastRating) => isPastRating ? Segoe.TriangleAlert : string.Empty;
}
