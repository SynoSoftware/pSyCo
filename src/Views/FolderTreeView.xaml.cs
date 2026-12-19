using System.ComponentModel;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Syno.SyCo.Commands;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;
using Syno.TableView;
using Windows.System;
using Windows.UI.Core;

namespace Syno.SyCo.Views;

/// <summary>
/// A folder tree. In the folder tree dialog, a filter box has the keyboard at start, above one status line and the
/// tree, and a typed character goes to the filter box. In place of a panel, the tree fills its place alone. Arrow keys
/// move in the tree as WinUI gives them.
/// </summary>
public sealed partial class FolderTreeView : UserControl
{
    // The dialog's tree stays; the separate tree's changes with the drive.
    private FolderTree? _tree;
    private readonly SeparateTree? _separate;

    internal FolderTreeView(FolderTree tree)
    {
        InitializeComponent();
        AttachTree();
        SubscribeText();
        Show(tree);
        Tree.AddHandler(CharacterReceivedEvent,
            new Windows.Foundation.TypedEventHandler<UIElement, CharacterReceivedRoutedEventArgs>(OnTreeCharacter), true);
        Filter.TextChanged += (_, _) => _ = Work.ObserveAsync(tree.FilterAsync(Filter.Text));
        Filter.PreviewKeyDown += OnFilterKey;
    }

