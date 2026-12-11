using System.Globalization;
using System.Text;

namespace Syno.Files;

public sealed partial class RenameRule
{
    private sealed record DateSource(char Kind, int Offset, char Unit) : Part
    {
        internal static DateSource? Parse(ReadOnlySpan<char> text)
        {
            if (text.IsEmpty || text[0] is < '1' or > '4')
                return null;
            if (text.Length == 1)
                return new(text[0], 0, '\0');
            if (text.Length < 4 || text[1] is not ('+' or '-') || !("smhDMY".Contains(text[^1])) ||
                DigitsAtStart(text[2..^1]) != text.Length - 3 ||
                !int.TryParse(text[1..^1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
                return null;
            return new(text[0], value, text[^1]);
        }

        internal DateTime? Read(MaskInput input)
        {
            var captured = Kind switch
            {
                '1' => input.Row.Entry.Modified,
                '2' => input.Context.Opened,
                '3' => input.Context.Changed,
                '4' => input.Row.Taken,
                _ => throw new InvalidOperationException()
            };
            if (captured is not { } instant)
                return null;
            var local = TimeZoneInfo.ConvertTime(instant, input.Context.Zone).DateTime;
            return Unit switch
            {
                's' => local.AddSeconds(Offset),
                'm' => local.AddMinutes(Offset),
                'h' => local.AddHours(Offset),
                'D' => local.AddDays(Offset),
                'M' => local.AddMonths(Offset),
                'Y' => local.AddYears(Offset),
                _ => local
            };
        }

        internal RenameNameError Missing => Kind == '4' ? RenameNameError.MissingTaken : RenameNameError.MissingModified;
    }

    private sealed record DatePart(string Fields) : Part
    {
        internal static DatePart? Parse(string text) =>
            (text is "i" or "i1" or "d" or "t" || text.All(field => "YyMDhHmsv".Contains(field))) ? new(text) : null;

        internal void Append(StringBuilder output, DateTime local, CultureInfo culture)
        {
            var am = local.Hour < 12;
            if (Fields is "i" or "i1" or "d" or "t")
            {
                output.Append(Fields switch
                {
                    "i" => am ? "am" : "pm",
                    "i1" => am ? "a" : "p",
                    "d" => local.ToString("d", culture).Replace('/', '-'),
                    _ => local.ToString("t", culture).Replace(':', '.')
                });
                return;
            }
            foreach (var field in Fields)
            {
                var format = field switch
                {
                    'Y' => "yyyy",
                    'y' => "yy",
                    'M' => "MM",
                    'D' => "dd",
                    'h' => "HH",
                    'H' => "hh",
                    'm' => "mm",
                    's' => "ss",
                    _ => "fff"
                };
                output.Append(local.ToString(format, CultureInfo.InvariantCulture));
            }
        }
    }
}
