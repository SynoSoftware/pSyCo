using System.ComponentModel;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace Kit.Controls;

/// <summary>
/// The one item at the left of a dialog's buttons. Each kind is a single item,
/// so the button row never stacks two, and the dialog draws each kind the same
/// way everywhere.
/// </summary>
public abstract record DialogFooter
{
    private DialogFooter() { }

    /// <summary>A check box such as "Don't ask again". It is enabled with the primary button.</summary>
    public sealed record OptOut(string Text, DialogPreference Preference) : DialogFooter;

    /// <summary>One fact about the whole dialog, such as a count and a total size.</summary>
    public sealed record Detail(string Text) : DialogFooter;
}

/// <summary>
/// What <see cref="Dialog.ConfirmAsync"/> asks. The title is the act as a question,
/// <see cref="Act"/> is the one word on the primary button, and the optional
/// <see cref="Line"/> is the one short line that adds what the title does not
/// say. <see cref="ToolTip"/> is the act button's tooltip: what the act does
/// that its word and the title leave unsaid. A <see cref="Destructive"/> act is
/// still the default button: the person chose it, and the dialog only confirms
/// it.
/// </summary>
public sealed record Question(
    string Title,
    string Act,
    string Glyph,
    string? Line = null,
    bool Destructive = false,
    string? ToolTip = null
);

/// <summary>The person's answer to an <see cref="DialogFooter.OptOut"/>. The caller saves it after a submit.</summary>
public sealed class DialogPreference : INotifyPropertyChanged
{
    private bool _neverShow;

    public bool NeverShow
    {
        get => _neverShow;
        set
        {
            if (_neverShow == value)
                return;
            _neverShow = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NeverShow)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// A ContentDialog that every dialog uses, so none decides focus, keys, width
/// or its buttons for itself. Every dialog opens inside
/// <see cref="InteractAsync"/>. It is as wide as WinUI's widest dialog. Its
/// buttons stand at the right, the action first and
/// then Cancel, each as wide as the widest (at least
/// <c>ContentDialogButtonMinWidth</c>), with <see cref="Footer"/> at their
/// left. Each button has an access key, the first letter of its word unless
/// the dialog names one. It opens with focus on the first text box that leaves
/// Enter and Escape to the dialog, else on the default button. Enter runs the
/// default button from anywhere except a control with an Enter of its own;
/// Ctrl+Enter runs the primary button from a multi-line box and from anywhere
/// else that has no Enter of its own; Shift+Enter and Alt+Enter run nothing; a
/// held Enter counts once;
/// Escape closes the dialog and drops what the person typed, as Cancel does;
/// while <see cref="Busy"/> no key leaves or submits;
/// and focus returns to the opener. The implicit style in Kit.xaml draws it,
/// because ContentDialog's own template stretches its buttons across the row.
/// The rules are in references\dialogs.md.
/// </summary>
public sealed partial class Dialog : ContentDialog
{
    // The windows where an interaction runs. WinUI shows one ContentDialog per
    // XamlRoot and throws on a second (ContentDialog_Partial.cpp,
    // ShowAsyncWithPlacementImpl).
    private static readonly HashSet<XamlRoot> Interacting = [];

    /// <summary>
    /// Cancel's word and tooltip in the app's language. The kit holds no text
    /// of its own, so the app sets both from its text catalogue at launch and
    /// after a language change; each dialog built after that uses them. Until
    /// then the button shows the property's name, so a missing word is seen
    /// at once.
    /// </summary>
    public static string CancelText { get; set; } = nameof(CancelText);

    /// <inheritdoc cref="CancelText"/>
    public static string CancelToolTip { get; set; } = nameof(CancelToolTip);

    private DialogFooter? _footer;
    private FrameworkElement? _footerElement;
    private bool _focusInitialized;
    private bool _destructive;
    private bool _unasked;
    private bool _busy;
    private Control? _opener;

    /// <summary>
    /// The primary button destroys or discards something the person chose to
    /// destroy. It stays the default button, so Enter and the opening focus
    /// run it. It takes the critical colour while the pointer is over it or it
    /// has keyboard focus, but only when it is not the accented default:
    /// critical text on the accent fill cannot be read, so on the accented
    /// button the word and the question carry the meaning.
    /// </summary>
    public bool Destructive
    {
        get => _destructive;
        set
        {
            _destructive = value;
            ShowDestructive();
        }
    }

    /// <summary>
    /// The dialog asks a question the person did not raise, so Cancel is the
    /// default button: Enter runs it and the accent stands on it.
    /// </summary>
    public bool Unasked
    {
        get => _unasked;
        set
        {
            _unasked = value;
            ShowDefault();
            ShowDestructive();
        }
    }

    /// <summary>
    /// The primary button's work is running. Escape, Enter and Ctrl+Enter do
    /// nothing, and the primary and Cancel buttons draw disabled. The work, not
    /// the dialog, owns its cancellation.
    /// </summary>
    public bool Busy
    {
        get => _busy;
        set
        {
            _busy = value;
            ShowEnabled();
        }
    }

    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph),
        typeof(string),
        typeof(Dialog),
        new PropertyMetadata(string.Empty, (dialog, _) => ((Dialog)dialog).ShowTitle())
    );

