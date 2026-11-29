using System.Globalization;
using System.Text.RegularExpressions;

namespace PrivateFlow.Core;

// The due date of an action item a model wrote, checked against the transcript rows the action cites. Both are read with the parser of
// the extractive notes' due dates (ExtractiveNotes.DueExpressions), and each date, weekday or relative day is resolved against the day of
// the meeting, so "Friday", "viernes", "Freitag" and, said on a Thursday, "tomorrow" or "morgen" are the same day.
public static partial class DueDates
{
    // One way to read an expression: the days it covers, one day or a span such as "next week", or a clock time in minutes after midnight.
    private readonly record struct Reading(DateOnly First, DateOnly Last, int Minutes = -1);

    // Every day and clock time the due date names must be named by a cited row as well, in any of the three languages; an expression that
    // can mean two things ("next Friday", "10:30") matches either. A due date that names no day or clock time is not supported. A day and a
    // time said together in a clause stay together: "Monday at 10:00 and Tuesday at 16:00" does not support "Monday 16:00", while a day
    // and a time from clauses that name nothing else ("By Friday?" "Yes, at 16:00.") do.
    public static bool Supported(string due, IEnumerable<string> citedRows, DateOnly meetingDay)
    {
        try
        {
            var named = Readings(due, meetingDay);
            var clauses = citedRows.SelectMany(row => ClauseBoundaryPattern().Split(row)).Select(clause => Readings(clause, meetingDay)).ToList();
            return named.Count > 0 && (clauses.Any(clause => named.All(readings => clause.Any(readings.Overlaps)))
                || named.All(readings => clauses.Any(clause => clause.All(said => IsClock(said) == IsClock(readings)) && clause.Any(readings.Overlaps))));
        }
        catch (RegexMatchTimeoutException) { return false; }
    }
    // The day the meeting took place on, where it was recorded.
    public static DateOnly MeetingDay(MeetingDocument document) => DateOnly.FromDateTime(document.Started.LocalDateTime);

    private static List<HashSet<Reading>> Readings(string text, DateOnly meetingDay) =>
        ExtractiveNotes.DueExpressions(text).Select(expression => Resolve(expression.ToLowerInvariant(), meetingDay)).Where(readings => readings.Count > 0).ToList();
    private static bool IsClock(HashSet<Reading> readings) => readings.First().Minutes >= 0;

