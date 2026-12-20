using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PrivateFlow.Core;

// Notes a model wrote for one meeting when the user pressed the button for it, kept with the meeting for later visits and exports.
public sealed class MeetingWrittenNotes
{
    public string Text { get; set; } = "";
    // Which model wrote them and where it ran, as MeetingNotesResult.Model gives it, such as "gpt-6-luna through the API".
    public string Model { get; set; } = "";
    public NoteAction[]? Actions { get; set; }
    public DateTimeOffset Written { get; set; }
    // The fingerprint of the transcript they were written from; edits or a new transcript afterwards make them stale.
    public string Transcript { get; set; } = "";
    // The template whose sections they have; notes written before templates were kept have the general ones.
    public string Template { get; set; } = NotesTemplates.GeneralId;
}

// The History page's view of the archive: search hits per meeting, how long a meeting lasted and which notes it shows.
// A stretch of the notes on the Notes tab: plain text, or a citation that leads to the transcript row with SegmentId, said at Time by
// Speaker.
public sealed record NotesPiece(string Text, string? SegmentId, TimeSpan Time = default, string Speaker = "");

public static partial class MeetingHistory
{
    // The transcript rows that match the search in each meeting, by meeting identifier and in time order; terms match exactly as in
    // MeetingArchive.Search. Only the given meeting is searched when one is named. Empty when the search has no terms.
    public static IReadOnlyDictionary<string, IReadOnlyList<MeetingSegment>> HitsByMeeting(IEnumerable<MeetingDocument> documents, string query, string? meetingId = null) =>
        MeetingArchive.Search(documents.Where(document => meetingId is null || document.Id == meetingId), query, int.MaxValue)
            .GroupBy(hit => hit.MeetingId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<MeetingSegment>)group.Select(hit => hit.Segment).OrderBy(segment => segment.Start).ToArray());
    // From start to end for a meeting that ended; otherwise as far as its saved audio or transcript reaches.
    public static TimeSpan Duration(MeetingDocument document) =>
        document.Ended is { } ended && ended > document.Started ? ended - document.Started
            : TimeSpan.FromSeconds(document.Chunks.Select(chunk => chunk.Offset + chunk.Duration).Concat(document.Segments.Where(segment => segment.HasTime).Select(segment => segment.End)).DefaultIfEmpty(0).Max());
    // "Today 10:33 · 25 min", "Fri 14:02 · 1 h 05 min" or "3 Nov 2026 09:00 · under 1 min" in local time.
    public static string Describe(MeetingDocument document, DateTimeOffset now)
    {
        var minutes = (int)Duration(document).TotalMinutes;
        var length = minutes < 1 ? "under 1 min" : minutes < 60 ? $"{minutes} min" : $"{minutes / 60} h {minutes % 60:00} min";
        return $"{When(document.Started, now)} · {length}";
    }
    // " · Stand-up" after a meeting's time and length on History, nothing for the general notes.
    public static string TemplateNote(MeetingDocument document) => NotesTemplates.Of(document) is { Id: not NotesTemplates.GeneralId } template ? " · " + template.Name : "";
    // "Today 10:33", "Fri 14:02" or "3 Nov 2026 09:00" in local time.
    public static string When(DateTimeOffset started, DateTimeOffset now)
    {
        var local = started.ToLocalTime(); var days = (now.ToLocalTime().Date - local.Date).Days;
        var day = days switch { 0 => "Today", 1 => "Yesterday", > 1 and < 7 => local.ToString("ddd", CultureInfo.InvariantCulture), _ => local.ToString("d MMM yyyy", CultureInfo.InvariantCulture) };
        return $"{day} {local:HH:mm}";
    }
    public static string TranscriptFingerprint(MeetingDocument document) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ModelNotes.Transcript(document))));
    public static bool WrittenNotesMatchTranscript(MeetingDocument document) =>
        document.WrittenNotes is { } notes && notes.Transcript == TranscriptFingerprint(document);
    // True when the rows shown on History differ from the saved ones in their number, time, speaker or text. Speaker and text count
    // apart: words moved from one to the other leave the transcript line "speaker: text" the same.
    public static bool RowsDiffer(MeetingDocument shown, MeetingDocument saved)
    {
        var shownRows = shown.Segments.OrderBy(row => row.Start).ToList();
        var savedRows = saved.Segments.OrderBy(row => row.Start).ToList();
        return shownRows.Count != savedRows.Count
            || shownRows.Zip(savedRows).Any(rows => rows.First.Start != rows.Second.Start || rows.First.Speaker != rows.Second.Speaker || rows.First.Text != rows.Second.Text);
    }
    // The rule-based notes as the Notes tab shows them: without their header, whose caveat the notice above them carries, and with the
    // lines before it, such as a channel that recorded no sound.
    public static string RuleNotesOnPage(MeetingDocument document)
    {
        var notes = MeetingArchive.Notes(document);
        var caveat = NotesTemplates.Of(document).RuleCaveat;
        var header = notes.IndexOf(caveat, StringComparison.Ordinal);
        return header < 0 ? notes : notes[..header] + notes[(header + caveat.Length)..].TrimStart();
    }
    // Notes a model wrote as the Notes tab shows them: the row above them says which model wrote them and when, so the opening that names
    // the model goes. The stored and exported notes keep it.
    public static string WrittenNotesOnPage(MeetingWrittenNotes notes)
    {
        var opening = notes.Text.IndexOf(ModelNotes.WrittenBy(notes.Model), StringComparison.Ordinal);
        return opening < 0 ? notes.Text : notes.Text.Remove(opening, ModelNotes.WrittenBy(notes.Model).Length);
    }
    // The notes as the Notes tab shows them: each citation of a transcript row reads as its time and speaker, "[04:30 · You]", and
    // keeps the row's identifier so the page can lead to it. The stored and exported notes keep the full citation with the meeting title.
    public static IReadOnlyList<NotesPiece> ReadableNotes(string notes, string title)
    {
        var pieces = new List<NotesPiece>();
        foreach (var (text, citation) in Pieces(notes, title))
        {
            if (citation is null) { pieces.Add(new(text, null)); continue; }
            var time = TimeSpan.ParseExact(citation.Groups["time"].Value, @"hh\:mm\:ss", CultureInfo.InvariantCulture);
            var clock = time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : time.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
            pieces.Add(new($"[{clock} · {citation.Groups["speaker"].Value}]", citation.Groups["id"].Value, time, citation.Groups["speaker"].Value));
        }
        return pieces;
    }
    // A re-transcription draws the rows anew, so the row said at the cited time may start a little later or earlier.
    private const double CitedTimeToleranceSeconds = 2;
    // The row a citation leads to: the row it names, or once that row is gone, as after a re-transcription gives every row a new
    // identifier, the cited speaker's row said during the cited second, which a re-transcription may have merged into a longer row,
    // otherwise the speaker's row that starts nearest the cited time; a later one on a tie. Null when there is none of these.
    public static MeetingSegment? CitedRow(IEnumerable<MeetingSegment> rows, NotesPiece citation)
    {
        if (citation.SegmentId is not { } id) return null;
        var listed = rows.ToList();
        if (listed.FirstOrDefault(row => row.Id == id) is { } named) return named;
        // Citations and the Time column name whole seconds.
        var second = Math.Floor(citation.Time.TotalSeconds);
        double Distance(MeetingSegment row) => Math.Abs(Math.Floor(row.Start) - second);
        bool SaidDuring(MeetingSegment row) => row.Start < second + 1 && row.End > second;
        return listed.Where(row => row.Speaker == citation.Speaker && (SaidDuring(row) || Distance(row) <= CitedTimeToleranceSeconds))
            .OrderByDescending(SaidDuring).ThenBy(Distance).ThenByDescending(row => row.Start).FirstOrDefault();
    }
    // A title typed for a rename, without surrounding spaces; nothing typed is the default title, as for a new meeting.
    public static string Title(string? typed) => string.IsNullOrWhiteSpace(typed) ? MeetingVocabulary.DefaultTitle : typed.Trim();
    // A new title for the meeting. Notes a model wrote cite each row with the meeting title; their citations take the new one, as the
    // rule-based notes do when they are built, so exported notes name the meeting as it is called now.
    public static void Rename(MeetingDocument document, string title)
    {
        if (document.WrittenNotes is { } notes)
            notes.Text = string.Concat(Pieces(notes.Text, document.Title).Select(piece => piece.Citation is { } citation ? $"[{title} · {citation.Value}" : piece.Text));
        document.Title = title;
    }
    // The notes split into text and citations, in order. EvidenceHit.Citation: "[Title · 00:04:30 · Speaker · 32 hexadecimal digits]".
    // The title and the speaker are typed by the user and may hold brackets or " · ", so a citation is read from the meeting's own title,
    // taken as it is, to the row identifier that ends it. Citation holds the part after the title.
    private static IEnumerable<(string Text, Match? Citation)> Pieces(string notes, string title)
    {
        var opening = "[" + title + " · "; var position = 0; var searchFrom = 0; int start;
        while ((start = notes.IndexOf(opening, searchFrom, StringComparison.Ordinal)) >= 0)
        {
            searchFrom = start + 1;
            if (CitationEnd().Match(notes, start + opening.Length) is not { Success: true } citation) continue;
            if (start > position) yield return (notes[position..start], null);
            yield return (notes[start..(citation.Index + citation.Length)], citation);
            position = searchFrom = citation.Index + citation.Length;
        }
        if (position < notes.Length) yield return (notes[position..], null);
    }
    // ASCII digits only and a time of day, as TimeSpan.ParseExact reads them: a time in full-width digits, or past 23:59:59 as in a damaged
    // file, is text, not a citation.
    [GeneratedRegex(@"\G(?<time>(?:[01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9]) · (?<speaker>[^\n]*?) · (?<id>[0-9a-f]{32})\]", RegexOptions.CultureInvariant)]
    private static partial Regex CitationEnd();
    // The notes the meeting shows: those a model wrote for it, otherwise the extractive notes.
    public static string Notes(MeetingDocument document) => document.WrittenNotes is { } written ? WithMissingAudio(document, written.Text) : MeetingArchive.Notes(document);
    // Notes a model wrote before the final pass found audio missing do not name the gap; it stands before them on the page and in exports.
    public static string WithMissingAudio(MeetingDocument document, string writtenNotes) =>
        document.MissingAudioSeconds > 0 && !writtenNotes.Contains(MeetingArchive.DescribeMissingAudio(document), StringComparison.Ordinal)
            ? MeetingArchive.DescribeMissingAudio(document) + "\n\n" + writtenNotes : writtenNotes;
    public const string StaleNotes = "The transcript changed after these notes were written, so they may cite rows that no longer say this.";
    // An exported file has no page around it to say that the transcript changed since a model wrote the notes. The marked moments are
    // built from the rows as they are now, as the page draws them, also after a row was corrected or removed. withScreenshotNames: the
    // notes of a backup, which holds the screenshots, name each mark's picture.
    public static string ExportedNotes(MeetingDocument document, bool withScreenshotNames = false)
    {
        var notes = document.WrittenNotes is not null && !WrittenNotesMatchTranscript(document) ? StaleNotes + "\n\n" + Notes(document) : Notes(document);
        return MeetingMarks.WithoutSection(document, notes) + MeetingMarks.Section(document, withScreenshotNames);
    }
}
