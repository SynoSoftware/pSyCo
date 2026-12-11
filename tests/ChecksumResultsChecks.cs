using Syno.Files;
using Syno.SyCo;
using Syno.SyCo.ViewModels;

/// <summary>What Verify checksums shows for each listed file, driven by outcomes the check makes, so no disk is read.</summary>
static class ChecksumResultsChecks
{
    private const string Folder = @"D:\Photos";
    private const string ListFile = @"D:\Photos\Lisbon.sha256";

    internal static void Check()
    {
        ChecksumCheck[] checks =
        [
            Listed(@"D:\Photos\a.jpg", new ChecksumOutcome.Match(), 1),
            Listed(@"D:\Photos\b.jpg", new ChecksumOutcome.Mismatch("00"), 2),
            Listed(@"D:\Photos\Raw\c.nef", new ChecksumOutcome.Missing(), 3),
            Listed(@"D:\Photos\d.jpg", new ChecksumOutcome.ReadFailed(unchecked((int)0x80070020)), 4),
            Listed(@"D:\Photos\e.jpg", new ChecksumOutcome.Unsupported("SHA224"), 5),
        ];

        var results = new ChecksumResults(Folder);
        results.Show(checks[..2]);
        Require(results.IsRunning && results.Verdict is null && results.Rows.Count == 2 &&
                results.Summary == "Checking… 1 OK · 1 different",
            "The outcomes that arrived while Verify runs were not listed with their totals at once.");
        Require(results.Rows[0].State == ChecksumState.Matches && results.Rows[1].State == ChecksumState.Different &&
                results.Rows[1].Detail.Length > 0 && results.Rows[0].Detail.Length == 0,
            "A file whose checksum is different was shown as OK, or a matching file as a problem.");

        results.Show(checks);
        var missing = results.Rows.SingleOrDefault(static row => row.State == ChecksumState.Missing);
        Require(missing is { Name: @"Raw\c.nef", LineText: "3" } && missing.Detail.Length > 0,
            "A missing file was not listed by its path below the checksum file's folder, with its line and the reason.");
        Require(results.Rows.Count == 5 && results.Rows[3].State == ChecksumState.ReadFailed &&
                results.Rows[4].State == ChecksumState.NotChecked,
            "A file that could not be read, or a line of an unsupported kind, was dropped or shown as another outcome.");

        var version = results.ListVersion;
        results.ProblemsOnly = true;
        Require(results.ListVersion != version && results.Rows.Count == 4 &&
                results.Rows.All(static row => row.State != ChecksumState.Matches),
            "Problems only still showed a matching file, or hid a problem.");
        results.Show([.. checks, Listed(@"D:\Photos\f.jpg", new ChecksumOutcome.Match(), 6)]);
        Require(results.Rows.Count == 4, "A matching file that arrived while Problems only was on was shown.");

        results.End(new ChecksumVerifyReport([.. checks, Listed(@"D:\Photos\f.jpg", new ChecksumOutcome.Match(), 6),
            Listed(@"D:\Photos\g.jpg", new ChecksumOutcome.Mismatch("01"), 7)], Stopped: false));
        Require(!results.IsRunning && results.Verdict == ChecksumState.Different && results.Rows.Count == 5 &&
                results.Summary == "2 OK · 2 different · 1 missing · 1 can't be read · 1 not checked",
            "The final report's last outcomes were not listed, or the totals did not count every outcome.");

        var stopped = new ChecksumResults(Folder);
        stopped.Show(checks[..1]);
        stopped.End(new ChecksumVerifyReport([.. checks[..1]], Stopped: true));
        Require(stopped.Rows.Count == 1 && stopped.Verdict == ChecksumState.NotChecked &&
                stopped.Summary.StartsWith("Stopped.", StringComparison.Ordinal),
            "A stopped Verify dropped the files it checked, or claimed that every file matches.");

        var failed = new ChecksumResults(Folder);
        failed.Show(checks[..1]);
        failed.End(report: null);
        Require(failed.Rows.Count == 1 && failed.Verdict == ChecksumState.NotChecked,
            "A Verify that failed hid the files it had already checked, or claimed that every file matches.");

        var good = new ChecksumResults(Folder);
        good.End(new ChecksumVerifyReport([checks[0], Listed(@"D:\Photos\f.jpg", new ChecksumOutcome.Match(), 6)], Stopped: false));
        Require(good.Verdict == ChecksumState.Matches && good.Summary == "All 2 files match.",
            "A Verify where every file matches did not say so.");
    }

    private static ChecksumCheck Listed(string path, ChecksumOutcome outcome, int line) =>
        new(path, ChecksumKind.Sha256, outcome, ListFile, line);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
