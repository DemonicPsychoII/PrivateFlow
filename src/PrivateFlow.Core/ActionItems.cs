using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PrivateFlow.Core;

// An action item the user marked done on the History page, stored in its meeting's own file. It names the item by the transcript rows
// the item cites and by its text, not by its owner or due date, so the mark holds when the notes are built or written again with the
// same item; a reworded item, or one that cites other rows, is another item.
public sealed class DoneActionItem
{
    public List<string> Rows { get; set; } = [];
    public string Text { get; set; } = "";
}

// Reads the done marks of a meeting file so that damage costs only the marks, as damaged written notes cost only those: a mark that is
// not an object with a list of row identifiers and a text is dropped, and a value that is no list reads as none. The standard converter
// would fail the whole file, and History would leave the meeting out.
public sealed class DoneActionItemsConverter : JsonConverter<List<DoneActionItem>>
{
    public override bool HandleNull => true;
    public override List<DoneActionItem> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var value = JsonDocument.ParseValue(ref reader);
        return value.RootElement.ValueKind == JsonValueKind.Array ? [.. value.RootElement.EnumerateArray().Select(Mark).OfType<DoneActionItem>()] : [];
    }
    private static DoneActionItem? Mark(JsonElement mark) =>
        mark.ValueKind == JsonValueKind.Object && mark.TryGetProperty(nameof(DoneActionItem.Rows), out var rows) && rows.ValueKind == JsonValueKind.Array
        && rows.EnumerateArray().All(row => row.ValueKind == JsonValueKind.String) && mark.TryGetProperty(nameof(DoneActionItem.Text), out var text) && text.ValueKind == JsonValueKind.String
            ? new() { Rows = [.. rows.EnumerateArray().Select(row => row.GetString()!)], Text = text.GetString()! } : null;
    public override void Write(Utf8JsonWriter writer, List<DoneActionItem> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var mark in value ?? []) JsonSerializer.Serialize(writer, mark, options);
        writer.WriteEndArray();
    }
}

// An action item of one meeting's notes, as the History page lists it with those of every other meeting. Rows are the identifiers of the
// transcript rows it cites, in the order the notes cite them; Citation is the first of them as the Notes tab shows it, "[04:30 · You]".
// DueDay is the day the due date names, counted from the meeting's day, when it names one.
public sealed record ActionItem(string MeetingId, string MeetingTitle, DateTimeOffset MeetingStarted, string Text, string? Owner, string? Due, DateOnly? DueDay,
    IReadOnlyList<string> Rows, string? Citation)
{
    public bool Done { get; init; }
}

public static partial class ActionItems
{
    // The action items of the notes the meeting shows, those a model wrote for it or otherwise the rule-based ones: the notes the Markdown
    // export writes. Done is not set here; Across sets it from the meeting's marks.
    public static IReadOnlyList<ActionItem> Of(MeetingDocument document)
    {
        if (document.WrittenNotes?.Actions is { } structured)
        {
            var day = DueDates.MeetingDay(document);
            var segments = document.Segments.DistinctBy(segment => segment.Id).ToDictionary(segment => segment.Id);
            return [.. structured.Where(action => action is { Text.Length: > 0, Rows.Length: > 0 } && action.Rows.All(id => Guid.TryParseExact(id, "N", out _))).Select(action =>
            {
                var cited = action.Rows.Select(id => segments.GetValueOrDefault(id)).OfType<MeetingSegment>().ToArray();
                var due = action.Due is { Length: > 0 } date && DueDates.Supported(date, cited.Select(row => row.Text), day) ? date : null;
                var first = cited.FirstOrDefault(row => row.HasTime);
                return new ActionItem(document.Id, document.Title, document.Started, action.Text, action.Owner, due, due is null ? null : DueDay(due, day),
                    action.Rows, first is null ? null : $"[{MeetingMarks.Clock(first.Start)} · {first.Speaker}]");
            })];
        }
        var lines = MeetingHistory.Notes(document).Split('\n');
        var heading = Array.FindIndex(lines, NotesTemplates.IsActionHeading);
        if (heading < 0) return [];
        // Both notes end every point with its citations, so a point a model wrote across lines, even with blank lines or lines that start
        // with "- ", goes on until its citations; after them a blank line ends the section and "- " starts the next point.
        var points = new List<string>();
        for (var index = heading + 1; index < lines.Length; index++)
        {
            var cited = points.Count == 0 || CitationTailPattern().IsMatch(points[^1]);
            if (cited && lines[index].Length == 0) break;
            if (cited && lines[index].StartsWith("- ", StringComparison.Ordinal)) points.Add(lines[index][2..]);
            else if (points.Count > 0) points[^1] += "\n" + lines[index];
        }
        var meetingDay = DateOnly.FromDateTime(document.Started.ToLocalTime().DateTime);
        return [.. points.Select(point => Read(document, point, meetingDay))];
    }

