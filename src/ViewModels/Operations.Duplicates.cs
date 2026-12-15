using Syno.Files;

namespace Syno.SyCo.ViewModels;

internal sealed partial class Operations
{
    /// <summary>Asks where to look and what makes files copies, then shows the duplicates in the panel in place of its
    /// folder. The search reads contents in the Transfers lane, so it never slows a copy.</summary>
    /// <param name="ask">Asks for the search with the panel's folder offered; null when the person cancels.</param>
    internal async Task FindDuplicatesAsync(Tab tab, Func<string, Task<DuplicateSearch?>> ask)
    {
        if (await ask(tab.Path) is not { } request)
            return;
        await tab.FindDuplicatesAsync(request.Folders, token => StartFindDuplicatesAsync(request, token));
    }

    private async Task<DuplicateFinding?> StartFindDuplicatesAsync(DuplicateSearch request, CancellationToken token)
    {
        if (_closing.IsCancellationRequested)
            return null;
        var session = (await RestoreSessionAsync()).Operations;
        return await Task.Run(() => session.StartFindDuplicates(request, token), token);
    }
}