    private static HashSet<Reading> Resolve(string expression, DateOnly day)
    {
        if (TodayPattern().IsMatch(expression)) return [Day(day)];
        if (DayAfterTomorrowPattern().IsMatch(expression)) return [Day(day.AddDays(2))];
        if (TomorrowPattern().IsMatch(expression)) return [Day(day.AddDays(1))];
        var weekdayOfMeeting = ((int)day.DayOfWeek + 6) % 7;
        var monday = day.AddDays(-weekdayOfMeeting);
        if (ThisWeekPattern().IsMatch(expression)) return [new(monday, monday.AddDays(6))];
        if (NextWeekPattern().IsMatch(expression)) return [new(monday.AddDays(7), monday.AddDays(13))];
        if (EndOfWeekPattern().IsMatch(expression)) return [new(monday.AddDays(4), monday.AddDays(6))];
        if (EndOfMonthPattern().IsMatch(expression)) return [EndOf(day.Year, day.Month)];
        if (MonthPartPattern().Match(expression) is { Success: true } part)
        {
            var month = Month(part.Groups["month"].Value);
            var year = part.Groups["year"].Success ? Number(part.Groups["year"].Value) : month < day.Month ? day.Year + 1 : day.Year;
            return [part.Groups["part"].Value == "end of" ? EndOf(year, month) : new(new(year, month, 1), new(year, month, 7))];
        }
        if (WeekdayPattern().Match(expression) is { Success: true } weekday)
        {
            // A weekday said in a meeting is the next one; the meeting's own weekday may be that very day ("today") or a week ahead, and
            // "next Friday" said on a Friday is not that day.
            var ahead = (Array.FindIndex(Weekdays, names => names.Contains(weekday.Groups["day"].Value)) - weekdayOfMeeting + 7) % 7;
            var coming = day.AddDays(ahead == 0 ? 7 : ahead);
            if (weekday.Groups["next"].Success) return [Day(coming), Day(coming.AddDays(7))];
            return ahead == 0 ? [Day(day), Day(coming)] : [Day(coming)];
        }
        if (MonthDayPattern().Match(expression) is { Success: true } monthDay)
        {
            var (month, dayOfMonth) = (Month(monthDay.Groups["month"].Value), Number(monthDay.Groups["day"].Value));
            var date = monthDay.Groups["year"].Success ? Date(Number(monthDay.Groups["year"].Value), month, dayOfMonth) : Upcoming(month, dayOfMonth, day);
            return date is { } monthDate ? [Day(monthDate)] : [];
        }
        if (IsoDatePattern().Match(expression) is { Success: true } iso)
            return Date(Number(iso.Groups[1].Value), Number(iso.Groups[2].Value), Number(iso.Groups[3].Value)) is { } isoDate ? [Day(isoDate)] : [];
        if (NumericDatePattern().Match(expression) is { Success: true } numeric)
        {
            var (first, second, year) = (Number(numeric.Groups[1].Value), Number(numeric.Groups[3].Value), Number(numeric.Groups[4].Value));
            if (year < 100) year += 2000;
            // German and Spanish write the day first; a slash may also be the English month first.
            var readings = new[] { Date(year, second, first), numeric.Groups[2].Value == "/" ? Date(year, first, second) : null };
            return readings.OfType<DateOnly>().Select(Day).ToHashSet();
        }
        if (expression is "noon" or "mediodía") return [Clock(12 * 60)];
        if (expression is "midnight" or "medianoche") return [Clock(0)];
        if (ClockPattern().Match(expression) is { Success: true } clock && Number(clock.Groups[1].Value) is var hour and <= 23)
        {
            var minutes = clock.Groups[2].Success ? Number(clock.Groups[2].Value) : 0;
            var suffix = clock.Groups[3].Value;
            if (suffix.Length > 0) return hour is >= 1 and <= 12 ? [Clock((hour % 12 + (suffix.StartsWith('p') ? 12 : 0)) * 60 + minutes)] : [];
            // Without a.m. or p.m., "4:00" may be four in the afternoon; "04:00" is not.
            return hour is >= 1 and <= 11 && !clock.Groups[1].Value.StartsWith('0') ? [Clock(hour * 60 + minutes), Clock((hour + 12) * 60 + minutes)] : [Clock(hour * 60 + minutes)];
        }
        return [];
    }
    private static Reading Day(DateOnly day) => new(day, day);
    private static Reading Clock(int minutes) => new(default, default, minutes);
    // The last seven days of the month.
    private static Reading EndOf(int year, int month)
    {
        var last = new DateOnly(year, month, DateTime.DaysInMonth(year, month));
        return new(last.AddDays(-6), last);
    }
    private static DateOnly? Date(int year, int month, int day) =>
        year is >= 1 and <= 9999 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month) ? new DateOnly(year, month, day) : null;
    // The first such date on or after the meeting: a date said without its year lies ahead.
    private static DateOnly? Upcoming(int month, int day, DateOnly from) =>
        Enumerable.Range(from.Year, 5).Select(year => Date(year, month, day)).FirstOrDefault(date => date >= from);
    private static int Number(string digits) => int.Parse(digits, CultureInfo.InvariantCulture);
    private static int Month(string name) => Array.FindIndex(Months, names => names.Contains(name)) + 1;

    private static readonly string[][] Weekdays = [["monday", "montag", "lunes"], ["tuesday", "dienstag", "martes"], ["wednesday", "mittwoch", "miércoles", "miercoles"],
        ["thursday", "donnerstag", "jueves"], ["friday", "freitag", "viernes"], ["saturday", "samstag", "sábado", "sabado"], ["sunday", "sonntag", "domingo"]];
    private static readonly string[][] Months = [["january", "januar", "enero"], ["february", "februar", "febrero"], ["march", "märz", "marzo"], ["april", "abril"],
        ["may", "mai", "mayo"], ["june", "juni", "junio"], ["july", "juli", "julio"], ["august", "agosto"], ["september", "septiembre"], ["october", "oktober", "octubre"],
        ["november", "noviembre"], ["december", "dezember", "diciembre"]];
    private const string WeekdayNames = "monday|tuesday|wednesday|thursday|friday|saturday|sunday|montag|dienstag|mittwoch|donnerstag|freitag|samstag|sonntag" +
        "|lunes|martes|miércoles|miercoles|jueves|viernes|sábado|sabado|domingo";
    private const string MonthNames = "january|february|march|april|may|june|july|august|september|october|november|december|januar|februar|märz|mai|juni|juli|oktober|dezember" +
        "|enero|febrero|marzo|abril|mayo|junio|julio|agosto|septiembre|octubre|noviembre|diciembre";
    private const RegexOptions Invariant = RegexOptions.CultureInvariant;
    private const int MatchTimeoutMilliseconds = 1000;
    [GeneratedRegex(@"^(?:today|tonight|end of (?:the )?day|hoy|heute)$", Invariant, MatchTimeoutMilliseconds)]
    private static partial Regex TodayPattern();
    [GeneratedRegex(@"^(?:day after tomorrow|pasado mañana|übermorgen)$", Invariant, MatchTimeoutMilliseconds)]
    private static partial Regex DayAfterTomorrowPattern();
    [GeneratedRegex(@"^(?:tomorrow(?: morning)?|mañana|morgen)$", Invariant, MatchTimeoutMilliseconds)]
    private static partial Regex TomorrowPattern();
    [GeneratedRegex(@"^(?:this week|esta semana|diese woche)$", Invariant, MatchTimeoutMilliseconds)]
    private static partial Regex ThisWeekPattern();
    [GeneratedRegex(@"^(?:next week|la semana que viene|la próxima semana|nächsten? woche)$", Invariant, MatchTimeoutMilliseconds)]
    private static partial Regex NextWeekPattern();
    [GeneratedRegex(@"^(?:end of (?:the )?week|fin(?:al)?(?:es)? de (?:la )?semana|ende der woche)$", Invariant, MatchTimeoutMilliseconds)]
    private static partial Regex EndOfWeekPattern();
    [GeneratedRegex(@"^(?:end of (?:the )?month|ende des monats)$", Invariant, MatchTimeoutMilliseconds)]
    private static partial Regex EndOfMonthPattern();
    // Digits are ASCII only: \d also matches other decimal digits, such as full-width ones, which int.Parse rejects.
    [GeneratedRegex(@"^(?<part>early|anfang|end of) (?<month>" + MonthNames + @")(?:,?\s+(?<year>[0-9]{4}))?$", Invariant, MatchTimeoutMilliseconds)]
    private static partial Regex MonthPartPattern();
    [GeneratedRegex(@"^(?:(?<next>next|nächste[nr]?) )?(?<day>" + WeekdayNames + @")(?:abend|morgen|nachmittag|vormittag|mittag)?(?<next> que viene)?$", Invariant, MatchTimeoutMilliseconds)]
    private static partial Regex WeekdayPattern();
    [GeneratedRegex(@"^(?:(?<month>" + MonthNames + @")\s+(?<day>[0-9]{1,2})(?:st|nd|rd|th)?|(?<day>[0-9]{1,2})(?:st|nd|rd|th|\.)?\s+(?:of\s+|de\s+)?(?<month>" + MonthNames + @"))" +
        @"(?:,?\s+(?:de\s+)?(?<year>[0-9]{4}))?$", Invariant, MatchTimeoutMilliseconds)]
    private static partial Regex MonthDayPattern();
    [GeneratedRegex(@"^([0-9]{4})-([0-9]{2})-([0-9]{2})$", Invariant, MatchTimeoutMilliseconds)]
    private static partial Regex IsoDatePattern();
    [GeneratedRegex(@"^([0-9]{1,2})([./])([0-9]{1,2})\2([0-9]{4}|[0-9]{2})$", Invariant, MatchTimeoutMilliseconds)]
    private static partial Regex NumericDatePattern();
    [GeneratedRegex(@"^([0-9]{1,2})(?:[.:]([0-9]{2}))?\s*(a\.m\.|p\.m\.|am|pm)?$", Invariant, MatchTimeoutMilliseconds)]
    private static partial Regex ClockPattern();
    // Where one action of a row ends and the next may begin: a sentence end (not the full stop of "12." in "12. März", and the dot of
    // "a.m." or "p.m." only before a capital that starts no day or month, as in "at 4 p.m. on Friday" and "at 4 p.m. Friday"), a comma
    // that no number or date follows ("March 12, 2027", "Friday, 4 pm", "Friday, March 27" and "Freitag, den 27." stay whole) and a
    // conjunction, but not the "y" of "las diez y media".
    [GeneratedRegex(@"(?<=[!?;]|[^0-9\s]\.)(?<!\b[ap]\.m\.)\s+|(?<=\b[ap]\.m\.)\s+(?=(?-i:\p{Lu}))(?!(?:" + WeekdayNames + "|" + MonthNames + @")\b)" +
        @"|,\s+(?![0-9]|(?:the|den|dem|der|el)\s+[0-9]|(?:" + MonthNames + @")\s+[0-9])" +
        @"|\s+(?:and|or|then|but|whereas|und|oder|dann|aber|sondern|sowie|während|luego|o|pero|sino|mientras|y(?!\s+(?:media|cuarto|cinco|diez|veinte|veinticinco|[0-9])))\s+",
        RegexOptions.IgnoreCase | Invariant, MatchTimeoutMilliseconds)]
    private static partial Regex ClauseBoundaryPattern();
}
