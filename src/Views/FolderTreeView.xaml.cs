using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;
using Windows.System;

namespace Syno.SyCo.Views;

/// <summary>
/// The content of the folder tree dialog: a filter box that has the keyboard at start, one status line and the tree.
/// Arrow keys move in the tree as WinUI gives them; a typed character goes to the filter box.
/// </summary>
public sealed partial class FolderTreeView : UserControl
{
    private readonly FolderTree _tree;

    internal FolderTreeView(FolderTree tree)
    {
        InitializeComponent();
        _tree = tree;
        Tree.ItemsSource = tree.Shown;
        Tree.Expanding += (sender, args) =>
        {
            if (args.Item is FolderNode node)
                _ = Work.ObserveAsync(_tree.LoadAsync(node));
        };
        Tree.SelectionChanged += (_, _) => SelectionChanged?.Invoke();
        Tree.DoubleTapped += (_, _) => Choose();
        Tree.PreviewKeyDown += OnTreeKey;
        Tree.AddHandler(CharacterReceivedEvent,
            new Windows.Foundation.TypedEventHandler<UIElement, CharacterReceivedRoutedEventArgs>(OnTreeCharacter), true);
        Filter.TextChanged += (_, _) => _ = Work.ObserveAsync(_tree.FilterAsync(Filter.Text));
        Filter.PreviewKeyDown += OnFilterKey;
        tree.PropertyChanged += OnTreeChanged;
    }

    /// <summary>The folder the person chose with Enter or a double click.</summary>
    internal event Action<string>? Chosen;

    internal event Action? SelectionChanged;

    internal string? SelectedPath => (Tree.SelectedItem as FolderNode)?.Path;

    public static string GlyphFor(bool isRoot, string? reason) =>
        reason is not null ? Segoe.TriangleAlert : isRoot ? Segoe.HardDrive : Segoe.Folder;

    /// <summary>Opens the folders on the way to <paramref name="folder"/> and selects it.</summary>
    internal async Task ShowAsync(string folder)
    {
        var node = await _tree.ExpandToAsync(folder);
        // A filter typed meanwhile shows other nodes, and selects its own first match.
        if (_tree.Shown is [var top] && ReferenceEquals(top, _tree.Root))
            Select(node);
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
        if (args.PropertyName == nameof(FolderTree.Status))
        {
            Status.Text = _tree.Status ?? string.Empty;
            Status.Visibility = _tree.Status is null ? Visibility.Collapsed : Visibility.Visible;
        }
        else if (args.PropertyName == nameof(FolderTree.FirstMatch) && _tree.FirstMatch is { } match)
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
        if (args.Key != VirtualKey.Down || _tree.Shown.Count == 0)
            return;
        args.Handled = true;
        if (Tree.SelectedItem is null)
            Tree.SelectedItem = _tree.Shown[0];
        Tree.Focus(FocusState.Keyboard);
    }
}
