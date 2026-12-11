using Kit.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Syno.SyCo.Services;
using Syno.SyCo.Services.Desktop;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

/// <summary>
/// The index service task on the Drives and service page of Settings, which creates it each time the page shows. It
/// keeps the index state read while it is loaded and the Settings page shows; the model outlives it.
/// </summary>
public sealed partial class IndexServiceView : UserControl
{
    internal IndexServiceView(IndexHealth model)
    {
        Model = model;
        InitializeComponent();
        Loaded += (_, _) =>
        {
            Model.SetViewing(IndexViewer.DrivesTask, true);
            Strings.Changed += ApplyText;
            ApplyText();
        };
        Unloaded += (_, _) =>
        {
            Model.SetViewing(IndexViewer.DrivesTask, false);
            Strings.Changed -= ApplyText;
            Bindings.StopTracking();
        };
        ApplyText();
    }

    internal IndexHealth Model { get; }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    /// <summary>Sets the drive table's column names and its own text in the current language.</summary>
    private void ApplyText()
    {
        DrivesTable.Strings = Strings.Table;
        DriveColumn.DisplayName = Strings.Get("index", "column_drive");
        StateColumn.DisplayName = Strings.Get("index", "column_state");
        EntriesColumn.DisplayName = Strings.Get("index", "column_entries");
    }

    internal static Visibility HasText(string text) => text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    internal static Visibility HasRows(IReadOnlyList<IndexDriveRow> rows) => rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    internal static string FixGlyph(IndexFix fix) => fix == IndexFix.TurnOn ? Segoe.Power : Segoe.Play;

    internal static string HealthGlyph(IndexServiceHealth health) => health switch
    {
        IndexServiceHealth.Checking => string.Empty,
        IndexServiceHealth.Answering => Segoe.CircleCheck,
        IndexServiceHealth.NotAnswering => Segoe.Hourglass,
        IndexServiceHealth.Stopped or IndexServiceHealth.Disabled or IndexServiceHealth.NotInstalled => Segoe.TriangleAlert,
        _ => Segoe.CircleX
    };

    internal static Tone HealthTone(IndexServiceHealth health) => health switch
    {
        IndexServiceHealth.Answering => Tone.Success,
        IndexServiceHealth.NotAnswering or IndexServiceHealth.Checking => Tone.Neutral,
        IndexServiceHealth.Stopped or IndexServiceHealth.Disabled or IndexServiceHealth.NotInstalled => Tone.Caution,
        _ => Tone.Critical
    };

    internal static string DriveGlyph(IndexDriveState state) => state switch
    {
        IndexDriveState.Indexed => Segoe.CircleCheck,
        IndexDriveState.Indexing => Segoe.Hourglass,
        IndexDriveState.LeftOut => Segoe.CircleOff,
        IndexDriveState.NotUpdating => Segoe.TriangleAlert,
        _ => Segoe.CircleX
    };

    internal static Tone DriveTone(IndexDriveState state) => state switch
    {
        IndexDriveState.Indexed => Tone.Success,
        IndexDriveState.NotUpdating => Tone.Caution,
        IndexDriveState.NotIndexed => Tone.Critical,
        _ => Tone.Neutral
    };

    private void OnFix(object sender, RoutedEventArgs args) => _ = Work.ObserveAsync(Model.RunFixAsync());

    private void OnCopy(object sender, RoutedEventArgs args) => _ = Work.ObserveAsync(CopyAsync());

    private async Task CopyAsync()
    {
        var problem = ShellItem.DescribeClipboard(await ShellItem.CopyTextAsync(Model.Report()));
        CopyMessage.Text = problem ?? string.Empty;
        CopyMessage.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
    }
}
