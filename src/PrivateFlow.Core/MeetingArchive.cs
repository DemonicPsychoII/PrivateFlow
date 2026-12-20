using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PrivateFlow.Core;

public sealed class MeetingDocument
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = MeetingVocabulary.DefaultTitle;
    public DateTimeOffset Started { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? Ended { get; set; }
    public string Status { get; set; } = "Recording";
    public bool RetainAudio { get; set; }
    // The languages the final pass chooses among for each stretch of speech, comma-separated; one fixes the language.
    public string Languages { get; set; } = SpeechLanguages.Offered;
    // Names and terms said in the meeting, given to Whisper as its prompt like the dictation vocabulary.
    public string Vocabulary { get; set; } = "";
    // The Windows names of the capture device and of the playback device whose output was recorded; empty when not recorded.
    public string MicrophoneDevice { get; set; } = "";
    public string PlaybackDevice { get; set; } = "";
    // The name of the audio file the meeting was imported from, without its folder; empty for a recorded meeting.
    public string ImportedFrom { get; set; } = "";
    // When the recording was imported; null for a recorded meeting and in meetings saved before imports. Retention counts from it.
    public DateTimeOffset? Imported { get; set; }
    // Why the meeting ended unfinished, one of the MeetingArchive reasons; empty once it is complete and for meetings saved before it was kept.
    public string UnfinishedReason { get; set; } = "";
    // The model that produced the final transcript, and why it is not the meeting model when the pass fell back to the speech model.
    // Empty before the transcript is final and in meetings from earlier versions.
    public string TranscriptModel { get; set; } = "";
    public string ModelFallback { get; set; } = "";
    // The fewest beams the final pass decoded with: 8, or 5 when too little GPU memory was free. 0 before the transcript is final and
    // in meetings from earlier versions.
    public int TranscriptBeams { get; set; }
    // Seconds of listed audio the final pass found missing that had no live preview either, so the transcript has a gap there.
    public double MissingAudioSeconds { get; set; }
    // The notes template chosen for this meeting (NotesTemplates); meetings saved before templates were kept have the general notes.
    public string Template { get; set; } = NotesTemplates.GeneralId;
    // Null until a model writes notes for this meeting, and in meetings saved before such notes were kept.
    public MeetingWrittenNotes? WrittenNotes { get; set; }
    // The action items of its notes the user marked done; empty in meetings saved before marks were kept.
    [JsonConverter(typeof(DoneActionItemsConverter))]
    public List<DoneActionItem> DoneActionItems { get; set; } = [];
    public List<MeetingChunk> Chunks { get; set; } = [];
    public List<MeetingSegment> Segments { get; set; } = [];
    // The moments marked while it recorded; empty in meetings saved before marks were kept.
    public List<MeetingMark> Marks { get; set; } = [];
    // What MeetingArchive.Load left out or changed because a stored time could not be used, for the card on the meeting's page; empty
    // when nothing. Not stored.
    [JsonIgnore]
    public string Damage { get; set; } = "";
    [JsonIgnore]
    public bool CleanupPending { get; set; }
    public override string ToString() => $"{Started.LocalDateTime:yyyy-MM-dd HH:mm} — {Title} ({Status})";
}
public sealed class MeetingChunk
{
    public string File { get; set; } = "";
    public string Channel { get; set; } = "";
    public double Offset { get; set; }
    public double Duration { get; set; }
    public bool Transcribed { get; set; }
    // The largest absolute sample, 0 to 1; null for chunks saved before it was recorded.
    public double? Peak { get; set; }
}
public sealed class MeetingSegment
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public double Start { get; set; }
    public double End { get; set; }
    public string Speaker { get; set; } = "Unknown";
    public string Channel { get; set; } = "";
    private IReadOnlyList<(string Text, bool Minutes)>? searchWords;
    internal IReadOnlyList<(string Text, bool Minutes)> SearchWords => searchWords ??= TranscriptScoring.SearchWords(Text);
    public string Text
    {
        get;
        set { field = value; searchWords = null; }
    } = "";
    // False for a row of a damaged file whose start no clock can show, such as 1e12 s: it keeps its text and is listed last without a
    // time, and the notes and subtitles, which need a time, leave it out.
    [JsonIgnore]
    public bool HasTime => MeetingMarks.IsValidTime(Start);
}
public sealed record EvidenceHit(string MeetingId, string MeetingTitle, MeetingSegment Segment, int Score)
{
    public string Citation => $"[{MeetingTitle} · {TimeSpan.FromSeconds(Segment.Start):hh\\:mm\\:ss} · {Segment.Speaker} · {Segment.Id}]";
}

