using System.Collections.Immutable;
using System.Text;
using System.Text.Json.Nodes;
using Syno.SyCo;
using Syno.SyCo.Models;
using Syno.SyCo.Services.Storage;
using Syno.SyCo.ViewModels;

/// <summary>Favorites are not lost after an update, a restart or an edit, and a hand-written file cannot exceed the limits.</summary>
static class FavoritesChecks
{
    internal static async Task CheckAsync()
    {
        var directory = Directory.CreateTempSubdirectory("pSyCo-Favorites-");
        try
        {
            var file = new ViewStateFile(directory.FullName);
            var path = Path.Combine(directory.FullName, "view-state.json");

            var earlier = await LoadAsync(new JsonArray(Encoded(@"D:\Work\Reports"), Encoded(@"C:\")));
            Check(Holds(earlier, new Favorite("Reports", @"D:\Work\Reports"), new Favorite(@"C:\", @"C:\")),
                "Favorites were lost, reordered or left without a title after an update.");

            ImmutableArray<FavoriteNode> tree =
            [
                new Favorite("Daily work", @"D:\Work"),
                new FavoriteSeparator(),
                new FavoriteGroup("Photos",
                    [new Favorite("Lisbon", @"D:\Photos\Lisbon"), new FavoriteGroup("Empty", []), new FavoriteSeparator()]),
                new Favorite("Last", @"\\server\share")
            ];
            await file.SaveAsync(new ViewState { Favorites = tree });
            Check((await file.LoadAsync()).State.Favorites.SequenceEqual(tree),
                "Favorites lost a group, a separator or their order after a restart.");

            var damaged = await LoadAsync(new JsonArray(
                new JsonObject { ["kind"] = "command", ["title"] = Encoded("Later version") },
                new JsonObject { ["kind"] = "favorite", ["folder"] = Encoded(@"D:\Untitled") },
                new JsonObject { ["kind"] = "favorite", ["title"] = Encoded("Relative"), ["folder"] = Encoded("here") },
                new JsonObject { ["kind"] = "group", ["children"] = new JsonArray(Node("Inside", @"D:\Inside")) },
                new JsonObject { ["kind"] = 3 }, null, Node("Good", @"D:\Good")));
            Check(Holds(damaged, new Favorite("Untitled", @"D:\Untitled"), new Favorite("Inside", @"D:\Inside"),
                new Favorite("Good", @"D:\Good")), "One unreadable favorite took others with it.");

            JsonNode deep = Node("Deepest", @"D:\Deepest");
            for (var level = 0; level < FavoriteTree.DepthLimit + 4; level++)
                deep = new JsonObject { ["kind"] = "group", ["title"] = Encoded("Level " + level), ["children"] = new JsonArray(deep) };
            var bounded = await LoadAsync(new JsonArray(deep));
            Check(Depth(bounded) == FavoriteTree.DepthLimit && FavoriteTree.Contains(bounded, @"D:\Deepest"),
                "A favorite in groups below the depth limit was lost, or the groups were not bounded.");

            var many = new JsonArray();
            for (var index = 0; index < FavoriteTree.NodeLimit + 10; index++)
                many.Add(Node("Folder " + index, @"D:\" + index));
            var full = await LoadAsync(new JsonArray(
                new JsonObject { ["kind"] = "group", ["title"] = Encoded("Many"), ["children"] = many }, Node("After", @"D:\After")));
            Check(FavoriteTree.Count(full) == FavoriteTree.NodeLimit, "A hand-written file exceeded the favorites limit.");
            Check(FavoriteTree.Toggle(full, @"D:\New").SequenceEqual(full) && !new FavoritesDraft(full).CanAdd,
                "A full favorites list took another entry.");

            CheckToggle(tree);
            CheckMoves(tree);

            async Task<ImmutableArray<FavoriteNode>> LoadAsync(JsonArray favorites)
            {
                await File.WriteAllTextAsync(path, new JsonObject { ["favorites"] = favorites }.ToJsonString());
                return (await file.LoadAsync()).State.Favorites;
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void CheckToggle(ImmutableArray<FavoriteNode> tree)
    {
        var removed = FavoriteTree.Toggle(tree, @"d:\photos\lisbon\");
        Check(!FavoriteTree.Contains(removed, @"D:\Photos\Lisbon") && FavoriteTree.Count(removed) == FavoriteTree.Count(tree) - 1,
            "Remove current folder kept the favorite in its group, or removed another entry.");
        Check(FavoriteTree.Toggle(tree, @"D:\New") is [.. var before, Favorite { Title: "New", Folder: @"D:\New" }] &&
            before.SequenceEqual(tree), "Add current folder changed the other favorites.");
    }

    private static void CheckMoves(ImmutableArray<FavoriteNode> tree)
    {
        var draft = new FavoritesDraft(tree);
        Check(draft.ToTree().SequenceEqual(tree), "Saving an unchanged edit changed the favorites.");

        var group = draft.Items[2];
        var last = draft.Items[3];
        draft.MoveIn(last);
        Check(last.Parent == group && group.Children[^1] == last && group.IsExpanded && draft.Count == FavoriteTree.Count(tree),
            "Moving a favorite into a group lost it or hid it.");
        draft.MoveUp(last);
        draft.MoveUp(last);
        Check(group.Children.IndexOf(last) == 1, "Moving a favorite up in its group put it elsewhere.");
        draft.MoveDown(last);
        draft.MoveDown(last);
        draft.MoveDown(last);
        Check(group.Children[^1] == last, "Moving a favorite down past the last place lost it.");
        draft.MoveOut(last);
        Check(draft.ToTree().SequenceEqual(tree), "Moving a favorite into a group and out again changed the favorites.");

        // Groups moved into one another stop at the depth limit, and every one of them stays.
        var nested = new FavoritesDraft([]);
        for (var index = 0; index <= FavoriteTree.DepthLimit; index++)
            nested.Add(FavoriteKind.Group, after: null, "Group " + index);
        while (nested.Items.Count > 1 && nested.CanMoveIn(nested.Items[^1]))
            nested.MoveIn(nested.Items[^1]);
        Check(nested.Count == FavoriteTree.DepthLimit + 1 && Depth(nested.ToTree()) <= FavoriteTree.DepthLimit,
            "Nesting groups lost one or went below the depth limit.");

        var blank = draft.Add(FavoriteKind.Favorite, after: null)!;
        Check(draft.Incomplete == blank, "A favorite without a title and a folder could be saved.");
        draft.ChangeFolder(blank, "\"D:\\Music\" ");
        Check(draft.Incomplete is null && blank is { Title: "Music", Folder: @"D:\Music" },
            "A pasted folder in quotes did not complete a new favorite.");
    }

    private static bool Holds(ImmutableArray<FavoriteNode> nodes, params FavoriteNode[] expected) =>
        nodes.AsEnumerable().SequenceEqual(expected);

    private static int Depth(ImmutableArray<FavoriteNode> nodes) =>
        nodes.OfType<FavoriteGroup>().Select(group => 1 + Depth(group.Children)).DefaultIfEmpty(0).Max();

    private static JsonObject Node(string title, string folder) =>
        new() { ["kind"] = "favorite", ["title"] = Encoded(title), ["folder"] = Encoded(folder) };

    private static string Encoded(string text) => Convert.ToBase64String(Encoding.Unicode.GetBytes(text));

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
