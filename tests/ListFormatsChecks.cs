using System.Globalization;
using Syno.SyCo;
using Syno.SyCo.Models;

/// <summary>
/// Relative dates name the local calendar day, whatever the hour: today, yesterday and tomorrow change at midnight,
/// also across a year, and every other day shows the Windows short date and time.
/// </summary>
static class ListFormatsChecks
{
    internal static void Check()
    {
        var german = CultureInfo.GetCultureInfo("de-DE");
        var today = new DateOnly(2026, 12, 11);
        string Relative(int year, int month, int day, int hour, int minute) =>
            ListFormats.Date(new DateTime(year, month, day, hour, minute, 0), DateFormat.Relative, german, today);

        Check(Relative(2026, 12, 11, 0, 0) == "Today 00:00" && Relative(2026, 12, 11, 23, 59) == "Today 23:59",
            "A time today was not named Today with its time.");
        Check(Relative(2026, 12, 10, 23, 59) == "Yesterday 23:59" && Relative(2026, 12, 10, 0, 0) == "Yesterday 00:00",
            "A time on the day before was not named Yesterday with its time.");
        Check(Relative(2026, 12, 9, 23, 59) == "09.12.2026 23:59",
            "A time two days before was named relatively instead of by its date.");
        Check(Relative(2026, 12, 12, 0, 0) == "Tomorrow 00:00" && Relative(2026, 12, 13, 0, 0) == "13.12.2026 00:00",
            "A date in the future was not named Tomorrow on the next day and by its date after it.");
        Check(ListFormats.Date(new DateTime(2026, 12, 31, 23, 59, 0), DateFormat.Relative, german, new DateOnly(2027, 1, 1)) ==
            "Yesterday 23:59", "The last day of a year was not Yesterday on the first day of the next.");
    }

    /// <summary>
    /// A narrow date column: the full date shows while it fits; otherwise gozler-ui's short label, whose borders are a
    /// minute, an hour and the local calendar day; the absolute formats drop the time; Windows' short date has nothing shorter.
    /// </summary>
    internal static void CheckShortDates()
    {
        var german = CultureInfo.GetCultureInfo("de-DE");
        var now = new DateTimeOffset(2026, 12, 11, 23, 30, 0, TimeSpan.Zero);
        string? Short(DateTimeOffset time, DateFormat format = DateFormat.Relative) =>
            ListFormats.ShortDate(time, format, german, now, TimeZoneInfo.Utc);
        string? Ago(TimeSpan before) => Short(now - before);

        Check(Ago(TimeSpan.FromSeconds(59)) == "Now" && Ago(TimeSpan.FromSeconds(-59)) == "Now",
            "A time within a minute either way was not Now.");
        Check(Ago(TimeSpan.FromSeconds(60)) == "1 min ago" && Ago(TimeSpan.FromSeconds(-60)) == "In 1 min",
            "A time a minute away did not count one minute.");
        Check(Ago(TimeSpan.FromMinutes(59) + TimeSpan.FromSeconds(59)) == "59 min ago" && Ago(TimeSpan.FromMinutes(60)) == "1 hr ago",
            "The hour did not start at 60 minutes.");
        Check(Ago(TimeSpan.FromHours(23)) == "23 hr ago", "A time earlier today did not count its hours.");
        Check(Short(new DateTimeOffset(2026, 12, 10, 23, 59, 0, TimeSpan.Zero)) == "Yesterday" &&
            Short(new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero)) == "Yesterday",
            "A time on the day before was not Yesterday.");
        Check(Short(new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero)) == "Tomorrow",
            "A time half an hour away on the next day was not Tomorrow.");
        Check(Short(new DateTimeOffset(2026, 12, 9, 23, 59, 0, TimeSpan.Zero)) == "09.12.2026" &&
            Short(new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero)) == "13.12.2026",
            "A time two days away was not its short date.");

        var old = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        Check(Short(old, DateFormat.ShortDateTime) == "04.03.2026" && Short(old, DateFormat.Iso) == "2026-03-04" &&
            Short(old, DateFormat.ShortDate) is null,
            "An absolute format did not drop the time, or the short date offered something shorter.");

        Check(ListFormats.FullDateFits(100, 100) && !ListFormats.FullDateFits(99.5, 100) &&
            ListFormats.FullDateFits(double.PositiveInfinity, 100),
            "A date cell did not show its full date exactly while it fits, and always while a column is fitted.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
