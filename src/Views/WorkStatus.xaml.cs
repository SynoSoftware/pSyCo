using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Input;
using Kit.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

/// <summary>
/// The status bar. It shows one thing in this order of need: a refusal the person must read, the operation that
/// runs or waits, the operations interrupted by the last exit, or the latest result. Every operation and report
/// stays on the File operations page, which its buttons open.
/// </summary>
public sealed partial class WorkStatus : UserControl
{
    private readonly Operations _operations;
    private OperationActivity? _shown;
    private OperationActivity? _latestResult;
    private string? _notice;
    private int _unfinished;
    private string? _updateVersion;
    // What the action button does: stop the shown operation (true) or hide the shown message (false); null before either.
    private bool? _actionStops;

    internal WorkStatus(Operations operations, ICommand showOperations)
    {
        _operations = operations;
        InitializeComponent();
        Open.Command = showOperations;
        Questions.Command = showOperations;
        Act.Click += (_, _) => RunAction();
        operations.Items.CollectionChanged += OnItemsChanged;
        operations.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(Operations.Recovery))
                Show();
        };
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

    /// <summary>
    /// Sets the text that code builds from the bar's state in the current language; the operations it shows do not
    /// change. The bar's own name is set here too: neither owner app binds an attribute of a control's root element, so
    /// that form is unproven.
    /// </summary>
    private void ApplyText()
    {
        AutomationProperties.SetName(this, Strings.Get("status", "name"));
        ShowUpdateText();
        ShowActionText();
        Show();
    }

    /// <summary>
    /// Raised with the number of unfinished operations and the status of the one the bar shows first, null when
    /// none is unfinished.
    /// </summary>
    internal event Action<int, string?>? WorkChanged;

    /// <summary>Raised when a message appears or goes, or the buttons change their width, so the key bar beside them can fit.</summary>
    internal event Action? RoomChanged;

    internal bool HasMessage => Summary.Visibility == Visibility.Visible;

    internal double ButtonsWidth { get; private set; }

    /// <summary>The width while Operations shows its icon alone.</summary>
    internal double WordlessButtonsWidth { get; private set; }

    /// <summary>Whether Operations shows its word; the window takes it away where the key bar needs the room.</summary>
    internal bool ShowsWords
    {
        get => !Open.IconOnly;
        set => Open.IconOnly = !value;
    }

    // What decides the widths, so a progress report measures nothing.
    private (bool, string, string, Visibility, Visibility) _room;

    private void PublishRoom()
    {
        var room = (HasMessage, Open.Text, Questions.Text, Questions.Visibility, Update.Visibility);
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

    /// <summary>Shows a refusal of something the person asked for. It stays until the person closes it.</summary>
    internal void ShowNotice(string message)
    {
        _notice = message;
        Show();
    }

    /// <summary>Shows that a newer release exists. The command is Check for updates, whose dialog offers its page.</summary>
    internal void ShowUpdate(string version, ICommand checkForUpdates)
    {
        Update.Command = checkForUpdates;
        _updateVersion = version;
        ShowUpdateText();
        Update.Visibility = Visibility.Visible;
        PublishRoom();
    }

    private void ShowUpdateText()
    {
        if (_updateVersion is not { } version)
            return;
        ToolTipService.SetToolTip(Update, Strings.Format("status", "update_tip", version));
        AutomationProperties.SetHelpText(Update, Strings.Format("status", "update_name", version));
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs change)
    {
        foreach (OperationActivity added in change.NewItems ?? Array.Empty<OperationActivity>())
            added.PropertyChanged += OnActivityChanged;
        foreach (OperationActivity removed in change.OldItems ?? Array.Empty<OperationActivity>())
        {
            removed.PropertyChanged -= OnActivityChanged;
            if (ReferenceEquals(_latestResult, removed))
                _latestResult = null;
        }
        Show();
    }

    private void OnActivityChanged(object? sender, PropertyChangedEventArgs change)
    {
        var activity = (OperationActivity)sender!;
        switch (change.PropertyName)
        {
            // An operation raises Action when it ends, and Turn when the engine starts, pauses or queues it.
            case nameof(OperationActivity.Action):
                if (activity.HasEnded)
                    _latestResult = activity;
                Show();
                break;
            case nameof(OperationActivity.Turn):
            case nameof(TransferActivity.Questions):
            case nameof(TransferActivity.MirrorQuestion):
                Show();
                break;
            case nameof(OperationActivity.Message) or nameof(OperationActivity.OverallFraction)
                or nameof(OperationActivity.CanAct) when ReferenceEquals(activity, _shown) && !activity.HasEnded:
                if (_notice is null)
                    ShowActivity(activity);
                if (change.PropertyName == nameof(OperationActivity.Message))
                    PublishWork();
                break;
        }
    }

    private void Show()
    {
        var active = 0;
        var questions = 0;
        OperationActivity? running = null;
        OperationActivity? waiting = null;
        foreach (var item in _operations.Items)
        {
            if (item.HasEnded)
                continue;
            active++;
            if (item.IsRunning)
                running ??= item;
            else
                waiting ??= item;
            questions += item.Questions.Count + (item is TransferActivity { MirrorQuestion: not null } ? 1 : 0);
        }

        Open.Text = active == 0 ? Strings.Get("status", "operations") : Strings.FormatCount("status", "operations", active);
        Questions.Text = Strings.FormatCount("status", "questions", questions);
        Questions.Visibility = questions == 0 ? Visibility.Collapsed : Visibility.Visible;

        _shown = running ?? waiting ?? _latestResult;
        var interrupted = _operations.Recovery?.Operations.Length ?? 0;
        if (_notice is { } notice)
            ShowText(Segoe.CircleX, Tone.Critical, notice, canClose: true);
        else if (_shown is { HasEnded: false } activity)
            ShowActivity(activity);
        else if (interrupted != 0)
            ShowText(Segoe.History, Tone.Caution, Strings.FormatCount("status", "interrupted", interrupted), canClose: false);
        else if (_shown is { } result)
            ShowText(CommandIcons.For(result.Kind), Tone.Neutral, result.Message, canClose: true);
        else
            Summary.Visibility = Visibility.Collapsed;
        _unfinished = active;
        PublishWork();
        PublishRoom();
    }

    private void PublishWork() => WorkChanged?.Invoke(_unfinished, _shown is { HasEnded: false } activity ? activity.Message : null);

    private void ShowActivity(OperationActivity activity)
    {
        Summary.Visibility = Visibility.Visible;
        Icon.Glyph = CommandIcons.For(activity.Kind);
        Icon.Tone = Tone.Neutral;
        SetText(activity.Message);

        var fraction = activity.OverallFraction;
        Progress.Visibility = fraction is not null || activity.IsRunning ? Visibility.Visible : Visibility.Collapsed;
        Progress.IsIndeterminate = fraction is null;
        Progress.Value = fraction ?? 0;
        Percent.Visibility = Progress.Visibility;
        Percent.Text = fraction is { } known ? Strings.Format("status", "percent", Math.Floor(known * 100)) : string.Empty;

        ShowAction(stops: true, activity.CanAct);
    }

    private void ShowText(string glyph, Tone tone, string text, bool canClose)
    {
        Summary.Visibility = Visibility.Visible;
        Icon.Glyph = glyph;
        Icon.Tone = tone;
        SetText(text);
        Progress.Visibility = Visibility.Collapsed;
        Percent.Visibility = Visibility.Collapsed;
        Act.Visibility = canClose ? Visibility.Visible : Visibility.Collapsed;
        if (canClose)
            ShowAction(stops: false, enabled: true);
    }

    private void SetText(string text)
    {
        if (Message.Text != text)
            Message.Text = text;
    }

    private void ShowAction(bool stops, bool enabled)
    {
        Act.Visibility = Visibility.Visible;
        Act.IsEnabled = enabled;
        if (_actionStops == stops)
            return;
        _actionStops = stops;
        ShowActionText();
    }

    private void ShowActionText()
    {
        if (_actionStops is not { } stops)
            return;
        Act.Glyph = stops ? CommandIcons.Stop : Segoe.X;
        Act.Text = stops ? Strings.Get("status", "stop") : Strings.Get("status", "hide");
        ToolTipService.SetToolTip(Act, stops ? Strings.Get("status", "stop_tip") : Strings.Get("status", "hide_tip"));
    }

    private void RunAction()
    {
        if (_notice is not null)
            _notice = null;
        else if (_shown is { HasEnded: false } activity)
        {
            _ = Services.Work.ObserveAsync(activity.StopAsync());
            return;
        }
        else
            _latestResult = null;
        Show();
    }
}
