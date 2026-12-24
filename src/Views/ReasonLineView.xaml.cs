using Kit.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Syno.SyCo.ViewModels;
using Windows.System;

namespace Syno.SyCo.Views;

/// <summary>One reason on the Problems page. The page places its files under it.</summary>
public sealed partial class ReasonLineView : UserControl
{
    /// <summary>The height of a line with its divider, which the page needs before the lines are laid out.</summary>
    internal const double LineHeight = 56;

    private Control? _focused;

    internal ReasonLineView(ReasonLine line)
    {
        Line = line;
        InitializeComponent();
        Toggle.KeyDown += OnToggleKey;
        foreach (var button in Answers.Children.OfType<ActionButton>())
        {
            button.GotFocus += (_, _) => _focused = button;
            button.LostFocus += (_, _) => _focused = null;
            // A pressed button is disabled while its files are copied, and a disabled button can't keep the focus.
            button.IsEnabledChanged += (_, _) =>
            {
                if (!button.IsEnabled && ReferenceEquals(_focused, button))
                    Toggle.Focus(FocusState.Programmatic);
            };
        }
        line.PropertyChanged += (_, _) =>
        {
            ShowAccessKeys();
            // Undo goes once its files are back, and only then the toggle can take the focus.
            if (!line.CanTakeBack && ReferenceEquals(_focused, UndoButton))
                DispatcherQueue.TryEnqueue(() => Toggle.Focus(FocusState.Programmatic));
        };
    }

    public ReasonLine Line { get; }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    /// <summary>The person opened or closed the line.</summary>
    internal event Action<ReasonLineView>? Toggled;

    /// <summary>The person asked to go into the files of the open line.</summary>
    internal event Action? Entered;

    internal bool HasFocus => FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused && VisualTree.IsWithin(focused, this);

    internal bool HasDivider { set => Frame.BorderThickness = new Thickness(0, value ? 1 : 0, 0, 0); }

    internal bool FocusLine(FocusState state) => Toggle.Focus(state);

    /// <summary>The width that the widest shown button needs with its word.</summary>
    internal double MeasureButtons()
    {
        foreach (var button in Answers.Children.OfType<ActionButton>())
        {
            button.IconOnly = false;
            button.ClearValue(WidthProperty);
        }
        return ButtonRow.WidestOf(Answers.Children.OfType<FrameworkElement>());
    }

    /// <param name="width">One width for the buttons of every line.</param>
    internal void SetButtons(double width, bool showsWords, bool showsBadge)
    {
        Badge.Visibility = showsBadge ? Visibility.Visible : Visibility.Collapsed;
        foreach (var button in Answers.Children.OfType<ActionButton>())
        {
            button.IconOnly = !showsWords;
            // An icon alone has the size of its style.
            if (showsWords)
                button.Width = width;
            else
                button.ClearValue(WidthProperty);
        }
    }

    public static bool Not(bool value) => !value;

    public static double Dim(bool isSettled) => isSettled ? 0.6 : 1;

    public static string Chevron(bool isOpen) => isOpen ? Segoe.ChevronDown : Segoe.ChevronRight;

    public static string Glyph(ProblemReason reason) => reason switch
    {
        ProblemReason.InUse => Segoe.Lock,
        ProblemReason.AccessDenied => Segoe.Shield,
        ProblemReason.Exists => Segoe.Files,
        ProblemReason.Unreadable => Segoe.HardDrive,
        ProblemReason.TooLarge => Segoe.Maximize,
        ProblemReason.NotFound => Segoe.FileSearch,
        _ => Segoe.CircleQuestionMark
    };

    // Every line has these buttons, so the keys belong to the open one.
    private void ShowAccessKeys()
    {
        SkipButton.AccessKey = Key("skip_key");
        KeepBothButton.AccessKey = Key("keep_both_key");
        ReplaceButton.AccessKey = Key("replace_key");

        string Key(string name) => Line.IsOpen ? Strings.Get("operations", name) : string.Empty;
    }

    private void OnToggle(object sender, RoutedEventArgs args) => Toggled?.Invoke(this);

    // As in a tree: Right opens the line and then goes into it, and Left closes it.
    private void OnToggleKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Right && Line.IsOpen)
            Entered?.Invoke();
        else if (args.Key == VirtualKey.Right && !Line.IsOpen || args.Key == VirtualKey.Left && Line.IsOpen)
            Toggled?.Invoke(this);
        else
            return;
        args.Handled = true;
    }
}
