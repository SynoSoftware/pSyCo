using System.Collections.Immutable;
using System.Globalization;
using Syno.Files;

internal static class RenameRuleChecks
{
    internal static async Task RunAsync()
    {
        var midnight = new DateTimeOffset(2026, 12, 31, 23, 30, 0, TimeSpan.Zero);
        var context = new RenameContext(midnight, midnight, CultureInfo.InvariantCulture) { Zone = TimeZoneInfo.Utc };
        const string folder = @"C:\Photos\2026\Trip";
        var photo = new RenameRow(folder, new("a😀bc.TXT", FileAttributes.Normal, 42, midnight));
        var dottedFolder = new RenameRow(folder, new("My.Folder", FileAttributes.Directory, null, midnight));
        var sample = photo with { Entry = photo.Entry with { Name = "abc.txt" } };

        var basic = await Read("[[][N2]-[C9+1:3]-[P1-3][]]", "[L][E]");
        Require(await basic.PreviewAsync([photo, dottedFolder], context) is
            [RenameName.Changed { RelativePath: "[😀-009-Tri].txt" }, RenameName.Changed { RelativePath: "[y-010-Tri]" }],
            "Masks must count Unicode scalars, keep folder dots in the stem, and preserve separate extension casing.");
        Require(await Preview("[N02-9]", sample) is
            [RenameName.Changed { RelativePath: "000000bc.txt" }], "Short names must use the requested left padding.");
        Require(await Preview("[Caa+1/2]-[c3]", photo, dottedFolder, sample) is
            [RenameName.Changed { RelativePath: "aa-3.TXT" }, RenameName.Changed { RelativePath: "aa-3" },
             RenameName.Changed { RelativePath: "ab-3.txt" }], "The letter counter must advance in the captured row order.");

        var dates = await Read("[T4+1h][YMD]-[hm]-[C]");
        Require(dates.UsesDateTaken && await dates.PreviewAsync([photo, sample with { Taken = midnight }], context) is
            [RenameName.Invalid { Error: RenameNameError.MissingTaken }, RenameName.Changed { RelativePath: "20270101-0030-2.txt" }],
            "A missing capture date must leave one row alone and preserve the later row's counter.");

        var stepped = sample with { Step = @"Sub\step.txt" };
        Require(await Preview("[N]-[P]-[G]", stepped) is [RenameName.Changed { RelativePath: @"Sub\step-Trip-2026.txt" }],
            "After a step into a subfolder, the name must come from the step and [P] and [G] from the folders on disk.");
        var undated = sample with { Step = "20261231.txt" };
        var dated = sample with { Entry = sample.Entry with { Name = "other.txt" }, Taken = midnight };
        Require(await (await Read("[T4][YMD]")).PreviewAsync([undated, dated], context) is
                [RenameName.Invalid { Error: RenameNameError.MissingTaken },
                 RenameName.Numbered { RelativePath: "20261231 (2).txt", RequestedPath: "20261231.txt" }],
            "A stepped row the rule cannot name must keep its step's name, so another row that wants it is numbered.");

        var captured = context with { Clipboard = "Blue?Red", Variables = context.Variables.Add("TEMP", @"C:\scratch\") };
        var values = await Read(@"[%temp%\]-[X]-[S]-[B+0]");
        Require(values.UsesClipboard && await values.PreviewAsync([photo], captured) is
            [RenameName.Changed { RelativePath: "scratch-Blue_Red-42-C.TXT" }],
            "System values must come from the captured context and use the matching placeholder rules.");
        Require(await Preview("[X]", photo) is [RenameName.Invalid { Error: RenameNameError.MissingClipboard }],
            "A required clipboard value must keep the row when none was captured.");

        Require(await RenameRule.ParseAsync(new("[N]", "ab[Q]")) is
            RenameRuleParse.Invalid { Field: RenameField.Extension, Offset: 2, Length: 3, Error: RenameMaskError.Unknown } &&
            await RenameRule.ParseAsync(new("[N", "[E]")) is RenameRuleParse.Invalid { Error: RenameMaskError.Unclosed },
            "A malformed rule must identify the field and reject the whole preview.");
        Require(await Preview(@"Archive\..\[N]", sample) is [RenameName.Unchanged] &&
            await Preview(@"..\[N]", sample) is [RenameName.Changed { RelativePath: @"..\abc.txt" }] &&
            await Preview(@"..\[N]", sample with { Parent = @"C:\" }) is
                [RenameName.Invalid { Error: RenameNameError.InvalidPath }] &&
            await Preview("NUL", sample) is [RenameName.Invalid { Error: RenameNameError.InvalidPath }],
            "Preview must normalize folder segments, reject paths above the root, and reject Windows device names.");

        await CheckReplaceAsync(sample, context);
        await CheckCollisionsAsync(sample, context);

        async Task<ImmutableArray<RenameName>> Preview(string mask, params RenameRow[] rows)
        {
            var rule = await Read(mask);
            return await rule.PreviewAsync([.. rows], context);
        }
    }

    private static async Task CheckCollisionsAsync(RenameRow sample, RenameContext context)
    {
        var a = sample with { Entry = sample.Entry with { Name = "ab.txt" } };
        var b = sample with { Entry = sample.Entry with { Name = "ba.txt" } };
        var swap = await Read("[N2][N1]");
        Require(await swap.PreviewAsync([a, b], context, (_, name) => name is "ab.txt" or "ba.txt") is
            [RenameName.Changed { RelativePath: "ba.txt" }, RenameName.Changed { RelativePath: "ab.txt" }],
            "The batch must be allowed to claim names that other rows will give up.");
        Require(await swap.PreviewAsync([a with { Typed = "ab.txt" }, b], context) is
            [RenameName.Unchanged, RenameName.Numbered { RelativePath: "ab (2).txt" }],
            "A row whose typed name keeps the entry's own name must hold that name against the other rows.");
        var same = await Read("photo");
        Require(await same.PreviewAsync([a with { Typed = "other.txt" }, b], context) is
            [RenameName.Changed { RelativePath: "other.txt" }, RenameName.Changed { RelativePath: "photo.txt" }],
            "A typed name must free the rule's name for the next row.");
        var uppercase = await Read("[U][N]");
        Require(await uppercase.PreviewAsync([a], context, (_, name) => name.Equals("ab.txt", StringComparison.OrdinalIgnoreCase)) is
            [RenameName.Changed { RelativePath: "AB.txt" }], "A case-only change must keep its requested casing.");

        var archive = await Read(@"Archive\target");
        var occupied = new HashSet<string>(["TARGET.TXT", "target (2).txt"], StringComparer.OrdinalIgnoreCase);
        Require(await archive.PreviewAsync([a, b], context, (path, name) => path == Path.Join(sample.Parent, "Archive") &&
            occupied.Contains(name)) is
            [RenameName.Numbered { RelativePath: @"Archive\target (3).txt", RequestedPath: @"Archive\target.txt" },
             RenameName.Numbered { RelativePath: @"Archive\target (4).txt" }],
            "The preview must probe the resolved destination and reuse Keep Both's numbering in row order.");

        var full = new string('x', 254);
        var tooLong = await Read(full + "[C]", "");
        var stationary = b with { Entry = b.Entry with { Name = full + "1" } };
        Require(await tooLong.PreviewAsync([a, stationary, b], context, (_, name) => name == full + "2") is
            [RenameName.Invalid { Error: RenameNameError.NumberingUnavailable },
             RenameName.Invalid { Error: RenameNameError.NumberingUnavailable }, RenameName.Changed],
            "If numbering cannot fit, the failed row must keep its name and displace any earlier claim to it.");

        const int count = 10_000;
        var rows = Enumerable.Range(0, count).Select(index =>
            sample with { Entry = sample.Entry with { Name = $"source{index}.txt" } }).ToImmutableArray();
        var repeated = await Read("target");
        var probes = 0;
        var preview = await repeated.PreviewAsync(rows, context, (_, _) =>
        {
            probes++;
            return false;
        });
        Require(preview[0] is RenameName.Changed { RelativePath: "target.txt" } &&
            preview[^1] is RenameName.Numbered { RelativePath: "target (10000).txt" } && probes == count,
            "Repeated collisions must keep their numbering cursor and probe each candidate only once.");
    }

    private static async Task<RenameRule> Read(string mask, string extension = "[E]") =>
        ((RenameRuleParse.Ready)await RenameRule.ParseAsync(new(mask, extension))).Rule;

    private static async Task CheckReplaceAsync(RenameRow sample, RenameContext context)
    {
        Require(await Preview("Ä ö X.txt", new("ä|ö|x", "ae|oe")) is [RenameName.Changed { RelativePath: "ae oe .txt" }] &&
            await Preview("a (1) b (2).txt", new("(*)", "")) is [RenameName.Changed { RelativePath: "a  b .txt" }] &&
            await Preview("a😀cadc.txt", new("a?c", "-")) is [RenameName.Changed { RelativePath: "--.txt" }],
            "Plain pairs must run in order, with literal replacements and Unicode wildcards.");
        Require(await Preview("aaa.a", new("a|b", "b|$1") { FirstOnly = true }) is
            [RenameName.Changed { RelativePath: "$1aa.a" }] &&
            await Preview("abcb.txt", new("b*", "") { MatchCase = true }) is [RenameName.Changed { RelativePath: "a.txt" }],
            "Each pair must honor First only and a trailing star must consume the rest of its input.");

        var groups = new RenameReplace(@"(\w+)-(?<day>\d+)", @"\U$1 ${day} $1$$") { RegularExpression = true };
        Require(await Preview("ab-12 x.txt", groups) is [RenameName.Changed { RelativePath: "AB 12 ab$ x.txt" }] &&
            await Preview("ab-12 x.txt", groups with { WholeName = true, Replacement = "$2" }) is
                [RenameName.Changed { RelativePath: "12.txt" }] &&
            await Preview("no match.txt", groups with { WholeName = true }) is [RenameName.Unchanged],
            "Group case directives must affect one group and replace the full selected scope only when requested.");
        Require(await Preview("ab-12 x.txt", new(@"(?P<word>\pL+)-(?P<day>\d+)", "${day}-${word}") { RegularExpression = true }) is
            [RenameName.Changed { RelativePath: "12-ab x.txt" }] &&
            await RenameRule.ParseAsync(new("[N]", "[E]"), transform: new RenameTransform(new(@"[a-z&&[^x]]", "") { RegularExpression = true })) is
                RenameRuleParse.InvalidExpression { Field: RenameField.Search, Offset: 4 },
            "An expression must read as Search's regex: does, and refuse what .NET would read differently.");
        Require(await Preview("the blue AND gold.JPG", new("JPG", "BIN") { IncludeExtension = true }, RenameCase.Title) is
            [RenameName.Changed { RelativePath: "The Blue and Gold.BIN" }],
            "Final title case must follow replacement and preserve the resulting extension.");

        var invalid = new RenameTransform(new("(", "") { RegularExpression = true });
        Require(await RenameRule.ParseAsync(new("[N]", "[E]"), transform: invalid) is
            RenameRuleParse.InvalidExpression { Field: RenameField.Search },
            "A broken expression must be reported before any rows are previewed.");
        Require(await Preview("aaaaaaaaa.txt", new("a", new string('b', 4096))) is
            [RenameName.Invalid { Error: RenameNameError.InvalidPath }],
            "Replacement expansion must honor the path limit.");

        async Task<ImmutableArray<RenameName>> Preview(string name, RenameReplace replace,
            RenameCase casing = RenameCase.Unchanged)
        {
            var parsed = await RenameRule.ParseAsync(new("[N]", "[E]"), transform: new(replace, casing));
            var rule = ((RenameRuleParse.Ready)parsed).Rule;
            return await rule.PreviewAsync([sample with { Entry = sample.Entry with { Name = name } }], context);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
