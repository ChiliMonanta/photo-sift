using System.Globalization;
using System.Text.RegularExpressions;

namespace PhotoSift.Core.Metadata;

/// <summary>
/// Dates in the file names phones and apps give photos and videos, for example
/// <c>IMG_20250612_140322.jpg</c>, <c>PXL_20250612_140322123.jpg</c>, <c>20250612_140322.mp4</c> (Samsung),
/// <c>IMG-20250612-WA0001.jpg</c> (WhatsApp, date only), <c>Screenshot_2025-06-12-14-03-22.png</c>, and
/// <c>WhatsApp Image 2025-06-12 at 14.03.22.jpeg</c>.
/// </summary>
public static partial class FileNameDates
{
    /// <summary>The date (and time, when there is one) in a file name; null when it has none.</summary>
    public static CaptureTime? FromFileName(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        foreach (Match match in DatePattern().Matches(name))
        {
            if (!TryDate(match, out var date))
            {
                continue;
            }

            if (match.Groups["hour"].Success && TryTime(match, out var time))
            {
                return new CaptureTime(date.Add(time), null, CaptureTimeSource.FileName);
            }

            // Only a date: it must not run on into more digits (then it is some other number).
            var end = match.Groups["day"].Index + 2;
            if (end < name.Length && char.IsAsciiDigit(name[end]))
            {
                continue;
            }

            return new CaptureTime(date, null, CaptureTimeSource.FileName, HasTimeOfDay: false);
        }

        return null;
    }

    private static bool TryDate(Match match, out DateTime date)
    {
        date = default;
        var year = Number(match, "year");
        var month = Number(match, "month");
        var day = Number(match, "day");
        if (year < 1990 || year > DateTime.Now.Year + 1 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month))
        {
            return false;
        }

        date = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Unspecified);
        return true;
    }

    private static bool TryTime(Match match, out TimeSpan time)
    {
        var hour = Number(match, "hour");
        var minute = Number(match, "minute");
        var second = Number(match, "second");
        time = new TimeSpan(hour, minute, second);
        return hour < 24 && minute < 60 && second < 60;
    }

    private static int Number(Match match, string group) =>
        int.Parse(match.Groups[group].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);

    // A year 19xx/20xx not preceded by a digit, month and day with optional separators, then optionally a time.
    [GeneratedRegex(@"(?<![0-9])(?<year>(?:19|20)\d{2})[-_.]?(?<month>\d{2})[-_.]?(?<day>\d{2})(?:(?:[-_ T.]| at )(?<hour>\d{2})[-_.:]?(?<minute>\d{2})[-_.:]?(?<second>\d{2}))?", RegexOptions.CultureInvariant)]
    private static partial Regex DatePattern();
}
