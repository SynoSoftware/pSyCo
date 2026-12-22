using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

/// <summary>The bar over the end of the page that shows one warning about writing. It never takes the focus by itself.</summary>
public sealed partial class WarningBar : UserControl
{
    private readonly WriteWarnings _model;
    private readonly Action<WriteWarning> _show;
    private WriteWarning? _shown;

    /// <param name="show">Goes to what the warning is about.</param>
    internal WarningBar(WriteWarnings model, Action<WriteWarning> show)
    {
        _model = model;
        _show = show;
        InitializeComponent();
        model.Changed += Show;
        Loaded += (_, _) =>
        {
            Strings.Changed += Show;
            Show();
        };
        Unloaded += (_, _) => Strings.Changed -= Show;
    }

    /// <summary>The root of the XAML's text bindings.</summary>
    internal Catalogue Catalogue => Catalogue.Shared;

    /// <summary>Raised before the bar goes while one of its buttons has the focus, so the window can give the focus to its page.</summary>
    internal event Action? LosesFocus;

    private void Show()
    {
        var hadFocus = ShowButton.FocusState != FocusState.Unfocused || CloseButton.FocusState != FocusState.Unfocused;
        var isNew = _model.Current is { } current && current.Subject != _shown?.Subject;
        _shown = _model.Current;
        if (_shown is not { } warning)
        {
            if (hadFocus)
                LosesFocus?.Invoke();
            Visibility = Visibility.Collapsed;
            return;
        }

        Heading.Text = warning.Title;
        Message.Text = warning.Message;
        ToolTipService.SetToolTip(Message, warning.EntryPath is { } path ? $"{warning.Message}\n{path}" : warning.Message);
        ToolTipService.SetToolTip(ShowButton, warning.ActionTip);
        AutomationProperties.SetHelpText(ShowButton, warning.ActionTip);
        // The focus moves before its button goes, or WinUI would send it to the start of the window.
        if (warning.Action is null && ShowButton.FocusState is var state && state != FocusState.Unfocused)
            CloseButton.Focus(state);
        ShowButton.Visibility = warning.Action is null ? Visibility.Collapsed : Visibility.Visible;
        Visibility = Visibility.Visible;
        if (isNew)
            FrameworkElementAutomationPeer.CreatePeerForElement(Message)?.RaiseNotificationEvent(
                AutomationNotificationKind.Other, AutomationNotificationProcessing.ImportantMostRecent,
                $"{warning.Title}. {warning.Message}", "WriteWarning");
    }

    private void OnShow(object sender, RoutedEventArgs args) => _show(_shown!);

    private void OnClose(object sender, RoutedEventArgs args) => _model.Dismiss(_shown!);
}
