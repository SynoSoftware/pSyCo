using System.ComponentModel;
using Kit.Controls;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Syno.Index;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;
using Syno.TableView;
using Windows.System;
using Windows.UI.Core;

namespace Syno.SyCo.Views;

public sealed partial class SearchPage : UserControl
{
    private long _shownList;

    internal SearchPage(Search model)
    {
        Model = model;
        InitializeComponent();
        // External sort mode reads no sort key; a key only gives its column the sort gesture.
        Results.Schema<ResultRow>()
            .SortKey(NameColumn, NotRead)
            .SortKey(PathColumn, NotRead)
            .SortKey(SizeColumn, NotRead)
            .SortKey(ModifiedColumn, NotRead);
        Results.Sort = new Sort(NameColumn);
        _shownList = model.ListVersion;
        Results.ItemsSource = model.Rows;

        model.PropertyChanged += OnModelChanged;
        Query.TextChanged += (_, _) => _ = Work.ObserveAsync(model.FindAsync(Query.Text));
        Query.PreviewKeyDown += OnQueryKeyDown;
        Results.PreviewKeyDown += OnResultsKeyDown;
        Results.ItemInvoked += (_, args) => Act(args.Item as ResultRow, locate: false);
        Results.SelectionChanged += (_, selection) => model.Select(selection.Current as ResultRow);
        Results.RealizedItemsChanged += (_, items) => _ = Work.ObserveAsync(model.ReadVisibleAsync(items));
        Results.LayoutChanged += (_, _) => _ = Work.ObserveAsync(model.SortAsync(OrderOf(Results.Sort)));
        OpenButton.Click += (_, _) => Act(Results.Selection.Current as ResultRow, locate: false);
        LocateButton.Click += (_, _) => Act(Results.Selection.Current as ResultRow, locate: true);
        RetryButton.Click += (_, _) => _ = Work.ObserveAsync(model.RetryAsync());
    }

    internal Search Model { get; }

    /// <summary>Puts the caret in the search box with its text selected, so typing replaces it.</summary>
    internal bool FocusQuery()
    {
        if (!Query.Focus(FocusState.Programmatic))
            return false;
        Query.SelectAll();
        return true;
    }

    internal void SetShown(bool shown) => Model.SetShown(shown);

    public static string NoticeGlyph(string notice, bool isError) =>
        notice.Length == 0 ? string.Empty : isError ? Segoe.CircleX : Segoe.TriangleAlert;

    public static Tone NoticeTone(bool isError) => isError ? Tone.Critical : Tone.Caution;

    public static string NoticeName(bool isError) => isError ? "Error" : "Warning";

    private static int NotRead(ResultRow row) => row.Position;

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(Search.Rows))
            return;
        // Another answer is the person's choice: it replaces the rows whole, from the top.
        if (_shownList != Model.ListVersion)
        {
            _shownList = Model.ListVersion;
            Results.Withdraw();
        }
        Results.ItemsSource = Model.Rows;
    }

    private SearchSort OrderOf(Sort? sort)
    {
        if (sort is not { } chosen)
            return default;
        var key = chosen.Column == PathColumn ? SearchSortKey.Path
            : chosen.Column == SizeColumn ? SearchSortKey.Size
            : chosen.Column == ModifiedColumn ? SearchSortKey.DateModified
            : SearchSortKey.Name;
        return new SearchSort(key, chosen.Direction == SortDirection.Descending);
    }

    private void Act(ResultRow? row, bool locate)
    {
        if (row is null)
            return;
        _ = Work.ObserveAsync(locate ? Model.ShowInCommanderAsync(row) : Model.OpenAsync(row));
    }

    /// <summary>Enter acts on the current result, or the first, as soon as the typed text's
    /// results are listed, so a person types a name and presses Enter to reach it.</summary>
    private async Task SubmitAsync(bool locate)
    {
        if (!await Model.SubmitAsync())
            return;
        var row = Results.Selection.Current is ResultRow current && Model.Holds(current) ? current : Model.Rows[0];
        Act(row, locate);
    }

    private void OnQueryKeyDown(object sender, KeyRoutedEventArgs args)
    {
        switch (args.Key)
        {
            case VirtualKey.Down when Model.Rows.Count > 0:
                args.Handled = Results.FocusRows(FocusState.Keyboard) || Results.Focus(FocusState.Keyboard);
                break;
            case VirtualKey.Enter:
                args.Handled = true;
                _ = Work.ObserveAsync(SubmitAsync(locate: IsDown(VirtualKey.Control)));
                break;
            case VirtualKey.Escape when Query.Text.Length > 0:
                args.Handled = true;
                Query.Text = string.Empty;
                break;
        }
    }

    private void OnResultsKeyDown(object sender, KeyRoutedEventArgs args)
    {
        // The table takes Enter with any modifier as Open, so Ctrl+Enter is taken before it.
        if (args.Key == VirtualKey.Enter && IsDown(VirtualKey.Control))
        {
            args.Handled = true;
            Act(Results.Selection.Current as ResultRow, locate: true);
        }
        else if (args.Key == VirtualKey.Escape)
            args.Handled = Query.Focus(FocusState.Keyboard);
    }

    private static bool IsDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;
}
