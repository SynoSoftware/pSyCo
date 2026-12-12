using System.ComponentModel;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Syno.SyCo.Commands;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.DataTransfer.DragDrop;
using Windows.System;
using Windows.UI.Core;

namespace Syno.SyCo.Views;

public sealed partial class CommanderPage : UserControl
{
    private static readonly Side[] Sides = [Side.Left, Side.Right];
    private readonly Commander _commander;
    private readonly CommandLine _commandLine;
    // A tab's panel is created when the tab first shows, and it keeps its scroll and focus while the tab is hidden.
    private readonly Dictionary<Tab, FolderPanel> _panels = [];
    private readonly Inspector _inspector = new(listsMarkedNames: true);
    private readonly QuickViewPane _quickView;
    private readonly SeparateTree _separateTree;
    private readonly FolderTreeView _treeView;
    private bool _isShowingTabs;
    // The tab a person drags out of a strip. While it is set, each side shows its strip, so the other side has a place
    // to drop the tab even when it has one tab.
    private Tab? _draggedTab;
    private double _splitter;
    private double _dragStart;
    private bool _isComposing;

    internal CommanderPage(Commander commander, CommandLine commandLine, double splitter, Syno.Files.Folders folders)
    {
        InitializeComponent();
        _commander = commander;
        _commandLine = commandLine;
        _quickView = new QuickViewPane(_inspector) { Visibility = Visibility.Collapsed };
        Grid.SetRowSpan(_quickView, 2);
        _quickView.PreviewKeyDown += OnCoverKey;
        PanelsGrid.Children.Add(_quickView);
        _separateTree = new SeparateTree(folders, () => commander.ShowHiddenFiles);
        _treeView = new FolderTreeView(_separateTree);
        _treeView.PreviewKeyDown += OnCoverKey;
        // Enter shows the folder in the active panel at once and gives the panel the keyboard.
        _treeView.Chosen += _ => FocusActivePanel();
        _treeView.AcceptDrops((kind, paths, folder) => FilesDropped?.Invoke(kind, paths, folder));
        _treeView.MenuRequested += (item, position, node) =>
            TreeMenuRequested?.Invoke(item, position, new CommandTarget(node.Path), () => _treeView.Open(node));
        TreePane.Child = _treeView;
        foreach (var side in Sides)
        {
            foreach (var tab in commander.Tabs(side).All)
                tab.PropertyChanged += OnTabChanged;
        }
        _commander.TabOpened += (_, tab) => tab.PropertyChanged += OnTabChanged;
        _commander.TabsChanged += (_, _) => ShowTabs();
        _commander.PropertyChanged += (_, args) =>
        {
            // A cover replaces the side that is not active, so a switch of sides moves it.
            if (args.PropertyName == nameof(Commander.Cover) ||
                args.PropertyName == nameof(Commander.ActiveSide) && _commander.Cover != PanelCover.None)
                ShowTabs();
            else if (args.PropertyName == nameof(Commander.ActiveSide))
                ShowActive();
        };
        AttachStrip(LeftTabs, Side.Left);
        AttachStrip(RightTabs, Side.Right);
        ShowTabs();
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

        Loaded += (sender, args) =>
        {
            Strings.Changed += ApplyText;
            ApplyText();
        };
        Unloaded += (sender, args) => Strings.Changed -= ApplyText;
        ApplyText();
    }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    /// <summary>Sets the text that code builds in the current language; no folder is read and the focus stays.</summary>
    private void ApplyText()
    {
        AutomationProperties.SetName(_quickView, Strings.Caption(CommandId.QuickView));
        AutomationProperties.SetName(_treeView, Strings.Caption(CommandId.FolderTree));
        foreach (var item in LeftTabs.TabItems.Concat(RightTabs.TabItems).OfType<TabViewItem>())
        {
            if (item.Tag is Tab tab)
                ShowItem(item, tab);
        }
        ShowCommandLineMessage();
    }

    /// <summary>A row of either panel asks for its menu. The window owns the commands, so it builds the menu.</summary>
    internal event Action<FrameworkElement, Windows.Foundation.Point?>? EntryMenuRequested;

    /// <summary>The empty area of either panel's listing asks for the folder's menu.</summary>
    internal event Action<FrameworkElement, Windows.Foundation.Point?>? FolderAreaMenuRequested;

    /// <summary>A folder tab asks for its menu. The tab is shown and its side active, so the tab commands act on it.</summary>
    internal event Action<FrameworkElement, Windows.Foundation.Point?>? TabMenuRequested;

