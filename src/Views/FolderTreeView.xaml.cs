using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;
using Windows.System;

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
                Select(node);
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

    private void Select(FolderNode node)
    {
        Tree.SelectedItem = node;
        // The node's row exists only after the tree's next layout.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () => (Tree.ContainerFromItem(node) as UIElement)?.StartBringIntoView());
    }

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

    private void OnTreeKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Enter)
            return;
        args.Handled = true;
        Choose();
    }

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
