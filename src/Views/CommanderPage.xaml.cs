using System.ComponentModel;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;
using Windows.System;
using Windows.UI.Core;

namespace Syno.SyCo.Views;

public sealed partial class CommanderPage : UserControl
{
    private readonly Commander _commander;
    private readonly CommandLine _commandLine;
    private readonly FolderPanel _first;
    private readonly FolderPanel _second;
    private double _splitter;
    private double _dragStart;
    private bool _isComposing;

    internal CommanderPage(Commander commander, CommandLine commandLine, double splitter)
    {
        InitializeComponent();
        _commander = commander;
        _commandLine = commandLine;
        _first = AddPanel(commander.Left);
        _second = AddPanel(commander.Right);
        PlacePanels();
        _commander.PanelsSwapped += (_, _) => PlacePanels();
        _commander.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(Commander.ActiveSide))
                ShowActive();
        };
        commander.Left.PropertyChanged += OnPanelChanged;
        commander.Right.PropertyChanged += OnPanelChanged;
        ShowActive();
        SetSplitter(splitter);

        _commandLine.PropertyChanged += OnCommandLineChanged;
        CommandLine.TextChanging += (sender, _) => _commandLine.Edit(sender.Text);
        CommandLine.TextCompositionStarted += (_, _) => _isComposing = true;
        CommandLine.TextCompositionEnded += (_, _) => _isComposing = false;
        CommandLine.PreviewKeyDown += OnCommandLineKey;

        Divider.DragStarted += (_, _) => _dragStart = _splitter;
        Divider.DragDelta += (_, args) => MoveDivider(args.HorizontalChange);
        Divider.DragCompleted += (_, args) =>
        {
            if (args.Canceled)
                SetSplitter(_dragStart);
        };
        Divider.KeyDown += OnDividerKey;
    }

    /// <summary>A row of either panel asks for its menu. The window owns the commands, so it builds the menu.</summary>
    internal event Action<FrameworkElement, Windows.Foundation.Point?>? EntryMenuRequested;

    /// <summary>The empty area of either panel's listing asks for the folder's menu.</summary>
    internal event Action<FrameworkElement, Windows.Foundation.Point?>? FolderAreaMenuRequested;

    /// <summary>Files dropped on either panel are to be copied or moved into the folder.</summary>
    internal event Action<Syno.Files.FileOperationKind, IReadOnlyList<string>, string>? FilesDropped;

    internal void FocusActivePanel() => ActivePanel.FocusListing();

    internal Task LoadFoldersAsync() => Task.WhenAll(_first.LoadAsync(), _second.LoadAsync());

    internal void CancelFolderReads()
    {
        _commandLine.Close();
        SetShown(false);
        _commander.Left.Close();
        _commander.Right.Close();
    }

    internal void SetShown(bool shown)
    {
        if (!shown)
            _commander.CancelComparison();
        _first.SetShown(shown);
        _second.SetShown(shown);
    }

    internal double Splitter => _splitter;

    internal void ShowFolderMenu(Side side, FolderMenu menu)
    {
        var panel = PanelAt(side);
        panel.FocusListing();
        _commander.Activate(side);
        panel.ShowLocations(menu, _commander);
    }

    internal void EditPath(Side side) => PanelAt(side).EditPath();

    private FolderPanel ActivePanel => PanelAt(_commander.ActiveSide);

    private FolderPanel PanelAt(Side side) => ReferenceEquals(_commander.Tab(side), _first.Tab) ? _first : _second;

    private void PlacePanels()
    {
        var left = PanelAt(Side.Left);
        var right = PanelAt(Side.Right);
        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 2);
        left.SetSide(Side.Left);
        right.SetSide(Side.Right);
    }

    private void OnCommandLineChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(_commandLine.Draft) && CommandLine.Text != _commandLine.Draft)
        {
            CommandLine.Text = _commandLine.Draft;
            CommandLine.Select(CommandLine.Text.Length, 0);
        }
        else if (args.PropertyName == nameof(_commandLine.Message))
        {
            CommandLineMessage.Text = _commandLine.Message ?? string.Empty;
            CommandLineMessage.Visibility = _commandLine.Message is null ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void OnCommandLineKey(object sender, KeyRoutedEventArgs args)
    {
        if (_isComposing || HasModifiers())
            return;

        switch (args.Key)
        {
            case VirtualKey.Enter:
                _ = Work.ObserveAsync(_commandLine.SubmitAsync());
                break;
            case VirtualKey.Escape:
                _commandLine.Clear();
                FocusActivePanel();
                break;
            case VirtualKey.Up:
                _commandLine.Recall(older: true);
                break;
            case VirtualKey.Down:
                _commandLine.Recall(older: false);
                break;
            default:
                return;
        }
        args.Handled = true;
    }

    private FolderPanel AddPanel(Tab tab)
    {
        var panel = new FolderPanel(tab);
        panel.GotFocus += (_, _) => _commander.Activate(_commander.SideOf(tab));
        panel.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler((_, args) =>
            {
                if (!ReferenceEquals(_commander.ActiveTab, tab) &&
                    args.GetCurrentPoint(panel).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed)
                    panel.FocusListing();
            }), true);
        panel.ListKeyDown += OnListKey;
        panel.EntryMenuRequested += (target, position) => EntryMenuRequested?.Invoke(target, position);
        panel.FilesDropped += (kind, paths, folder) => FilesDropped?.Invoke(kind, paths, folder);
        // The menu acts on the active panel, so the panel the person points at becomes it.
        panel.FolderAreaMenuRequested += (target, position) =>
        {
            panel.FocusListing();
            _commander.Activate(_commander.SideOf(tab));
            FolderAreaMenuRequested?.Invoke(target, position);
        };
        PanelsGrid.Children.Add(panel);
        return panel;
    }

    private void OnPanelChanged(object? sender, PropertyChangedEventArgs args)
    {
        var active = _commander.Tab(_commander.ActiveSide);
        if (ReferenceEquals(sender, active) && args.PropertyName == nameof(Tab.Path))
            WorkingFolder.Text = active.Path;
    }

    private void OnListKey(object? sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Tab || HasModifiers())
            return;

        var other = ReferenceEquals(sender, _first) ? _second : _first;
        args.Handled = other.FocusListing();
    }

    private static bool HasModifiers() => IsDown(VirtualKey.Shift) || IsDown(VirtualKey.Control) || IsDown(VirtualKey.Menu);

    private static bool IsDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private void ShowActive()
    {
        var active = ActivePanel;
        _first.ShowActive(ReferenceEquals(active, _first));
        _second.ShowActive(ReferenceEquals(active, _second));
        WorkingFolder.Text = _commander.ActiveTab.Path;
    }

    private void OnDividerKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is not (VirtualKey.Left or VirtualKey.Right))
            return;

        MoveDivider(args.Key == VirtualKey.Left ? -16 : 16);
        args.Handled = true;
    }

    private void MoveDivider(double change)
    {
        var width = LeftWidth.ActualWidth + RightWidth.ActualWidth;
        if (width > 0)
            SetSplitter(_splitter + change / width);
    }

    private void SetSplitter(double value)
    {
        _splitter = Math.Clamp(value, 0.25, 0.75);
        LeftWidth.Width = new GridLength(_splitter, GridUnitType.Star);
        RightWidth.Width = new GridLength(1 - _splitter, GridUnitType.Star);
    }
}
