using System.Globalization;
using System.Windows.Input;
using Kit.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Syno.Files;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

/// <summary>The status bar. It renders <see cref="StatusBar"/> and owns its widths and the focus.</summary>
public sealed partial class WorkStatus : UserControl
{
    // The room that the window keeps for one message or one entry, and for each of two entries, so a name is not cut
    // to nothing.
    private const double MessageWidth = 320;
    private const double EntryWidth = 240;

    // Each queue has its own entry, so a transfer's button never becomes a delete's.
    private readonly Entry _transfer;
    private readonly Entry _delete;
    private bool _showsWords = true;

    /// <param name="showLane">Opens the File operations page on the tab of a queue.</param>
    /// <param name="showQuestion">Opens the first file that waits for an answer, on Not done by reason.</param>
    internal WorkStatus(StatusBar model, ICommand showOperations, ICommand showProblems, ICommand checkForUpdates,
        Action<OperationLane> showLane, Action showQuestion)
    {
        Model = model;
        InitializeComponent();
        _transfer = new Entry(() => showLane(OperationLane.Transfers));
        _delete = new Entry(() => showLane(OperationLane.Deletes));
        Grid.SetColumn(_delete, 1);
        Entries.Children.Add(_transfer);
        Entries.Children.Add(_delete);
        Open.Command = showOperations;
        // A Mirror question is answered on the Transfers tab, a question about a file on Not done by reason.
        Questions.Click += (_, _) =>
        {
            if (Model.HasMirrorQuestions)
                showLane(OperationLane.Transfers);
            else
                showQuestion();
        };
        ProblemsButton.Command = showProblems;
        Update.Command = checkForUpdates;
        CloseButton.Click += (_, _) => Model.Close();
        model.Changed += Show;
        model.Advanced += ShowWork;
        model.UnlockEnding += LeaveUnlock;
        Loaded += (sender, args) =>
        {
            Strings.Changed += ApplyText;
            ApplyText();
            MeasureButtons();
        };
        Unloaded += (sender, args) => Strings.Changed -= ApplyText;
        ApplyText();
    }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    internal StatusBar Model { get; }

    /// <summary>
    /// Words the bar in the current language. The bar's own name is set here too: neither owner app binds an attribute
    /// of a control's root element, so that form is unproven.
    /// </summary>
    private void ApplyText()
    {
        AutomationProperties.SetName(this, Strings.Get("status", "name"));
        Model.Unlock.RefreshText();
        _transfer.ApplyText();
        _delete.ApplyText();
        Show();
    }

    /// <summary>Raised when a message appears or goes, or the buttons change their width, so the key bar beside them can fit.</summary>
    internal event Action? RoomChanged;

    /// <summary>Raised before the button that has the focus goes, so the window can give the focus to its page.</summary>
    internal event Action? LosesFocus;

    /// <summary>The width that the window keeps for what the bar says: nothing while it says nothing.</summary>
    internal double MessageRoom => Entries.Visibility == Visibility.Visible
        ? Model.Transfer is not null && Model.Delete is not null ? 2 * EntryWidth : MessageWidth
        : Summary.Visibility == Visibility.Visible ? MessageWidth : 0;

    internal double ButtonsWidth { get; private set; }

    /// <summary>The width while every button shows its icon, with its number where it has one.</summary>
    internal double WordlessButtonsWidth { get; private set; }

    /// <summary>Whether the buttons show their words; the window takes the words away where the row has no room for them.</summary>
    internal bool ShowsWords
    {
        get => _showsWords;
        set
        {
            if (value == _showsWords)
                return;
            _showsWords = value;
            var buttons = Buttons.Children.OfType<ActionButton>().ToArray();
            foreach (var button in buttons)
            {
                button.ClearValue(MinWidthProperty);
                button.IconOnly = !value;
            }
            WordCounts();
            if (!value)
                return;
            var width = ButtonRow.WidestOf(buttons.Where(static button => button.Visibility == Visibility.Visible));
            foreach (var button in buttons)
                button.MinWidth = width;
        }
    }

    // What decides the widths, so a progress report measures nothing.
    private (double Message, string Buttons) _room;

    private void PublishRoom()
    {
        var buttons = string.Join('|', Buttons.Children.OfType<ActionButton>().Select(static button => button.Visibility == Visibility.Visible));
        // The language is part of it, because the words have other widths in another language.
        var room = (MessageRoom, $"{Strings.Language}|{buttons}|{Model.Unfinished}|{Model.Questions}|{Model.ProblemCount}");
        if (room == _room)
            return;
        _room = room;
        MeasureButtons();
    }

    private void MeasureButtons()
    {
        ShowsWords = false;
        WordlessButtonsWidth = Measured();
        ShowsWords = true;
        ButtonsWidth = Measured();
        RoomChanged?.Invoke();

        double Measured()
        {
            Buttons.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            return Buttons.DesiredSize.Width;
        }
    }

