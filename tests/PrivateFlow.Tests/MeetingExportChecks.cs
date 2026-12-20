using System.Text;
using PrivateFlow.Core;
using static Harness;

static class MeetingExportChecks
{
    // A Monday, 23 November 2026, at 10:00 local time.
    static readonly DateTimeOffset Monday = new(new DateTime(2026, 11, 23, 10, 0, 0, DateTimeKind.Local));

    static MeetingDocument Meeting(string answer)
    {
        var document = new MeetingDocument
        {
            Title = "Pricing, sync; Q4", Started = Monday, Status = "Complete",
            Segments = [new() { Start = 10, End = 14, Speaker = "Ben", Text = "I'll send the offer on Friday at 15:00." },
                new() { Start = 20, End = 24, Speaker = "Anna", Text = "Someone has to book the room by March 12 and check the logs by the end of the week." },
                new() { Start = 30, End = 34, Speaker = "You", Text = "Und die Übersetzung prüfe ich." }]
        };
        var notes = ModelNotes.Read(answer, document, "stand-in model");
        document.WrittenNotes = new() { Text = notes.Text, Model = "stand-in model", Written = Monday, Transcript = MeetingHistory.TranscriptFingerprint(document) };
        return document;
    }
    const string LongItem = "Prüfe die Übersetzung aller Fehlermeldungen 🔧 und die Hinweise für den Bildschirmleser, ehe das Paket gebaut wird – ohne Ausnahme";
    static string Answer(params string[] items) =>
        "{\"summary\": [\"Prices and the room.\"], \"decisions\": [], \"openQuestions\": [], \"timesMentioned\": [], \"actionItems\": [" + string.Join(", ", items) + "]}";
    const string Offer = "{\"text\": \"Send the offer, with prices; and the terms\\\\ back\", \"owner\": \"Ben\", \"due\": \"Friday 15:00\", \"citations\": [\"00:10\"]}";
    const string Room = "{\"text\": \"Book the room\", \"owner\": null, \"due\": \"March 12\", \"citations\": [\"00:20\"]}";
    const string Logs = "{\"text\": \"Check the logs\", \"owner\": \"Anna\", \"due\": \"end of the week\", \"citations\": [\"00:20\"]}";
    const string Translation = "{\"text\": \"" + LongItem + "\", \"owner\": \"You\", \"due\": null, \"citations\": [\"00:30\"]}";
    // The same meeting, its rows keeping their identifiers, with notes a model wrote again.
    static MeetingDocument WrittenAgain(MeetingDocument meeting, string answer)
    {
        var again = Meeting(answer);
        again.Id = meeting.Id;
        for (var row = 0; row < again.Segments.Count; row++) again.Segments[row].Id = meeting.Segments[row].Id;
        again.WrittenNotes = new() { Text = ModelNotes.Read(answer, again, "stand-in model").Text, Model = "stand-in model", Written = Monday, Transcript = MeetingHistory.TranscriptFingerprint(again) };
        return again;
    }

    static string Unfold(string calendar) => calendar.Replace("\r\n ", "");
    static string[] Values(string calendar, string property) =>
        Unfold(calendar).Split("\r\n").Where(line => line.StartsWith(property, StringComparison.Ordinal)).Select(line => line[(line.IndexOf(':') + 1)..]).ToArray();

