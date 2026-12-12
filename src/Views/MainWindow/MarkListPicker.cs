using Microsoft.Windows.Storage.Pickers;
using Syno.SyCo.Services.Storage;

namespace Syno.SyCo.Views;

public sealed partial class MainWindow
{
    /// <summary>Asks where Save selection to file writes (true), or which file Load selection from file reads.</summary>
    /// <returns>The file's path; null when the person cancels.</returns>
    private async Task<string?> PickMarkListAsync(bool save)
    {
        string? path;
        if (save)
        {
            var picker = new FileSavePicker(AppWindow.Id)
            {
                SuggestedFileName = Strings.Get("mark_list", "file_name"),
                DefaultFileExtension = MarkListFile.Extension,
            };
            picker.FileTypeChoices.Add(Strings.Get("mark_list", "file_type"), [MarkListFile.Extension]);
            path = (await picker.PickSaveFileAsync())?.Path;
        }
        else
        {
            var picker = new FileOpenPicker(AppWindow.Id);
            picker.FileTypeFilter.Add(MarkListFile.Extension);
            picker.FileTypeFilter.Add("*");
            path = (await picker.PickSingleFileAsync())?.Path;
        }
        return _isClosing ? null : path;
    }
}