    private void Show()
    {
        var showsCounts = Model.ShowsOperations;
        Open.Visibility = Shown(showsCounts);
        Questions.Visibility = Shown(showsCounts && Model.Questions != 0);
        ProblemsButton.Visibility = Shown(showsCounts && Model.ProblemCount != 0);
        if (Model.NewRelease is { } release)
        {
            ToolTipService.SetToolTip(Update, Strings.Format("status", "update_tip", release));
            AutomationProperties.SetHelpText(Update, Strings.Format("status", "update_name", release));
            Update.Visibility = Visibility.Visible;
        }
        var showsEntries = Model.Subject == StatusSubject.Work;
        var transfer = showsEntries ? Model.Transfer : null;
        var delete = showsEntries ? Model.Delete : null;
        // A button that goes takes the focus with it, and an entry that shows another operation would give its focused
        // Stop to that operation. So the window gives the focus to its page first.
        if (_transfer.HasFocus && !ReferenceEquals(transfer, _transfer.Operation) ||
            _delete.HasFocus && !ReferenceEquals(delete, _delete.Operation) ||
            CloseButton.FocusState != FocusState.Unfocused && !Model.CanClose)
            LosesFocus?.Invoke();
        CloseButton.Visibility = Shown(Model.CanClose);
        Entries.Visibility = Shown(showsEntries);
        TransferColumn.Width = EntryWidthOf(transfer);
        DeleteColumn.Width = EntryWidthOf(delete);
        Entries.ColumnSpacing = transfer is not null && delete is not null ? 16 : 0;
        _transfer.Show(transfer);
        _delete.Show(delete);

        Summary.Visibility = Shown(Model.Subject is not (StatusSubject.None or StatusSubject.Work));
        (Icon.Glyph, Icon.Tone) = Model.Subject switch
        {
            StatusSubject.Notice => (Segoe.CircleX, Tone.Critical),
            StatusSubject.Interrupted => (Segoe.History, Tone.Caution),
            StatusSubject.Result => Model.Operation! switch
            {
                { InUse.Entries.IsEmpty: false } => (Segoe.TriangleAlert, Tone.Caution),
                { Finishes: not null, State: OperationState.Finished } => (Segoe.CircleCheck, Tone.Success),
                var result => (CommandIcons.For(result.Kind), Tone.Neutral)
            },
            _ => (string.Empty, Tone.Neutral)
        };
        if (Message.Text != Model.Message)
            Message.Text = Model.Message;
        WordCounts();
        PublishRoom();
    }

    /// <summary>Shows what a progress report changes: the entries' words, their progress and whether Stop acts.</summary>
    private void ShowWork()
    {
        _transfer.ShowProgress();
        _delete.ShowProgress();
    }

    private static GridLength EntryWidthOf(OperationActivity? shown) =>
        shown is null ? new GridLength(0) : new GridLength(1, GridUnitType.Star);

    /// <summary>
    /// Words the three buttons that count. Without its words such a button keeps its number beside the icon, and its
    /// tooltip starts with its words.
    /// </summary>
    private void WordCounts()
    {
        ShowCount(ProblemsButton, Strings.FormatCount("status", "problems", Model.ProblemCount), Model.ProblemCount,
            Strings.Get("status", "problems_tip"));
        ShowCount(Questions, Strings.FormatCount("status", "questions", Model.Questions), Model.Questions,
            Strings.Get("status", "questions_tip"));
        ShowCount(Open, Model.Unfinished == 0 ? Strings.Get("status", "operations")
            : Strings.FormatCount("status", "operations", Model.Unfinished), Model.Unfinished, Strings.Get("status", "open_tip"));

        void ShowCount(ActionButton button, string words, int count, string tip)
        {
            var showsNumber = !_showsWords && count != 0;
            button.IconOnly = !_showsWords && count == 0;
            button.Text = showsNumber ? count.ToString("N0", CultureInfo.CurrentCulture) : words;
            // The words stay the button's name while it shows only its number.
            AutomationProperties.SetName(button, words);
            ToolTipService.SetToolTip(button, _showsWords ? tip : $"{words}\n{tip}");
        }
    }

    // The button goes once the finishing run starts.
    private void OnUnlock(object sender, RoutedEventArgs args) => LeaveUnlock();

    private void LeaveUnlock()
    {
        if (UnlockButton.FocusState != FocusState.Unfocused)
            LosesFocus?.Invoke();
    }

    private static Visibility Shown(bool isShown) => isShown ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// One operation that works: its name, its percent and its own Stop. Where it has room it adds its bar, and then
    /// what it did so far and how fast. A press on the name opens the operation's tab of the File operations page.
    /// </summary>
    private sealed partial class Entry : Grid
    {
        // From these widths on an entry shows its bar, and then also what the operation did so far.
        private const double BarWidth = 300;
        private const double WholeWidth = 480;