    public static void VerifyMeetingCalendar()
    {
        var document = Meeting(Answer(Offer, Room, Logs, Translation));
        var items = ActionItems.Of(document);
        Check(items.Count == 4 && items[0] is { Owner: "Ben", Due: "Friday 15:00" } && items[0].Text == "Send the offer, with prices; and the terms\\ back"
            && items[0].Rows.SequenceEqual([document.Segments[0].Id]) && items[1] is { Owner: null, Due: "March 12" }
            && items[3] is { Text: LongItem, Due: null }, "the action items of model-written notes are read with their text, owner, due date and cited rows");

        var calendar = MeetingCalendar.Write(document, new DateTimeOffset(2026, 11, 23, 12, 30, 5, TimeSpan.Zero))!;
        // A damaged file's row at 1e12 s, which no clock shows, cited by the notes.
        var untimed = Meeting(Answer(Offer, Room, Logs, Translation)); untimed.Segments[0].Start = 1e12; untimed.Segments[0].End = 1e12;
        string? untimedCalendar = null; string failure = "";
        try { untimedCalendar = MeetingCalendar.Write(untimed, DateTimeOffset.UtcNow); } catch (Exception ex) { failure = ex.GetType().Name; }
        Check(untimedCalendar is not null && Values(untimedCalendar, "DESCRIPTION:")[0].Contains("Meeting: ") && !Values(untimedCalendar, "DESCRIPTION:")[0].Contains("Transcript rows: "),
            $"an action item that cites a row without a time, as in a damaged file, is exported without that row's time instead of failing ({failure})");
        Check(calendar.StartsWith("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:", StringComparison.Ordinal) && calendar.EndsWith("END:VCALENDAR\r\n", StringComparison.Ordinal)
            && calendar.Replace("\r\n", "").IndexOf('\n') < 0 && calendar.Replace("\r\n", "").IndexOf('\r') < 0, "the calendar is one VCALENDAR with CRLF line ends only");
        Check(Values(calendar, "BEGIN:VTODO").Length == 4 && Values(calendar, "END:VTODO").Length == 4 && Values(calendar, "DTSTAMP:").All(stamp => stamp == "20261123T123005Z"),
            "one VTODO per action item, each with its UTC time stamp");
        var physical = calendar.Split("\r\n")[..^1];
        Check(physical.All(line => Encoding.UTF8.GetByteCount(line) <= 75) && physical.Count(line => line.StartsWith(' ')) >= 2,
            "long content lines are folded to at most 75 octets");
        var strict = new UTF8Encoding(false, true);
        Check(physical.All(line => { try { strict.GetString(Encoding.UTF8.GetBytes(line)); return !line.Contains('�'); } catch (DecoderFallbackException) { return false; } })
            && Values(calendar, "SUMMARY:").Contains(LongItem.Replace(",", "\\,")), "folding never splits a character, and unfolding gives the text back");
        Check(Values(calendar, "SUMMARY:")[0] == "Send the offer\\, with prices\\; and the terms\\\\ back", "commas, semicolons and backslashes in a summary are escaped");
        var description = Values(calendar, "DESCRIPTION:")[0];
        Check(description == "Owner: Ben\\nDue as said: Friday 15:00\\nMeeting: Pricing\\, sync\\; Q4\\, 2026-11-23 10:00\\nTranscript rows: 00:10 Ben\\nCheck the owner and the due date against these rows of the transcript.",
            "the description names the owner, the due date as said, the meeting and the times of the cited rows, with line breaks escaped");
        var dues = Unfold(calendar).Split("\r\n").Where(line => line.StartsWith("DUE", StringComparison.Ordinal)).ToArray();
        Check(dues.SequenceEqual(["DUE:20261127T150000", "DUE;VALUE=DATE:20270312"]),
            $"a weekday with a clock time is a local DATE-TIME, a date alone an all-day DATE, and items without a day carry no DUE ({string.Join(" | ", dues)})");
        var uids = Values(calendar, "UID:");
        Check(uids.Distinct().Count() == 4 && uids.All(uid => uid.StartsWith(document.Id + "-", StringComparison.Ordinal) && uid.EndsWith("@private-flow", StringComparison.Ordinal)),
            "every task has its own UID, which names the meeting, also two that cite the same row");
        Check(Values(MeetingCalendar.Write(document, DateTimeOffset.UtcNow)!, "UID:").SequenceEqual(uids), "exporting the same notes again gives the same UIDs");
        var rewritten = WrittenAgain(document, Answer(Logs, Room, Offer, Translation));
        string[] UidsBySummary(string written) => [.. Values(written, "SUMMARY:").Zip(Values(written, "UID:"), (summary, uid) => summary + " " + uid).Order(StringComparer.Ordinal)];
        Check(UidsBySummary(MeetingCalendar.Write(rewritten, DateTimeOffset.UtcNow)!).SequenceEqual(UidsBySummary(calendar)),
            "notes written again with the items in another order, also two citing the same row, keep each item's UID");
        string UidOf(MeetingDocument meeting, string summary) =>
            UidsBySummary(MeetingCalendar.Write(meeting, DateTimeOffset.UtcNow)!).Single(line => line.StartsWith(summary + " ", StringComparison.Ordinal))[(summary.Length + 1)..];
        const string Reserve = "{\"text\": \"Reserve the room\", \"owner\": null, \"due\": \"March 12\", \"citations\": [\"00:20\"]}";
        var roomAlone = WrittenAgain(document, Answer(Offer, Room, Translation));
        Check(UidOf(roomAlone, "Book the room") == UidOf(document, "Book the room") && UidOf(WrittenAgain(document, Answer(Offer, Reserve, Translation)), "Reserve the room") != UidOf(roomAlone, "Book the room"),
            "an item keeps its UID when another item starts or stops citing its row, and an item with other text citing that row never takes it over");
        var twice = MeetingCalendar.Write(WrittenAgain(document, Answer(Offer, Room, Room, Translation)), DateTimeOffset.UtcNow)!;
        Check(Values(twice, "UID:") is [var offerUid, var roomUid, var secondRoomUid, var translationUid] && roomUid == UidOf(document, "Book the room") && secondRoomUid == roomUid.Replace("@", "-2@")
            && offerUid == uids[0] && translationUid == uids[3], "an item listed twice with the same text and rows gets its own UID the second time, and the other items keep theirs");
        Check(Values(calendar, "STATUS:").All(status => status == "NEEDS-ACTION"), "open items are tasks that need action");
        ActionItems.SetDone(document, items[2], true);
        var withDone = MeetingCalendar.Write(document, DateTimeOffset.UtcNow)!;
        Check(Values(withDone, "STATUS:").SequenceEqual(["NEEDS-ACTION", "NEEDS-ACTION", "COMPLETED", "NEEDS-ACTION"]) && Values(withDone, "UID:").SequenceEqual(uids),
            "an item marked done on the History page is a completed task with the same UID");
        ActionItems.SetDone(document, items[2], false);
        document.Segments[0].Text = "I'll send the offer on Thursday.";
        Check(Values(MeetingCalendar.Write(document, DateTimeOffset.UtcNow)!, "DESCRIPTION:")[0].Contains("The transcript changed after these notes were written", StringComparison.Ordinal),
            "tasks from notes written before the transcript changed say so");

        var ruleBased = new MeetingDocument { Title = "Rules", Started = Monday, Status = "Complete",
            Segments = [new() { Start = 5, End = 8, Speaker = "Ben", Text = "I'll send the report tomorrow." }] };
        var ruleItems = ActionItems.Of(ruleBased);
        Check(ruleItems.Count == 1 && ruleItems[0].Owner == "Ben" && ruleItems[0].Due == "tomorrow" && ruleItems[0].Rows.SequenceEqual([ruleBased.Segments[0].Id])
            && Unfold(MeetingCalendar.Write(ruleBased, DateTimeOffset.UtcNow)!).Contains("\r\nDUE;VALUE=DATE:20261124\r\n", StringComparison.Ordinal),
            "the rule-based notes the meeting shows without model notes give their action items too");
        var twoLines = Meeting("{\"summary\": [], \"decisions\": [], \"openQuestions\": [], \"timesMentioned\": [], \"actionItems\": ["
            + "{\"text\": \"Send the offer\\nwith the prices\", \"owner\": \"Ben\", \"due\": null, \"citations\": [\"00:10\"]}]}");
        var twoLinesCalendar = Unfold(MeetingCalendar.Write(twoLines, DateTimeOffset.UtcNow)!);
        Check(MeetingHistory.Notes(twoLines).Contains("Send the offer\nwith the prices", StringComparison.Ordinal)
            && Values(twoLinesCalendar, "SUMMARY:").SequenceEqual(["Send the offer\\nwith the prices"]) && twoLinesCalendar.Contains("Transcript rows: 00:10 Ben", StringComparison.Ordinal),
            "an action item a model wrote over two lines is one task with both lines and its cited row, as the History page lists it");
        var noActions = new MeetingDocument { Title = "Chat", Started = Monday, Status = "Complete", Segments = [new() { Start = 1, End = 2, Speaker = "You", Text = "Hello everyone." }] };
        Check(MeetingCalendar.Write(noActions, DateTimeOffset.UtcNow) is null, "notes without action items give no calendar, which RFC 5545 would not allow empty");
        Check(MeetingCalendar.Text("a\u0007b\tc\r\nd") == "ab\tc\\nd", "control characters other than tab are left out of a text value");

        var day = DateOnly.FromDateTime(Monday.DateTime);
        foreach (var (due, expected) in new (string, string?)[]
        {
            ("Friday", "2026-11-27"), ("by next Friday", "2026-11-27"), ("Monday", "2026-11-30"), ("tomorrow", "2026-11-24"), ("today", "2026-11-23"),
            ("morgen um 10 Uhr", "2026-11-24 10:00"), ("15:00", "2026-11-23 15:00"), ("4 pm", "2026-11-23 16:00"), ("Thursday 9:30 a.m.", "2026-11-26 09:30"),
            ("12.03.2027", "2027-03-12"), ("March 12", "2027-03-12"), ("12. März", "2027-03-12"), ("el 12 de marzo", "2027-03-12"), ("December 1st", "2026-12-01"),
            ("2026-12-01", "2026-12-01"), ("Friday, March 12", "2027-03-12"), ("viernes que viene", "2026-11-27"), ("25/12/2026", "2026-12-25"), ("bis Freitag", "2026-11-27"),
            ("end of the week", null), ("next week", null), ("Friday or Monday", null), ("Friday, Monday", null), ("Monday, March 12", null), ("31.02.2027", null),
            ("03/04/2027", null), ("after the release", null), ("10:00, 11:00", null), ("", null),
            ("heute Morgen", "2026-11-23"), ("Freitag Morgen", "2026-11-27"), ("Freitagmorgen", "2026-11-27"), ("am Morgen", null), ("para la mañana", null),
            ("el viernes por la mañana", "2026-11-27"), ("mañana por la mañana", "2026-11-24"), ("guten Morgen", null),
            ("el viernes a las 3:00 de la tarde", "2026-11-27 15:00"), ("el viernes a las 9:30 de la noche", "2026-11-27 21:30"), ("mañana a las 9:00 de la mañana", "2026-11-24 09:00"),
            ("el viernes a las 15:00 de la tarde", "2026-11-27 15:00"), ("el viernes a las 15:00 de la mañana", "2026-11-27"), ("el viernes a las 12:00 de la noche", "2026-11-27"),
            ("Freitag um 3 Uhr nachmittags", "2026-11-27 15:00"), ("morgen um 8 Uhr abends", "2026-11-24 20:00"), ("Freitag am Nachmittag um 4 Uhr", "2026-11-27 16:00"),
            ("Freitagabend um 7:30", "2026-11-27 19:30"), ("Freitag um 21 Uhr nachmittags", "2026-11-27"), ("morgen um 15 Uhr", "2026-11-24 15:00"),
            ("Friday at 3:00 in the afternoon", "2026-11-27 15:00"), ("tomorrow at 8:00 in the evening", "2026-11-24 20:00"), ("tonight at 8:00", "2026-11-23 20:00"),
            ("Friday morning at 10:00", "2026-11-27 10:00"), ("Friday at 3 p.m. in the morning", "2026-11-27"), ("Friday afternoon at 03:00", "2026-11-27"),
            ("Friday morning, 4 pm in the afternoon", "2026-11-27"),
            ("٢٠٢٦-١٢-٠١", null), ("１２.０３.２０２７", null), ("Friday １５:００", null), ("March １２", null),
        })
        {
            var resolved = MeetingCalendar.ResolveDue(due, day);
            var text = resolved is null ? null : resolved.Date.ToString("yyyy-MM-dd") + (resolved.Time is { } time ? time.ToString(" HH:mm") : "");
            Check(text == expected, $"the due date “{due}” of a Monday meeting resolves to {expected ?? "no day"} (got {text ?? "no day"})");
        }
    }

