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

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
