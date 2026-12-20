using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PrivateFlow.Core;

// The optional copy of each meeting's notes in a folder the user chose, such as an Obsidian vault: "<date> <title>.md" with the notes as
// the Notes export writes them, below a header that names the meeting and the hash of those notes. Private Flow replaces only a file
// whose header names the same meeting and that is still as it wrote it, and otherwise takes a free name, so a file of another meeting
// or of the user, and edits made to the meeting's file, are never replaced; deleting the meeting leaves its file.
public static partial class NotesFolder
{
    public const string MeetingProperty = "private-flow-meeting";
    private const string HashProperty = "private-flow-sha256";
    // Room for the folder below the usual path limit of other programs, such as Obsidian and Explorer.
    public const int MaximumNameLength = 120;
    private const int MaximumCandidates = 100;

    public static string FileStem(MeetingDocument document) => FileStem(document, document.Title);
    private static string FileStem(MeetingDocument document, string title) =>
        SafeFileName(document.Started.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " " + title);

    // A name Windows accepts for a file: no reserved characters, control or format characters, no trailing dot or space, no device name
    // such as CON, and short enough for the folder.
    public static string SafeFileName(string stem)
    {
        var cleaned = new StringBuilder(stem.Length);
        foreach (var character in stem)
            cleaned.Append(char.IsControl(character) || CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.Format || "<>:\"/\\|?*".Contains(character) ? ' ' : character);
        var name = Whitespace().Replace(cleaned.ToString(), " ").Trim().TrimEnd('.', ' ');
        if (name.Length > MaximumNameLength)
        {
            var elements = StringInfo.GetTextElementEnumerator(name); var length = 0;
            while (elements.MoveNext() && elements.ElementIndex + ((string)elements.Current).Length <= MaximumNameLength) length = elements.ElementIndex + ((string)elements.Current).Length;
            name = name[..length].TrimEnd('.', ' ');
        }
        if (name.Length == 0) name = MeetingVocabulary.DefaultTitle;
        return DeviceName().IsMatch(name) ? name + "_" : name;
    }