    /// <summary>
    /// The separate tree in place of a panel. It has no filter: a filter would narrow the tree that leads the panel,
    /// and the panel would read each folder it selects.
    /// </summary>
    internal FolderTreeView(SeparateTree separate)
    {
        _separate = separate;
        InitializeComponent();
        AttachTree();
        SubscribeText();
        Filter.Visibility = Visibility.Collapsed;
        Body.RowSpacing = 0;
        TreeRow.Height = new GridLength(1, GridUnitType.Star);
        Show(separate.Tree);
        separate.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SeparateTree.Tree))
                Show(separate.Tree);
            else if (args.PropertyName == nameof(SeparateTree.Selected) && separate.Selected is { } node)
                _ = Work.ObserveAsync(SelectAsync(node, keepsKeyboard: true));
        };
        SelectionChanged += () =>
        {
            if (SelectedNode is { } node)
                separate.Choose(node, rest: true);
        };
        Chosen += _ =>
        {
            if (SelectedNode is { } node)
                separate.Choose(node, rest: false);
        };
        // The menu acts on the folder pointed at, which keeps the selection, as File Explorer's folder pane does.
        Tree.ItemContextRequested += (_, args) => MenuRequested?.Invoke(args.Target, args.Position, (FolderNode)args.Item);
    }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    // The language the tree's text is in, so loading again rewords it only after a change of language.
    private string _language = Strings.Language;

    private void SubscribeText()
    {
        ApplyText();
        Loaded += (sender, args) =>
        {
            Strings.Changed += ApplyText;
            if (_language != Strings.Language)
                ApplyText();
        };
        Unloaded += (sender, args) => Strings.Changed -= ApplyText;
    }

    /// <summary>The folders' tooltips and the filter's status line follow the language; no folder is read again.</summary>
    private void ApplyText()
    {
        _language = Strings.Language;
        NameColumn.DisplayName = Strings.Get("folder_tree", "folders");
        Tree.Strings = Strings.Table;
        _tree?.RefreshText();
    }

    /// <summary>The folder the person chose with Enter or a double click.</summary>
    internal event Action<string>? Chosen;

    internal event Action? SelectionChanged;

    internal string? SelectedPath => SelectedNode?.Path;

    private FolderNode? SelectedNode => Tree.Selection.Items is [FolderNode node] ? node : null;

    public static string GlyphFor(bool isRoot, string? reason) =>
        reason is not null ? Segoe.TriangleAlert : isRoot ? Segoe.HardDrive : Segoe.Folder;

    // The keyboard was sent to the tree before it listed the folder to select, so that folder takes it. The rows that
    // arrive until then replace the focused one, and WinUI gives the keyboard to another control of the window.
    private bool _awaitsKeyboard;

    /// <summary>Puts the keyboard in the tree, on the folder it selects next while it still looks for it.</summary>
    internal void FocusTree() => _awaitsKeyboard = !Tree.FocusRows(FocusState.Keyboard) || _separate is { IsRevealing: true };

    /// <summary>Files dropped on a folder of the tree go into it. A drag that rests on a closed folder opens it.</summary>
    internal void AcceptDrops(Action<Syno.Files.FileOperationKind, IReadOnlyList<string>, string> drop) =>
        FolderDropTarget.Attach(Tree, Tree, DropHighlight, DropAt, drop, scrolls: true,
            rest: element =>
            {
                if (element is Syno.TableView.Body.Row { Item: FolderNode node })
                    _tree?.Open(node);
            });

    private DropPoint DropAt(DependencyObject? source) =>
        VisualTree.Ancestor<Syno.TableView.Body.Row>(source, Tree) is { Item: FolderNode node } row ? new(node.Path, row) : default;

    /// <summary>Opens the folders on the way to <paramref name="folder"/> and selects it.</summary>
    internal async Task ShowAsync(string folder)
    {
        if (_tree is not { } tree)
            return;
        var node = await tree.ExpandToAsync(folder);
        // A filter typed meanwhile shows other nodes, and selects its own first match.
        if (tree.Shown is [var top] && ReferenceEquals(top, tree.Root))
            await SelectAsync(node, keepsKeyboard: false);
    }

    private void AttachTree()
    {
        Tree.Schema<FolderNode>().Key(node => node.Path).Hierarchy(NameColumn, node => node.Children, node => node.IsExpanded,
            (node, expanded) => _tree?.SetExpanded(node, expanded), node => node.HasUnreadChildren);
        Tree.Placeholder = Placeholder.Loading;
        Tree.SelectionChanged += (_, _) => SelectionChanged?.Invoke();
        Tree.ItemInvoked += (_, _) =>
        {
            // Enter with Ctrl or Shift is a command's key, and the dialog's own Ctrl+Enter.
            if (!IsDown(VirtualKey.Control) && !IsDown(VirtualKey.Shift))
                Choose();
        };
    }

    private void Show(FolderTree? tree)
    {
        if (_tree is { } previous)
        {
            previous.PropertyChanged -= OnTreeChanged;
            previous.Changed -= OnFolderChanged;
        }
        _tree = tree;
        if (tree is not null)
        {
            tree.PropertyChanged += OnTreeChanged;
            tree.Changed += OnFolderChanged;
        }
        Tree.ItemsSource = tree?.Shown;
    }

    // The table reads only this folder again, so a folder with 25,000 subfolders opens at once.
    private void OnFolderChanged(FolderNode folder) => Tree.RefreshView([folder]);

    // The folder asked for last; a wait for an earlier one ends without selecting it.
    private FolderNode? _revealing;

    /// <param name="keepsKeyboard">
    /// The selected folder's row takes the keyboard when the tree had it, or when nothing has it because the focused row
    /// left the tree, as after a Delete of its folder. The separate tree asks this; the dialog's filter box keeps the
    /// keyboard while the person types.
    /// </param>
    private async Task SelectAsync(FolderNode node, bool keepsKeyboard)
    {
        _revealing = node;
        // The folders opened on the way show only in the table's next view.
        await Tree.ViewReady;
        if (!ReferenceEquals(_revealing, node))
            return;
        Tree.Selection = new([node], node);
        // A tree just shown gets its height only with this layout, and the scroll needs it.
        Tree.UpdateLayout();
        Tree.ScrollIntoView(node);
        // The first layout of the table gives its header room after this, which can cut the last row.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (ReferenceEquals(_revealing, node) && ReferenceEquals(SelectedNode, node))
                Tree.ScrollIntoView(node);
        });
        if (!keepsKeyboard || XamlRoot is not { } root)
            return;
        var focused = FocusManager.GetFocusedElement(root) as DependencyObject;
        if (_awaitsKeyboard || focused is null || VisualTree.IsWithin(focused, this))
            FocusTree();
    }

    /// <summary>
    /// The target of a key's command: null while the keyboard is outside the tree; while it is inside, the folder of the
    /// focused row, else the selected folder, else <see cref="CommandTarget.NoFolder"/>. So a key pressed in the tree
    /// never acts on the panel's selection.
    /// </summary>
    internal CommandTarget? KeyTarget(DependencyObject? focused) =>
        !VisualTree.IsWithin(focused, this) ? null
            : (NodeAt(focused) ?? SelectedNode) is { } node ? new(node.Path) : CommandTarget.NoFolder;

    private void OnTreeChanged(object? sender, PropertyChangedEventArgs args)
    {
        var tree = (FolderTree)sender!;
        if (args.PropertyName == nameof(FolderTree.Shown))
            Tree.ItemsSource = tree.Shown;
        else if (args.PropertyName == nameof(FolderTree.Status))
        {
            Status.Text = tree.Status ?? string.Empty;
            Status.Visibility = tree.Status is null ? Visibility.Collapsed : Visibility.Visible;
        }
        else if (args.PropertyName == nameof(FolderTree.FirstMatch) && tree.FirstMatch is { } match)
            _ = Work.ObserveAsync(SelectAsync(match, keepsKeyboard: false));
    }

    private void Choose()
    {
        if (SelectedPath is { } path)
            Chosen?.Invoke(path);
    }

    /// <summary>A folder of the separate tree asks for its menu: a right click, Shift+F10 or the Menu key on it.</summary>
    internal event Action<FrameworkElement, Windows.Foundation.Point?, FolderNode>? MenuRequested;

    /// <summary>The folder of the tree that <paramref name="element"/>, such as the keyboard focus, lies in; null outside the tree.</summary>
    internal FolderNode? NodeAt(DependencyObject? element) =>
        VisualTree.Ancestor<ListViewItem>(element, Tree) is null ? null : Tree.Selection.Current as FolderNode;

    /// <summary>Selects the folder and shows it in the panel at once, as Enter does.</summary>
    internal void Open(FolderNode node)
    {
        Tree.Selection = new([node], node);
        Choose();
    }

    private static bool IsDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private void OnTreeCharacter(UIElement sender, CharacterReceivedRoutedEventArgs args)
    {
        // Space expands a folder in the tree until a filter has begun.
        if (char.IsControl(args.Character) || args.Character == ' ' && Filter.Text.Length == 0)
            return;
        args.Handled = true;
        Filter.Text += args.Character;
        Filter.Select(Filter.Text.Length, 0);
        Filter.Focus(FocusState.Keyboard);
    }

    private void OnFilterKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Down || _tree is not { Shown.Count: > 0 } tree)
            return;
        args.Handled = true;
        if (SelectedNode is null)
            Tree.Selection = new([tree.Shown[0]], tree.Shown[0]);
        Tree.FocusRows(FocusState.Keyboard);
    }
}
