using Syno.Files;
using Syno.SyCo.Models;
using Syno.SyCo.Services.Storage;

/// <summary>
/// Multi-Rename's saved renames and box histories: a file of an earlier version still loads, a damaged saved rename
/// leaves out only itself, and what Save writes loads again after a restart.
/// </summary>
static class RenameRulesChecks
{
    internal static async Task CheckAsync()
    {
        var folder = Directory.CreateTempSubdirectory("pSyCo-MultiRename-");
        try
        {
            var path = Path.Combine(folder.FullName, "multi-rename.json");
            await File.WriteAllTextAsync(path, """
                {
                  "saved": [
                    { "name": "Photos by date", "nameMask": "[YMD]_[C]", "digits": 3 },
                    { "name": "Broken", "nameMask": 12 },
                    "not a rename",
                    { "nameMask": "[N]" },
                    { "name": "photos BY date", "nameMask": "[N]" },
                    { "name": "Lowercase names", "case": "Lower", "digits": null }
                  ],
                  "history": { "name": ["[N]_old", "", 7, "[N]_old", "[C]"], "search": "not a list" }
                }
                """);
            var file = new RenameRulesFile(folder.FullName);
            var (rules, error) = await file.LoadAsync();
            Check(error is null, "A readable Multi-Rename file reported an error.");
            Check(rules.Saved.Select(saved => saved.Name).SequenceEqual(new[] { "Lowercase names", "Photos by date" }),
                "A damaged saved rename took other saved renames with it, or the list is not in alphabetical order.");
            var photos = rules.Find("photos by date")!.Fields;
            Check(photos == RenameFields.Default with { Name = "[YMD]_[C]", Digits = 3 },
                "A saved rename that an earlier version wrote without some members did not take their defaults.");
            Check(rules.Find("Lowercase names")!.Fields == RenameFields.Default with { Case = RenameCase.Lower, Digits = null },
                "A saved rename lost its case or its automatic digits.");
            Check(rules.NameMasks.SequenceEqual(new[] { "[N]_old", "[C]" }) && rules.Searches.IsEmpty,
                "A history text that cannot be read was not left out alone.");

            var changed = rules.Save("Photos by date", photos with { Step = 5 })
                .Delete("Lowercase names")
                .Remember(RenameFields.Default with { Name = "[C]", Search = "draft" });
            await file.SaveAsync(changed);
            var (reloaded, _) = await new RenameRulesFile(folder.FullName).LoadAsync();
            Check(reloaded.Saved is [{ Name: "Photos by date" } saved] && saved.Fields == photos with { Step = 5 } &&
                  reloaded.NameMasks.SequenceEqual(new[] { "[C]", "[N]_old" }) &&
                  reloaded.ExtensionMasks.SequenceEqual(new[] { "[E]" }) &&
                  reloaded.Searches.SequenceEqual(new[] { "draft" }) && reloaded.Replacements.IsEmpty,
                "Saved renames and histories did not survive a restart as they were saved.");

            await File.WriteAllTextAsync(path, "{ not json");
            var (damaged, damage) = await new RenameRulesFile(folder.FullName).LoadAsync();
            Check(damage is not null && damaged.Saved.IsEmpty, "A file that is not JSON did not load as empty rules with its error.");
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