    // Both notes write a point as "text · Owner: … · Due: … [citation] [citation]", owner and due only when they are known.
    private static ActionItem Read(MeetingDocument document, string point, DateOnly meetingDay)
    {
        var pieces = MeetingHistory.ReadableNotes(point, document.Title);
        var said = string.Concat(pieces.Where(piece => piece.SegmentId is null).Select(piece => piece.Text)).Trim();
        string? Take(string label)
        {
            var at = said.LastIndexOf(" · " + label + ": ", StringComparison.Ordinal);
            if (at < 0) return null;
            var value = said[(at + label.Length + 5)..].Trim();
            said = said[..at].TrimEnd();
            return value.Length == 0 ? null : value;
        }
        var due = Take("Due"); var owner = Take("Owner");
        return new(document.Id, document.Title, document.Started, said, owner, due, due is null ? null : DueDay(due, meetingDay),
            [.. pieces.Select(piece => piece.SegmentId).OfType<string>().Distinct()], pieces.FirstOrDefault(piece => piece.SegmentId is not null)?.Text);
    }

    // The action items of every given meeting, with their done marks: open ones only, or all. Those with a due day come first, the soonest
    // first, then the others; among equal ones the older meeting first, and within a meeting the order of its notes. itemsOf gives the items
    // of a meeting, so a caller can keep them between calls; by default they are read from its notes.
    public static IReadOnlyList<ActionItem> Across(IEnumerable<MeetingDocument> documents, bool openOnly, Func<MeetingDocument, IReadOnlyList<ActionItem>>? itemsOf = null) =>
        [.. documents.SelectMany(document => (itemsOf ?? Of)(document).Select(item => item with { Done = IsDone(document, item) }))
            .Where(item => !openOnly || !item.Done)
            .OrderBy(item => item.DueDay is null).ThenBy(item => item.DueDay).ThenBy(item => item.MeetingStarted)];

