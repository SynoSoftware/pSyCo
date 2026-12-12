using System.ComponentModel;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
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

    // The keyboard was sent to the tree before it had a row, so the folder it selects next takes it.
    private bool _awaitsKeyboard;

    /// <summary>Puts the keyboard in the tree, on the folder it selects next while it has no row yet.</summary>
    internal void FocusTree() => _awaitsKeyboard = !Tree.Focus(FocusState.Keyboard);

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
        _revealing = node;
        _ = Work.ObserveAsync(RevealAsync());

        async Task RevealAsync()
        {
            // The tree's first rows exist only after its next layout.
            await FrameAsync();
            var row = await BringIntoViewAsync(node);
            if (!ReferenceEquals(_revealing, node))
                return;
            Tree.SelectedItem = node;
            if (row is null || !keepsKeyboard || XamlRoot is not { } root)
                return;
            var focused = FocusManager.GetFocusedElement(root) as DependencyObject;
            if (_awaitsKeyboard || focused is null || VisualTree.IsWithin(focused, this))
                row.Focus(FocusState.Keyboard);
            _awaitsKeyboard = false;
        }
    }

    // The folder asked for last; scrolling to an earlier one stops.
    private FolderNode? _revealing;

    // TreeView inserts an opened folder's subfolders one by one, which blocks the window: 19,000 of them took 14 seconds.
    private const int MostOpenedAtOnce = 2000;

    /// <summary>
    /// Scrolls to the folder and gives its row. The tree makes rows only for the folders on screen, and only a row opens
    /// its folder, so each folder on the way is scrolled to and opened in turn.
    /// </summary>
    /// <returns>
    /// Null when the tree does not show the folder, when a folder on the way has more than <see cref="MostOpenedAtOnce"/>
    /// subfolders, or when another folder is asked for meanwhile.
    /// </returns>
    private async Task<TreeViewItem?> BringIntoViewAsync(FolderNode node)
    {
        if (_tree is not { } tree || VisualTree.Descendant<ListView>(Tree) is not { } list ||
            VisualTree.Descendant<ScrollViewer>(list) is not { } scroller)
            return null;
        foreach (var step in tree.WayTo(node))
        {
            var isLast = ReferenceEquals(step, node);
            var index = -1;
            if (!await BecomesAsync(() => (index = IndexOf(list, step)) >= 0))
                return null;
            if (isLast || Tree.ContainerFromItem(step) is null)
            {
                Tree.UpdateLayout();
                var rowHeight = scroller.ExtentHeight / list.Items.Count;
                scroller.ChangeView(null, index * rowHeight - (scroller.ViewportHeight - rowHeight) / 2, null, disableAnimation: true);
            }
            if (!await BecomesAsync(() => Tree.ContainerFromItem(step) is TreeViewItem) || !ReferenceEquals(_revealing, node) ||
                Tree.ContainerFromItem(step) is not TreeViewItem row)
                return null;
            if (isLast)
                return row;
            if (step.Children.Count > MostOpenedAtOnce)
                return null;
            row.IsExpanded = true;
        }
        return null;
    }

    // The list inside the tree does not find a folder by its item.
    private static int IndexOf(ListView list, FolderNode node)
    {
        var index = 0;
        foreach (var item in list.Items)
        {
            if (ReferenceEquals(item, node))
                return index;
            index++;
        }
        return -1;
    }

    /// <summary>
    /// Waits while the tree makes rows, scrolls and adds the folders inside an opened one, which takes it some frames.
    /// </summary>
    /// <returns>False when the condition does not hold after a second's frames.</returns>
    private static async Task<bool> BecomesAsync(Func<bool> condition)
    {
        for (var frame = 0; frame < 60; frame++)
        {
            if (condition())
                return true;
            await FrameAsync();
        }
        return condition();
    }

    private static Task FrameAsync()
    {
        var frame = new TaskCompletionSource();
        void OnRendering(object? sender, object args)
        {
            CompositionTarget.Rendering -= OnRendering;
            frame.SetResult();
        }
        CompositionTarget.Rendering += OnRendering;
        return frame.Task;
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
