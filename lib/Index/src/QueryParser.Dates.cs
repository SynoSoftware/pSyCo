using System.Globalization;

namespace Syno.Index;

internal sealed partial class QueryParser
{
    private static readonly DateTime FileTimeEpoch = new(1601, 1, 1);
    private TimeZoneInfo Zone => _options.TimeZone ?? TimeZoneInfo.Local;
    private DayOfWeek WeekStart => _options.WeekStart ?? CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
    private readonly record struct DatePeriod(long Start, long End, bool IsAge = false);

    private Operand ReadDate(QueryField field, string value, int column)
    {
        var (negated, text) = OwnNegation(value);
        return One(text.Equals("unknown", StringComparison.OrdinalIgnoreCase) ? new QueryTest.Missing(field)
            : new QueryTest.Dates(field, ReadDateRange(text, column)), negated);
    }

    private QueryDateRange ReadDateRange(string value, int column)
    {
        var text = value.Trim().ToLowerInvariant();
        try
        {
            var separator = text.IndexOf("..", StringComparison.Ordinal);
            if (separator >= 0)
            {
                var low = text[..separator].Trim();
                var high = text[(separator + 2)..].Trim();
                DatePeriod? first = low.Length == 0 ? null : Period(low, column);
                DatePeriod? last = high.Length == 0 ? null : Period(high, column);
                if (first is { } left && last is { } right && left.Start > right.Start)
                    throw new QuerySyntaxException("The date range begins after it ends.", column);
                return new(first?.Start ?? long.MinValue, last is { } end ? end.End - 1 : long.MaxValue);
            }

            var length = text.StartsWith(">=", StringComparison.Ordinal) || text.StartsWith("<=", StringComparison.Ordinal)
                ? 2 : text.StartsWith('>') || text.StartsWith('<') || text.StartsWith('=') ? 1 : 0;
            var op = text[..length];
            var period = Period(text[length..].Trim(), column);
            if (period.IsAge)
                return op switch
                {
                    "<" => new(period.Start + 1, long.MaxValue),
                    "<=" => new(period.Start, long.MaxValue),
                    ">" => new(long.MinValue, period.Start - 1),
                    ">=" => new(long.MinValue, period.Start),
                    _ => new(period.Start, period.End - 1)
                };
            return op switch
            {
                "<" => new(long.MinValue, period.Start - 1),
                "<=" => new(long.MinValue, period.End - 1),
                ">" => new(period.End, long.MaxValue),
                ">=" => new(period.Start, long.MaxValue),
                _ => new(period.Start, period.End - 1)
            };
        }
        catch (Exception error) when (error is ArgumentOutOfRangeException or OverflowException)
        {
            throw new QuerySyntaxException($"Date range '{value}' exceeds the calendar.", column);
        }
    }

    private DatePeriod Period(string text, int column)
    {
        var localNow = TimeZoneInfo.ConvertTime(_start, Zone).DateTime;
        var today = localNow.Date;
        if (CalendarPeriod(text, today) is { } calendar)
            return AtMidnight(calendar.First, calendar.End);
        switch (text)
        {
            case "today": return AtMidnight(today, today.AddDays(1));
            case "yesterday": return AtMidnight(today.AddDays(-1), today);
            case "tomorrow": return AtMidnight(today.AddDays(1), today.AddDays(2));
            case "mtd": return AtMidnight(new(today.Year, today.Month, 1), today);
            case "qtd": return AtMidnight(new(today.Year, (today.Month - 1) / 3 * 3 + 1, 1), today);
            case "ytd": return AtMidnight(new(today.Year, 1, 1), today);
        }

        var duration = text.StartsWith("last", StringComparison.Ordinal) ? text[4..] : text;
        var digits = LeadingDigits(duration);
        if (digits != 0 && uint.TryParse(duration.AsSpan(0, digits), NumberStyles.None, CultureInfo.InvariantCulture,
            out var count) && count != 0)
        {
            var unit = duration[digits..];
            var seconds = unit switch
            {
                "s" or "sec" or "secs" or "second" or "seconds" => 1,
                "m" or "min" or "mins" or "minute" or "minutes" => 60,
                "h" or "hrs" or "hour" or "hours" => 3600,
                "d" or "day" or "days" => 86400,
                "w" or "week" or "weeks" => 604800,
                _ => 0
            };
            if (seconds != 0)
                return new(FileTime(_start.AddSeconds(-(long)count * seconds)), FileTime(_start), true);
            var months = unit switch { "mo" or "month" or "months" => 1, "y" or "year" or "years" => 12, _ => 0 };
            if (months != 0)
                return new(FileTime(LocalTime(localNow.AddMonths(checked(-(int)count * months)))), FileTime(_start), true);
        }
        if (NamedDate(text, today) is { } named)
            return AtMidnight(named.First, named.End);
        if (DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return AtMidnight(day, day.AddDays(1));
        if (DateTime.TryParseExact(text + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var month))
            return AtMidnight(month, month.AddMonths(1));
        if (text.Length == 4 && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var year))
        {
            var first = new DateTime(year, 1, 1);
            return AtMidnight(first, first.AddYears(1));
        }
        throw new QuerySyntaxException($"Invalid date '{text}'.", column);
    }

