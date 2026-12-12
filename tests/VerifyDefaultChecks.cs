using Syno.SyCo;
using Syno.SyCo.Models;
using Syno.SyCo.Services.Storage;

/// <summary>
/// The Verify default of the Copy and Move question: off in a settings file from an earlier version, a value this
/// version cannot read falls back alone, and a change survives a restart.
/// </summary>
static class VerifyDefaultChecks
{
    internal static async Task CheckAsync()
    {
        var folder = Directory.CreateTempSubdirectory("pSyCo-VerifyDefault-");
        try
        {
            var path = Path.Join(folder.FullName, "settings.json");
            await File.WriteAllTextAsync(path, """{ "theme": "Dark" }""");
            Check(!(await PreferencesFile.OpenAsync(folder.FullName)).Current.VerifyCopies,
                "A settings file from an earlier version turned Verify on.");

            await File.WriteAllTextAsync(path, """{ "theme": "Dark", "verifyCopies": "yes" }""");
            var file = await PreferencesFile.OpenAsync(folder.FullName);
            Check(file.LoadError is null && file.Current is { Theme: Theme.Dark, VerifyCopies: false },
                "A Verify default this version cannot read did not fall back alone.");

            // The value that was not read must not also stay as an unknown member: the file would name it twice.
            await file.UpdateAsync(current => current with { VerifyCopies = true });
            var restarted = await PreferencesFile.OpenAsync(folder.FullName);
            Check(restarted.LoadError is null && restarted.Current is { Theme: Theme.Dark, VerifyCopies: true },
                "The Verify default did not survive a restart.");
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
