using System.ComponentModel;
using Syno.SynapseCommander.Panels;

namespace Syno.SynapseCommander.Shell;

public enum PageId
{
    Commander,
    Search
}

public sealed class MainViewModel : INotifyPropertyChanged
{
    private readonly List<PageId> _history = [PageId.Commander];

    public MainViewModel(Action exit, Side activeSide = Side.Left)
    {
        Commander = new(activeSide);
        Commands = new(this, exit);
    }

    public PageId Page => _history[^1];
    public bool CanGoBack => _history.Count > 1;
    public Commander Commander { get; }
    public Commands Commands { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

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

    internal void Back()
    {
        if (!CanGoBack)
            return;

        _history.RemoveAt(_history.Count - 1);
        PublishPage(couldGoBack: true);
    }

    private void PublishPage(bool couldGoBack)
    {
        PropertyChanged?.Invoke(this, new(nameof(Page)));
        if (CanGoBack != couldGoBack)
            PropertyChanged?.Invoke(this, new(nameof(CanGoBack)));
    }
}
