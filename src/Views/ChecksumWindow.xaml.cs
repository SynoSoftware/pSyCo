using System.ComponentModel;
using Kit.Controls;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;
using Syno.TableView;
using Windows.Graphics;
using Windows.System;

namespace Syno.SyCo.Views;

/// <summary>
/// Verify checksums: one row for each listed file, filled while the operation reads, in a window beside
/// the main window, as Synchronize folders is. The operation belongs to File operations: closing the
/// window stops only the list, and Stop stops the operation.
/// </summary>
public sealed partial class ChecksumWindow : Window
{
    private static readonly List<ChecksumWindow> s_open = [];

    private readonly ChecksumVerifyActivity _activity;
    private readonly Window _main;
    private long _shownList;
    private bool _activatesMain = true;

    private ChecksumWindow(ChecksumVerifyActivity activity, string checksumFiles, Window main)
    {
        _activity = activity;
        _main = main;
        Model = new ChecksumResults(activity.Source ?? string.Empty);
        InitializeComponent();
        Title = $"{checksumFiles} - Verify checksums";
        SourceText.Text = activity.Source ?? string.Empty;
        StopButton.Glyph = CommandIcons.Stop;

        Results.Schema<ChecksumRow>()
            .SortKey(StateColumn, static row => row.State)
            .SortKey(NameColumn, static row => row.Name, StringComparer.CurrentCultureIgnoreCase)
            .SortKey(LineColumn, static row => row.Line);
        _shownList = Model.ListVersion;
        Results.ItemsSource = Model.Rows;

        Model.PropertyChanged += OnModelChanged;
        activity.PropertyChanged += OnActivityChanged;
        // The operation may have published before the window subscribed.
        Model.Show(activity.Progress.Checks);
        if (activity.HasEnded)
            Model.End(activity.Report);
        ShowVerdict();

        StopButton.Click += (_, _) => Stop();
        CloseButton.Click += (_, _) => Close();
        var escape = new KeyboardAccelerator { Key = VirtualKey.Escape };
        escape.Invoked += (_, args) =>
        {
            args.Handled = true;
            if (Model.IsRunning)
                Stop();
            else
                Close();
        };
        Root.KeyboardAccelerators.Add(escape);
        Root.Loaded += (_, _) => Results.Focus(FocusState.Programmatic);
        Closed += OnClosed;
    }

    internal ChecksumResults Model { get; }

    /// <summary>Opens the list of a Verify that File operations accepted, below and to the right of the last one.</summary>
    /// <param name="checksumFiles">The checksum file's name, or how many files the Verify reads.</param>
    internal static void Open(ChecksumVerifyActivity activity, string checksumFiles, Window main)
    {
        var window = new ChecksumWindow(activity, checksumFiles, main);
        ToolWindow.FollowTheme(window, main);
        if (s_open.Count == 0)
            ToolWindow.Place(window, main, 900, 600);
        else
        {
            var last = s_open[^1].AppWindow;
            var step = last.TitleBar.Height > 0 ? last.TitleBar.Height : 32;
            window.AppWindow.MoveAndResize(new RectInt32(last.Position.X + step, last.Position.Y + step,
                last.Size.Width, last.Size.Height));
        }
        _ = Work.ObserveAsync(ToolWindow.SetIconAsync(window));
        s_open.Add(window);
        window.Activate();
    }

    /// <summary>Closes every checksum list, for Exit; none of them activates the main window.</summary>
    internal static void CloseAll()
    {
        foreach (var window in s_open.ToArray())
        {
            window._activatesMain = false;
            window.Close();
        }
    }

    public static string StateGlyph(ChecksumState state) => state switch
    {
        ChecksumState.Matches => Segoe.CircleCheck,
        ChecksumState.Different => Segoe.CircleX,
        ChecksumState.Missing => Segoe.CircleOff,
        ChecksumState.ReadFailed => Segoe.TriangleAlert,
        _ => Segoe.CircleQuestionMark
    };

    public static Tone StateTone(ChecksumState state) => state switch
    {
        ChecksumState.Matches => Tone.Success,
        ChecksumState.Different or ChecksumState.ReadFailed => Tone.Critical,
        _ => Tone.Caution
    };

    private void Stop() => _ = Work.ObserveAsync(_activity.StopAsync());

    private void OnActivityChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ChecksumVerifyActivity.Progress))
            Model.Show(_activity.Progress.Checks);
        else if (args.PropertyName == nameof(OperationActivity.Action) && _activity.HasEnded)
            Model.End(_activity.Report);
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ChecksumResults.Verdict))
            ShowVerdict();
        if (args.PropertyName != nameof(ChecksumResults.Rows))
            return;
        // Another filter is the person's choice: it replaces the rows whole, from the top.
        if (_shownList != Model.ListVersion)
        {
            _shownList = Model.ListVersion;
            Results.Withdraw();
        }
        Results.ItemsSource = Model.Rows;
    }

    private void ShowVerdict()
    {
        var verdict = Model.Verdict;
        VerdictIcon.Glyph = verdict is { } state ? StateGlyph(state) : string.Empty;
        VerdictIcon.Tone = verdict is { } tone ? StateTone(tone) : Tone.Neutral;
        VerdictIcon.Text = verdict is { } words ? ChecksumRow.Words(words) : string.Empty;
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        s_open.Remove(this);
        Model.PropertyChanged -= OnModelChanged;
        _activity.PropertyChanged -= OnActivityChanged;
        // Windows would otherwise activate whichever window was behind this one. A main window
        // that the person minimized or hid stays so.
        if (!_activatesMain)
            return;
        var main = _main.AppWindow;
        if (main.IsVisible && main.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized })
            _main.Activate();
    }
}