    // Why the notes must not be written to this folder, or null: it must exist, lie outside Private Flow's data folder, and be reached
    // without any junction or symbolic link on its path, so a link cannot lead the notes elsewhere.
    public static string? Refusal(string folder, string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(folder)) return "Choose a folder for the notes.";
        const string PathNeeded = "Choose the folder with Choose folder; a path such as C:\\Notes is needed.";
        if (!Path.IsPathFullyQualified(folder)) return PathNeeded;
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return PathNeeded; }
        // A device path such as \\?\C:\Notes names the same folder as C:\Notes in a form the comparison with the data folder would miss.
        if (new[] { @"\\?\", @"\\.\", @"\??\" }.Any(prefix => full.StartsWith(prefix, StringComparison.Ordinal))) return PathNeeded;
        var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot));
        if ((full + Path.DirectorySeparatorChar).StartsWith(data + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return "This folder is inside Private Flow's own data folder. Choose a folder of yours outside it.";
        var missing = $"The folder {full} does not exist. Create it, or choose another one; Private Flow does not create it.";
        try
        {
            var root = Path.GetPathRoot(full) ?? "";
            if (!Directory.Exists(root)) return missing;
            var current = root;
            foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                var info = new DirectoryInfo(current);
                if (info.LinkTarget is not null || info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return $"“{info.Name}” on the folder's path is a link to another place. Choose the folder it leads to, or another one.";
                if (!info.Exists) return missing;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return $"The folder {full} cannot be read: {ex.Message}"; }
        return null;
    }

    // Writes the meeting's notes into the folder. Its own file, the one of "<date> <title>.md", "<date> <title> (2).md" and so on whose
    // header names the meeting, is replaced only while it is as Private Flow wrote it; one changed since is left as it is and Written is
    // false. Without such a file the notes go to the first free name. Throws InvalidOperationException with the reason when it cannot.
    public static (string File, bool Written) Write(MeetingDocument document, string folder, string dataRoot)
    {
        if (Refusal(folder, dataRoot) is { } refusal) throw new InvalidOperationException(refusal);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var stem = FileStem(document);
        var candidates = Candidates(full, stem);
        var content = Content(document);
        if (OwnFile(candidates, document.Id) is { } own) return (own, Place(full, own, content, document.Id));
        foreach (var file in candidates.Where(file => !Taken(file)))
            if (Place(full, file, content, null)) return (file, true);
        throw new InvalidOperationException($"The folder already has {MaximumCandidates} files named like “{stem}.md” that belong to other meetings or to you.");
    }

    // The meeting's file follows a new title: it moves to the first free name of that title and then takes the notes as Write gives
    // them to a meeting's own file, so a file changed since Private Flow wrote it keeps its content under the new name. Nothing is
    // deleted and no file is moved over another. Null, with nothing written, when the meeting has no file under the previous title, so
    // a rename alone never starts a file. Throws as Write does, and IOException when the file cannot be moved, as while another
    // program holds it open.
    public static (string File, bool Written)? Rename(MeetingDocument document, string previousTitle, string folder, string dataRoot)
    {
        if (Refusal(folder, dataRoot) is { } refusal) throw new InvalidOperationException(refusal);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (OwnFile(Candidates(full, FileStem(document, previousTitle)), document.Id) is not { } previous) return null;
        var candidates = Candidates(full, FileStem(document));
        // With another file of the meeting already under the new title, that one takes the notes and this one stays where it is.
        if (OwnFile([.. candidates.Where(file => !SameFile(file, previous))], document.Id) is null)
            foreach (var file in candidates)
            {
                // A name of the new title the file already has: titles that give the same file name, or "Weekly (2)" renamed to
                // "Weekly" while "Weekly.md" is another meeting's.
                if (SameFile(file, previous)) break;
                if (Taken(file)) continue;
                try { File.Move(previous, file, false); break; }
                // Another file took the name since it was found free; the next one is tried.
                catch (IOException) when (Taken(file) && IsPlainFile(previous)) { }
            }
        return Write(document, folder, dataRoot);
    }
    // Windows names a file without regard to case, so "meeting.md" and "Meeting.md" are one file there.
    private static bool SameFile(string one, string other) => string.Equals(one, other, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    private static string[] Candidates(string folder, string stem) =>
        [.. Enumerable.Range(1, MaximumCandidates).Select(number => Path.Combine(folder, number == 1 ? stem + ".md" : $"{stem} ({number}).md"))];
    private static string? OwnFile(string[] candidates, string meetingId) => candidates.FirstOrDefault(file => IsPlainFile(file) && BelongsTo(file, meetingId));

    public static string Content(MeetingDocument document) => Framed(document.Id, MeetingHistory.ExportedNotes(document) + "\n");
    private static string Framed(string meetingId, string notes) => Header(meetingId, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(notes)))) + notes;
    private static string Header(string meetingId, string hash) => $"---\n{MeetingProperty}: {meetingId}\n{HashProperty}: {hash}\n---\n\n";
    // Still as Content wrote it: framing the notes below its header again gives the same text, so neither the notes nor the header changed.
    private static bool Unchanged(string text, string meetingId)
    {
        var headerLength = Header(meetingId, new string('0', 64)).Length;
        return text.Length >= headerLength && text == Framed(meetingId, text[headerLength..]);
    }

    // The header Content writes, with this meeting's identifier, at the top of the file.
    public static bool BelongsTo(string file, string meetingId)
    {
        using var reader = new StreamReader(file, Encoding.UTF8, true);
        if (reader.ReadLine() != "---") return false;
        for (var line = 0; line < 20 && reader.ReadLine() is { } text && text != "---"; line++)
            if (text.Trim() == $"{MeetingProperty}: {meetingId}") return true;
        return false;
    }
    private static bool IsPlainFile(string file)
    {
        var info = new FileInfo(file);
        return info.Exists && info.LinkTarget is null && !info.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }
    private static bool Taken(string file) => File.Exists(file) || Directory.Exists(file) || new FileInfo(file).LinkTarget is not null;

    // Written beside the file and renamed to its name, so a reader never sees half of it and the rename never writes through a link. With
    // ownMeeting the rename replaces the meeting's file only if it is still as Private Flow wrote it; without, it fails when another file
    // took the name since it was found free, such as one a sync client brought. Returns whether the notes were placed.
    private static bool Place(string folder, string file, string content, string? ownMeeting)
    {
        var partial = Path.Combine(folder, $".private-flow-{Guid.NewGuid():N}.partial");
        try
        {
            using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(new UTF8Encoding(false).GetBytes(content));
                stream.Flush(true);
            }
            if (ownMeeting is not null)
            {
                if (!Unchanged(File.ReadAllText(file), ownMeeting)) return false;
                MeetingArchive.ReplaceWith(partial, file);
                return true;
            }
            try { File.Move(partial, file, false); return true; }
            catch (IOException) when (Taken(file)) { return false; }
        }
        finally { if (File.Exists(partial)) File.Delete(partial); }
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();
    [GeneratedRegex(@"^(?:con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³])(?:\..*)?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex DeviceName();
}
