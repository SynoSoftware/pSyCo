using System.ComponentModel;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Syno.SyCo.Commands;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;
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
        tree.PropertyChanged += OnTreeChanged;
    }

    /// <summary>
    /// The separate tree in place of a panel. It has no filter: a filter would narrow the tree that leads the panel,
    /// and the panel would read each folder it selects.
    /// </summary>
    internal FolderTreeView(SeparateTree separate)
    {
        InitializeComponent();
        AttachTree();
        SubscribeText();
        Filter.Visibility = Visibility.Collapsed;
        Body.Width = double.NaN;
        Body.RowSpacing = 0;
        TreeRow.Height = new GridLength(1, GridUnitType.Star);
        Show(separate.Tree);
        separate.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SeparateTree.Tree))
                Show(separate.Tree);
            else if (args.PropertyName == nameof(SeparateTree.Selected) && separate.Selected is { } node)
                Select(node, keepsKeyboard: true);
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
        Tree.ContextRequested += OnContextRequested;
    }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    // The language the tree's text is in, so loading again rewords it only after a change of language.
    private string _language = Strings.Language;

    private void SubscribeText()
    {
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
        _tree?.RefreshText();
    }

    /// <summary>The folder the person chose with Enter or a double click.</summary>
    internal event Action<string>? Chosen;

    internal event Action? SelectionChanged;

    internal string? SelectedPath => SelectedNode?.Path;

    private FolderNode? SelectedNode => Tree.SelectedItem as FolderNode;

    public static string GlyphFor(bool isRoot, string? reason) =>
        reason is not null ? Segoe.TriangleAlert : isRoot ? Segoe.HardDrive : Segoe.Folder;

    /// <summary>Puts the keyboard in the tree; false when it cannot take it yet.</summary>
    internal bool FocusTree() => Tree.Focus(FocusState.Keyboard);

    /// <summary>Files dropped on a folder of the tree go into it. A drag that rests on a closed folder opens it.</summary>
    internal void AcceptDrops(Action<Syno.Files.FileOperationKind, IReadOnlyList<string>, string> drop) =>
        FolderDropTarget.Attach(Tree, Tree, DropHighlight, DropAt, drop, scrolls: true,
            rest: element => ((TreeViewItem)element).IsExpanded = true);

    private DropPoint DropAt(DependencyObject? source) =>
        VisualTree.Ancestor<TreeViewItem>(source, Tree) is { } item && Tree.ItemFromContainer(item) is FolderNode node
            ? new(node.Path, item)
            : default;

    /// <summary>Opens the folders on the way to <paramref name="folder"/> and selects it.</summary>
    internal async Task ShowAsync(string folder)
    {
        if (_tree is not { } tree)
            return;
        var node = await tree.ExpandToAsync(folder);
        // A filter typed meanwhile shows other nodes, and selects its own first match.
        if (tree.Shown is [var top] && ReferenceEquals(top, tree.Root))
            Select(node);
    }

    private void AttachTree()
    {
        Tree.Expanding += (sender, args) =>
        {
            if (args.Item is FolderNode node && _tree is { } tree)
                _ = Work.ObserveAsync(tree.LoadAsync(node));
        };
        Tree.SelectionChanged += (_, _) => SelectionChanged?.Invoke();
        Tree.DoubleTapped += (_, _) => Choose();
        Tree.PreviewKeyDown += OnTreeKey;
    }

    private void Show(FolderTree? tree)
    {
        _tree = tree;
        Tree.ItemsSource = tree?.Shown;
    }

    /// <param name="keepsKeyboard">
    /// The selected folder's row takes the keyboard when the tree had it, or when nothing has it because the focused row
    /// left the tree, as after a Delete of its folder. The separate tree asks this; the dialog's filter box keeps the
    /// keyboard while the person types.
    /// </param>
    private void Select(FolderNode node, bool keepsKeyboard = false)
    {
        Tree.SelectedItem = node;
        // The node's row exists only after the tree's next layout.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (Tree.ContainerFromItem(node) is not Control row)
                return;
            row.StartBringIntoView();
            if (!keepsKeyboard || XamlRoot is not { } root)
                return;
            var focused = FocusManager.GetFocusedElement(root) as DependencyObject;
            if (focused is null || Holds(focused))
                row.Focus(FocusState.Keyboard);
        });
    }

    private bool Holds(DependencyObject? element)
    {
        for (var node = element; node is not null; node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, this))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The target of a key's command: null while the keyboard is outside the tree; while it is inside, the folder of the
    /// focused row, else the selected folder, else <see cref="CommandTarget.NoFolder"/>. So a key pressed in the tree
    /// never acts on the panel's selection.
    /// </summary>
    internal CommandTarget? KeyTarget(DependencyObject? focused) =>
        !Holds(focused) ? null
            : (NodeAt(focused) ?? SelectedNode) is { } node ? new(node.Path) : CommandTarget.NoFolder;

    private void OnTreeChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is not FolderTree tree)
            return;
        if (args.PropertyName == nameof(FolderTree.Status))
        {
            Status.Text = tree.Status ?? string.Empty;
            Status.Visibility = tree.Status is null ? Visibility.Collapsed : Visibility.Visible;
        }
        else if (args.PropertyName == nameof(FolderTree.FirstMatch) && tree.FirstMatch is { } match)
            Select(match);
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
        VisualTree.Ancestor<TreeViewItem>(element, Tree) is { } item ? Tree.ItemFromContainer(item) as FolderNode : null;

    /// <summary>Selects the folder and shows it in the panel at once, as Enter does.</summary>
    internal void Open(FolderNode node)
    {
        Tree.SelectedItem = node;
        Choose();
    }

    // The menu acts on the folder pointed at, which keeps the selection, as File Explorer's folder pane does.
    private void OnContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (VisualTree.Ancestor<TreeViewItem>(args.OriginalSource as DependencyObject, Tree) is not { } item ||
            Tree.ItemFromContainer(item) is not FolderNode node)
            return;
        args.Handled = true;
        MenuRequested?.Invoke(item, args.TryGetPosition(item, out var point) ? point : null, node);
    }

    private void OnTreeKey(object sender, KeyRoutedEventArgs args)
    {
        // Enter with Ctrl or Shift is a command's key, and the dialog's own Ctrl+Enter.
        if (args.Key != VirtualKey.Enter || IsDown(VirtualKey.Control) || IsDown(VirtualKey.Shift))
            return;
        args.Handled = true;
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
        if (Tree.SelectedItem is null)
            Tree.SelectedItem = tree.Shown[0];
        Tree.Focus(FocusState.Keyboard);
    }
}
