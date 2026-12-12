using System.Globalization;
using Syno.Index;

namespace Syno.SyCo.Models;

/// <summary>
/// The text of the lists' Size and date columns, in the formats the settings choose. Status lines, progress and
/// Quick View keep their own formats. Sorting compares the values, never this text.
/// </summary>
internal static class ListFormats
{
    /// <summary>The window sets it from the settings, on the UI thread, which also reads it.</summary>
    internal static SizeFormat Sizes { get; set; }

    /// <summary>The window sets it from the settings, on the UI thread, which also reads it.</summary>
    internal static DateFormat Dates { get; set; }

    /// <summary>
    /// The local day that <see cref="DateFormat.Relative"/> names days from, so every row compares with the same day.
    /// The window sets it on the UI thread with <see cref="Dates"/>, and again when the day changes.
    /// </summary>
    internal static DateOnly Today { get; set; }

    internal static string Size(ulong bytes) => Size(bytes, Sizes, CultureInfo.CurrentCulture);

    internal static string Size(ulong bytes, SizeFormat format, CultureInfo culture) => format switch
    {
        SizeFormat.Kilobytes => string.Format(culture, "{0:N0} KB", RoundUp(bytes, 1024)),
        SizeFormat.Megabytes => string.Format(culture, "{0:N2} MB", HundredthsOfMegabyte(bytes) / 100m),
        _ => bytes.ToString("N0", culture)
    };

    /// <summary>The bytes that writes put on the disk, after "≥" when that is only the least.</summary>
    internal static string Written(SearchWrites writes) => writes.Bytes is { } bytes
        ? (writes.BytesAtLeast ? "≥" : string.Empty) + Size(bytes) : string.Empty;

    private const ulong Megabyte = 1 << 20;

    private static ulong RoundUp(ulong bytes, ulong unit) => bytes / unit + (bytes % unit == 0 ? 0UL : 1UL);

    // The part below one MB is less than 2^20, so a hundred times it cannot overflow.
    private static ulong HundredthsOfMegabyte(ulong bytes) =>
        bytes / Megabyte * 100 + RoundUp(bytes % Megabyte * 100, Megabyte);

    internal static string Date(DateTimeOffset time) => Date(time.ToLocalTime().DateTime, Dates, CultureInfo.CurrentCulture, Today);

    /// <param name="local">The time in the time zone it is shown in.</param>
    internal static string Date(DateTime local, DateFormat format, CultureInfo culture) => Date(local, format, culture, Today);

    /// <param name="local">The time in the time zone it is shown in.</param>
    /// <param name="today">The local day that <see cref="DateFormat.Relative"/> names days from.</param>
    internal static string Date(DateTime local, DateFormat format, CultureInfo culture, DateOnly today) => format switch
    {
        DateFormat.ShortDate => local.ToString("d", culture),
        DateFormat.Iso => local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
        DateFormat.Relative => Relative(local, culture, today),
        _ => local.ToString("g", culture)
    };

    private static string Relative(DateTime local, CultureInfo culture, DateOnly today)
    {
        var day = (DateOnly.FromDateTime(local).DayNumber - today.DayNumber) switch
        {
            0 => Strings.Get("columns", "date_today"),
            -1 => Strings.Get("columns", "date_yesterday"),
            1 => Strings.Get("columns", "date_tomorrow"),
            _ => null
        };
        return day is null ? local.ToString("g", culture) : string.Format(culture, day, local.ToString("t", culture));
    }

    /// <summary>Whether a date cell's full text, <paramref name="fullWidth"/> wide, shows in <paramref name="room"/>.</summary>
    /// <remarks>A fitted column's room is the full width plus and minus the cell padding, which can round off by far
    /// less than the tolerance.</remarks>
    internal static bool FullDateFits(double room, double fullWidth) => fullWidth <= room + 0.01;

    /// <summary>
    /// What a date cell shows when <see cref="Date(DateTimeOffset)"/> does not fit its column; null when the format has
    /// nothing shorter. Only <see cref="DateFormat.Relative"/> words change with the clock.
    /// </summary>
    internal static string? ShortDate(DateTimeOffset time) =>
        ShortDate(time, Dates, CultureInfo.CurrentCulture, DateTimeOffset.Now, TimeZoneInfo.Local);

    /// <param name="now">The moment <see cref="DateFormat.Relative"/> counts from; its day in <paramref name="zone"/> is today.</param>
    internal static string? ShortDate(DateTimeOffset time, DateFormat format, CultureInfo culture, DateTimeOffset now,
        TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(time, zone).DateTime;
        return format switch
        {
            DateFormat.ShortDate => null,
            DateFormat.Iso => local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateFormat.Relative => Nearby(time, local, culture, now, zone) ?? local.ToString("d", culture),
            _ => local.ToString("d", culture)
        };
    }

    // gozler-ui's labels: Now within a minute either way, then the calendar days beside today, then whole minutes or
    // hours on today; null for every other day.
    private static string? Nearby(DateTimeOffset time, DateTime local, CultureInfo culture, DateTimeOffset now, TimeZoneInfo zone)
    {
        var seconds = (time - now).TotalSeconds;
        var distance = Math.Abs(seconds);
        if (distance < 60)
            return Strings.Get("columns", "date_now");
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        switch (DateOnly.FromDateTime(local).DayNumber - today.DayNumber)
        {
            case -1:
                return Strings.Get("columns", "date_yesterday_short");
            case 1:
                return Strings.Get("columns", "date_tomorrow_short");
            case not 0:
                return null;
        }
        var past = seconds < 0;
        if (distance < 3600)
        {
            var minutes = (long)(distance / 60);
            return string.Format(culture, past ? Strings.Get("columns", "date_minutes_ago") : Strings.Get("columns", "date_in_minutes"), minutes);
        }
        var hours = (long)(distance / 3600);
        return string.Format(culture, past ? Strings.Get("columns", "date_hours_ago") : Strings.Get("columns", "date_in_hours"), hours);
    }
}