public sealed partial class MeetingArchive
{
    public string Root { get; }
    public MeetingArchive(string root) { Root = Path.GetFullPath(root); Directory.CreateDirectory(Root); EnsurePlain(Root); }
    public string DirectoryFor(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidOperationException("Invalid meeting identifier.");
        EnsurePlain(Root);
        var path = Path.Combine(Root, id);
        if (Directory.Exists(path)) EnsurePlain(path);
        return path;
    }
    public string ChunkPath(string id, string name)
    {
        if (!Regex.IsMatch(name, @"^(mic|system)-[0-9]{6}\.wav$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))) throw new InvalidOperationException("Invalid audio chunk name.");
        var path = Path.Combine(DirectoryFor(id), name);
        if (File.Exists(path)) EnsurePlain(path);
        return path;
    }
    // A mark's screenshot in the meeting's folder.
    public string ScreenshotPath(string id, string name)
    {
        if (!MeetingMarks.IsScreenshotName(name)) throw new InvalidOperationException("Invalid screenshot name.");
        var path = Path.Combine(DirectoryFor(id), name);
        if (File.Exists(path)) EnsurePlain(path);
        return path;
    }
    public void Save(MeetingDocument document) => Save(document, CancellationToken.None);
    private void Save(MeetingDocument document, CancellationToken token)
    {
        var directory = DirectoryFor(document.Id); Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "meeting.json");
        if (File.Exists(file)) EnsurePlain(file);
        var partial = file + ".partial"; if (File.Exists(partial)) EnsurePlain(partial);
        using (var stream = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
        { JsonSerializer.Serialize(stream, document, new JsonSerializerOptions { WriteIndented = true }); stream.Flush(true); }
        if (token.IsCancellationRequested)
        {
            File.Delete(partial);
            token.ThrowIfCancellationRequested();
        }
        File.Move(partial, file, true);
    }
    // Runs the final pass, which gives the meeting its new transcript, and saves the meeting as complete. When the pass or the save fails,
    // every stored part of the meeting is as it was before, so no page shows a transcript or a status as saved that is not.
    public async Task CompleteAsync(MeetingDocument document, Func<Task> finalPass, CancellationToken token = default)
    {
        var before = JsonSerializer.Serialize(document);
        try
        {
            await finalPass();
            token.ThrowIfCancellationRequested();
            document.Ended ??= DateTimeOffset.UtcNow; document.Status = "Complete"; document.UnfinishedReason = "";
            Save(document, token);
            // Saved, the file keeps only the rows without a time; audio left out when the meeting was read is listed again before every final pass.
            document.Damage = DescribeDamage(document.Segments.Count(segment => !segment.HasTime));
        }
        catch
        {
            var previous = JsonSerializer.Deserialize<MeetingDocument>(before)!;
            foreach (var property in typeof(MeetingDocument).GetProperties().Where(property => property.CanWrite && !property.IsDefined(typeof(JsonIgnoreAttribute), true)))
                property.SetValue(document, property.GetValue(previous));
            throw;
        }
    }
    // Adds the mark to the meeting and saves it. A mark the record cannot take is taken back with its screenshot, so no picture stays
    // that no mark names.
    public void SaveMark(MeetingDocument document, MeetingMark mark)
    {
        document.Marks.Add(mark);
        try { Save(document); }
        catch
        {
            document.Marks.Remove(mark);
            // A picture that cannot be deleted does not hide why the mark was not saved.
            if (mark.Screenshot.Length > 0)
                foreach (var suffix in new[] { "", ".partial" })
                    try { File.Delete(ScreenshotPath(document.Id, mark.Screenshot) + suffix); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
            throw;
        }
    }
    // Writes a file that does not exist yet, such as a mark's screenshot: into a folder that is not a link, never over an existing file
    // and never through a link. Its unfinished write is a file this call creates, and only that one is deleted when the write fails.
    public static void WriteNew(string file, byte[] content)
    {
        EnsurePlain(Path.GetDirectoryName(file)!);
        var partial = file + ".partial"; var created = false;
        try
        {
            using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                // A link that was not there yet when the name was checked is followed by the create; nothing is written through it.
                EnsurePlain(partial);
                created = true;
                stream.Write(content); stream.Flush(true);
            }
            File.Move(partial, file, false);
            created = false;
        }
        finally { if (created) try { File.Delete(partial); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }
    public MeetingDocument Load(string id)
    {
        var file = Path.Combine(DirectoryFor(id), "meeting.json"); EnsurePlain(file);
        if (new FileInfo(file).Length > 64 * 1024 * 1024) throw new InvalidOperationException("Meeting manifest is too large.");
        var document = JsonSerializer.Deserialize<MeetingDocument>(File.ReadAllText(file)) ?? throw new InvalidOperationException("Invalid meeting manifest.");
        if (document.Id != id || document.Chunks is null || document.Segments is null) throw new InvalidOperationException("Invalid meeting manifest.");
        foreach (var chunk in document.Chunks)
            if (chunk is null || chunk.File is null) throw new InvalidOperationException("Invalid chunk.");
            else if (!double.IsFinite(chunk.Offset) || !double.IsFinite(chunk.Duration) || chunk.Offset < 0 || chunk.Duration < 0) throw new InvalidOperationException("Invalid chunk timing.");
            else ChunkPath(id, chunk.File);
        // A row whose speaker is written as null reads as the unknown speaker, so its meeting is not hidden.
        foreach (var segment in document.Segments) if (segment is not null) segment.Speaker ??= "Unknown";
        foreach (var segment in document.Segments)
            if (segment is null || !double.IsFinite(segment.Start) || !double.IsFinite(segment.End) || segment.Start < 0 || segment.End < segment.Start || segment.Text is null || !Guid.TryParseExact(segment.Id, "N", out _)) throw new InvalidOperationException("Invalid segment.");
        // A time past what a TimeSpan holds, such as 1e12 s, would fail where the meeting is listed or opened. Such a chunk is left out of
        // the list of its audio; a row keeps its text, and its end, when only that is unusable, is set to its start.
        var chunksLeftOut = document.Chunks.RemoveAll(chunk => !MeetingMarks.IsValidTime(chunk.Offset + chunk.Duration));
        var endsSet = 0;
        foreach (var segment in document.Segments.Where(segment => segment.HasTime && !MeetingMarks.IsValidTime(segment.End))) { segment.End = segment.Start; endsSet++; }
        // Damaged written notes fall back to the extractive notes instead of hiding the whole meeting, and so do damaged marks: a mark without
        // a valid time is left out, a screenshot name that is not one of the meeting's own pictures is never followed.
        if (document.WrittenNotes is { } notes && (notes.Text is null || notes.Model is null || notes.Transcript is null)) document.WrittenNotes = null;
        // A text written as null, as in "ImportedFrom": null, reads as its default, so a damaged file never fails where it is shown.
        document.Title ??= MeetingVocabulary.DefaultTitle; document.Status ??= "Recording"; document.Languages ??= SpeechLanguages.Offered;
        document.Vocabulary ??= ""; document.MicrophoneDevice ??= ""; document.PlaybackDevice ??= ""; document.ImportedFrom ??= "";
        document.UnfinishedReason ??= ""; document.TranscriptModel ??= ""; document.ModelFallback ??= ""; document.Template ??= NotesTemplates.GeneralId;
        document.DoneActionItems ??= [];
        foreach (var chunk in document.Chunks) chunk.Channel ??= "";
        foreach (var segment in document.Segments) segment.Channel ??= "";
        var marks = document.Marks ?? [];
        document.Marks = marks.Where(mark => mark is not null && MeetingMarks.IsValidTime(mark.Time)).ToList();
        document.Damage = DescribeDamage(document.Segments.Count(segment => !segment.HasTime), endsSet, chunksLeftOut, marks.Count - document.Marks.Count);
        foreach (var mark in document.Marks.Where(mark => mark.Screenshot is null || mark.Screenshot.Length > 0 && !MeetingMarks.IsScreenshotName(mark.Screenshot))) mark.Screenshot = "";
        return document;
    }
    // Every meeting but imports that are not kept and wait to be deleted, which nothing shows.
    public List<MeetingDocument> List() => List(out _);
    public List<MeetingDocument> List(out int unreadable)
    {
        unreadable = 0;
        var documents = new List<MeetingDocument>(); var discarded = Discarded().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in Directory.EnumerateDirectories(Root))
        {
            var id = Path.GetFileName(directory);
            if (!Guid.TryParseExact(id, "N", out _) || discarded.Contains(id)) continue;
            try { documents.Add(Load(id)); }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException) { unreadable++; }
        }
        return documents.OrderByDescending(d => d.Started).ToList();
    }
    // An import that is not kept is marked by a file next to its folder, apart from its meeting file, which a reader such as a scanner
    // can hold open so that it can be neither saved nor deleted. The mark goes only once the folder has.
    private const string DiscardedMark = ".discarded";
    public void MarkDiscarded(string id)
    {
        var mark = DirectoryFor(id) + DiscardedMark;
        if (File.Exists(mark)) EnsurePlain(mark);
        using var stream = new FileStream(mark, FileMode.Create, FileAccess.Write, FileShare.None); stream.Flush(true);
    }
    public void DeleteDiscarded(string id) { Delete(id); File.Delete(DirectoryFor(id) + DiscardedMark); }
    // The meetings marked as imports that are not kept.
    public IReadOnlyList<string> Discarded() => Directory.EnumerateFiles(Root, "*" + DiscardedMark).Select(file => Path.GetFileName(file)[..^DiscardedMark.Length])
        .Where(id => Guid.TryParseExact(id, "N", out _)).ToArray();
    public void Delete(string id)
    {
        var directory = DirectoryFor(id); if (!Directory.Exists(directory)) return;
        EnsurePlain(directory);
        // Inspect the entire app-owned tree before recursive deletion. Never follow a junction. The audio goes first: audio held open,
        // such as by a scanner, then keeps the meeting file that lists it, instead of staying behind unlisted.
        VerifyTree(directory); DeleteAudio(id); Directory.Delete(directory, true);
    }
    // Meetings whose transcript is not final and whose audio is still on disk, so they can be finished; except the one recording now.
    public IReadOnlyList<(MeetingDocument Document, long AudioBytes)> Unfinished(string? recordingId = null) => Unfinished(List(), recordingId);
    // The same among meetings List() has just read, so the caller reads no meeting file again.
    public IReadOnlyList<(MeetingDocument Document, long AudioBytes)> Unfinished(IEnumerable<MeetingDocument> documents, string? recordingId = null) =>
        documents.Where(document => document.Status != "Complete" && document.Id != recordingId).Select(document => (Document: document, AudioBytes: AudioBytes(document.Id)))
            .Where(found => found.AudioBytes > 0).ToArray();
    // An imported file being decoded into the meeting's chunks; the final pass follows as for a recorded meeting.
    public const string Importing = "Importing";
    public const string StoppedToFinishLater = "Stopped by you with Stop; finish later.";
    public const string FinishingCancelled = "Finishing was cancelled by you.";
    public const string QuitBeforeFinished = "Private Flow was quit before the transcript was finished.";
    public static string FinalTranscriptFailed(string message) => "The final transcript failed: " + message;
    public static string CaptureStopped(string error) => $"The capture stopped on its own ({error}).";
    // A meeting still Recording or Finalizing when it is found unfinished was ended by a crash or by Windows, not by Private Flow.
    public static string DescribeUnfinished(MeetingDocument document) => document + (UnfinishedReasonText(document) is { Length: > 0 } reason ? " · " + reason : "");
    public static string UnfinishedReasonText(MeetingDocument document) => document.Status switch
    {
        "Recording" => "Private Flow ended unexpectedly while recording it, such as in a crash.",
        "Finalizing" => "Private Flow ended unexpectedly while finishing its transcript, such as in a crash.",
        Importing => "Private Flow ended while importing it, so it holds only part of the file. Delete it and import the file again.",
        _ => document.UnfinishedReason ?? ""
    };
    // What unfinished meetings have as their transcript, for the summary of them: a recorded meeting its live preview, an imported
    // recording none, as nothing transcribes it while it is read.
    public static string UnfinishedTranscripts(IReadOnlyCollection<MeetingDocument> documents) =>
        documents.All(document => document.ImportedFrom.Length > 0) ? (documents.Count == 1 ? "it has no transcript yet" : "they have no transcripts yet")
        : documents.Count == 1 ? "its transcript is only the live preview, which can miss parts"
        : documents.Any(document => document.ImportedFrom.Length > 0) ? "their transcripts are only the live preview, which can miss parts, or none yet for an imported recording"
        : "their transcripts are only the live preview, which can miss parts";
    // Listed chunks whose audio is gone and that no live preview covered; audio with a preview keeps its preview text.
    public static double MissingAudioSeconds(MeetingDocument document, IReadOnlySet<MeetingChunk> present) =>
        document.Chunks.Where(chunk => !chunk.Transcribed && !present.Contains(chunk)).Sum(chunk => chunk.Duration);
    public static string DescribeMissingAudio(MeetingDocument document) =>
        $"{Math.Ceiling(document.MissingAudioSeconds):0} s of the recorded audio was missing when the transcript was finished, so that part is not in the transcript.";
    public static string DescribeDamage(int rowsWithoutTime, int endsSet = 0, int chunksLeftOut = 0, int marksLeftOut = 0) => string.Join(" ", new[]
    {
        rowsWithoutTime == 0 ? "" : rowsWithoutTime == 1
            ? "1 transcript row has a time that cannot be read: it is listed last without a time and left out of the notes and of subtitle exports."
            : $"{rowsWithoutTime} transcript rows have a time that cannot be read: they are listed last without a time and left out of the notes and of subtitle exports.",
        endsSet == 0 ? "" : endsSet == 1
            ? "1 transcript row has an end time that cannot be read: it now ends where it starts."
            : $"{endsSet} transcript rows have an end time that cannot be read: they now end where they start.",
        chunksLeftOut == 0 ? "" : chunksLeftOut == 1
            ? "1 piece of the recorded audio has a time that cannot be read and is left out."
            : $"{chunksLeftOut} pieces of the recorded audio have a time that cannot be read and are left out.",
        marksLeftOut == 0 ? "" : marksLeftOut == 1 ? "1 marked moment cannot be read and is left out." : $"{marksLeftOut} marked moments cannot be read and are left out."
    }.Where(part => part.Length > 0));
    public long AudioBytes(string id) => AudioFiles(id).Sum(file => new FileInfo(file).Length);
    // Every audio file of the meeting: listed and unlisted chunks and chunk writes a crash left unfinished.
    public void DeleteAudio(string id) { foreach (var file in AudioFiles(id)) File.Delete(file); }
    private IEnumerable<string> AudioFiles(string id)
    {
        var directory = DirectoryFor(id);
        if (!Directory.Exists(directory)) return [];
        var files = Directory.EnumerateFiles(directory).Where(file => AudioName.IsMatch(Path.GetFileName(file))).ToArray();
        foreach (var file in files) EnsurePlain(file);
        return files;
    }
    private static readonly Regex AudioName = new(@"^(mic|system)-[0-9]{6}\.wav(\.partial)?$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    // Audio an earlier run left in meetings whose transcript is final and that do not retain audio, such as after a crash between
    // saving the transcript and deleting the audio. Unfinished meetings keep theirs until they are finished or the user deletes it.
    // documents: the meetings as List() has just read them.
    public int DeleteLeftoverAudio(IEnumerable<MeetingDocument> documents)
    {
        var deleted = 0;
        foreach (var document in documents.Where(document => document.Status == "Complete" && !document.RetainAudio))
        {
            document.CleanupPending = false;
            try
            {
                foreach (var file in AudioFiles(document.Id))
                {
                    try { File.Delete(file); deleted++; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { document.CleanupPending = true; }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { document.CleanupPending = true; }
        }
        return deleted;
    }
    // Imports that are not kept: those marked discarded, whatever stage they reached and also when their meeting file cannot be read, and
    // those an earlier run left while reading the file, which hold only part of it; the file is still where it was. Deleted ones leave
    // documents, the meetings as List() has just read them. Returns why one was not deleted, also when the folder cannot be read, or null.
    public string? DeleteDiscardedImports(List<MeetingDocument> documents)
    {
        string? failure = null;
        try
        {
            foreach (var id in Discarded().Concat(documents.Where(document => document.Status == Importing).Select(document => document.Id)).Distinct().ToArray())
                try { DeleteDiscarded(id); documents.RemoveAll(document => document.Id == id); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { failure ??= ex.Message; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failure ??= ex.Message; }
        return failure;
    }
    // A channel that delivered no sound for the whole meeting: every saved chunk below the silence level, or no chunk at all from a
    // device that was recorded (system audio sends nothing while nothing plays). Unknown for meetings saved before levels were kept.
    public static IReadOnlyList<string> SilentChannels(MeetingDocument document, double threshold = SilenceWatch.Threshold) =>
        new[] { (Channel: "mic", Device: document.MicrophoneDevice), (Channel: "system", Device: document.PlaybackDevice) }
            .Where(recorded => recorded.Device.Length > 0 && document.Chunks.Where(chunk => chunk.Channel == recorded.Channel).All(chunk => chunk.Peak is { } peak && peak < threshold))
            .Select(recorded => recorded.Channel).ToArray();
    public static string DescribeSilence(MeetingDocument document, string channel) => channel == "mic"
        ? $"The microphone “{document.MicrophoneDevice}” delivered no sound during the whole meeting, so your side is not in the transcript."
        : $"The system audio of “{document.PlaybackDevice}” delivered no sound during the whole meeting, so the other side is not in the transcript.";
    public void RecoverUnlistedChunks(MeetingDocument document)
    {
        var directory = DirectoryFor(document.Id);
        // A chunk whose write completed but whose rename a crash prevented; its header then counts the whole file.
        foreach (var partial in Directory.EnumerateFiles(directory, "*.wav.partial"))
        {
            var file = partial[..^".partial".Length];
            if (!AudioName.IsMatch(Path.GetFileName(partial)) || File.Exists(file)) continue;
            EnsurePlain(partial);
            if (CompleteWave(partial)) File.Move(partial, file);
        }
        foreach (var file in Directory.EnumerateFiles(directory, "*.wav").Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(file);
            if (document.Chunks.Any(c => c.File == name)) continue;
            var match = Regex.Match(name, @"^(mic|system)-([0-9]{6})\.wav$");
            if (!match.Success) continue;
            ChunkPath(document.Id, name);
            var channel = match.Groups[1].Value;
            var number = int.Parse(match.Groups[2].Value);
            static int Number(MeetingChunk chunk) => int.Parse(chunk.File.AsSpan(chunk.Channel.Length + 1, 6));
            var previous = document.Chunks.Where(c => c.Channel == channel && Number(c) < number).MaxBy(Number);
            var length = new FileInfo(file).Length;
            if (length < 44) continue;
            // Capture writes mono 16-bit WAV chunks of at most 20 s; exact timestamps remain in the manifest
            // when available. This closes the crash window between rename and manifest save.
            var offset = previous is null ? number * 20.0 : previous.Offset + previous.Duration + (number - Number(previous) - 1) * 20.0;
            document.Chunks.Add(new() { File = name, Channel = channel, Offset = offset, Duration = (length - 44) / 32000.0 });
        }
        Save(document);
    }
    private static bool CompleteWave(string file)
    {
        using var stream = File.OpenRead(file);
        var header = new byte[12];
        if (stream.Read(header, 0, header.Length) != header.Length) return false;
        return Encoding.ASCII.GetString(header, 0, 4) == "RIFF" && Encoding.ASCII.GetString(header, 8, 4) == "WAVE" && BitConverter.ToUInt32(header, 4) == stream.Length - 8;
    }
    private static void VerifyTree(string directory)
    { foreach (var path in Directory.EnumerateFileSystemEntries(directory)) { EnsurePlain(path); if (Directory.Exists(path)) VerifyTree(path); } }
    private static void EnsurePlain(string path)
    { if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Meeting archive cannot follow links or junctions."); }
    public IReadOnlyList<MeetingDocument> Expired(int days, DateTimeOffset now) =>
        List().Where(m => RetentionStart(m) is { } since && since < now.AddDays(-Math.Clamp(days, 1, 3650)) && m.Status is "Complete").ToArray();
    // An imported recording is kept from its import, so an old recording is not expired the moment it arrives; a recorded meeting from its end.
    public static DateTimeOffset? RetentionStart(MeetingDocument document) => document.Imported ?? document.Ended;
    public int DeleteExpired(int days, DateTimeOffset now)
    {
        return DeleteConfirmed(Expired(days, now), days, now);
    }
    public int DeleteConfirmed(IEnumerable<MeetingDocument> confirmed, int days, DateTimeOffset cutoff)
    {
        var count = 0;
        var failures = new List<string>();
        foreach (var candidate in confirmed.DistinctBy(item => item.Id))
        {
            try
            {
                var current = Load(candidate.Id);
                if (current.Status != "Complete" || RetentionStart(current) is not { } since || since >= cutoff.AddDays(-Math.Clamp(days, 1, 3650))) continue;
                Delete(current.Id);
                count++;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException)
            { failures.Add(candidate.Title); }
        }
        if (failures.Count > 0) throw new IOException($"Deleted {count}. Could not remove {string.Join(", ", failures)}. Close other programs using these meetings and retry.");
        return count;
    }
    // The meeting as a ZIP of its record, its audio chunks and the screenshots its marks name, with notes, when given, as notes.md. Nothing
    // else in its folder goes in, such as an unfinished write or a picture no mark names.
    public void Export(string id, string destination, string? notes = null)
    {
        var target = Path.GetFullPath(destination);
        if (target.StartsWith(Root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Export backups outside the live meeting archive.");
        var directory = DirectoryFor(id); VerifyTree(directory);
        var document = Load(id);
        string[] files = [Path.Combine(directory, "meeting.json"), .. (document.Status == "Complete" && !document.RetainAudio ? Array.Empty<string>() : AudioFiles(id).Where(file => !file.EndsWith(".partial", StringComparison.Ordinal))),
            .. document.Marks.Where(mark => mark.Screenshot.Length > 0).Select(mark => ScreenshotPath(id, mark.Screenshot)).Distinct()];
        ValidateRetainedAudio(document, files.Select(file => Path.GetFileName(file)));
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            using (var written = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
            using (var zip = new ZipArchive(written, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var file in files)
                {
                    if (file.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && !File.Exists(file))
                        throw new InvalidDataException($"The marked screenshot {Path.GetFileName(file)} is missing. Restore it from an intact copy and try again.");
                    using var source = File.OpenRead(file);
                    if (file.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) ValidateScreenshot(source);
                    if (file.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) && !CompleteWave(file))
                        throw new InvalidDataException("Invalid recording in backup.");
                    source.Position = 0;
                    using var entry = zip.CreateEntry(Path.GetFileName(file), CompressionLevel.Optimal).Open();
                    source.CopyTo(entry);
                }
                if (notes is not null)
                    using (var writer = new StreamWriter(zip.CreateEntry(BackupNotes, CompressionLevel.Optimal).Open(), new UTF8Encoding(false)))
                        writer.Write(notes);
            }
            // Flushed to the disk before it takes the place of an earlier backup.
            written.Flush(true);
            }
            ReplaceWith(temporary, target);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public const string BackupNotes = "notes.md";
    // A text export, of a meeting or from another page, written beside its file and renamed over it, so a failed write, such as a full
    // disk, keeps the earlier export whole.
    public static void WriteExport(string destination, string text)
    {
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            // Flushed to the disk before it takes the place of the earlier file, as the app's own files are.
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(new UTF8Encoding(false).GetBytes(text));
                stream.Flush(true);
            }
            ReplaceWith(temporary, destination);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    // Puts a finished file in the place of target in a folder the user chose. An existing target keeps its permissions and attributes
    // (File.Replace), so a file the user had made private does not take the wider permissions of the folder that the new file inherits.
    public static void ReplaceWith(string finished, string target)
    {
        if (!File.Exists(target)) { File.Move(finished, target); return; }
        // A share that refuses to carry the permissions over still takes the file, with the folder's permissions, as before.
        try { File.Replace(finished, target, null, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { File.Move(finished, target, true); }
    }
    public static string ExportText(MeetingDocument document) =>
        string.Join("\n", document.Segments.OrderBy(s => s.Start).Select(s => $"[{(s.HasTime ? TimeSpan.FromSeconds(s.Start).ToString(@"hh\:mm\:ss") : "--:--:--")}] {s.Speaker}: {s.Text}"));
    // A subtitle needs a time, so a row without one is left out; the text export keeps it.
    public static string ExportSrt(IEnumerable<TranscriptSegment> segments)
    {
        var builder = new StringBuilder(); var index = 1;
        foreach (var segment in segments.Where(segment => MeetingMarks.IsValidTime(segment.Start)))
        {
            static string Time(double value) => TimeSpan.FromSeconds(Math.Max(0, value)).ToString(@"hh\:mm\:ss\,fff");
            builder.AppendLine((index++).ToString()).AppendLine($"{Time(segment.Start)} --> {Time(Math.Max(segment.Start, segment.End))}").AppendLine(segment.Text).AppendLine();
        }
        return builder.ToString();
    }
    public static IReadOnlyList<EvidenceHit> Search(IEnumerable<MeetingDocument> documents, string question, int maximum = 12)
    {
        // Words compare as the accuracy scoring compares them, so "twelve thirty-four" finds "12:34" and "1234"; adjacent numbers
        // of the question form one term.
        var terms = new List<string>(); var afterNumber = false;
        var searchWords = TranscriptScoring.SearchWords(question);
        var asked = searchWords.Select(word => word.Text).ToArray();
        bool Number(int index) => index >= 0 && index < asked.Length && asked[index].All(char.IsAsciiDigit);
        // Only a pair of numbers is a time; "ocho siete tres" stays 873.
        for (var index = 1; index < asked.Length; index++)
            if (searchWords[index].Minutes && !Number(index - 2) && !Number(index + 1)) asked[index] = "0" + asked[index];
        foreach (var word in asked)
        {
            var number = word.All(char.IsAsciiDigit);
            if (number && afterNumber) terms[^1] += word;
            else if (!StopWords.Contains(word) && (number || word.Length >= 2)) terms.Add(word);
            afterNumber = number;
        }
        if (terms.Count == 0) return [];
        var distinctTerms = terms.Distinct().ToArray();
        return documents.SelectMany(d => d.Segments.Select(s => (Document: d, Segment: s, Words: s.SearchWords)))
            .Select(found => new EvidenceHit(found.Document.Id, found.Document.Title, found.Segment, distinctTerms.Count(term => Says(found.Words, term))))
            .Where(hit => hit.Score > 0).OrderByDescending(hit => hit.Score).ThenBy(hit => hit.Segment.Start).Take(maximum).ToArray();
    }
    // Words in a row spell the term: "9am" in "9 a.m.", "1234" in "12:34" (several words only with a number among them, so
    // "together" is not in "to get her"); or the term is the number a word starts with: "40" in "40mm".
    // Minutes below ten are written without their zero by the search words ("12:05" is "12", "5"), so minutes after an hour
    // read as "05": "12:05", "1205", "twelve oh five" and "doce y cinco" then spell the same term.
    private static bool Says(IReadOnlyList<(string Text, bool Minutes)> words, string term)
    {
        var number = term.All(char.IsAsciiDigit);
        for (var first = 0; first < words.Count; first++)
        {
            if (number && words[first].Text.Length > term.Length && words[first].Text.StartsWith(term, StringComparison.Ordinal) && char.IsLetter(words[first].Text[term.Length])) return true;
            var spelled = ""; var hasNumber = false;
            for (var last = first; last < words.Count; last++)
            {
                var word = last == first + 1 && words[last].Minutes ? "0" + words[last].Text : words[last].Text;
                if (!term.StartsWith(spelled + word, StringComparison.Ordinal) && !term.StartsWith(spelled + (word = words[last].Text), StringComparison.Ordinal)) break;
                spelled += word; hasNumber |= word.All(char.IsAsciiDigit);
                if (spelled.Length == term.Length && (last == first || hasNumber)) return true;
            }
        }
        return false;
    }
    // Shown in yellow with extractive notes; the notes text carries the same caveat (ExtractiveNotes.Header), so exports keep it.
    public const string ExtractiveNoticeText = "Notes built by rules on this PC, without a model: listed action items and times are usually right, but some are missing; decisions and open questions are only candidates and most are missing. Useful notes need an API connection set up under Settings, or the meeting notes model installed on this PC.";
    public static string? ExtractiveNotice(MeetingDocument document) => document.Segments.Count == 0 ? null : ExtractiveNoticeText;
    public static string Notes(MeetingDocument document) => ExtractiveNotes.Write(document);
    // What a reader must know before the notes: that the speech model stood in for the meeting model or the pass had fewer beams, and
    // channels that stayed silent.
    public static string Caveats(MeetingDocument document) =>
        (SpeechRuntime.FinalModelNote(document.ModelFallback ?? "", document.TranscriptModel ?? "", document.TranscriptBeams) is { Length: > 0 } model ? model + "\n\n" : "") +
        (document.MissingAudioSeconds > 0 ? DescribeMissingAudio(document) + "\n\n" : "") +
        string.Concat(SilentChannels(document).Select(channel => DescribeSilence(document, channel) + "\n\n"));
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal) { "what", "when", "where", "who", "why", "how", "the", "was", "were", "is", "are", "did", "do", "we", "in", "on", "of", "to", "about", "meeting", "meetings", "and", "or", "a", "an", "der", "die", "das", "was", "wer", "wie", "wann", "wo", "ist", "sind", "haben", "wir", "und", "zu", "den", "dem", "ein", "eine", "über" };
}