    private (DateTime First, DateTime End)? CalendarPeriod(string text, DateTime today)
    {
        foreach (var (prefix, direction, takesCount) in new (string, int, bool)[]
        {
            ("this", 0, false), ("current", 0, false), ("last", -1, false), ("past", -1, false),
            ("previous", -1, true), ("prev", -1, true), ("next", 1, true), ("coming", 1, false)
        })
        {
            if (!text.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            var rest = text[prefix.Length..];
            var digits = LeadingDigits(rest);
            var count = 1;
            if (digits != 0 && (!takesCount || !int.TryParse(rest.AsSpan(0, digits), NumberStyles.None,
                CultureInfo.InvariantCulture, out count) || count == 0))
                return null;
            var unit = rest[digits..];
            if (digits != 0 && unit.EndsWith('s'))
                unit = unit[..^1];
            var offset = direction < 0 ? -count : direction;
            return unit switch
            {
                "day" => Days(today, offset, count),
                "week" => Days(today.AddDays(-DaysSince(today.DayOfWeek, WeekStart)), (long)offset * 7, (long)count * 7),
                "month" => Months(new(today.Year, today.Month, 1), offset, count),
                "year" => Months(new(today.Year, 1, 1), checked(offset * 12), checked(count * 12)),
                _ => null
            };
        }
        return null;
    }

    private static (DateTime First, DateTime End)? NamedDate(string text, DateTime today)
    {
        DayOfWeek? weekday = text switch
        {
            "mon" or "monday" => DayOfWeek.Monday,
            "tue" or "tues" or "tuesday" => DayOfWeek.Tuesday,
            "wed" or "wednesday" => DayOfWeek.Wednesday,
            "thu" or "thur" or "thurs" or "thursday" => DayOfWeek.Thursday,
            "fri" or "friday" => DayOfWeek.Friday,
            "sat" or "saturday" => DayOfWeek.Saturday,
            "sun" or "sunday" => DayOfWeek.Sunday,
            _ => null
        };
        if (weekday is { } day)
            return Days(today, -DaysSince(today.DayOfWeek, day), 1);

        var letters = 0;
        while (letters < text.Length && char.IsAsciiLetter(text[letters]))
            letters++;
        var digits = LeadingDigits(text);
        var name = letters != 0 ? text[..letters] : text[digits..];
        var yearText = letters != 0 ? text[letters..].TrimStart('-') : text[..digits];
        var format = CultureInfo.InvariantCulture.DateTimeFormat;
        for (var month = 1; month <= 12; month++)
        {
            if (!name.Equals(format.GetMonthName(month), StringComparison.OrdinalIgnoreCase) &&
                !name.Equals(format.GetAbbreviatedMonthName(month), StringComparison.OrdinalIgnoreCase))
                continue;
            var year = month > today.Month ? today.Year - 1 : today.Year;
            if (yearText.Length != 0 && (yearText.Length != 4 ||
                !int.TryParse(yearText, NumberStyles.None, CultureInfo.InvariantCulture, out year)))
                return null;
            return Months(new(year, month, 1), 0, 1);
        }
        return null;
    }

    private static int LeadingDigits(string text)
    {
        var count = 0;
        while (count < text.Length && char.IsAsciiDigit(text[count]))
            count++;
        return count;
    }

    private static int DaysSince(DayOfWeek day, DayOfWeek start) => ((int)day - (int)start + 7) % 7;

    private static (DateTime First, DateTime End) Days(DateTime first, long offset, long count)
    {
        var start = first.AddDays(offset);
        return (start, start.AddDays(count));
    }

    private static (DateTime First, DateTime End) Months(DateTime first, int offset, int count)
    {
        var start = first.AddMonths(offset);
        return (start, start.AddMonths(count));
    }

    private DatePeriod AtMidnight(DateTime start, DateTime end) => new(FileTime(LocalTime(start)), FileTime(LocalTime(end)));

    private DateTimeOffset LocalTime(DateTime local)
    {
        // The reference resolves a fold to its first instant and moves a gap forward.
        var offset = Zone.IsAmbiguousTime(local) ? Zone.GetAmbiguousTimeOffsets(local).Max()
            : Zone.IsInvalidTime(local) ? Zone.GetUtcOffset(local.AddDays(-1)) : Zone.GetUtcOffset(local);
        return new(local, offset);
    }

    private static long FileTime(DateTimeOffset value) =>
        value.UtcTicks / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond - FileTimeEpoch.Ticks;
}