    public static bool IsDone(MeetingDocument document, ActionItem item) => document.DoneActionItems.Any(mark => Names(mark, item));
    // Marks the item done or open in the meeting; the caller saves the meeting.
    public static void SetDone(MeetingDocument document, ActionItem item, bool done)
    {
        if (!done) document.DoneActionItems.RemoveAll(mark => Names(mark, item));
        else if (!IsDone(document, item)) document.DoneActionItems.Add(new() { Rows = [.. item.Rows.Order(StringComparer.Ordinal)], Text = item.Text });
    }
    // The same rows in any order, and the same text apart from case and spacing.
    private static bool Names(DoneActionItem mark, ActionItem item) =>
        mark.Rows.Order(StringComparer.Ordinal).SequenceEqual(item.Rows.Order(StringComparer.Ordinal))
        && string.Equals(Spaced(mark.Text), Spaced(item.Text), StringComparison.OrdinalIgnoreCase);
    internal static string Spaced(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // Changes whenever what Of reads from the meeting may change its items: the title, the start, the vocabulary that names who was
    // addressed, the template the meeting has now with its sections (a user's template can be edited or deleted), the notes a model wrote
    // and every transcript row. A caller that keeps the items reads them again when it changes.
    public static string SourceKey(MeetingDocument document)
    {
        var source = new StringBuilder().Append(document.Title).Append('\n').Append(document.Started.ToString("O", CultureInfo.InvariantCulture)).Append('\n')
            .Append(document.Vocabulary).Append('\n').Append(document.Template).Append('\n').Append(JsonSerializer.Serialize(NotesTemplates.Of(document))).Append('\n')
            .Append(document.WrittenNotes?.Text).Append(JsonSerializer.Serialize(document.WrittenNotes?.Actions)).Append('\n');
        foreach (var segment in document.Segments)
            source.Append(segment.Id).Append(' ').Append(segment.Start.ToString("R", CultureInfo.InvariantCulture)).Append(' ').Append(segment.Speaker).Append(' ').Append(segment.Text).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source.ToString())));
    }

    // The day a due date names, counted from the day of the meeting, in English, German or Spanish: a date, a weekday (the next one after
    // the meeting; with "next week" the one in that week), today, tomorrow, the day after, this or next week (its Friday; this week at a
    // weekend meeting is its day), the end of this or next month, or early, mid and end of a month. A date without a year is the next one, unless it lies less than a month before the
    // meeting. Of several, the earliest. A clock time alone is due on the meeting's day. Null when the due date names no day, as "soon".
    public static DateOnly? DueDay(string due, DateOnly meetingDay)
    {
        var text = due.Normalize(NormalizationForm.FormC).ToLowerInvariant();
        var days = new List<DateOnly>();
        try
        {
            var nextWeek = NextWeekPattern().IsMatch(text);
            foreach (Match match in DayPattern().Matches(text))
            {
                var groups = match.Groups;
                DateOnly? day = null;
                if (groups["iso"].Success) day = Date(Number(groups["isoYear"]), Number(groups["isoMonth"]), Number(groups["isoDay"]));
                else if (groups["numeric"].Success)
                {
                    var year = Number(groups["numericYear"]); if (year < 100) year += 2000;
                    // Day first, as in German and Spanish; an English month first when the day-first reading is no date ("3/25/2026").
                    day = Date(year, Number(groups["numericSecond"]), Number(groups["numericFirst"])) ?? Date(year, Number(groups["numericFirst"]), Number(groups["numericSecond"]));
                }
                else if (groups["monthDay"].Success)
                    day = Coming(meetingDay, Year(groups["yearOfMonthDay"]), Months[groups["monthOfMonthDay"].Value.TrimEnd('.')], Number(groups["dayOfMonthDay"]));
                else if (groups["dayMonth"].Success)
                    day = Coming(meetingDay, Year(groups["yearOfDayMonth"]), Months[groups["monthOfDayMonth"].Value.TrimEnd('.')], Number(groups["dayOfDayMonth"]));
                else if (groups["part"].Success)
                {
                    var month = Months[groups["partMonth"].Value.TrimEnd('.')];
                    var last = DateTime.DaysInMonth(meetingDay.Year, month);
                    day = Coming(meetingDay, Year(groups["yearOfPart"]), month, groups["early"].Success ? 1 : groups["mid"].Success ? 15 : last, last);
                }
                else if (groups["weekday"].Success)
                {
                    var weekday = Weekdays[groups["weekday"].Value];
                    var ahead = ((int)weekday - (int)meetingDay.DayOfWeek + 7) % 7;
                    day = nextWeek ? Monday(meetingDay).AddDays(7 + ((int)weekday + 6) % 7) : meetingDay.AddDays(ahead == 0 ? 7 : ahead);
                }
                else if (groups["today"].Success) day = meetingDay;
                else if (groups["tomorrow"].Success) day = meetingDay.AddDays(1);
                else if (groups["afterTomorrow"].Success) day = meetingDay.AddDays(2);
                else if (groups["thisWeek"].Success) day = meetingDay.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? meetingDay : Monday(meetingDay).AddDays(4);
                else if (groups["nextWeek"].Success && !WeekdayPattern().IsMatch(text)) day = Monday(meetingDay).AddDays(11);
                else if (groups["thisMonth"].Success) day = new DateOnly(meetingDay.Year, meetingDay.Month, DateTime.DaysInMonth(meetingDay.Year, meetingDay.Month));
                else if (groups["nextMonth"].Success) { var next = meetingDay.AddMonths(1); day = new DateOnly(next.Year, next.Month, DateTime.DaysInMonth(next.Year, next.Month)); }
                if (day is { } found) days.Add(found);
            }
            if (days.Count == 0 && ClockTimePattern().IsMatch(text)) days.Add(meetingDay);
        }
        catch (RegexMatchTimeoutException) { return null; }
        return days.Count == 0 ? null : days.Min();
    }
    private static int Number(Group group) => int.Parse(group.Value, CultureInfo.InvariantCulture);
    private static int? Year(Group group) => group.Success ? Number(group) : null;
    private static DateOnly? Date(int year, int month, int day) =>
        year is >= 1 and <= 9999 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month) ? new DateOnly(year, month, day) : null;
    private static DateOnly Monday(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
    // The day of that month in the year the due date names; without one, in the meeting's year, or in the next year when it lies more than
    // a month before the meeting. lastDay is the day used for the end of the month, which depends on the year.
    private static DateOnly? Coming(DateOnly meetingDay, int? namedYear, int month, int day, int? lastDay = null)
    {
        int[] years = namedYear is { } named ? [named] : [meetingDay.Year, meetingDay.Year + 1];
        foreach (var year in years.Where(year => year is >= 1 and <= 9999))
        {
            var chosen = lastDay is not null && day == lastDay ? DateTime.DaysInMonth(year, month) : day;
            if (Date(year, month, chosen) is { } date && (namedYear is not null || date >= meetingDay.AddMonths(-1))) return date;
        }
        return null;
    }

    private static readonly Dictionary<string, int> Months = new(StringComparer.Ordinal)
    {
        ["january"] = 1, ["jan"] = 1, ["januar"] = 1, ["enero"] = 1, ["february"] = 2, ["feb"] = 2, ["februar"] = 2, ["febrero"] = 2, ["march"] = 3, ["mar"] = 3, ["märz"] = 3, ["marzo"] = 3,
        ["april"] = 4, ["apr"] = 4, ["abril"] = 4, ["may"] = 5, ["mai"] = 5, ["mayo"] = 5, ["june"] = 6, ["jun"] = 6, ["juni"] = 6, ["junio"] = 6,
        ["july"] = 7, ["jul"] = 7, ["juli"] = 7, ["julio"] = 7, ["august"] = 8, ["aug"] = 8, ["agosto"] = 8, ["september"] = 9, ["sep"] = 9, ["sept"] = 9, ["septiembre"] = 9, ["setiembre"] = 9,
        ["october"] = 10, ["oct"] = 10, ["oktober"] = 10, ["octubre"] = 10, ["november"] = 11, ["nov"] = 11, ["noviembre"] = 11, ["december"] = 12, ["dec"] = 12, ["dezember"] = 12, ["diciembre"] = 12,
    };
    private static readonly Dictionary<string, DayOfWeek> Weekdays = new(StringComparer.Ordinal)
    {
        ["monday"] = DayOfWeek.Monday, ["mon"] = DayOfWeek.Monday, ["montag"] = DayOfWeek.Monday, ["lunes"] = DayOfWeek.Monday,
        ["tuesday"] = DayOfWeek.Tuesday, ["tue"] = DayOfWeek.Tuesday, ["tues"] = DayOfWeek.Tuesday, ["dienstag"] = DayOfWeek.Tuesday, ["martes"] = DayOfWeek.Tuesday,
        ["wednesday"] = DayOfWeek.Wednesday, ["wed"] = DayOfWeek.Wednesday, ["mittwoch"] = DayOfWeek.Wednesday, ["miércoles"] = DayOfWeek.Wednesday, ["miercoles"] = DayOfWeek.Wednesday,
        ["thursday"] = DayOfWeek.Thursday, ["thu"] = DayOfWeek.Thursday, ["thur"] = DayOfWeek.Thursday, ["thurs"] = DayOfWeek.Thursday, ["donnerstag"] = DayOfWeek.Thursday, ["jueves"] = DayOfWeek.Thursday,
        ["friday"] = DayOfWeek.Friday, ["fri"] = DayOfWeek.Friday, ["freitag"] = DayOfWeek.Friday, ["viernes"] = DayOfWeek.Friday,
        ["saturday"] = DayOfWeek.Saturday, ["sat"] = DayOfWeek.Saturday, ["samstag"] = DayOfWeek.Saturday, ["sábado"] = DayOfWeek.Saturday, ["sabado"] = DayOfWeek.Saturday,
        ["sunday"] = DayOfWeek.Sunday, ["sun"] = DayOfWeek.Sunday, ["sonntag"] = DayOfWeek.Sunday, ["domingo"] = DayOfWeek.Sunday,
    };

    private const int MatchTimeoutMilliseconds = 1000;
    private const string MonthNames = @"january|jan\.?|januar|enero|february|feb\.?|februar|febrero|march|mar\.?|märz|marzo|april|apr\.?|abril|may|mai|mayo|june|jun\.?|juni|junio"
        + @"|july|jul\.?|juli|julio|august|aug\.?|agosto|september|sept?\.?|septiembre|setiembre|october|oct\.?|oktober|octubre|november|nov\.?|noviembre|december|dec\.?|dezember|diciembre";
    private const string WeekdayNames = "monday|tuesday|wednesday|thursday|friday|saturday|sunday|mon|tues?|wed|thu(?:rs?)?|fri|sat|sun"
        + "|montag|dienstag|mittwoch|donnerstag|freitag|samstag|sonntag|lunes|martes|mi[eé]rcoles|jueves|viernes|s[aá]bado|domingo";
    // Alternatives that start at the same place are tried longest first, so "day after tomorrow" is not read as tomorrow. Digits are
    // ASCII only: \d also matches other decimal digits, such as full-width ones, which int.Parse rejects.
    [GeneratedRegex(@"(?<iso>\b(?<isoYear>[0-9]{4})-(?<isoMonth>[0-9]{1,2})-(?<isoDay>[0-9]{1,2})\b)"
        + @"|(?<numeric>\b(?<numericFirst>[0-9]{1,2})[./](?<numericSecond>[0-9]{1,2})[./](?<numericYear>[0-9]{4}|[0-9]{2})\b)"
        + @"|(?<monthDay>\b(?<monthOfMonthDay>" + MonthNames + @")\s+(?<dayOfMonthDay>[0-9]{1,2})(?:st|nd|rd|th)?\b(?:,?\s+(?<yearOfMonthDay>[0-9]{4})\b)?)"
        + @"|(?<dayMonth>\b(?<dayOfDayMonth>[0-9]{1,2})(?:st|nd|rd|th|\.)?\s+(?:of\s+|de\s+)?(?<monthOfDayMonth>" + MonthNames + @")(?![\p{L}])(?:,?\s+(?:del?\s+)?(?<yearOfDayMonth>[0-9]{4})\b)?)"
        + @"|(?<part>\b(?:(?<early>early|beginning of|start of|anfang|principios de|comienzos de)|(?<mid>mid-?|middle of|mitte|mediados de)|end of|ende|finales de|fin(?:al)? de)\s*(?<partMonth>" + MonthNames + @")(?![\p{L}])(?:,?\s+(?:del?\s+)?(?<yearOfPart>[0-9]{4})\b)?)"
        + @"|(?<afterTomorrow>\bday after tomorrow\b|\bübermorgen\b|\bpasado mañana\b)"
        + @"|(?<today>\btoday\b|\btonight\b|\bthis (?:evening|afternoon)\b|\bend of (?:the )?day\b|\beod\b|\bheute\b|\bhoy\b|\besta (?:tarde|noche|mañana)\b)"
        + @"|(?<tomorrow>\btomorrow\b|(?<!guten |am |jeden )\bmorgen\b|(?<!la |esta |por la )\bmañana\b)"
        + @"|(?<thisWeek>\bthis week\b|\bend of (?:the |this )?week\b|\bdiese woche\b|\bende (?:der|dieser) woche\b|\besta semana\b|\b(?:a )?fin(?:al)?(?:es)? de (?:la |esta )?semana\b)"
        + @"|(?<nextWeek>\bnext week\b|\bnächste[nr]? woche\b|\bkommende[nr]? woche\b|\bla semana que viene\b|\bla (?:próxima|siguiente) semana\b|\bla semana próxima\b)"
        + @"|(?<thisMonth>\bend of (?:the |this )?month\b|\bende (?:des|dieses) monats\b|\bmonatsende\b|\b(?:a )?fin(?:al)?(?:es)? de(?:l)? mes\b)"
        + @"|(?<nextMonth>\bnext month\b|\bnächste[nr]? monat\b|\bel (?:mes que viene|próximo mes)\b)"
        + @"|\b(?<weekday>" + WeekdayNames + @")(?:abend|morgen|nachmittag|vormittag|mittag)?\b",
        RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex DayPattern();
    [GeneratedRegex(@"\b(?:next week|nächste[nr]? woche|kommende[nr]? woche|la semana que viene|la (?:próxima|siguiente) semana|la semana próxima)\b", RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex NextWeekPattern();
    [GeneratedRegex(@"\b(?:" + WeekdayNames + @")(?:abend|morgen|nachmittag|vormittag|mittag)?\b", RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex WeekdayPattern();
    [GeneratedRegex(@"(?<![\d.:])(?:[01]?\d|2[0-3]):[0-5]\d(?![\d.:])|\b(?:1[0-2]|0?[1-9])(?::[0-5]\d)?\s*(?:am\b|pm\b|a\.m\.|p\.m\.)|\b(?:[01]?\d|2[0-3])(?:[.:][0-5]\d)?\s*uhr\b|\b(?:noon|midday|mittag|mediodía)\b",
        RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex ClockTimePattern();
    // The end of EvidenceHit.Citation, which does not depend on the meeting's title.
    [GeneratedRegex(@" · [0-9a-f]{32}\]\s*$", RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex CitationTailPattern();
}

// The action items of each meeting's notes as last read, under the key of what they were read from, so the History page reads again only
// the meetings whose notes changed, and off the interface thread. Only the newest read is kept: an older one can end after it and would
// bring back items the notes no longer have.
public sealed class ActionItemsCache
{
    public sealed record Found(string MeetingId, string Key, IReadOnlyList<ActionItem>? Items, string? Failure);
    private readonly Dictionary<string, (string Key, IReadOnlyList<ActionItem> Items)> itemsByMeeting = [];
    private int newestRead;
    public bool Started => newestRead > 0;

    // Starts a read of the given meetings: those whose items are to be read again, with their keys, and the number Keep takes. The items
    // of those and of meetings no longer given are forgotten, so none is listed, or marked, while it may be stale.
    public (int Read, (MeetingDocument Document, string Key)[] Changed) Begin(IReadOnlyCollection<MeetingDocument> meetings)
    {
        var changed = meetings.Select(document => (Document: document, Key: ActionItems.SourceKey(document)))
            .Where(found => !itemsByMeeting.TryGetValue(found.Document.Id, out var known) || known.Key != found.Key).ToArray();
        var unchanged = meetings.Select(document => document.Id).Except(changed.Select(found => found.Document.Id)).ToHashSet();
        foreach (var id in itemsByMeeting.Keys.Where(id => !unchanged.Contains(id)).ToArray()) itemsByMeeting.Remove(id);
        return (++newestRead, changed);
    }
    // The items of each meeting, read on its own. Any failure, even a fault in the rules, is that meeting's reason instead of its items,
    // so the other meetings are still listed and the page does not wait for a read that never ends.
    public static Found[] Read(IEnumerable<(MeetingDocument Document, string Key)> meetings, Func<MeetingDocument, IReadOnlyList<ActionItem>>? itemsOf = null) =>
        [.. meetings.Select(meeting =>
        {
            try { return new Found(meeting.Document.Id, meeting.Key, (itemsOf ?? ActionItems.Of)(meeting.Document), null); }
            catch (Exception ex) { return new Found(meeting.Document.Id, meeting.Key, null, ex.Message); }
        })];
    // Keeps what the read found, unless a newer read started meanwhile, which reads those meetings again; false then. A meeting whose
    // items could not be read is not kept, so the next read tries it again.
    public bool Keep(int read, IEnumerable<Found> found)
    {
        if (read != newestRead) return false;
        foreach (var meeting in found) if (meeting.Items is { } items) itemsByMeeting[meeting.MeetingId] = (meeting.Key, items);
        return true;
    }
    public IReadOnlyList<ActionItem> Of(MeetingDocument document) => itemsByMeeting.TryGetValue(document.Id, out var known) ? known.Items : [];
}
