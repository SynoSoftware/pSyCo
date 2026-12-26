using System.ComponentModel;
using Syno.Files;
using Syno.SyCo.Commands;
using Syno.SyCo.Models;
using Syno.SyCo.Services.Desktop;

namespace Syno.SyCo.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged
{
    private readonly List<PageId> _history = [PageId.Commander];

    internal MainViewModel(Action exit, Commander commander, Action<Side, FolderMenu> showMenu,
        Func<EntryNamePrompt, Task<string?>> requestName, Func<Tab, Task>? requestDelete = null,
        Func<Tab, FileOperationKind, Task>? requestTransfer = null, Action<Side>? editPath = null,
        CommandActions? actions = null, InspectorLayout? searchInspector = null)
    {
        SearchInspector = searchInspector ?? InspectorLayout.Default;
        Commander = commander;
        CommandLine = new(commander, CommandPrompt.LaunchAsync);
        Commands = new(this, exit, showMenu, requestName, requestDelete, requestTransfer, editPath, actions);
    }

    public PageId Page => _history[^1];
    public bool CanGoBack => _history.Count > 1;

    /// <summary>The person closed the window and it stays hidden in the notification area until it returns.</summary>
    internal bool IsInNotificationArea { get; private set; }

    /// <summary>
    /// The page the person sees: <see cref="Page"/>, or null while the window is in the notification area. A page's
    /// model works only while this is its page.
    /// </summary>
    internal PageId? VisiblePage => IsInNotificationArea ? null : Page;

    public Commander Commander { get; }
    internal CommandLine CommandLine { get; }
    public CommandTable Commands { get; }

    /// <summary>The Search page's results, the active list while that page shows; null until it first shows.</summary>
    internal Search? Results { get; private set; }

    /// <summary>The inspector pane below the Search results. Its height is the one the person chose; the page shows
    /// less where the window leaves less room.</summary>
    internal InspectorLayout SearchInspector { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void ToggleSearchInspector() =>
        SetSearchInspector(SearchInspector with { IsOpen = !SearchInspector.IsOpen });

    internal void SetSearchInspectorHeight(double height)
    {
        if (double.IsFinite(height) && height > 0)
            SetSearchInspector(SearchInspector with { Height = Math.Min(height, InspectorLayout.MaxHeight) });
    }

    private void SetSearchInspector(InspectorLayout layout)
    {
        if (layout == SearchInspector)
            return;
        SearchInspector = layout;
        PropertyChanged?.Invoke(this, new(nameof(SearchInspector)));
    }

    internal void SetResults(Search results)
    {
        Results = results;
        PropertyChanged?.Invoke(this, new(nameof(Results)));
    }

    internal void Show(PageId page)
    {
        if (Page == page)
            return;

        var couldGoBack = CanGoBack;
        var index = _history.IndexOf(page);
        if (index < 0)
            _history.Add(page);
        else
            _history.RemoveRange(index + 1, _history.Count - index - 1);

        PublishPage(couldGoBack);
    }

    /// <summary>Shows the File operations page on its Not done by reason tab, which lists the files that were not done.</summary>
    /// <param name="firstQuestion">Selects the first file that waits for an answer.</param>
    internal void ShowNotDone(bool firstQuestion = false)
    {
        Show(PageId.Operations);
        NotDoneRequested?.Invoke(firstQuestion);
    }

    /// <summary>Raised after the File operations page became the page, when it is to open Not done by reason. The
    /// argument tells whether the first file that waits for an answer is to be selected.</summary>
    internal event Action<bool>? NotDoneRequested;

    /// <summary>Shows the File operations page on the tab of one queue, Transfers or Deletes.</summary>
    internal void ShowLane(OperationLane lane)
    {
        Show(PageId.Operations);
        LaneRequested?.Invoke(lane);
    }

    /// <summary>Raised after the File operations page became the page, when it is to open a queue's tab.</summary>
    internal event Action<OperationLane>? LaneRequested;

    internal void Back()
    {
        if (!CanGoBack)
            return;

        _history.RemoveAt(_history.Count - 1);
        PublishPage(couldGoBack: true);
    }

    internal void SetInNotificationArea(bool isInNotificationArea)
    {
        if (IsInNotificationArea == isInNotificationArea)
            return;
        IsInNotificationArea = isInNotificationArea;
        PropertyChanged?.Invoke(this, new(nameof(IsInNotificationArea)));
        PropertyChanged?.Invoke(this, new(nameof(VisiblePage)));
    }

    private void PublishPage(bool couldGoBack)
    {
        // Commander follows Page, not VisiblePage: in the notification area a size calculation or a comparison the
        // person started goes on, and its folder watches do no work while nothing changes.
        Commander.SetShown(Page == PageId.Commander);
        PropertyChanged?.Invoke(this, new(nameof(Page)));
        if (CanGoBack != couldGoBack)
            PropertyChanged?.Invoke(this, new(nameof(CanGoBack)));
        if (!IsInNotificationArea)
            PropertyChanged?.Invoke(this, new(nameof(VisiblePage)));
    }
}
