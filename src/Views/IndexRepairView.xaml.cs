using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Syno.SyCo.Services;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

/// <summary>
/// The cause of a failed search and its fix, in Search's empty area. It keeps the index state read while Search
/// shows its failure, and runs the search again once the service answers.
/// </summary>
public sealed partial class IndexRepairView : UserControl
{
    private IndexHealth? _health;
    private bool _isPageShown;

    public IndexRepairView()
    {
        InitializeComponent();
        // Search shows this view only while its search failed.
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => Watch());
    }

    /// <param name="retry">Runs the failed search again.</param>
    internal void Attach(IndexHealth health, Func<Task> retry)
    {
        _health = health;
        health.PropertyChanged += (_, _) => Update();
        health.Recovered += () =>
        {
            if (IsWatching)
                _ = Work.ObserveAsync(retry());
        };
        Update();
        Watch();
    }

    internal void SetShown(bool shown)
    {
        _isPageShown = shown;
        Watch();
    }

    private bool IsWatching => _isPageShown && Visibility == Visibility.Visible;

    private void Watch() => _health?.SetViewing(IndexViewer.SearchFailure, IsWatching);

    private void Update()
    {
        var health = _health!;
        Body.Visibility = health.Health is IndexServiceHealth.Checking or IndexServiceHealth.Answering
            ? Visibility.Collapsed : Visibility.Visible;
        Cause.Text = health.Headline;
        Instruction.Text = health.FixMessage.Length > 0 ? health.FixMessage : health.Detail;
        Instruction.Visibility = IndexServiceView.HasText(Instruction.Text);
        FixButton.Visibility = health.HasFix ? Visibility.Visible : Visibility.Collapsed;
        FixButton.IsEnabled = health.CanFix;
        FixButton.Text = health.FixCaption;
        FixButton.Glyph = IndexServiceView.FixGlyph(health.Fix);
        ToolTipService.SetToolTip(FixButton, health.FixTooltip);
    }

    private void OnFix(object sender, RoutedEventArgs args)
    {
        if (_health is { } health)
            _ = Work.ObserveAsync(health.RunFixAsync());
    }
}