    /// <summary>Files dropped on either panel are to be copied or moved into the folder.</summary>
    internal event Action<Syno.Files.FileOperationKind, IReadOnlyList<string>, string>? FilesDropped;

    /// <summary>
    /// A folder of the folder tree asks for its menu. The window builds it with the folder as the commands' target; the
    /// action shows the folder in the panel, as Enter in the tree does.
    /// </summary>
    internal event Action<FrameworkElement, Windows.Foundation.Point?, CommandTarget, Action>? TreeMenuRequested;

    /// <summary>The folder tree beside the active panel, which also renames and creates its folders.</summary>
    internal SeparateTree SeparateTree => _separateTree;

    /// <summary>
    /// The target of a key's command while the folder tree has the keyboard, possibly <see cref="CommandTarget.NoFolder"/>;
    /// null while the keyboard is elsewhere, so the command acts on the active panel.
    /// </summary>
    internal CommandTarget? TreeTarget(DependencyObject? focused) =>
        _commander.Cover == PanelCover.FolderTree ? _treeView.KeyTarget(focused) : null;

    internal void FocusActivePanel() => ActivePanel.FocusListing();

    internal Task LoadFoldersAsync() => Task.WhenAll(PanelAt(Side.Left).LoadAsync(), PanelAt(Side.Right).LoadAsync());

    internal void CancelFolderReads()
    {
        _commandLine.Close();
        SetShown(false);
        _commander.Close();
    }

    internal void SetShown(bool shown)
    {
        _commander.SetShown(shown);
        ShowTabs();
    }

    internal double Splitter => _splitter;

    internal void ShowFolderMenu(Side side, FolderMenu menu)
    {
        // Activating first shows a panel that Quick View covered, so the menu opens on it.
        _commander.Activate(side);
        var panel = PanelAt(side);
        panel.FocusListing();
        panel.ShowLocations(menu, _commander);
    }

    internal void EditPath(Side side) => PanelAt(side).EditPath();

    internal void FocusPathBar(Side side)
    {
        // Activating first shows a panel that Quick View covered.
        _commander.Activate(side);
        PanelAt(side).FocusPathBar();
    }

    private FolderPanel ActivePanel => PanelAt(_commander.ActiveSide);

    private FolderPanel PanelAt(Side side) => PanelFor(_commander.Tab(side));

    private TabView StripAt(Side side) => side == Side.Left ? LeftTabs : RightTabs;

