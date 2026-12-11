using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Syno.SyCo.Models;
using Syno.SyCo.Services;

namespace Syno.SyCo.Views;

public sealed partial class MainWindow
{
    private int _startRequest;

    /// <summary>Comes forward and does what a start of pSyCo asked, this process's own start or a later one.</summary>
    /// <returns>False when the window is ending, so a later start waits for the data folder instead.</returns>
    internal bool Accept(StartRequest request)
    {
        if (_isClosing)
            return false;

        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        Activate();
        if (Root.IsLoaded)
            Apply(request);
        else
            Root.Loaded += ApplyOnLoaded;
        return true;

        // Runs after OnLoaded, so the request's folder replaces the saved folder that OnLoaded opens.
        void ApplyOnLoaded(object sender, RoutedEventArgs args)
        {
            Root.Loaded -= ApplyOnLoaded;
            if (!_isClosing)
                Apply(request);
        }
    }

    private void Apply(StartRequest request)
    {
        var generation = ++_startRequest;
        var problems = request.Problems;
        switch (request.Action)
        {
            case StartAction.Search search:
                _model.Show(PageId.Search);
                _ = Work.ObserveAsync(_search!.FindNowAsync(search.Text));
                break;
            case StartAction.Reveal reveal:
                _ = Work.ObserveAsync(ShowInCommanderAsync(reveal.Path));
                break;
            case StartAction.Open open:
                _ = Work.ObserveAsync(OpenPathAsync(open.Path, generation));
                break;
            case StartAction.Compare:
                problems = problems.Add("“--compare” was not used, because this pSyCo has no Compare window yet.");
                break;
        }
        if (!problems.IsEmpty)
            _status.ShowNotice("pSyCo could not use part of its command line. " + string.Join(" ", problems));
    }

    /// <summary>Opens a folder in the active panel, or a file's folder with the cursor on the file.</summary>
    private async Task OpenPathAsync(string path, int generation)
    {
        var isFile = await Task.Run(() => File.Exists(path));
        if (_isClosing || generation != _startRequest)
            return;
        if (isFile)
        {
            await ShowInCommanderAsync(path);
            return;
        }
        _model.Show(PageId.Commander);
        await _model.Commander.ActiveTab.NavigateAsync(path);
    }
}