    public static void VerifyNotesFolder()
    {
        Check(NotesFolder.SafeFileName("2026-11-23 Review: API/v2? <draft> \"final\" a|b*c\\d.") == "2026-11-23 Review API v2 draft final a b c d", "characters Windows refuses in file names are replaced");
        Check(NotesFolder.SafeFileName("CON") == "CON_" && NotesFolder.SafeFileName("lpt1.md") == "lpt1.md_" && NotesFolder.SafeFileName("2026-11-23 CON") == "2026-11-23 CON", "device names get a suffix");
        Check(NotesFolder.SafeFileName("Plan\u202Egpj.exe\u0001  ...  ") == "Plan gpj.exe" && NotesFolder.SafeFileName(" . ") == MeetingVocabulary.DefaultTitle,
            "format and control characters, trailing dots and spaces go, and an empty name becomes the default title");
        var shortened = NotesFolder.SafeFileName("2026-11-23 " + new string('a', 108) + "🔧🔧");
        Check(shortened.Length == 119 && shortened.EndsWith('a'), $"a long name is shortened without splitting a character ({shortened.Length})");

        var temporary = Path.Combine(Path.GetTempPath(), "PrivateFlow-notes-folder-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(temporary, "data"); var vault = Path.Combine(temporary, "Vault"); var elsewhere = Path.Combine(temporary, "elsewhere");
        try
        {
            Directory.CreateDirectory(data); Directory.CreateDirectory(vault); Directory.CreateDirectory(elsewhere);
            Check(NotesFolder.Refusal(vault, data) is null, "an existing folder outside the data folder is accepted");
            Check(NotesFolder.Refusal(Path.Combine(vault, "missing"), data) is { } missing && missing.Contains("does not exist") && !Directory.Exists(Path.Combine(vault, "missing")),
                "a missing folder is refused and not created");
            Directory.CreateDirectory(Path.Combine(data, "meetings"));
            Check(NotesFolder.Refusal(Path.Combine(data, "meetings"), data)?.Contains("inside Private Flow's own data folder") == true
                && NotesFolder.Refusal(data + Path.DirectorySeparatorChar, data) is not null,
                "the data folder and folders inside it are refused");
            Check(NotesFolder.Refusal("Vault", data) is not null && NotesFolder.Refusal("", data) is not null, "a relative or empty folder is refused");
            Check(NotesFolder.Refusal(@"\\?\" + Path.Combine(data, "meetings"), data) is not null && NotesFolder.Refusal(@"\\.\" + Path.Combine(data, "meetings"), data) is not null,
                "a device path such as \\\\?\\ that names a folder in another way is refused");
            var missingDrive = Enumerable.Range('D', 23).Select(letter => $"{(char)letter}:\\").FirstOrDefault(root => !Directory.Exists(root)) ?? @"\\";
            Check(NotesFolder.Refusal(Path.Combine(vault, "a\0b"), data) is not null && NotesFolder.Refusal(missingDrive, data) is not null && NotesFolder.Refusal(@"\\", data) is not null
                && NotesFolder.Refusal(Path.GetPathRoot(vault)!, data) is null, $"a path with a null character and a drive or share that does not exist ({missingDrive}) are refused, an existing drive is accepted");
            var linked = Path.Combine(temporary, "linked");
            if (OperatingSystem.IsWindows())
            {
                using var junction = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{linked}\" \"{elsewhere}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
                junction.WaitForExit();
            }
            else Directory.CreateSymbolicLink(linked, elsewhere);
            Directory.CreateDirectory(Path.Combine(elsewhere, "inner"));
            Check(NotesFolder.Refusal(linked, data)?.Contains("is a link") == true && NotesFolder.Refusal(Path.Combine(linked, "inner"), data)?.Contains("is a link") == true,
                "a folder that is a link, or is reached through one, is refused");

            var meeting = new MeetingDocument { Title = "Weekly: sync", Started = Monday, Status = "Complete", Segments = [new() { Start = 5, End = 8, Speaker = "Ben", Text = "I'll send the report tomorrow." }] };
            var users = Path.Combine(vault, "2026-11-23 Weekly sync.md");
            File.WriteAllText(users, "My own note");
            var (first, firstWritten) = NotesFolder.Write(meeting, vault, data);
            Check(firstWritten && Path.GetFileName(first) == "2026-11-23 Weekly sync (2).md" && File.ReadAllText(users) == "My own note", "a file of the user with the meeting's name is left alone");
            Check(File.ReadAllText(first) == NotesFolder.Content(meeting) && NotesFolder.Content(meeting).EndsWith(MeetingHistory.ExportedNotes(meeting) + "\n", StringComparison.Ordinal)
                && NotesFolder.BelongsTo(first, meeting.Id), "the file holds the notes as the Notes export writes them, below a header naming the meeting");
            meeting.Segments[0].Text = "I'll send the report on Friday.";
            Check(NotesFolder.Write(meeting, vault, data) == (first, true) && File.ReadAllText(first).Contains("on Friday", StringComparison.Ordinal),
                "a later update replaces the meeting's own file while it is as Private Flow wrote it");
            var other = new MeetingDocument { Title = "Weekly: sync", Started = Monday, Status = "Complete", Segments = [new() { Start = 5, End = 8, Speaker = "Anna", Text = "I'll book the room." }] };
            var (third, _) = NotesFolder.Write(other, vault, data);
            Check(Path.GetFileName(third) == "2026-11-23 Weekly sync (3).md" && File.ReadAllText(first).Contains("on Friday", StringComparison.Ordinal) && File.ReadAllText(users) == "My own note",
                "another meeting with the same date and title gets its own file and never replaces the first meeting's");
            Check(Directory.EnumerateFiles(vault).Count() == 3 && !Directory.EnumerateFiles(vault, "*.partial").Any(), "nothing else is left in the folder");
            File.Delete(users);
            Check(NotesFolder.Write(other, vault, data) == (third, true) && Directory.EnumerateFiles(vault).Count() == 2,
                "the meeting's own file is found under a later number when an earlier name is free again, so no second copy is written");
            File.AppendAllText(first, "\nMy own line in Obsidian.\n");
            var editedByUser = File.ReadAllText(first);
            meeting.Segments[0].Text = "I'll send the report on Monday.";
            File.WriteAllText(third, File.ReadAllText(third).Replace("\n---\n\n", "\ntags: meeting\n---\n\n", StringComparison.Ordinal));
            var propertyAdded = File.ReadAllText(third);
            Check(NotesFolder.Write(meeting, vault, data) == (first, false) && File.ReadAllText(first) == editedByUser && NotesFolder.Write(other, vault, data) == (third, false)
                && File.ReadAllText(third) == propertyAdded && Directory.EnumerateFiles(vault).Count() == 2,
                "the meeting's own file changed since Private Flow wrote it, in its notes or its header, is left as it is and no other file is written");
            Check(!Directory.EnumerateFileSystemEntries(elsewhere).Any(entry => entry.EndsWith(".md", StringComparison.Ordinal)), "nothing is written through a link");
            string? refused = null;
            try { NotesFolder.Write(meeting, Path.Combine(vault, "gone"), data); } catch (InvalidOperationException error) { refused = error.Message; }
            Check(refused?.Contains("does not exist") == true && !Directory.Exists(Path.Combine(vault, "gone")), "writing to a missing folder refuses with the reason and creates nothing");

            // A renamed meeting's file moves; nothing in the folder is deleted (NotesFolderRenameChecks holds the rule's other cases).
            var renames = Directory.CreateDirectory(Path.Combine(temporary, "Renames")).FullName;
            MeetingDocument Renamable(string title) => new() { Title = title, Started = Monday, Status = "Complete", Segments = [new() { Start = 5, End = 8, Speaker = "Ben", Text = "I'll send the report tomorrow." }] };
            var numbered = Renamable("Weekly (2)");
            var numberedFile = NotesFolder.Write(numbered, renames, data).File;
            numbered.Title = "Weekly";
            var plainName = Path.Combine(renames, "2026-11-23 Weekly.md");
            Check(Path.GetFileName(numberedFile) == "2026-11-23 Weekly (2).md" && NotesFolder.Rename(numbered, "Weekly (2)", renames, data) == (plainName, true) && !File.Exists(numberedFile)
                && File.ReadAllText(plainName) == NotesFolder.Content(numbered) && Directory.GetFileSystemEntries(renames).Length == 1,
                "a meeting renamed from “Weekly (2)” to “Weekly” takes the free name of the new title, although its old name is also the second name of that title");
            var second = Renamable("Weekly (2)");
            var secondFile = NotesFolder.Write(second, renames, data).File;
            second.Title = "Weekly";
            Check(Path.GetFileName(secondFile) == "2026-11-23 Weekly (2).md" && NotesFolder.Rename(second, "Weekly (2)", renames, data) == (secondFile, true)
                && File.ReadAllText(secondFile) == NotesFolder.Content(second) && File.ReadAllText(plainName) == NotesFolder.Content(numbered) && Directory.GetFileSystemEntries(renames).Length == 2,
                "with “Weekly.md” another meeting's, the file that already has the second name of the new title keeps it and takes the new notes");
            var held = Renamable("Held open");
            var heldFile = NotesFolder.Write(held, renames, data).File;
            var heldContent = File.ReadAllText(heldFile);
            held.Title = "Released";
            if (OperatingSystem.IsWindows())
            {
                var moved = true;
                using (new FileStream(heldFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                    try { NotesFolder.Rename(held, "Held open", renames, data); } catch (IOException) { moved = false; }
                Check(!moved && File.ReadAllText(heldFile) == heldContent && Directory.GetFileSystemEntries(renames).Length == 3,
                    "a file another program holds open cannot be moved: the rename fails with the reason and the folder stays as it was");
            }
            var releasedName = Path.Combine(renames, "2026-11-23 Released.md");
            Check(NotesFolder.Rename(held, "Held open", renames, data) == (releasedName, true) && !File.Exists(heldFile) && File.ReadAllText(releasedName) == NotesFolder.Content(held)
                && Directory.GetFileSystemEntries(renames).Length == 3 && !Directory.EnumerateFiles(renames, "*.partial").Any(),
                "once released, the same rename moves the file and writes the notes under the new title");
            held.Title = "RELEASED";
            Check(NotesFolder.Rename(held, "Released", renames, data) is { Written: true } capitals && File.ReadAllText(capitals.File) == NotesFolder.Content(held)
                && Directory.GetFileSystemEntries(renames).Length == 3,
                "a title that differs only in capitals leaves one file with the new notes");
        }
        finally
        {
            var link = Path.Combine(temporary, "linked");
            if (Directory.Exists(link)) Directory.Delete(link);
            Directory.Delete(temporary, true);
        }
    }
}