    // Each button's icon, and the tooltip that says what its one word does
    // not. The close button is Cancel, so the constructor gives it Cancel's
    // word, icon and tooltip: no dialog builds a Cancel of its own.
    public static readonly DependencyProperty PrimaryGlyphProperty = Text(nameof(PrimaryGlyph), string.Empty);
    public static readonly DependencyProperty SecondaryGlyphProperty = Text(nameof(SecondaryGlyph), string.Empty);
    public static readonly DependencyProperty CloseGlyphProperty = Text(nameof(CloseGlyph), "\uE711");
    public static readonly DependencyProperty PrimaryToolTipProperty = Text(nameof(PrimaryToolTip), null);
    public static readonly DependencyProperty SecondaryToolTipProperty = Text(nameof(SecondaryToolTip), null);
    public static readonly DependencyProperty CloseToolTipProperty = Text(nameof(CloseToolTip), null);

    // A button's access key is the first letter of its word, unless the dialog
    // names one, for example when two words start alike.
    public static readonly DependencyProperty PrimaryAccessKeyProperty = Text(nameof(PrimaryAccessKey), null);
    public static readonly DependencyProperty SecondaryAccessKeyProperty = Text(nameof(SecondaryAccessKey), null);
    public static readonly DependencyProperty CloseAccessKeyProperty = Text(nameof(CloseAccessKey), null);

    /// <summary>The one item at the left of the buttons. An opt-out stays the footer for the dialog's life.</summary>
    public DialogFooter? Footer
    {
        get => _footer;
        set
        {
            if (_footer == value)
                return;
            if (_footer is DialogFooter.OptOut)
                throw new InvalidOperationException("The opt-out check box is the whole footer.");
            _footer = value;
            _footerElement = value switch
            {
                DialogFooter.OptOut optOut => NewOptOut(optOut),
                DialogFooter.Detail detail => new TextBlock
                {
                    Text = detail.Text,
                    Style = (Style)Application.Current.Resources["SecondaryTextStyle"],
                },
                _ => null,
            };
            ShowFooter();
        }
    }

