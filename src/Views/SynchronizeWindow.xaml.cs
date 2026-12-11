using System.ComponentModel;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;
using Syno.TableView;
using Windows.System;
using Windows.UI.Core;

namespace Syno.SyCo.Views;

/// <summary>
/// Synchronize folders: the person compares two folder trees, reads the differences and starts
/// the Sync or Mirror. The window closes once File operations accepts it; closing it any other
/// way cancels the comparison and drops its late replies.
/// </summary>
public sealed partial class SynchronizeWindow : Window
{
    private long _shownList;
    private bool _isClosed;

    internal SynchronizeWindow(Synchronize model)
    {
        Model = model;
        InitializeComponent();
        StopButton.Glyph = CommandIcons.Stop;
        SynchronizeButton.Glyph = CommandIcons.Sync;
        SourceBox.Text = model.SourceText;
        DestinationBox.Text = model.DestinationText;

        Differences.Schema<SynchronizeRow>()
            .SortKey(ActionColumn, static row => row.Entry.Difference)
            .SortKey(PathColumn, static row => row.Path, StringComparer.CurrentCultureIgnoreCase)
            .SortKey(SourceSizeColumn, static row => row.SourceBytes, emptyLast: true)
            .SortKey(SourceModifiedColumn, static row => row.SourceDate, emptyLast: true)
            .SortKey(DestinationSizeColumn, static row => row.DestinationBytes, emptyLast: true)
            .SortKey(DestinationModifiedColumn, static row => row.DestinationDate, emptyLast: true);
        Differences.Sort = new Sort(PathColumn);
        _shownList = model.ListVersion;
        Differences.ItemsSource = model.Rows;

        model.PropertyChanged += OnModelChanged;
        model.Started += Close;
        SourceBox.TextChanged += (_, _) => model.SetSource(SourceBox.Text);
        DestinationBox.TextChanged += (_, _) => model.SetDestination(DestinationBox.Text);
        SourceBox.KeyDown += OnBoxKeyDown;
        DestinationBox.KeyDown += OnBoxKeyDown;
        Differences.PreviewKeyDown += OnTableKeyDown;
        BrowseSourceButton.Click += (_, _) => _ = Work.ObserveAsync(BrowseAsync(SourceBox));
        BrowseDestinationButton.Click += (_, _) => _ = Work.ObserveAsync(BrowseAsync(DestinationBox));
        CompareButton.Click += (_, _) => Compare();
        RetryButton.Click += (_, _) => Compare();
        StopButton.Click += (_, _) => model.Stop();
        SynchronizeButton.Click += (_, _) => StartSynchronize();
        AddKey(VirtualKey.F5, VirtualKeyModifiers.None, Compare);
        AddKey(VirtualKey.Enter, VirtualKeyModifiers.Control, StartSynchronize);
        AddKey(VirtualKey.Escape, VirtualKeyModifiers.None, StopOrClose);
        Root.Loaded += (_, _) =>
        {
            SourceBox.Focus(FocusState.Programmatic);
            SourceBox.SelectAll();
        };
        Strings.Changed += ApplyText;
        Closed += (_, _) =>
        {
            _isClosed = true;
            Strings.Changed -= ApplyText;
            model.PropertyChanged -= OnModelChanged;
            model.Started -= Close;
            model.Close();
        };
        ApplyText();
    }

    internal Synchronize Model { get; }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    /// <summary>Sets the text that code builds in the current language. The comparison, the list and the boxes stay.</summary>
    private void ApplyText()
    {
        Title = Strings.Caption(CommandId.SynchronizeFolders);
        Differences.Strings = Strings.Table;
        Model.RefreshText();
    }

    private void Compare() => _ = Work.ObserveAsync(Model.CompareAsync());

    private void StartSynchronize() => _ = Work.ObserveAsync(Model.SynchronizeAsync());

    private void StopOrClose()
    {
        if (Model.IsComparing)
            Model.Stop();
        else
            Close();
    }

    private void AddKey(VirtualKey key, VirtualKeyModifiers modifiers, Action act)
    {
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        accelerator.Invoked += (_, args) =>
        {
            args.Handled = true;
            act();
        };
        Root.KeyboardAccelerators.Add(accelerator);
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(ViewModels.Synchronize.Rows))
            return;
        // Another comparison or another filter is the person's choice: it replaces the rows whole, from the top.
        if (_shownList != Model.ListVersion)
        {
            _shownList = Model.ListVersion;
            Differences.Withdraw();
        }
        Differences.ItemsSource = Model.Rows;
    }

    private void OnBoxKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Enter || IsControlDown())
            return;
        args.Handled = true;
        Compare();
    }

    // The table takes Enter with any modifier as Open, so Ctrl+Enter is taken before it.
    private void OnTableKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Enter || !IsControlDown())
            return;
        args.Handled = true;
        StartSynchronize();
    }

    private static bool IsControlDown() =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0;

    private async Task BrowseAsync(TextBox box)
    {
        var picker = new FolderPicker(AppWindow.Id);
        var folder = await picker.PickSingleFolderAsync();
        if (folder is null || _isClosed)
            return;
        box.Text = folder.Path;
        box.Focus(FocusState.Programmatic);
    }
}
