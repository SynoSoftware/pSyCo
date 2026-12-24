using System.Windows.Input;
using Kit.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

/// <summary>The status bar. It renders <see cref="StatusBar"/> and owns its widths and the focus.</summary>
public sealed partial class WorkStatus : UserControl
{
    // The button's word and tip that the bar shows now; a progress report sets neither again.
    private StatusAction? _shownAction;

    internal WorkStatus(StatusBar model, ICommand showOperations, ICommand showProblems, ICommand checkForUpdates)
    {
        Model = model;
        InitializeComponent();
        Open.Command = showOperations;
        Questions.Command = showOperations;
        ProblemsButton.Command = showProblems;
        Update.Command = checkForUpdates;
        Act.Click += (_, _) => Model.Act();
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
        _shownAction = null;
        Model.Unlock.RefreshText();
        Show();
    }

    /// <summary>Raised when a message appears or goes, or the buttons change their width, so the key bar beside them can fit.</summary>
    internal event Action? RoomChanged;

    /// <summary>Raised before the button that has the focus goes, so the window can give the focus to its page.</summary>
    internal event Action? LosesFocus;

    internal bool HasMessage => Summary.Visibility == Visibility.Visible;

    internal double ButtonsWidth { get; private set; }

    /// <summary>The width while every button shows its icon alone.</summary>
    internal double WordlessButtonsWidth { get; private set; }

    /// <summary>Whether the buttons show their words; the window takes the words away where the row has no room for them.</summary>
    internal bool ShowsWords
    {
        get => !Open.IconOnly;
        set
        {
            if (value == ShowsWords)
                return;
            var buttons = Buttons.Children.OfType<ActionButton>().ToArray();
            foreach (var button in buttons)
            {
                button.ClearValue(MinWidthProperty);
                button.IconOnly = !value;
            }
            if (value)
            {
                var width = ButtonRow.WidestOf(buttons.Where(static button => button.Visibility == Visibility.Visible));
                foreach (var button in buttons)
                    button.MinWidth = width;
            }
            ShowToolTips();
        }
    }

    /// <summary>An icon alone hides its button's count, so the tooltip then starts with it.</summary>
    private void ShowToolTips()
    {
        Show(ProblemsButton, Strings.Get("status", "problems_tip"));
        Show(Questions, Strings.Get("status", "questions_tip"));
        Show(Open, Strings.Get("status", "open_tip"));

        static void Show(ActionButton button, string tip) =>
            ToolTipService.SetToolTip(button, button.IconOnly ? $"{button.Text}\n{tip}" : tip);
    }

    // What decides the widths, so a progress report measures nothing.
    private (bool HasMessage, string Buttons) _room;

    private void PublishRoom()
    {
        var room = (HasMessage, string.Join('|', Buttons.Children.OfType<ActionButton>()
            .Select(static button => button.Visibility == Visibility.Visible ? button.Text : string.Empty)));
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
        Open.Text = Model.Unfinished == 0 ? Strings.Get("status", "operations")
            : Strings.FormatCount("status", "operations", Model.Unfinished);
        Questions.Text = Strings.FormatCount("status", "questions", Model.Questions);
        Questions.Visibility = Model.Questions == 0 ? Visibility.Collapsed : Visibility.Visible;
        ProblemsButton.Text = Strings.FormatCount("status", "problems", Model.ProblemCount);
        ProblemsButton.Visibility = Model.ProblemCount == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (Model.NewRelease is { } release)
        {
            ToolTipService.SetToolTip(Update, Strings.Format("status", "update_tip", release));
            AutomationProperties.SetHelpText(Update, Strings.Format("status", "update_name", release));
            Update.Visibility = Visibility.Visible;
        }

        Summary.Visibility = Model.Subject == StatusSubject.None ? Visibility.Collapsed : Visibility.Visible;
        (Icon.Glyph, Icon.Tone) = Model.Subject switch
        {
            StatusSubject.Notice => (Segoe.CircleX, Tone.Critical),
            StatusSubject.Interrupted => (Segoe.History, Tone.Caution),
            StatusSubject.Work => (CommandIcons.For(Model.Operation!.Kind), Tone.Neutral),
            StatusSubject.Result => Model.Operation! switch
            {
                { InUse.Entries.IsEmpty: false } => (Segoe.TriangleAlert, Tone.Caution),
                { Finishes: not null, State: OperationState.Finished } => (Segoe.CircleCheck, Tone.Success),
                var result => (CommandIcons.For(result.Kind), Tone.Neutral)
            },
            _ => (string.Empty, Tone.Neutral)
        };
        ShowWork();
        ShowToolTips();
        PublishRoom();
    }

    /// <summary>Shows what a progress report changes: the message, the progress and whether the button acts.</summary>
    private void ShowWork()
    {
        if (Message.Text != Model.Message)
            Message.Text = Model.Message;

        var work = Model.Subject == StatusSubject.Work ? Model.Operation : null;
        var fraction = work?.OverallFraction;
        Progress.Visibility = fraction is not null || work is { IsAdvancing: true } ? Visibility.Visible : Visibility.Collapsed;
        Progress.IsIndeterminate = work is not null && fraction is null;
        Progress.Value = fraction ?? 0;
        Percent.Visibility = Progress.Visibility;
        Percent.Text = fraction is { } known ? Strings.Format("status", "percent", Math.Floor(known * 100)) : string.Empty;

        Act.Visibility = Model.Action is null ? Visibility.Collapsed : Visibility.Visible;
        Act.IsEnabled = Model.CanAct;
        if (Model.Action is not { } action || action == _shownAction)
            return;
        _shownAction = action;
        var stops = action == StatusAction.Stop;
        Act.Glyph = stops ? CommandIcons.Stop : Segoe.X;
        Act.Text = stops ? Strings.Get("status", "stop") : Strings.Get("buttons", "close");
        ToolTipService.SetToolTip(Act, stops ? Strings.Get("status", "stop_tip") : Strings.Get("status", "close_tip"));
    }

    // The button goes once the finishing run starts.
    private void OnUnlock(object sender, RoutedEventArgs args) => LeaveUnlock();

    private void LeaveUnlock()
    {
        if (UnlockButton.FocusState != FocusState.Unfocused)
            LosesFocus?.Invoke();
    }
}
