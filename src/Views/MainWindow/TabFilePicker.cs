using Microsoft.Windows.Storage.Pickers;
using Syno.SyCo.Services.Storage;

namespace Syno.SyCo.Views;

public sealed partial class MainWindow
{
    /// <summary>Asks where Save tabs to file writes (true), or which file Load tabs from file reads.</summary>
    /// <returns>The file's path; null when the person cancels.</returns>
    private async Task<string?> PickTabFileAsync(bool save)
    {
        string? path;
        if (save)
        {
            var picker = new FileSavePicker(AppWindow.Id)
            {
                SuggestedFileName = Strings.Get("tabs", "file_name"),
                DefaultFileExtension = TabSetFile.Extension,
            };
            picker.FileTypeChoices.Add(Strings.Get("tabs", "file_type"), [TabSetFile.Extension]);
            path = (await picker.PickSaveFileAsync())?.Path;
        }
        else
        {
            var picker = new FileOpenPicker(AppWindow.Id);
            picker.FileTypeFilter.Add(TabSetFile.Extension);
            picker.FileTypeFilter.Add("*");
            path = (await picker.PickSingleFileAsync())?.Path;
        }
        return _isClosing ? null : path;
    }
}
