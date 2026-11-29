using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PrivateFlow.Core;

// A due date that names a day; Time is set when it also names a clock time.
public sealed record DueDate(DateOnly Date, TimeOnly? Time);

// The action items of a meeting's notes as an iCalendar file (RFC 5545): one task (VTODO) per item. Written to a local file only.
public static partial class MeetingCalendar
{
    // The day, and the clock time if one is named, of a due date written only with a weekday, a date, a relative day and a clock time in
    // English, German or Spanish, seen from the meeting's day; null for anything else, such as "end of the week" or two different days.
    // A weekday is the next such day after the meeting; a date without a year the next such date from the meeting on; a clock time alone
    // is on the meeting's day. A part of the day ("in the afternoon", "abends", "de la tarde") puts a clock time in its hours, so "3:00 de
    // la tarde" is 15:00; a clock time it does not fit, or two parts of the day, leave only the day. Stricter than ActionItems.DueDay,
    // which also reads vaguer words to sort the History list: a task's DUE is set only when the due date names one day, and keeps its
    // clock time.
    public static DueDate? ResolveDue(string? due, DateOnly meetingDay)
    {
        if (string.IsNullOrWhiteSpace(due)) return null;
        var text = " " + due.Normalize(NormalizationForm.FormC).ToLowerInvariant() + " ";
        var dates = new List<DateOnly>(); var weekdays = new List<DayOfWeek>(); var times = new List<TimeOnly[]>(); var parts = new List<(int First, int Last)>();
        bool invalid = false;
        void Take(Regex pattern, Action<Match> read) => text = pattern.Replace(text, match => { read(match); return " "; });
        static int Number(Group group) => int.Parse(group.Value, CultureInfo.InvariantCulture);
        // Without a.m. or p.m., "3:00" and "3 Uhr" may also be 15:00; "03:00" and "15:00" are only what they say.
        static TimeOnly[] Readings(Group hour, Group minute)
        {
            var (value, minutes) = (Number(hour), minute.Success ? Number(minute) : 0);
            return value is >= 1 and <= 12 && !hour.Value.StartsWith('0') ? [new(value, minutes), new((value + 12) % 24, minutes)] : [new(value, minutes)];
        }
        static int Year(Group group, int fallback) => !group.Success ? fallback : group.Value.Length == 2 ? 2000 + Number(group) : Number(group);
        void Date(int year, int month, int day) { try { dates.Add(new DateOnly(year, month, day)); } catch (ArgumentOutOfRangeException) { invalid = true; } }
        void Coming(int month, int day, Group year)
        {
            if (year.Success) { Date(Year(year, 0), month, day); return; }
            try { var date = new DateOnly(meetingDay.Year, month, day); dates.Add(date < meetingDay ? date.AddYears(1) : date); }
            catch (ArgumentOutOfRangeException) { invalid = true; }
        }
        Take(IsoDate(), match => Date(Number(match.Groups[1]), Number(match.Groups[2]), Number(match.Groups[3])));
        Take(DottedDate(), match => Date(Year(match.Groups[3], 0), Number(match.Groups[2]), Number(match.Groups[1])));
        Take(SlashedDate(), match =>
        {
            int first = Number(match.Groups[1]), second = Number(match.Groups[2]);
            if (first > 12 && second <= 12) Date(Year(match.Groups[3], 0), second, first);
            else if (second > 12 && first <= 12) Date(Year(match.Groups[3], 0), first, second);
            else invalid = true;
        });
        Take(MonthDay(), match => Coming(Months[match.Groups["month"].Value], Number(match.Groups["day"]), match.Groups["year"]));
        Take(DayMonth(), match => Coming(Months[match.Groups["month"].Value], Number(match.Groups["day"]), match.Groups["year"]));
        Take(TwelveHourClock(), match =>
        {
            var hour = Number(match.Groups[1]) % 12 + (match.Groups[3].Value.StartsWith('p') ? 12 : 0);
            times.Add([new(hour, match.Groups[2].Success ? Number(match.Groups[2]) : 0)]);
        });
        Take(GermanClock(), match => times.Add(Readings(match.Groups[1], match.Groups[2])));
        Take(Clock(), match => times.Add(Readings(match.Groups[1], match.Groups[2])));
        Take(Noon(), _ => times.Add([new(12, 0)]));
        Take(PartOfDay(), match => parts.Add(PartsOfDay[match.Groups["part"].Value]));
        Take(RelativeDay(), match =>
        {
            var word = match.Value.Trim();
            if (word == "tonight") parts.Add(PartsOfDay[word]);
            dates.Add(meetingDay.AddDays(word switch
            {
                "day after tomorrow" or "übermorgen" or "pasado mañana" => 2,
                "tomorrow" or "morgen" or "mañana" => 1,
                _ => 0
            }));
        });
        Take(Weekday(), match =>
        {
            weekdays.Add(Weekdays[match.Groups["day"].Value]);
            if (match.Groups["part"].Success) parts.Add(PartsOfDay[match.Groups["part"].Value]);
        });
        if (invalid || Leftover().Matches(text).Any(word => !Fillers.Contains(word.Value))) return null;
        if (dates.Distinct().Count() > 1 || weekdays.Distinct().Count() > 1 || times.Select(readings => readings[0]).Distinct().Count() > 1) return null;
        TimeOnly? time = times.Count == 0 ? null : parts.Distinct().Count() switch
        {
            0 => times[0][0],
            1 => times[0].Where(reading => reading.Hour >= parts[0].First && reading.Hour <= parts[0].Last).ToArray() is [var only] ? only : null,
            _ => null
        };
        if (dates.Count > 0) return weekdays.Count > 0 && dates[0].DayOfWeek != weekdays[0] ? null : new(dates[0], time);
        if (weekdays.Count > 0)
        {
            var day = meetingDay.AddDays(1);
            while (day.DayOfWeek != weekdays[0]) day = day.AddDays(1);
            return new(day, time);
        }
        return time is null ? null : new(meetingDay, time);
    }

