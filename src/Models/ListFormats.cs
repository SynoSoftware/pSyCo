using System.Globalization;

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
}