    /// <summary>
    /// Shows the tab each side shows, with its strip when the side has more than one tab, and hides the other tabs'
    /// panels. Quick View or the folder tree takes the place of the covered side's panel and strip, and follows the
    /// active panel while the page shows. A panel that held the keyboard focus hands it to the active panel before it
    /// hides, and so does the panel that is no longer active.
    /// </summary>
    private void ShowTabs()
    {
        var focused = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as DependencyObject : null;
        var losesFocus = false;
        var coveredHeldFocus = false;
        var cover = _commander.Cover;
        var covered = _commander.CoveredSide;
        foreach (var side in Sides)
        {
            var tabs = _commander.Tabs(side);
            var isCovered = side == covered;
            var hasStrip = (tabs.All.Length > 1 || _draggedTab is not null) && !isCovered;
            var panel = PanelFor(tabs.Active);
            Grid.SetColumn(panel, side == Side.Left ? 0 : 2);
            Grid.SetRow(panel, hasStrip ? 1 : 0);
            Grid.SetRowSpan(panel, hasStrip ? 1 : 2);
            panel.SetSide(side);
            // Ctrl+F8 switches sides without the keyboard, so the keyboard can be in the panel that is no longer active.
            var holdsFocus = side != _commander.ActiveSide && Holds(panel);
            coveredHeldFocus |= isCovered && holdsFocus;
            losesFocus |= holdsFocus;
            panel.Visibility = isCovered ? Visibility.Collapsed : Visibility.Visible;
            panel.SetShown(_commander.IsShown && !isCovered);
            var strip = StripAt(side);
            losesFocus |= !hasStrip && Holds(strip);
            ShowStrip(strip, tabs, hasStrip);
        }

        losesFocus |= cover != PanelCover.QuickView && Holds(_quickView) || cover != PanelCover.FolderTree && Holds(TreePane);
        ShowCover(_quickView, PanelCover.QuickView);
        ShowCover(TreePane, PanelCover.FolderTree);
        var followed = _commander.IsShown ? _commander.ActiveTab : null;
        _inspector.Follow(cover == PanelCover.QuickView ? followed : null);
        _separateTree.Follow(cover == PanelCover.FolderTree ? followed : null);

        var hidden = _panels.Where(pair => !ReferenceEquals(pair.Key, _commander.Tabs(_commander.SideOf(pair.Key)).Active))
            .ToArray();
        losesFocus |= hidden.Any(pair => Holds(pair.Value));
        // The panel that had the keyboard became the tree, as Total Commander's Ctrl+F8 does, so the keyboard stays there.
        if (coveredHeldFocus && cover == PanelCover.FolderTree)
            FocusTree();
        else if (losesFocus)
            FocusShownPanel();
        foreach (var (tab, panel) in hidden)
        {
            panel.SetShown(false);
            panel.Visibility = Visibility.Collapsed;
            if (!_commander.Tabs(_commander.SideOf(tab)).All.Contains(tab))
            {
                PanelsGrid.Children.Remove(panel);
                _panels.Remove(tab);
            }
        }
        ShowActive();

        bool Holds(UIElement area) => focused is not null && IsWithin(focused, area);

        void ShowCover(FrameworkElement pane, PanelCover kind)
        {
            if (cover == kind && covered is { } side)
                Grid.SetColumn(pane, side == Side.Left ? 0 : 2);
            pane.Visibility = cover == kind ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>Puts the keyboard in the folder tree, after its next layout when it has just shown.</summary>
    private void FocusTree()
    {
        if (!_treeView.FocusTree())
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_commander.Cover == PanelCover.FolderTree)
                    _treeView.FocusTree();
            });
        }
    }

    /// <summary>A panel shown for the first time takes the focus once it is loaded.</summary>
    private void FocusShownPanel()
    {
        var panel = ActivePanel;
        if (panel.FocusListing())
            return;
        panel.Loaded += FocusWhenLoaded;

        void FocusWhenLoaded(object sender, RoutedEventArgs args)
        {
            panel.Loaded -= FocusWhenLoaded;
            if (ReferenceEquals(panel, ActivePanel))
                panel.FocusListing();
        }
    }

    private void ShowStrip(TabView strip, PanelTabs tabs, bool isVisible)
    {
        _isShowingTabs = true;
        try
        {
            if (!strip.TabItems.Select(item => ((TabViewItem)item).Tag).SequenceEqual(tabs.All))
            {
                strip.TabItems.Clear();
                foreach (var tab in tabs.All)
                    strip.TabItems.Add(StripItem(tab));
            }
            strip.SelectedItem = strip.TabItems.First(item => ReferenceEquals(((TabViewItem)item).Tag, tabs.Active));
            strip.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _isShowingTabs = false;
        }
    }

    private TabViewItem StripItem(Tab tab)
    {
        var item = new TabViewItem { Tag = tab };
        ShowItem(item, tab);
        item.ContextRequested += (_, args) =>
        {
            args.Handled = true;
            var side = _commander.SideOf(tab);
            _commander.ShowTab(tab);
            PanelAt(side).FocusListing();
            _commander.Activate(side);
            TabMenuRequested?.Invoke(item, args.TryGetPosition(item, out var point) ? point : null);
        };
        return item;
    }

    /// <summary>
    /// A locked tab shows its lock's glyph before its name and has no close button, because it does not close. The
    /// tooltip of a tab locked with folder changes allowed names the folder it returns to, as Total Commander shows both.
    /// </summary>
    private static void ShowItem(TabViewItem item, Tab tab)
    {
        item.Header = Title(tab);
        item.IsClosable = !tab.IsLocked;
        item.IconSource = LockGlyph(tab) is { } glyph ? new FontIconSource { Glyph = glyph } : null;
        ToolTipService.SetToolTip(item, tab.Lock switch
        {
            TabLock.Locked => Strings.Format("tabs", "locked_tip", tab.Path),
            TabLock.FolderChangesAllowed when tab.LockedFolder is { } folder &&
                !string.Equals(folder, tab.Path, StringComparison.OrdinalIgnoreCase) =>
                Strings.Format("tabs", "returns_away_tip", tab.Path, folder),
            TabLock.FolderChangesAllowed => Strings.Format("tabs", "returns_tip", tab.Path),
            _ => tab.Path,
        });
    }

    /// <summary>A lock for a tab that keeps its folder; a pin for a tab that returns to its folder.</summary>
    private static string? LockGlyph(Tab tab) => tab.Lock switch
    {
        TabLock.Locked => Segoe.Lock,
        TabLock.FolderChangesAllowed => Segoe.Pin,
        _ => null,
    };

    /// <summary>The name a tab shows: the one the person gave it, or its folder's name.</summary>
    private static string Title(Tab tab) => tab.Name ?? FolderName(tab.Path);

    private static string FolderName(string path) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path;

    /// <summary>
    /// Shows the tabs of both sides as a menu, left side first, as Total Commander's Ctrl+Shift+A does; the shown tab
    /// of each side is checked. Choosing a tab shows it and makes its side active.
    /// </summary>
    internal void ShowTabList()
    {
        var menu = new MenuFlyout();
        foreach (var side in Sides)
        {
            var tabs = _commander.Tabs(side);
            if (side == Side.Right)
                menu.Items.Add(new MenuFlyoutSeparator());
            foreach (var tab in tabs.All)
            {
                var item = new RadioMenuFlyoutItem
                {
                    Text = Title(tab),
                    GroupName = side.ToString(),
                    IsChecked = ReferenceEquals(tab, tabs.Active),
                    Icon = LockGlyph(tab) is { } glyph ? new FontIcon { Glyph = glyph } : null,
                };
                ToolTipService.SetToolTip(item, tab.Path);
                item.Click += (_, _) =>
                {
                    // The tab may have closed, or Swap may have moved it, while the menu was open.
                    var tabSide = _commander.SideOf(tab);
                    if (!_commander.Tabs(tabSide).All.Contains(tab))
                        return;
                    _commander.ShowTab(tab);
                    _commander.Activate(tabSide);
                    if (!PanelAt(tabSide).FocusListing())
                        FocusShownPanel();
                };
                menu.Items.Add(item);
            }
        }
        menu.ShowAt(ActivePanel, new FlyoutShowOptions { Position = new Windows.Foundation.Point(24, 24) });
    }

    /// <summary>A strip stays with its side, so after Swap it shows the tabs that moved to that side.</summary>
    private void AttachStrip(TabView strip, Side side)
    {
        strip.SelectionChanged += (_, _) =>
        {
            if (!_isShowingTabs && strip.SelectedItem is TabViewItem { Tag: Tab tab })
                _commander.ShowTab(tab);
        };
        strip.TabCloseRequested += (_, args) =>
        {
            if (args.Tab.Tag is Tab tab)
                _commander.CloseTab(tab);
        };
        // A drag in the strip removes the tab and inserts it at its new place; the order is the commander's, so the
        // strip reports the move after the drag has finished changing its items.
        strip.TabItemsChanged += (_, args) =>
        {
            if (_isShowingTabs || args.CollectionChange != Windows.Foundation.Collections.CollectionChange.ItemInserted ||
                strip.TabItems[(int)args.Index] is not TabViewItem { Tag: Tab tab } item)
                return;
            DispatcherQueue.TryEnqueue(() =>
            {
                var index = strip.TabItems.IndexOf(item);
                if (index >= 0 && _commander.Tabs(side).All.Contains(tab))
                    _commander.MoveTab(tab, index);
            });
        };
        strip.GotFocus += (_, _) => _commander.Activate(side);
        // A tab dropped on the other side's strip moves there, or with Ctrl a copy opens there, through the commander's
        // Move and Copy tab to other panel. A drop in the tab's own strip is the reorder above.
        strip.TabDragStarting += (_, args) =>
        {
            if (args.Tab.Tag is not Tab tab)
                return;
            _draggedTab = tab;
            args.Data.RequestedOperation = DataPackageOperation.Move | DataPackageOperation.Copy;
            ShowTabs();
        };
        strip.TabDragCompleted += (_, _) =>
        {
            _draggedTab = null;
            ShowTabs();
        };
        strip.TabStripDragOver += (_, args) =>
        {
            if (DraggedFromOtherSide(side) is not null)
                args.AcceptedOperation = args.Modifiers.HasFlag(DragDropModifiers.Control)
                    ? DataPackageOperation.Copy : DataPackageOperation.Move;
        };
        strip.TabStripDrop += (_, args) =>
        {
            if (DraggedFromOtherSide(side) is not { } tab)
                return;
            var index = DropIndex(strip, args);
            var copies = args.Modifiers.HasFlag(DragDropModifiers.Control);
            args.Handled = true;
            // The source strip still holds the dragged item until its drag completes, so the tabs change after it.
            DispatcherQueue.TryEnqueue(() =>
            {
                var from = _commander.SideOf(tab);
                if (from == side || !_commander.Tabs(from).All.Contains(tab))
                    return;
                if (copies)
                {
                    _commander.CopyTabToOtherSide(tab, index);
                    return;
                }
                _commander.MoveTabToOtherSide(tab, index);
                if (!PanelAt(side).FocusListing())
                    FocusShownPanel();
            });
        };
        // A click on a tab leaves the keyboard in its listing, as a click on the panel does.
        strip.AddHandler(UIElement.TappedEvent, new TappedEventHandler((_, _) =>
        {
            _commander.Activate(side);
            if (!PanelAt(side).FocusListing())
                FocusShownPanel();
        }), true);
        // Files dropped on a tab go into its folder. A file drag that rests on a tab shows it, as Total Commander and
        // browsers do, so the drag can go on to a folder of its listing.
        FolderDropTarget.Attach(strip, strip, side == Side.Left ? LeftTabsDropHighlight : RightTabsDropHighlight,
            source => TabDropAt(source, strip), (kind, paths, folder) => FilesDropped?.Invoke(kind, paths, folder),
            rest: element => _commander.ShowTab((Tab)((TabViewItem)element).Tag),
            isOwnDrag: () => _draggedTab is not null);
    }

    /// <summary>A tab that shows results or an archive, or has not read its folder, takes no drop.</summary>
    private static DropPoint TabDropAt(DependencyObject? source, TabView strip) =>
        VisualTree.Ancestor<TabViewItem>(source, strip) is { Tag: Tab tab } item
            ? new(tab.HasFolder && tab.Search is null && tab.Archive is null ? tab.Path : null, item)
            : default;

    private Tab? DraggedFromOtherSide(Side side) =>
        _draggedTab is { } tab && _commander.SideOf(tab) != side ? tab : null;

    /// <summary>The place before the first tab of the strip whose middle lies right of the pointer, or after the last tab.</summary>
    private static int DropIndex(TabView strip, DragEventArgs args)
    {
        for (var index = 0; index < strip.TabItems.Count; index++)
        {
            if (strip.TabItems[index] is TabViewItem item && args.GetPosition(item).X < item.ActualWidth / 2)
                return index;
        }
        return strip.TabItems.Count;
    }

    private void OnTabChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(Tab.Path) or nameof(Tab.Name) or nameof(Tab.Lock)) || sender is not Tab tab)
            return;
        if (ReferenceEquals(tab, _commander.ActiveTab))
            WorkingFolder.Text = tab.Path;
        foreach (var item in LeftTabs.TabItems.Concat(RightTabs.TabItems).OfType<TabViewItem>())
        {
            if (ReferenceEquals(item.Tag, tab))
                ShowItem(item, tab);
        }
    }

    private void OnCommandLineChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(_commandLine.Draft) && CommandLine.Text != _commandLine.Draft)
        {
            CommandLine.Text = _commandLine.Draft;
            CommandLine.Select(CommandLine.Text.Length, 0);
        }
        else if (args.PropertyName == nameof(_commandLine.Message))
            ShowCommandLineMessage();
    }

    private void ShowCommandLineMessage()
    {
        var message = _commandLine.Message;
        CommandLineMessage.Text = message ?? string.Empty;
        CommandLineMessage.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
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

    private FolderPanel PanelFor(Tab tab)
    {
        if (_panels.TryGetValue(tab, out var existing))
            return existing;

        var panel = new FolderPanel(tab) { Visibility = Visibility.Collapsed };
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
        _panels.Add(tab, panel);
        return panel;
    }

    private void OnListKey(object? sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Tab || HasModifiers() || sender is not FolderPanel panel)
            return;

        var other = _commander.SideOf(panel.Tab) == Side.Left ? Side.Right : Side.Left;
        if (other == _commander.CoveredSide)
        {
            // As in Total Commander, Tab moves into Quick View, where the keys scroll the page, or into the tree; the
            // active panel stays.
            if (_commander.Cover == PanelCover.QuickView)
                _quickView.FocusContent();
            else
                FocusTree();
            args.Handled = true;
            return;
        }
        args.Handled = PanelAt(other).FocusListing();
    }

    /// <summary>In Quick View or the tree, Tab returns to the active panel; Esc closes the cover and the panel returns.</summary>
    private void OnCoverKey(object sender, KeyRoutedEventArgs args)
    {
        if (HasModifiers() || args.Key is not (VirtualKey.Tab or VirtualKey.Escape))
            return;
        if (args.Key == VirtualKey.Escape)
            _commander.CloseCover();
        args.Handled = true;
        FocusActivePanel();
    }

    private static bool HasModifiers() => IsDown(VirtualKey.Shift) || IsDown(VirtualKey.Control) || IsDown(VirtualKey.Menu);

    private static bool IsDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private static bool IsWithin(DependencyObject element, UIElement area)
    {
        for (DependencyObject? node = element; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, area))
                return true;
        }
        return false;
    }

    private void ShowActive()
    {
        var active = ActivePanel;
        foreach (var side in Sides)
        {
            var panel = PanelAt(side);
            panel.ShowActive(ReferenceEquals(panel, active));
        }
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
