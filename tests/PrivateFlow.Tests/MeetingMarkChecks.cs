using System.IO.Compression;
using PrivateFlow.Core;
using static Harness;

static class MeetingMarkChecks
{
    // A meeting with rows every 10 s and marks at 0:42 (with a screenshot) and 2:00 (without), as MeetingCapture stores them.
    private static MeetingDocument Marked(string? screenshot = "mark-001.png") => new()
    {
        Title = "Launch review", Status = "Complete", Started = new DateTimeOffset(2026, 11, 23, 9, 0, 0, TimeSpan.Zero), Ended = new DateTimeOffset(2026, 11, 23, 9, 5, 0, TimeSpan.Zero),
        Segments = [.. new[] { "Let's start with the budget.", "The budget is 40,000 euros.", "We ship on Friday.", "Agreed, Friday it is.", "Next, the hiring plan.", "Two engineers in March." }
            .Select((text, index) => new MeetingSegment { Start = 10 * index + 10, End = 10 * index + 17, Speaker = index % 2 == 0 ? "You" : "Remote speaker", Channel = index % 2 == 0 ? "mic" : "system", Text = text })],
        Marks = [new() { Time = 42.3, Screenshot = screenshot ?? "" }, new() { Time = 120 }]
    };

    public static async Task VerifyMeetingMarks()
    {
        // The mark shortcut marks only a meeting that records, and says why not otherwise.
        Check(MeetingMarks.Decide(false, true, false, false).Action == MarkAction.Mark, "the mark shortcut marks a meeting that records");
        foreach (var (decision, description) in new[] {
            (MeetingMarks.Decide(true, true, false, false), "in a diagnostic instance"), (MeetingMarks.Decide(false, false, false, false), "while no meeting records"),
            (MeetingMarks.Decide(false, false, true, false), "while a meeting is still starting"), (MeetingMarks.Decide(false, false, false, true), "while a transcript is being finished") })
            Check(decision.Action == MarkAction.Refuse && decision.Reason.Length > 0, "the mark shortcut marks nothing " + description + " and says why");

        // The screenshot takes the window in front only when it is another app's window that can be read.
        ForegroundWindow Window(string process = "chrome", bool exists = true, bool secure = false, bool own = false, bool minimized = false, bool hidden = false, bool hung = false, int width = 1280, int height = 800,
            bool excluded = false, uint processId = 4321, bool inFront = true) => new(exists, secure, own, process, minimized, hidden, hung, width, height, excluded, processId, 8765, 638_000_000_000_000_000, inFront);
        Check(MeetingMarks.ScreenshotRefusal(Window()) is null && MeetingMarks.ScreenshotRefusal(Window("Teams")) is null, "another app's window in front is captured");
        foreach (var (window, expected, description) in new[] {
            (Window(own: true), "Private Flow itself is in front.", "Private Flow itself"),
            (Window(""), "the app of the window in front cannot be identified.", "a window whose process cannot be read"),
            (Window(processId: 0), "the app of the window in front cannot be identified.", "a window of process 0"), (Window("System", processId: 4), "the app of the window in front cannot be identified.", "a window of the System process"),
            (Window(excluded: true), "the window in front does not allow screenshots.", "a window that keeps itself out of screenshots"),
            (Window("LockApp"), "the lock or sign-in screen is in front.", "the lock screen"), (Window("LogonUI"), "the lock or sign-in screen is in front.", "the sign-in screen"),
            (Window("CredentialUIBroker"), "the lock or sign-in screen is in front.", "the Windows credential prompt"), (Window("consent"), "the lock or sign-in screen is in front.", "the UAC prompt"),
            (Window(secure: true), "a secure desktop, such as the sign-in screen or a Windows security prompt, is in front.", "a secure desktop"),
            (Window(exists: false, secure: true), "a secure desktop, such as the sign-in screen or a Windows security prompt, is in front.", "a secure desktop without a window"),
            (Window(exists: false), "no window is in front.", "no window"), (Window(minimized: true), "the window in front cannot be read.", "a minimized window"),
            (Window(hidden: true), "the window in front cannot be read.", "a hidden or cloaked window"), (Window(width: 0), "the window in front cannot be read.", "a window without size"),
            (Window(hung: true), "the window in front does not respond.", "a window that does not respond"),
            (Window(inFront: false), MeetingMarks.WindowChanged, "a window that is no longer in front") })
            Same(MeetingMarks.ScreenshotRefusal(window) ?? "captured", expected, "no screenshot is taken of " + description + ", and the reason is given");
        // The picture is kept only of the window checked at the mark, read again before and after it is taken: another window with the
        // same handle, another desktop or a change of its state refuses it.
        var atMark = Window();
        Check(MeetingMarks.CaptureRefusal(atMark, Window()) is null, "the window checked at the mark, unchanged, is captured");
        foreach (var (now, description) in new[] { (atMark with { ProcessId = 999 }, "another process"), (atMark with { ThreadId = 1 }, "another thread"),
            (atMark with { ProcessStarted = atMark.ProcessStarted + 1 }, "a process started later with the same number"), (atMark with { SecureDesktop = true }, "the secure desktop"),
            (atMark with { Hidden = true }, "hidden or cloaked"), (atMark with { Minimized = true }, "minimized"), (atMark with { ExcludedFromCapture = true }, "kept out of screenshots"),
            (atMark with { Exists = false }, "closed"), (atMark with { Width = 640 }, "resized"), (atMark with { InFront = false }, "no longer in front, as another window came to the front") })
            Same(MeetingMarks.CaptureRefusal(atMark, now) ?? "captured", MeetingMarks.WindowChanged, $"no screenshot is kept when the window in front is {description} by the time it is read");

        // The marked moments: each mark's time and the rows around it, cited like the other points, in every notes style.
        var meeting = Marked();
        var rows = MeetingMarks.RowsAround(meeting, meeting.Marks[0]);
        Check(rows.Select(row => row.Text).SequenceEqual(["Let's start with the budget.", "The budget is 40,000 euros.", "We ship on Friday.", "Agreed, Friday it is.", "Next, the hiring plan."]),
            "a mark lists the rows of the 30 s before it and the 10 s after it, in the order they were said");
        var crowded = Marked(); crowded.Segments = [.. Enumerable.Range(0, 20).Select(index => new MeetingSegment { Start = 30 + index * 1.5, End = 31 + index * 1.5, Speaker = "You", Text = $"Row {index}." })];
        Check(MeetingMarks.RowsAround(crowded, crowded.Marks[0]) is { Count: MeetingMarks.MaximumRows } nearest && nearest.All(row => Math.Abs(row.Start - 42.3) <= 6) && nearest.Zip(nearest.Skip(1)).All(pair => pair.First.Start < pair.Second.Start),
            "in a crowded stretch a mark lists the six rows nearest to it, in order");
        Same(MeetingMarks.Line(meeting, meeting.Marks[1]), "- 02:00 · No transcript row around this moment.", "a mark far from any row says so");
        var line = MeetingMarks.Line(meeting, meeting.Marks[0]);
        Check(line.StartsWith("- 00:42 · You: “Let's start with the budget.” Remote speaker: “The budget is 40,000 euros.”") && !line.Contains("mark-001.png")
            && meeting.Segments.Take(5).All(row => line.Contains(new EvidenceHit(meeting.Id, meeting.Title, row, 0).Citation)),
            "a mark's line gives its time, quotes the rows and cites each of them, without the picture's file name");
        Check(MeetingMarks.Line(meeting, meeting.Marks[0], true).StartsWith("- 00:42 · Screenshot mark-001.png · You:") && MeetingMarks.Clock(3725) == "1:02:05",
            "for notes that travel with the pictures the line names the screenshot; past the hour the time has its hours");
        var section = MeetingMarks.Section(meeting);
        var extractive = MeetingArchive.Notes(meeting);
        Check(section.StartsWith("\n\n" + MeetingMarks.SectionHeading + "\n- 00:42 · ") && extractive.EndsWith(section) && extractive.Contains(ExtractiveNotes.TimesHeading),
            "the rule-based notes end with the marked moments after their other sections");
        var unmarked = System.Text.Json.JsonSerializer.Deserialize<MeetingDocument>(System.Text.Json.JsonSerializer.Serialize(meeting))!; unmarked.Marks = [];
        Check(!MeetingArchive.Notes(unmarked).Contains(MeetingMarks.SectionHeading) && MeetingMarks.WithoutSection(unmarked, extractive) == extractive && MeetingMarks.WithoutSection(meeting, extractive) == MeetingArchive.Notes(unmarked),
            "a meeting without marks has no marked moments, and the page takes the section off the notes exactly");
        var silent = Marked(); silent.Segments = [];
        Check(MeetingArchive.Notes(silent).EndsWith(MeetingMarks.Section(silent)) && MeetingArchive.Notes(silent).Contains("No transcript row around this moment."), "a meeting marked without a transcript still lists its marks");
        const string Answer = """{"summary": ["The team set the budget and the launch."], "decisions": [{"text": "Ship on Friday.", "citations": ["00:30", "00:40"]}], "actionItems": [], "openQuestions": [], "timesMentioned": [{"time": "Friday", "text": "Launch day.", "citations": ["00:30"]}]}""";
        var written = ModelNotes.Read(Answer, meeting, "test-model through the API");
        Check(written.Text.EndsWith(section) && written.Text.Contains("Decisions\n- Ship on Friday.") && ModelNotes.Fallback(meeting, "The API did not answer.").EndsWith(section),
            "notes a model wrote and the fallback with its reason end with the same marked moments");
        Check(ModelNotes.Request(meeting) == ModelNotes.Request(unmarked) && !ModelNotes.Request(meeting).Contains("mark-001"),
            "the request to a model is the same with and without marks: neither the marks nor a screenshot's name are sent");
        string? sent = null;
        var settings = new PrivateFlow.Windows.Settings { MeetingNotesStyle = MeetingNotesStyle.Api, RewriteModel = "test-model", RewriteEndpoint = "https://notes.invalid/v1" };
        var result = await PrivateFlow.Windows.MeetingNotesWriter.WriteAsync(meeting, settings, CancellationToken.None, (_, user, _) => { sent = user; return Task.FromResult(Answer); });
        Check(result.Written && result.Text.EndsWith(section) && sent == ModelNotes.Request(unmarked), "API notes send the transcript text as before and add the marked moments on this PC");

        // The Markdown export lists the marks with their times; the notes of a backup also name each picture, once.
        meeting.WrittenNotes = new() { Text = written.Text, Model = "test-model through the API", Written = DateTimeOffset.UtcNow, Transcript = MeetingHistory.TranscriptFingerprint(meeting) };
        var markdown = MeetingHistory.ExportedNotes(meeting);
        var backupNotes = MeetingHistory.ExportedNotes(meeting, withScreenshotNames: true);
        Check(markdown.EndsWith(section) && !markdown.Contains("mark-001.png") && backupNotes.EndsWith(MeetingMarks.Section(meeting, true)) && backupNotes.Contains("- 00:42 · Screenshot mark-001.png · ")
            && backupNotes.Split(MeetingMarks.SectionHeading).Length == 2 && backupNotes.StartsWith(written.Text[..written.Text.IndexOf(MeetingMarks.SectionHeading, StringComparison.Ordinal)]),
            "the Markdown notes list the marks with their times; the backup's notes name the screenshot of each mark and list the marks once");
        // A row corrected and another removed after the notes were written: the marked moments of the Markdown export, Copy notes and the
        // backup's notes quote the rows as they are now, as the page does, under the warning that the notes were written for another transcript.
        meeting.Segments[2].Text = "We ship on Monday."; meeting.Segments.RemoveAt(3);
        var editedMarkdown = MeetingHistory.ExportedNotes(meeting);
        var editedBackup = MeetingHistory.ExportedNotes(meeting, withScreenshotNames: true);
        static string MarkedPart(string notes) => notes[notes.LastIndexOf(MeetingMarks.SectionHeading, StringComparison.Ordinal)..];
        Check(editedMarkdown.EndsWith(MeetingMarks.Section(meeting)) && editedBackup.EndsWith(MeetingMarks.Section(meeting, true))
            && new[] { editedMarkdown, editedBackup }.All(notes => notes.StartsWith(MeetingHistory.StaleNotes) && notes.Contains("Decisions\n- Ship on Friday.")
                && notes.Split(MeetingMarks.SectionHeading).Length == 2 && MarkedPart(notes).Contains("You: “We ship on Monday.”") && !MarkedPart(notes).Contains("Friday")),
            "after a row is corrected and another removed, the exported and copied notes quote the rows as they are now in the marked moments and keep the warning");

        var root = Path.Combine(Path.GetTempPath(), "PrivateFlow-marks-" + Guid.NewGuid().ToString("N"));
        var oldRoot = Environment.GetEnvironmentVariable("PRIVATE_FLOW_DATA_DIR");
        try
        {
            // The meeting record keeps the marks; damaged ones never hide the meeting, and a picture outside its own names is never followed.
            var archive = new MeetingArchive(Path.Combine(root, "meetings"));
            var stored = Marked(); stored.RetainAudio = true; stored.Ended = DateTimeOffset.UtcNow.AddDays(-40); archive.Save(stored);
            var picture = archive.ScreenshotPath(stored.Id, "mark-001.png");
            File.WriteAllBytes(picture, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
            using (var writer = new NAudio.Wave.WaveFileWriter(archive.ChunkPath(stored.Id, "mic-000000.wav"), new NAudio.Wave.WaveFormat(16000, 16, 1)))
                writer.WriteSamples(new float[1600], 0, 1600);
            var loaded = archive.Load(stored.Id);
            Check(loaded.Marks is [{ Time: 42.3, Screenshot: "mark-001.png" }, { Time: 120, Screenshot: "" }], "the marks and their screenshot names survive saving and loading");
            foreach (var name in new[] { "../mark-001.png", "mark-1.png", "mark-001.png.partial", "notes.md", "C:\\mark-001.png" })
                Reject(() => archive.ScreenshotPath(stored.Id, name), $"a screenshot name outside the meeting's own pictures is refused ({name})");
            var manifest = Path.Combine(archive.DirectoryFor(stored.Id), "meeting.json");
            var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
            json.Remove("Marks"); File.WriteAllText(manifest, json.ToJsonString());
            var older = archive.Load(stored.Id);
            json["Marks"] = null; File.WriteAllText(manifest, json.ToJsonString());
            var withoutMarks = archive.Load(stored.Id);
            json["Marks"] = System.Text.Json.Nodes.JsonNode.Parse("""[null, {"Time": -1}, {"Time": 1e12}, {"Time": 1e300}, {"Time": 5, "Screenshot": "..\\..\\secret.png"}, {"Time": 7, "Screenshot": null}, {"Time": 9, "Screenshot": "mark-003.png"}]""");
            File.WriteAllText(manifest, json.ToJsonString());
            var damaged = archive.Load(stored.Id);
            Check(older.Marks.Count == 0 && withoutMarks.Marks.Count == 0 && damaged.Marks is [{ Time: 5, Screenshot: "" }, { Time: 7, Screenshot: "" }, { Time: 9, Screenshot: "mark-003.png" }]
                && archive.List().Any(document => document.Id == stored.Id) && MeetingArchive.Notes(damaged).EndsWith(MeetingMarks.Section(damaged)),
                "a meeting saved before marks has none; a damaged mark, also one at a time no clock can show, is left out and a foreign screenshot name is dropped, while the meeting stays listed and opens");
            archive.Save(loaded);

            // The backup holds the record, the kept audio, the screenshots and the notes that name them, and nothing else of the folder:
            // no unfinished write, no picture no mark names, no second notes.md.
            var folder = archive.DirectoryFor(stored.Id);
            string[] stray = ["mark-002.png", "mark-001.png.partial", "meeting.json.partial", "mic-000001.wav.partial", MeetingArchive.BackupNotes];
            foreach (var name in stray) File.WriteAllBytes(Path.Combine(folder, name), [1]);
            var backup = root + "-backup.zip";
            archive.Export(stored.Id, backup, MeetingHistory.ExportedNotes(loaded, withScreenshotNames: true));
            using (var zip = ZipFile.OpenRead(backup))
            {
                var notesEntry = zip.GetEntry(MeetingArchive.BackupNotes);
                using var reader = notesEntry is null ? null : new StreamReader(notesEntry.Open());
                Check(zip.GetEntry("meeting.json") is not null && zip.GetEntry("mark-001.png") is { Length: > 57 } && zip.GetEntry("mic-000000.wav") is not null
                    && reader?.ReadToEnd() is { } notesText && notesText.Contains("- 00:42 · Screenshot mark-001.png · "),
                    "the Meeting backup holds the meeting record, its audio, the screenshots of its marks and notes.md naming them");
                Check(zip.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal).SequenceEqual(["mark-001.png", "meeting.json", "mic-000000.wav", MeetingArchive.BackupNotes]),
                    "the Meeting backup leaves out unfinished writes, a screenshot no mark names and a notes.md in the folder: " + string.Join(", ", zip.Entries.Select(entry => entry.FullName)));
            }
            var goodBackup = File.ReadAllBytes(backup);
            var goodPicture = File.ReadAllBytes(picture);
            File.Delete(picture);
            foreach (var missing in new[] { true, false })
            {
                if (!missing) File.WriteAllBytes(picture, goodPicture[..8]);
                try { archive.Export(stored.Id, backup); Check(false, "invalid marked picture rejects export"); }
                catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException)
                { Check(goodBackup.SequenceEqual(File.ReadAllBytes(backup)), "a missing or damaged picture preserves the previous backup"); }
            }
            File.WriteAllBytes(picture, goodPicture);
            var recovered = archive.Restore(backup);
            Check(File.ReadAllBytes(archive.ScreenshotPath(recovered.Id, "mark-001.png")).SequenceEqual(goodPicture), "the previous backup restores its screenshot");
            archive.Delete(recovered.Id);
            File.Delete(backup);
            foreach (var name in stray) File.Delete(Path.Combine(folder, name));

            // A mark the meeting record cannot take leaves neither the mark nor its picture behind.
            var unsaved = Marked(); unsaved.Marks = []; archive.Save(unsaved);
            var unsavedPicture = archive.ScreenshotPath(unsaved.Id, "mark-001.png");
            File.WriteAllBytes(unsavedPicture, [1]); File.WriteAllBytes(unsavedPicture + ".partial", [1]);
            var blocked = Path.Combine(archive.DirectoryFor(unsaved.Id), "meeting.json.partial"); Directory.CreateDirectory(blocked);
            var saveFailed = false;
            try { archive.SaveMark(unsaved, new() { Time = 5, Screenshot = "mark-001.png" }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { saveFailed = true; }
            Directory.Delete(blocked);
            Check(saveFailed && unsaved.Marks.Count == 0 && !File.Exists(unsavedPicture) && !File.Exists(unsavedPicture + ".partial") && archive.Load(unsaved.Id).Marks.Count == 0,
                "a mark whose meeting record cannot be saved is taken back, and its screenshot and unfinished picture are deleted");
            archive.SaveMark(unsaved, new() { Time = 6 });
            Check(archive.Load(unsaved.Id).Marks is [{ Time: 6 }], "a mark the record takes is saved");

            // A screenshot is written as a new file of the meeting's folder. A link planted at its unfinished file or at its name, here a hard
            // link, which needs no rights, does not carry the picture out of the folder; only the unfinished file the write created is deleted.
            var outside = Path.Combine(root, "outside.bin"); File.WriteAllBytes(outside, [7, 7, 7]);
            var linkedPartial = archive.ScreenshotPath(unsaved.Id, "mark-002.png");
            var linkedName = archive.ScreenshotPath(unsaved.Id, "mark-003.png");
            var newPicture = archive.ScreenshotPath(unsaved.Id, "mark-004.png");
            var linked = HardLink(linkedPartial + ".partial", outside) && HardLink(linkedName, outside);
            static bool Refused(string file) { try { MeetingArchive.WriteNew(file, [1, 2, 3, 4]); return false; } catch (IOException) { return true; } }
            Check(linked && Refused(linkedPartial) && Refused(linkedName) && File.ReadAllBytes(outside).SequenceEqual(new byte[] { 7, 7, 7 })
                && !File.Exists(linkedPartial) && File.Exists(linkedPartial + ".partial") && !File.Exists(linkedName + ".partial"),
                "a screenshot is never written through a link at its unfinished file or at its name, and only the unfinished file the write created is deleted");
            MeetingArchive.WriteNew(newPicture, [1, 2, 3, 4]);
            Check(File.ReadAllBytes(newPicture).SequenceEqual(new byte[] { 1, 2, 3, 4 }) && !File.Exists(newPicture + ".partial"), "a screenshot is written as a new file of the meeting's folder");
            archive.Delete(unsaved.Id);

            // The pictures stay with the meeting while its audio goes, and go with the meeting.
            archive.DeleteAudio(stored.Id);
            Check(File.Exists(picture) && archive.AudioBytes(stored.Id) == 0, "deleting a meeting's audio keeps the screenshots of its marks");
            File.WriteAllBytes(archive.ChunkPath(stored.Id, "mic-000000.wav"), new byte[64]);
            loaded.RetainAudio = false; archive.Save(loaded);
            Check(archive.DeleteLeftoverAudio(archive.List()) == 1 && File.Exists(picture), "audio left from an earlier run is deleted, the screenshots stay");
            var kept = Marked(); kept.Ended = DateTimeOffset.UtcNow; archive.Save(kept);
            var keptPicture = archive.ScreenshotPath(kept.Id, "mark-001.png"); File.WriteAllBytes(keptPicture, [1]);
            Check(archive.DeleteExpired(30, DateTimeOffset.UtcNow) == 1 && !File.Exists(picture) && !Directory.Exists(archive.DirectoryFor(stored.Id)) && File.Exists(keptPicture),
                "retention deletes an expired meeting with its screenshots and keeps a recent one with its own");
            archive.Delete(kept.Id);
            Check(!File.Exists(keptPicture) && !Directory.Exists(archive.DirectoryFor(kept.Id)), "Delete meeting removes its screenshots with it");

            // The settings: no mark shortcut and no screenshots by default; a stored mark shortcut follows the rules of the meeting shortcut.
            Environment.SetEnvironmentVariable("PRIVATE_FLOW_DATA_DIR", root);
            var file = Path.Combine(root, "settings.json");
            var fresh = PrivateFlow.Windows.Settings.Load();
            Check(fresh is { MarkScreenshots: false, MarkShortcutKey: 0, MarkShortcutModifiers: 0 }, "a fresh install has no mark shortcut and takes no screenshots");
            fresh.MarkShortcutModifiers = 3; fresh.MarkShortcutKey = 0x4B; fresh.MarkScreenshots = true; fresh.SaveAs(fresh);
            Check(PrivateFlow.Windows.Settings.Load() is { MarkShortcutModifiers: 3, MarkShortcutKey: 0x4B, MarkScreenshots: true }, "the mark shortcut and the screenshot option survive restart");
            File.WriteAllText(file, "{\"SettingsVersion\":5,\"ShortcutModifiers\":3,\"ShortcutKey\":32,\"MarkShortcutModifiers\":3,\"MarkShortcutKey\":32}");
            var sameAsDictation = PrivateFlow.Windows.Settings.Load();
            File.WriteAllText(file, "{\"SettingsVersion\":5,\"MeetingShortcutModifiers\":3,\"MeetingShortcutKey\":77,\"MarkShortcutModifiers\":3,\"MarkShortcutKey\":77}");
            var sameAsMeeting = PrivateFlow.Windows.Settings.Load();
            File.WriteAllText(file, "{\"SettingsVersion\":5,\"MarkShortcutModifiers\":1,\"MarkShortcutKey\":115}");
            var refused = PrivateFlow.Windows.Settings.Load();
            Check(sameAsDictation is { MarkShortcutKey: 0, ShortcutKey: 0x20 } && sameAsMeeting is { MarkShortcutKey: 0, MeetingShortcutKey: 0x4D }
                && refused is { MarkShortcutKey: 0 } && refused.DroppedShortcuts.SequenceEqual([("the mark shortcut", new ActivationShortcut(1, 0x73))]),
                "a stored mark shortcut equal to the dictation or meeting shortcut is cleared, and one this version refuses (Alt + F4) is cleared and named");
            var marking = PrivateFlow.Windows.Settings.Load(); marking.MarkShortcutModifiers = 3; marking.MarkShortcutKey = 0x4B; marking.SaveAs(marking);
            var shown = marking.Snapshot(); shown.Profiles = [new() { Name = "Code", Language = "en", ShortcutModifiers = 3, ShortcutKey = 0x4B }];
            Check(PrivateFlow.Windows.PreferenceSections.Problem(shown, marking) is (PrivateFlow.Windows.PreferenceSections.Profiles, "The profile “Code” has the mark shortcut. Choose another one for it."),
                "a profile shortcut equal to the mark shortcut is refused when saving");
            Check(new[] { nameof(PrivateFlow.Windows.Settings.MarkShortcutModifiers), nameof(PrivateFlow.Windows.Settings.MarkShortcutKey) }
                    .All(name => PrivateFlow.Windows.PreferenceSections.Table.Single(setting => setting.Name == name).Section == PrivateFlow.Windows.PreferenceSections.Shortcuts)
                && PrivateFlow.Windows.PreferenceSections.Table.Single(setting => setting.Name == nameof(PrivateFlow.Windows.Settings.MarkScreenshots)).Section == PrivateFlow.Windows.PreferenceSections.MeetingDefaults,
                "the mark shortcut is a preference of Shortcuts and the screenshot option one of Meeting defaults");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PRIVATE_FLOW_DATA_DIR", oldRoot);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
    // A hard link, which needs no rights: CreateHardLink on Windows, ln elsewhere, as the build checks run on Linux too.
    private static bool HardLink(string link, string existing)
    {
        if (OperatingSystem.IsWindows()) return CreateHardLink(link, existing, 0);
        using var made = System.Diagnostics.Process.Start("ln", [existing, link])!;
        made.WaitForExit();
        return made.ExitCode == 0;
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string link, string existing, nint security);
}
