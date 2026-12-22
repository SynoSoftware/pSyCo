using Syno.Files;

namespace Syno.SyCo.ViewModels;

/// <summary>What the saves of a Compare window ask the person.</summary>
/// <param name="SaveChanges">Whether to save the unsaved changes of the named files, before the window closes.</param>
/// <param name="SaveChangedFile">Whether to save to another file, because another program changed this one.</param>
/// <param name="PickFile">Where to save a side, offered next to its file; null when the person cancels.</param>
internal sealed record CompareQuestions(Func<string, Task<SaveChoice>> SaveChanges, Func<string, Task<bool>> SaveChangedFile,
    Func<string, Task<string?>> PickFile);

/// <summary>The saves of one Compare window: each waits for the line that is still being typed, never writes over a file that
/// another program changed, and says whether every requested side ended saved.</summary>
internal sealed class CompareSaves(CompareDocument document, CompareQuestions questions)
{
    private Task<bool>? _settling;

    /// <summary>Saves each changed side to its own file.</summary>
    internal async Task<bool> SaveAsync()
    {
        await document.HasUnsavedChangesAsync();
        return await ResolveAsync(await document.SaveChangesAsync());
    }

    internal Task<bool> SaveSideAsync(CompareSide side) => SaveSideAsync(side, new ComparisonSaveTarget.Original());

    internal async Task<bool> SaveSideAsAsync(CompareSide side)
    {
        if (await questions.PickFile(document.PathOf(side)) is not { } path || !document.IsShown)
            return false;
        // The picker already asked whether to replace a file that has the chosen name.
        return await SaveSideAsync(side, new ComparisonSaveTarget.NewFile(path) { ReplacesExisting = true });
    }

    /// <summary>
    /// Asks once whether to save the unsaved changes, before the window closes or pSyCo exits. While the question is open,
    /// another caller gets its answer.
    /// </summary>
    /// <returns>True when the window may close.</returns>
    internal Task<bool> SettleAsync() => _settling is { IsCompleted: false } asking ? asking : _settling = AskAsync();

    private async Task<bool> AskAsync()
    {
        if (!await document.HasUnsavedChangesAsync())
            return true;
        return await questions.SaveChanges(document.ChangedNames) switch
        {
            SaveChoice.Save => await SaveAsync(),
            SaveChoice.DontSave => true,
            _ => false
        };
    }

    private async Task<bool> SaveSideAsync(CompareSide side, ComparisonSaveTarget target)
    {
        await document.HasUnsavedChangesAsync();
        return await ResolveAsync(await document.SaveAsync(side == CompareSide.Left ? target : null,
            side == CompareSide.Right ? target : null));
    }

    /// <summary>A side that another program changed after Compare read it is never written over; the person chooses whether its
    /// changes go to another file.</summary>
    private async Task<bool> ResolveAsync(CompareSaveResult result)
    {
        var saved = result.IsSaved;
        foreach (var side in result.ChangedOnDisk)
            saved &= document.IsShown && await questions.SaveChangedFile(document.PathOf(side)) && await SaveSideAsAsync(side);
        return saved;
    }
}