    /// <summary>The icon before the title.</summary>
    public string Glyph
    {
        get => (string)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    public string PrimaryGlyph
    {
        get => (string)GetValue(PrimaryGlyphProperty);
        set => SetValue(PrimaryGlyphProperty, value);
    }

    public string SecondaryGlyph
    {
        get => (string)GetValue(SecondaryGlyphProperty);
        set => SetValue(SecondaryGlyphProperty, value);
    }

    public string CloseGlyph
    {
        get => (string)GetValue(CloseGlyphProperty);
        set => SetValue(CloseGlyphProperty, value);
    }

    public string? PrimaryToolTip
    {
        get => (string?)GetValue(PrimaryToolTipProperty);
        set => SetValue(PrimaryToolTipProperty, value);
    }

    public string? SecondaryToolTip
    {
        get => (string?)GetValue(SecondaryToolTipProperty);
        set => SetValue(SecondaryToolTipProperty, value);
    }

    public string? CloseToolTip
    {
        get => (string?)GetValue(CloseToolTipProperty);
        set => SetValue(CloseToolTipProperty, value);
    }

    public string? PrimaryAccessKey
    {
        get => (string?)GetValue(PrimaryAccessKeyProperty);
        set => SetValue(PrimaryAccessKeyProperty, value);
    }

    public string? SecondaryAccessKey
    {
        get => (string?)GetValue(SecondaryAccessKeyProperty);
        set => SetValue(SecondaryAccessKeyProperty, value);
    }

    public string? CloseAccessKey
    {
        get => (string?)GetValue(CloseAccessKeyProperty);
        set => SetValue(CloseAccessKeyProperty, value);
    }

    private static DependencyProperty Text(string name, string? value) =>
        DependencyProperty.Register(name, typeof(string), typeof(Dialog), new PropertyMetadata(value));

    /// <summary>
    /// The default button is the primary one, the act the person chose, unless
    /// the dialog is <see cref="Unasked"/>. It alone sets
    /// <see cref="ContentDialog.DefaultButton"/>, so Enter and the accent
    /// agree.
    /// </summary>
    public Dialog()
    {
        ShowDefault();
        CloseButtonText = CancelText;
        CloseToolTip = CancelToolTip;
        RegisterPropertyChangedCallback(IsPrimaryButtonEnabledProperty, (_, _) => ShowEnabled());
        RegisterPropertyChangedCallback(PrimaryButtonTextProperty, (_, _) => ShowAccessKeys());
        RegisterPropertyChangedCallback(SecondaryButtonTextProperty, (_, _) => ShowAccessKeys());
        RegisterPropertyChangedCallback(CloseButtonTextProperty, (_, _) => ShowAccessKeys());
        Opened += (_, _) => XamlRoot.Changed += OnRootChanged;
        Closed += (_, _) =>
        {
            XamlRoot.Changed -= OnRootChanged;
            _focusInitialized = false;
            if (_opener is { XamlRoot: not null } opener)
                opener.Focus(FocusState.Programmatic);
            _opener = null;
        };
        RegisterPropertyChangedCallback(TitleProperty, (_, _) => ShowTitle());
    }

    /// <summary>
    /// Runs one interaction in a window: the dialogs it shows and the act that
    /// follows them, so no other dialog opens before the act ends. While one
    /// runs in that window, a second is refused and shows nothing, because the
    /// person cannot see the page that raised it. A page opens every dialog
    /// inside one, and never calls <see cref="ContentDialog.ShowAsync()"/>.
    /// </summary>
    public static async Task InteractAsync(XamlRoot xamlRoot, Func<Task> interaction)
    {
        if (!Interacting.Add(xamlRoot))
            return;
        try
        {
            await interaction();
        }
        finally
        {
            Interacting.Remove(xamlRoot);
        }
    }

    /// <summary>
    /// Asks a yes-or-no question and returns whether the person chose the act.
    /// The primary button is the act, with the question's glyph, and its
    /// tooltip is the question's <see cref="Question.ToolTip"/>: what the act
    /// does that the title does not say. The optional footer is the one item
    /// at the left of the buttons.
    /// </summary>
    public static async Task<bool> ConfirmAsync(XamlRoot xamlRoot, Question question, DialogFooter? footer = null)
    {
        var dialog = new Dialog
        {
            XamlRoot = xamlRoot,
            Title = question.Title,
            Glyph = question.Glyph,
            PrimaryButtonText = question.Act,
            PrimaryGlyph = question.Glyph,
            PrimaryToolTip = question.ToolTip,
            Destructive = question.Destructive,
            Footer = footer,
        };
        if (question.Line is { } line)
            dialog.Content = new TextBlock { Text = line, Style = (Style)Application.Current.Resources["BodyTextStyle"] };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    /// <summary>
    /// Lifts ContentDialog's maximum size, for a work area that sizes itself
    /// to the window. The dialog is still at least its one width.
    /// </summary>
    public void SizeToContent()
    {
        Resources["ContentDialogMaxWidth"] = double.PositiveInfinity;
        Resources["ContentDialogMaxHeight"] = double.PositiveInfinity;
    }

    // Every dialog is one width, so no call site picks one and a form never
    // widens while the person types. It is WinUI's ContentDialogMaxWidth, the
    // widest a dialog sized to its content becomes. WinUI defines that value
    // only in its theme dictionaries, so it is repeated here.
    private const double StandardWidth = 548;

    /// <summary>
    /// Gives the focus to the Cancel button, for content that is about to hide
    /// or disable the control that has it.
    /// </summary>
    public void FocusClose()
    {
        if (GetTemplateChild("CloseButton") is Button close)
            close.Focus(FocusState.Programmatic);
    }

    // In a window narrower than the standard width, the dialog leaves the
    // page's 24 margin at each side instead of being cut.
    private void FitWidth()
    {
        if (GetTemplateChild("BackgroundElement") is FrameworkElement box && XamlRoot is { } root)
            box.MinWidth = Math.Max(0, Math.Min(StandardWidth, root.Size.Width - 48));
    }

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => FitWidth();

    // Only a submit saves the opt-out, so it is enabled with the primary button.
    private CheckBox NewOptOut(DialogFooter.OptOut optOut)
    {
        var box = new CheckBox { Content = optOut.Text };
        box.SetBinding(
            ToggleButton.IsCheckedProperty,
            new Binding
            {
                Source = optOut.Preference,
                Path = new PropertyPath(nameof(DialogPreference.NeverShow)),
                Mode = BindingMode.TwoWay,
            }
        );
        box.SetBinding(
            IsEnabledProperty,
            new Binding
            {
                Source = this,
                Path = new PropertyPath(nameof(IsPrimaryButtonEnabled)),
                Mode = BindingMode.OneWay,
            }
        );
        return box;
    }

    protected override void OnApplyTemplate()
    {
        _focusInitialized = false;
        base.OnApplyTemplate();
        // A shown ContentDialog moves LayoutRoot into a popup, so focus and key
        // events route through it, not through the dialog element.
        if (GetTemplateChild("LayoutRoot") is FrameworkElement root)
        {
            root.GettingFocus += OnGettingFocus;
            root.PreviewKeyDown += OnPreviewKeyDown;
            root.Loading += (_, _) => _focusInitialized = false;
            root.Loaded += (_, _) => _focusInitialized = true;
        }
        foreach (var part in ButtonParts)
        {
            if (GetTemplateChild(part) is FrameworkElement button)
                button.SizeChanged += (_, _) => SizeButtons();
        }
        if (GetTemplateChild("CommandSpace") is FrameworkElement row)
            row.SizeChanged += (_, _) => PlaceButtons();
        ShowTitle();
        ShowFooter();
        ShowEnabled();
        ShowAccessKeys();
        ShowDestructive();
        FitWidth();
    }

    private static readonly string[] ButtonParts = ["PrimaryButton", "SecondaryButton", "CloseButton"];

    private void ShowFooter()
    {
        if (GetTemplateChild("FooterHost") is ContentControl host)
        {
            host.Content = _footerElement;
            host.Visibility = _footerElement is null ? Visibility.Collapsed : Visibility.Visible;
        }
        PlaceButtons();
    }

    // The buttons stand at the right. Without a footer, buttons that fill more
    // than two thirds of the row are centred, because a gap of less than a
    // third reads as leftover rather than as a deliberate division (owner
    // ruling, TT ui.md "Buttons"). The first column and EndColumn then share
    // the free space equally.
    private void PlaceButtons()
    {
        if (
            GetTemplateChild("CommandSpace") is not Grid row
            || GetTemplateChild("EndColumn") is not ColumnDefinition end
        )
            return;
        var free = row.ColumnDefinitions[0].ActualWidth + end.ActualWidth;
        var width = row.ActualWidth - row.Padding.Left - row.Padding.Right;
        end.Width =
            _footerElement is null && free < width / 3
                ? new GridLength(1, GridUnitType.Star)
                : new GridLength(0);
    }

    // The buttons are one size: each as wide as the widest, and no narrower
    // than ContentDialogButtonMinWidth. Each one is measured from the minimum,
    // so a button that got narrower, or a hidden one, lets the others shrink.
    private void SizeButtons()
    {
        var minimum = (double)Application.Current.Resources["ContentDialogButtonMinWidth"];
        var shown = ButtonParts
            .Select(part => GetTemplateChild(part))
            .OfType<FrameworkElement>()
            .Where(button => button.Visibility == Visibility.Visible)
            .ToList();
        foreach (var button in shown)
            button.MinWidth = minimum;
        var widest = ButtonRow.WidestOf(shown, minimum);
        foreach (var button in shown)
            button.MinWidth = widest;
    }

    // The primary draws disabled while it is not allowed or the work runs, and
    // Cancel while the work runs. Code sets both, because one binding cannot
    // combine the two reasons.
    private void ShowEnabled()
    {
        if (GetTemplateChild("PrimaryButton") is Button primary)
            primary.IsEnabled = IsPrimaryButtonEnabled && !Busy;
        if (GetTemplateChild("CloseButton") is Button close)
            close.IsEnabled = !Busy;
    }

    private void ShowAccessKeys()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keys = new[]
        {
            (Part: "PrimaryButton", Text: PrimaryButtonText, Key: PrimaryAccessKey),
            (Part: "SecondaryButton", Text: SecondaryButtonText, Key: SecondaryAccessKey),
            (Part: "CloseButton", Text: CloseButtonText, Key: CloseAccessKey),
        };
        foreach (var (part, text, key) in keys)
        {
            if (GetTemplateChild(part) is not Button button)
                continue;
            var chosen = string.IsNullOrEmpty(key) ? (text.Length > 0 ? text[..1] : "") : key;
            button.AccessKey = taken.Add(chosen) ? chosen : "";
        }
    }

    // Enter and the accent agree: the default button is the primary one, and
    // Cancel when the question is unasked.
    private void ShowDefault() =>
        DefaultButton = Unasked ? ContentDialogButton.Close : ContentDialogButton.Primary;

    private void ShowDestructive()
    {
        if (GetTemplateChild("PrimaryButton") is ActionButton primary)
            primary.Destructive = Destructive && Unasked;
    }

    // An empty icon still takes the column spacing, and an empty title row
    // still takes its margin, which pushes down content that draws its own
    // heading.
    private void ShowTitle()
    {
        if (GetTemplateChild("TitleIcon") is FontIcon icon)
        {
            icon.Glyph = Glyph;
            icon.Visibility = Glyph.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        if (GetTemplateChild("TitleArea") is UIElement area)
            area.Visibility = Title is null or "" && Glyph.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // Redirects the first focus before it lands, so the focus visual never
    // appears on one control and then jumps to another. The element that had
    // focus before is the opener.
    private void OnGettingFocus(UIElement sender, GettingFocusEventArgs args)
    {
        if (_focusInitialized)
            return;
        _opener ??= args.OldFocusedElement as Control;
        Control? target = Content is DependencyObject content ? FirstTextBox(content) : null;
        target ??= OpeningButton();
        if (target is { IsEnabled: true } && target != args.NewFocusedElement)
            args.TrySetNewFocusedElement(target);
    }

    // While the work runs, Escape does nothing. Otherwise Escape is the
    // platform's: an open list closes, else the dialog closes as Cancel does,
    // and the person's input is dropped. Shift+Enter and Alt+Enter run
    // nothing. Ctrl+Enter runs the primary button from a multi-line box and
    // from anywhere else that has no Enter of its own. Plain Enter is the
    // platform's: ContentDialog clicks its enabled default button
    // unless a control with its own Enter keeps the key. This handler only
    // stops what the platform would let through: Enter while the work runs,
    // because Busy does not disable the dialog's own buttons, and a held Enter,
    // so one press cannot also reach the control under the closing dialog.
    // These keys are decided here, before KeyDown, because ContentDialog acts
    // on them in a KeyDown handler on LayoutRoot that it attaches before this
    // class can attach one.
    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        var focused = FocusManager.GetFocusedElement(XamlRoot);
        if (args.Key == VirtualKey.Escape)
        {
            if (Busy)
                args.Handled = true;
            return;
        }
        if (args.Key != VirtualKey.Enter)
            return;
        if (IsDown(VirtualKey.Shift) || IsDown(VirtualKey.Menu))
        {
            args.Handled = !HasOwnEnter(focused);
            return;
        }
        if (IsDown(VirtualKey.Control))
        {
            // A multi-line box is the one control with its own Enter that
            // Ctrl+Enter submits from.
            if (HasOwnEnter(focused) && focused is not TextBox { AcceptsReturn: true })
                return;
            args.Handled = true;
            if (!args.KeyStatus.WasKeyDown)
                PressPrimary();
            return;
        }
        if (!HasOwnEnter(focused) && (Busy || args.KeyStatus.WasKeyDown))
            args.Handled = true;
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    // A button presses, a list opens its item, a combo or suggestion box picks,
    // and a multi-line box starts a new line. The text box inside a suggestion
    // box or an editable combo box belongs to that control.
    private static bool HasOwnEnter(object? focused)
    {
        if (focused is Button or HyperlinkButton or ComboBox or SelectorItem or ListViewBase or TextBox { AcceptsReturn: true })
            return true;
        for (var node = focused as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is AutoSuggestBox or ComboBox)
                return true;
        }
        return false;
    }

    // A disabled primary, or one whose work runs, does nothing.
    private void PressPrimary()
    {
        if (!Busy && GetTemplateChild("PrimaryButton") is Button { IsEnabled: true } button)
            new ButtonAutomationPeer(button).Invoke();
    }

    private Button? OpeningButton() =>
        DefaultButton switch
        {
            ContentDialogButton.Primary => GetTemplateChild("PrimaryButton") as Button,
            ContentDialogButton.Secondary => GetTemplateChild("SecondaryButton") as Button,
            ContentDialogButton.Close => GetTemplateChild("CloseButton") as Button,
            _ => null,
        };

    // The first text box that leaves Enter and Escape to the dialog. A combo
    // box uses both for its own list, and a multi-line box uses Enter.
    private static Control? FirstTextBox(DependencyObject parent)
    {
        if (parent is UIElement { Visibility: Visibility.Collapsed } or Control { IsEnabled: false } or ComboBox)
            return null;
        if (parent is AutoSuggestBox { IsTabStop: true } search)
            return search;
        if (parent is TextBox { IsReadOnly: false, AcceptsReturn: false, IsTabStop: true } or PasswordBox { IsTabStop: true })
            return (Control)parent;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            if (FirstTextBox(VisualTreeHelper.GetChild(parent, index)) is { } found)
                return found;
        }
        return null;
    }
}