    // The iCalendar file of the action items in the notes the meeting shows, as the History page lists them; null when they list none.
    // exported is the time stamp every task carries (DTSTAMP).
    public static string? Write(MeetingDocument document, DateTimeOffset exported)
    {
        var items = ActionItems.Of(document);
        if (items.Count == 0) return null;
        var stale = document.WrittenNotes is not null && !MeetingHistory.WrittenNotesMatchTranscript(document);
        var started = document.Started.ToLocalTime();
        var meetingDay = DateOnly.FromDateTime(started.DateTime);
        var output = new StringBuilder();
        void Line(string content) => Fold(output, content);
        Line("BEGIN:VCALENDAR"); Line("VERSION:2.0"); Line("PRODID:-//Private Flow//Meeting action items//EN"); Line("CALSCALE:GREGORIAN");
        var keys = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var key = Key(item);
            keys[key] = keys.GetValueOrDefault(key) + 1;
            Line("BEGIN:VTODO");
            Line($"UID:{document.Id}-{key}{(keys[key] > 1 ? "-" + keys[key].ToString(CultureInfo.InvariantCulture) : "")}@private-flow");
            Line("DTSTAMP:" + exported.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture));
            Line("SUMMARY:" + Text(item.Text));
            Line("STATUS:" + (ActionItems.IsDone(document, item) ? "COMPLETED" : "NEEDS-ACTION"));
            var description = new List<string>();
            if (item.Owner is { } owner) description.Add("Owner: " + owner);
            if (item.Due is { } spoken) description.Add("Due as said: " + spoken);
            description.Add($"Meeting: {document.Title}, {started.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}");
            var rows = item.Rows.Select(id => document.Segments.FirstOrDefault(segment => segment.Id == id)).OfType<MeetingSegment>().Where(segment => segment.HasTime).ToArray();
            if (rows.Length > 0) description.Add("Transcript rows: " + string.Join(", ", rows.Select(row => Clock(TimeSpan.FromSeconds(row.Start)) + " " + row.Speaker)));
            if (stale) description.Add(MeetingHistory.StaleNotes);
            description.Add("Check the owner and the due date against these rows of the transcript.");
            Line("DESCRIPTION:" + Text(string.Join("\n", description)));
            if (ResolveDue(item.Due, meetingDay) is { } due)
                Line(due.Time is { } time ? "DUE:" + due.Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "T" + time.ToString("HHmmss", CultureInfo.InvariantCulture)
                    : "DUE;VALUE=DATE:" + due.Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
            Line("END:VTODO");
        }
        Line("END:VCALENDAR");
        return output.ToString();
    }

    // Of the item alone, so neither the order of the items nor which other items cite the same rows changes it: the rows it cites and its
    // text as a done mark compares it. Items alike in both are told apart by their order among themselves.
    private static string Key(ActionItem item)
    {
        var rows = item.Rows.Count == 0 ? "" : "rows:" + string.Join(",", item.Rows.Distinct().Order(StringComparer.Ordinal));
        var source = rows + " text:" + ActionItems.Spaced(item.Text).ToLowerInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)))[..16].ToLowerInvariant();
    }
    private static string Clock(TimeSpan time) => time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : time.ToString(@"mm\:ss", CultureInfo.InvariantCulture);

    // A TEXT value (RFC 5545 3.3.11): backslash, semicolon, comma and line breaks escaped; other control characters cannot be written.
    public static string Text(string value)
    {
        var escaped = new StringBuilder(value.Length);
        foreach (var character in value.Replace("\r\n", "\n").Replace('\r', '\n'))
            switch (character)
            {
                case '\\': escaped.Append(@"\\"); break;
                case ';': escaped.Append(@"\;"); break;
                case ',': escaped.Append(@"\,"); break;
                case '\n': escaped.Append(@"\n"); break;
                default: if (!char.IsControl(character) || character == '\t') escaped.Append(character); break;
            }
        return escaped.ToString();
    }
    // A content line of at most 75 octets of UTF-8, continued on lines that start with a space (RFC 5545 3.1); a character is never split.
    public static void Fold(StringBuilder output, string line)
    {
        var octets = 0;
        foreach (var rune in line.EnumerateRunes())
        {
            if (octets + rune.Utf8SequenceLength > 75) { output.Append("\r\n "); octets = 1; }
            output.Append(rune.ToString()); octets += rune.Utf8SequenceLength;
        }
        output.Append("\r\n");
    }

    private static readonly Dictionary<string, int> Months = new(StringComparer.Ordinal)
    {
        ["january"] = 1, ["february"] = 2, ["march"] = 3, ["april"] = 4, ["may"] = 5, ["june"] = 6, ["july"] = 7, ["august"] = 8, ["september"] = 9, ["october"] = 10, ["november"] = 11, ["december"] = 12,
        ["januar"] = 1, ["februar"] = 2, ["märz"] = 3, ["mai"] = 5, ["juni"] = 6, ["juli"] = 7, ["oktober"] = 10, ["dezember"] = 12,
        ["enero"] = 1, ["febrero"] = 2, ["marzo"] = 3, ["abril"] = 4, ["mayo"] = 5, ["junio"] = 6, ["julio"] = 7, ["agosto"] = 8, ["septiembre"] = 9, ["octubre"] = 10, ["noviembre"] = 11, ["diciembre"] = 12,
    };
    private static readonly Dictionary<string, DayOfWeek> Weekdays = new(StringComparer.Ordinal)
    {
        ["monday"] = DayOfWeek.Monday, ["tuesday"] = DayOfWeek.Tuesday, ["wednesday"] = DayOfWeek.Wednesday, ["thursday"] = DayOfWeek.Thursday, ["friday"] = DayOfWeek.Friday, ["saturday"] = DayOfWeek.Saturday, ["sunday"] = DayOfWeek.Sunday,
        ["montag"] = DayOfWeek.Monday, ["dienstag"] = DayOfWeek.Tuesday, ["mittwoch"] = DayOfWeek.Wednesday, ["donnerstag"] = DayOfWeek.Thursday, ["freitag"] = DayOfWeek.Friday, ["samstag"] = DayOfWeek.Saturday, ["sonntag"] = DayOfWeek.Sunday,
        ["lunes"] = DayOfWeek.Monday, ["martes"] = DayOfWeek.Tuesday, ["miércoles"] = DayOfWeek.Wednesday, ["jueves"] = DayOfWeek.Thursday, ["viernes"] = DayOfWeek.Friday, ["sábado"] = DayOfWeek.Saturday, ["domingo"] = DayOfWeek.Sunday,
    };
    // The hours a part of the day spans; "tonight" is also today.
    private static readonly Dictionary<string, (int First, int Last)> PartsOfDay = new(StringComparer.Ordinal)
    {
        ["morning"] = (1, 11), ["afternoon"] = (12, 20), ["evening"] = (17, 23), ["tonight"] = (17, 23),
        ["morgen"] = (1, 11), ["morgens"] = (1, 11), ["vormittag"] = (1, 11), ["vormittags"] = (1, 11), ["mittag"] = (11, 14),
        ["nachmittag"] = (12, 20), ["nachmittags"] = (12, 20), ["abend"] = (17, 23), ["abends"] = (17, 23),
        ["mañana"] = (1, 11), ["tarde"] = (12, 20), ["noche"] = (17, 23),
    };
    // Words around a due date that do not change the day: "by Friday", "bis Freitag um 10 Uhr", "para el viernes que viene".
    private static readonly HashSet<string> Fillers = new(StringComparer.Ordinal)
    {
        "by", "on", "at", "until", "till", "before", "the", "of", "next", "this", "coming",
        "bis", "am", "um", "zum", "den", "der", "spätestens", "nächsten", "nächste", "kommenden", "diesen",
        "para", "por", "el", "la", "antes", "del", "de", "a", "las", "hasta", "que", "viene", "próximo", "este",
    };
    private const string MonthNames = "january|february|march|april|may|june|july|august|september|october|november|december|januar|februar|märz|mai|juni|juli|oktober|dezember" +
        "|enero|febrero|marzo|abril|mayo|junio|julio|agosto|septiembre|octubre|noviembre|diciembre";
    [GeneratedRegex(@"(?<![0-9.])([0-9]{4})-([0-9]{2})-([0-9]{2})(?![0-9.])", RegexOptions.CultureInvariant)]
    private static partial Regex IsoDate();
    [GeneratedRegex(@"(?<![0-9.])([0-9]{1,2})\.([0-9]{1,2})\.([0-9]{4}|[0-9]{2})(?![0-9.])", RegexOptions.CultureInvariant)]
    private static partial Regex DottedDate();
    [GeneratedRegex(@"(?<![0-9/])([0-9]{1,2})/([0-9]{1,2})/([0-9]{4}|[0-9]{2})(?![0-9/])", RegexOptions.CultureInvariant)]
    private static partial Regex SlashedDate();
    [GeneratedRegex(@"(?<!\p{L})(?<month>" + MonthNames + @")\s+(?<day>[0-9]{1,2})(?:st|nd|rd|th)?(?![0-9\p{L}])(?:,?\s+(?<year>[0-9]{4})(?![0-9]))?", RegexOptions.CultureInvariant)]
    private static partial Regex MonthDay();
    [GeneratedRegex(@"(?<![0-9.])(?<day>[0-9]{1,2})(?:st|nd|rd|th|\.)?\s+(?:of\s+|de\s+)?(?<month>" + MonthNames + @")(?!\p{L})(?:,?\s+(?:de\s+)?(?<year>[0-9]{4})(?![0-9]))?", RegexOptions.CultureInvariant)]
    private static partial Regex DayMonth();
    [GeneratedRegex(@"(?<![0-9.:])(1[0-2]|0?[1-9])(?::([0-5][0-9]))?\s*(am|pm|a\.m\.|p\.m\.)(?!\p{L})", RegexOptions.CultureInvariant)]
    private static partial Regex TwelveHourClock();
    [GeneratedRegex(@"(?<![0-9.:])([01]?[0-9]|2[0-3])(?:[.:]([0-5][0-9]))?\s*uhr(?!\p{L})", RegexOptions.CultureInvariant)]
    private static partial Regex GermanClock();
    [GeneratedRegex(@"(?<![0-9.:])([01]?[0-9]|2[0-3]):([0-5][0-9])(?![0-9.:])", RegexOptions.CultureInvariant)]
    private static partial Regex Clock();
    [GeneratedRegex(@"(?<!\p{L})(?:noon|midday|mittag|mediodía)(?!\p{L})", RegexOptions.CultureInvariant)]
    private static partial Regex Noon();
    [GeneratedRegex(@"(?<!\p{L})(?:day after tomorrow|übermorgen|pasado mañana|tomorrow|morgen|mañana|today|tonight|heute|hoy)(?!\p{L})", RegexOptions.CultureInvariant)]
    private static partial Regex RelativeDay();
    // A part of the day, which names no day itself. "Morgen" after "am", "heute" or a weekday, and "mañana" after "la" or "esta", are the
    // morning, not tomorrow: "heute Morgen", "am Morgen", "por la mañana".
    [GeneratedRegex(@"(?<!\p{L})(?:in\s+the\s+)?(?<part>morning|afternoon|evening|morgens|vormittags?|nachmittags?|abends?|tarde|noche)(?!\p{L})" +
        @"|(?<=(?<!\p{L})(?:am|heute|montag|dienstag|mittwoch|donnerstag|freitag|samstag|sonntag)\s+)(?<part>morgen)(?!\p{L})|(?<=(?<!\p{L})(?:la|esta)\s+)(?<part>mañana)(?!\p{L})", RegexOptions.CultureInvariant)]
    private static partial Regex PartOfDay();
    [GeneratedRegex(@"(?<!\p{L})(?<day>monday|tuesday|wednesday|thursday|friday|saturday|sunday|montag|dienstag|mittwoch|donnerstag|freitag|samstag|sonntag|lunes|martes|miércoles|jueves|viernes|sábado|domingo)(?<part>morgen|vormittag|mittag|nachmittag|abend)?(?!\p{L})", RegexOptions.CultureInvariant)]
    private static partial Regex Weekday();
    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Leftover();
}
