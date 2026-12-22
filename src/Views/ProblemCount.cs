using System.ComponentModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Syno.SyCo.ViewModels;

namespace Syno.SyCo.Views;

/// <summary>A cell of the folder grid: how many problems of one reason a folder has. It is blank for none, and dimmed while the
/// person chose another reason of the folder.</summary>
public sealed partial class ProblemCount : UserControl
{
    public static readonly DependencyProperty FolderProperty = DependencyProperty.Register(nameof(Folder), typeof(ProblemFolder),
        typeof(ProblemCount), new PropertyMetadata(null, static (cell, change) =>
            ((ProblemCount)cell).Follow((ProblemFolder?)change.OldValue, (ProblemFolder?)change.NewValue)));

    private readonly TextBlock _text = new()
    {
        Style = (Style)Application.Current.Resources["BodyTextStyle"],
        TextAlignment = TextAlignment.Right
    };

    public ProblemCount()
    {
        IsTabStop = false;
        // The whole cell takes a press, not only the digits.
        Content = new Grid { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Children = { _text } };
    }

    public ProblemFolder? Folder
    {
        get => (ProblemFolder?)GetValue(FolderProperty);
        set => SetValue(FolderProperty, value);
    }

    /// <summary>The column's reason.</summary>
    public ProblemReason Reason
    {
        get;
        set
        {
            field = value;
            Show();
        }
    }

    internal bool IsBlank => _text.Text.Length == 0;

    private void Follow(ProblemFolder? before, ProblemFolder? folder)
    {
        if (before is not null)
            before.PropertyChanged -= OnFolderChanged;
        if (folder is not null)
            folder.PropertyChanged += OnFolderChanged;
        Show();
    }

    private void OnFolderChanged(object? sender, PropertyChangedEventArgs change) => Show();

    private void Show()
    {
        var count = Folder?.CountOf(Reason) ?? 0;
        _text.Text = count == 0 ? string.Empty : count.ToString("N0", CultureInfo.CurrentCulture);
        _text.Opacity = Folder?.ChosenReason is { } chosen && chosen != Reason ? 0.4 : 1;
        AutomationProperties.SetName(_text, count == 0 ? string.Empty : ProblemFacts.Short(Reason, count));
    }
}