        private readonly StatusIcon _icon = new();
        private readonly TextBlock _text = new()
        {
            Style = (Style)Application.Current.Resources["BodyTextStyle"], TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(4, 0, 4, 0)
        };
        // The kit's button without fill or border until pointed at, as wide as its text has room.
        private readonly Button _name = new()
        {
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"], Width = double.NaN,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left
        };
        private readonly ProgressBar _bar = new() { Width = 80, Maximum = 1, VerticalAlignment = VerticalAlignment.Center };
        // As wide as "100%", so the bar does not move while the figure grows.
        private readonly TextBlock _percent = new()
        {
            Style = (Style)Application.Current.Resources["SecondaryTextStyle"], MinWidth = 36,
            TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center
        };
        private readonly ActionButton _stop = new() { Glyph = CommandIcons.Stop, IconOnly = true };
        // One tooltip that keeps its place while its words change, so it stays open and readable during a copy.
        private readonly ToolTip _tip = new();
        private readonly Windows.UI.ViewManagement.UISettings _system = new();
        private OperationActivity? _operation;
        // When the entry began to show its operation, in milliseconds of Environment.TickCount64.
        private long _shownAt;
        private string? _whole;

        /// <param name="open">Opens the tab of this entry's queue.</param>
        internal Entry(Action open)
        {
            ToolTipService.SetToolTip(_name, _tip);
            ColumnSpacing = 8;
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _name.Content = _text;
            AutomationProperties.SetAccessibilityView(_percent, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            UIElement[] parts = [_icon, _name, _bar, _percent, _stop];
            for (var column = 0; column < parts.Length; column++)
            {
                SetColumn((FrameworkElement)parts[column], column);
                Children.Add(parts[column]);
            }
            _name.Click += (_, _) => open();
            _stop.Click += (_, _) =>
            {
                // The entry shows the next operation of its queue when one ends. A press just after that was meant
                // for the operation before, such as the second press of a double click, and stops nothing.
                if (_operation is { } operation && Environment.TickCount64 - _shownAt >= _system.DoubleClickTime)
                    StatusBar.Stop(operation);
            };
            SizeChanged += (_, _) => ShowProgress();
            Visibility = Visibility.Collapsed;
        }

        internal bool HasFocus => _name.FocusState != FocusState.Unfocused || _stop.FocusState != FocusState.Unfocused;

        /// <summary>The operation that the entry shows; null while it is hidden.</summary>
        internal OperationActivity? Operation => _operation;

        internal void ApplyText()
        {
            _stop.Text = Strings.Get("status", "stop");
            ToolTipService.SetToolTip(_stop, Strings.Get("status", "stop_tip"));
        }

        /// <param name="operation">Null hides the entry.</param>
        internal void Show(OperationActivity? operation)
        {
            if (!ReferenceEquals(operation, _operation))
                _shownAt = Environment.TickCount64;
            _operation = operation;
            Visibility = operation is null ? Visibility.Collapsed : Visibility.Visible;
            if (operation is null)
                return;
            _icon.Glyph = CommandIcons.For(operation.Kind);
            ShowProgress();
        }

        /// <summary>Shows what a progress report changes: the words, the progress and whether Stop acts.</summary>
        internal void ShowProgress()
        {
            if (_operation is not { } operation)
                return;
            // An operation that works says what it does, "Copying Projects". One that waits or stops says that.
            var works = operation.IsAdvancing && operation.State != OperationState.Stopping;
            var name = works ? OperationText.Doing(operation) : OperationText.Join(OperationText.Title(operation), operation.Message);
            var whole = works && operation.ProgressWords is { } progress ? OperationText.Join(name, progress) : name;
            var text = ActualWidth >= WholeWidth ? whole : name;
            if (_text.Text != text)
                _text.Text = text;
            if (whole != _whole)
            {
                _whole = whole;
                _tip.Content = whole;
                AutomationProperties.SetName(_name, whole);
            }

            var fraction = operation.OverallFraction;
            var showsProgress = fraction is not null || operation.IsAdvancing;
            _bar.Visibility = showsProgress && ActualWidth >= BarWidth ? Visibility.Visible : Visibility.Collapsed;
            _bar.IsIndeterminate = showsProgress && fraction is null;
            _bar.Value = fraction ?? 0;
            _percent.Visibility = showsProgress ? Visibility.Visible : Visibility.Collapsed;
            _percent.Text = fraction is { } known ? Strings.Format("status", "percent", Math.Floor(known * 100)) : string.Empty;
            _stop.IsEnabled = operation.CanAct;
        }
    }
}
