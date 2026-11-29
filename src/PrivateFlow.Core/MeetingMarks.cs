using System.Globalization;
using System.Text.RegularExpressions;

namespace PrivateFlow.Core;

// A moment the user marked while a meeting recorded, with the screenshot of the window in front when that option is on.
public sealed class MeetingMark
{
    // Seconds into the meeting, on the clock of the audio chunks and the transcript rows.
    public double Time { get; set; }
    // The PNG in the meeting's folder (MeetingMarks.ScreenshotName); empty without one.
    public string Screenshot { get; set; } = "";
}

public enum MarkAction { Mark, Refuse }

public readonly record struct MarkDecision(MarkAction Action, string Reason = "");

// The window in front when a mark is set, as the screenshot would capture it. SecureDesktop: the input desktop is not the user's
// own, such as the sign-in screen or a security prompt, or it cannot be read. Hidden: not visible, or cloaked by Windows.
// ExcludedFromCapture: the window asks Windows to keep it out of screenshots, as password managers and protected video do, or this
// cannot be read. ProcessId, ThreadId and ProcessStarted tell it apart from a later window that gets the same handle; ProcessName is
// empty when its process cannot be read. InFront: it is the window Windows has in front now.
public sealed record ForegroundWindow(bool Exists, bool SecureDesktop, bool OwnProcess, string ProcessName, bool Minimized, bool Hidden, bool Hung, int Width, int Height,
    bool ExcludedFromCapture, uint ProcessId, uint ThreadId, long ProcessStarted, bool InFront);

public static partial class MeetingMarks
{
    public const string SectionHeading = "Marked moments";
    // The rows that overlap this stretch around a mark are listed with it: what was just said and the reply right after.
    public const double SecondsBefore = 30, SecondsAfter = 10;
    public const int MaximumRows = 6;

    // The mark shortcut marks the meeting that records; anything else is refused with a reason for a tray notice, as the window may be hidden.
    public static MarkDecision Decide(bool diagnostic, bool recording, bool starting, bool finishing) =>
        diagnostic ? Refuse("Diagnostic instance: the mark shortcut marks nothing.")
        : starting ? Refuse("The meeting is still starting. Mark again once it records.")
        : finishing ? Refuse("No meeting is recording: a transcript is being finished.")
        : !recording ? Refuse("No meeting is recording. The mark shortcut marks a moment while a meeting records.")
        : new(MarkAction.Mark);
    private static MarkDecision Refuse(string reason) => new(MarkAction.Refuse, reason);

    // Why the window in front is not captured, or null when it may be. Private Flow itself, the lock and sign-in screens, a secure
    // desktop, a window whose process is unknown and one that keeps itself out of screenshots are never captured; a window that cannot
    // be read, or that is no longer in front, gives no picture either. The mark is kept either way.
    public static string? ScreenshotRefusal(ForegroundWindow window) =>
        window.SecureDesktop ? "a secure desktop, such as the sign-in screen or a Windows security prompt, is in front."
        : !window.Exists ? "no window is in front."
        : window.OwnProcess ? "Private Flow itself is in front."
        : window.ProcessId is 0 or 4 || window.ProcessName.Length == 0 ? "the app of the window in front cannot be identified."
        : LockAndSignIn.Contains(window.ProcessName) ? "the lock or sign-in screen is in front."
        : window.ExcludedFromCapture ? "the window in front does not allow screenshots."
        : window.Hung ? "the window in front does not respond."
        : window.Minimized || window.Hidden || window.Width <= 0 || window.Height <= 0 ? "the window in front cannot be read."
        : !window.InFront ? WindowChanged
        : null;
    public const string WindowChanged = "the window in front changed before it could be read.";
    // Why the picture of the window is not kept, read again just before and just after it is taken, or null when it may be: it must
    // still be the window that was checked at the mark, in the same state, on the same desktop, and still in front if it was then.
    public static string? CaptureRefusal(ForegroundWindow checkedAtMark, ForegroundWindow now) => now == checkedAtMark ? null : WindowChanged;
    // The lock screen, the sign-in screen, the credential prompt and the UAC prompt, by their process names.
    private static readonly HashSet<string> LockAndSignIn = new(StringComparer.OrdinalIgnoreCase) { "LockApp", "LogonUI", "CredentialUIBroker", "consent" };

    // The screenshot of the mark with this number, counted from 1 in the order the marks were set.
    public static string ScreenshotName(int number) => $"mark-{number:D3}.png";
    public static bool IsScreenshotName(string name) => ScreenshotNamePattern().IsMatch(name);
    [GeneratedRegex(@"^mark-[0-9]{3,6}\.png$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ScreenshotNamePattern();

    // A stored time Clock can show: a time past what a TimeSpan holds, such as 1e12 s, would fail when the meeting opens.
    public static bool IsValidTime(double seconds) => double.IsFinite(seconds) && seconds >= 0 && seconds < TimeSpan.MaxValue.TotalSeconds;
    // Seconds into the meeting as 04:12, or 1:02:05 past the hour, as the Notes tab shows the times of its citations.
    public static string Clock(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Floor(Math.Max(0, seconds)));
        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : time.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
    }

    // The transcript rows around a mark, nearest first up to MaximumRows, in the order they were said.
    public static IReadOnlyList<MeetingSegment> RowsAround(MeetingDocument document, MeetingMark mark)
    {
        static double Distance(MeetingSegment row, double time) => row.Start > time ? row.Start - time : row.End < time ? time - row.End : 0;
        return document.Segments.Where(row => !string.IsNullOrWhiteSpace(row.Text) && row.End >= mark.Time - SecondsBefore && row.Start <= mark.Time + SecondsAfter)
            .OrderBy(row => Distance(row, mark.Time)).ThenBy(row => row.Start).Take(MaximumRows).OrderBy(row => row.Start).ToArray();
    }
    // "- 04:12 · You: “We ship on Friday.” Remote speaker: “Agreed.” [citations]"; withFileName adds the screenshot's file name, for
    // notes that travel with the pictures.
    public static string Line(MeetingDocument document, MeetingMark mark, bool withFileName = false)
    {
        var rows = RowsAround(document, mark);
        var picture = withFileName && mark.Screenshot.Length > 0 ? " · Screenshot " + mark.Screenshot : "";
        var said = rows.Count == 0 ? " · No transcript row around this moment."
            : " · " + string.Join(" ", rows.Select(row => $"{row.Speaker}: “{row.Text.Trim()}”")) + " " + string.Join(" ", rows.Select(row => new EvidenceHit(document.Id, document.Title, row, 0).Citation));
        return "- " + Clock(mark.Time) + picture + said;
    }
    // The last section of the notes in every style, built on this PC from the marks and the transcript; empty for a meeting without marks.
    public static string Section(MeetingDocument document, bool withFileNames = false) =>
        document.Marks.Count == 0 ? "" : "\n\n" + SectionHeading + "\n" + string.Join("\n", document.Marks.OrderBy(mark => mark.Time).Select(mark => Line(document, mark, withFileNames)));
    // The notes without their marked moments, which always come last; the History page draws them itself with their screenshots.
    public static string WithoutSection(MeetingDocument document, string notes)
    {
        if (document.Marks.Count == 0) return notes;
        var start = notes.LastIndexOf("\n\n" + SectionHeading + "\n", StringComparison.Ordinal);
        return start < 0 ? notes : notes[..start];
    }
}
