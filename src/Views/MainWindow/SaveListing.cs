using Microsoft.UI;
using Syno.SyCo.ViewModels;
using Windows.Storage.Pickers;

namespace Syno.SyCo.Views;

public sealed partial class MainWindow
{
    /// <summary>Asks where Save listing writes, offering the Search page's export formats.</summary>
    /// <returns>The file and the format its type names; null when the person cancels.</returns>
    private async Task<ListingFile?> PickListingFileAsync(string suggestedName)
    {
        var picker = new FileSavePicker { SuggestedFileName = suggestedName, DefaultFileExtension = ".csv" };
        foreach (var (label, extension, _) in SearchPage.ExportFormats)
            picker.FileTypeChoices.Add(label, [extension]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Win32Interop.GetWindowFromWindowId(AppWindow.Id));
        if (await picker.PickSaveFileAsync() is not { } file || _isClosing)
            return null;
        var format = SearchPage.ExportFormats.FirstOrDefault(choice =>
            string.Equals(choice.Extension, file.FileType, StringComparison.OrdinalIgnoreCase)).Format;
        return new ListingFile(file.Path, format);
    }
}
