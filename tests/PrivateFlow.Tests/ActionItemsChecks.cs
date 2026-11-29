using System.Text.Json.Nodes;
using PrivateFlow.Core;
using static Harness;

static class ActionItemsChecks
{
    static MeetingDocument Meeting(string title, DateTime started, params (string Speaker, string Text)[] spoken) => new()
    {
        Title = title, Status = "Complete", Started = new DateTimeOffset(DateTime.SpecifyKind(started, DateTimeKind.Local)), Ended = new DateTimeOffset(DateTime.SpecifyKind(started.AddMinutes(20), DateTimeKind.Local)),
        Vocabulary = "Priya, Ben", Segments = [.. spoken.Select((row, index) => new MeetingSegment { Start = 10 * index, End = 10 * index + 6, Speaker = row.Speaker, Channel = "mic", Text = row.Text })]
    };
    // Notes a model wrote for the meeting from the given answer, stored as the History page stores them.
    static void WriteNotes(MeetingDocument document, string answer) =>
        document.WrittenNotes = new() { Text = ModelNotes.Read(answer, document, "test-model through the API").Text, Model = "test-model through the API", Written = DateTimeOffset.UtcNow, Transcript = MeetingHistory.TranscriptFingerprint(document) };
    static string Listed(IEnumerable<ActionItem> items) => string.Join(" | ", items.Select(item => $"{item.MeetingTitle}: {item.Text} · {item.Owner} · {item.Due} · {item.DueDay:yyyy-MM-dd} · {(item.Done ? "done" : "open")}"));

    public static void VerifyActionItems()
    {
        var root = Path.Combine(Path.GetTempPath(), "PrivateFlow-actions-" + Guid.NewGuid().ToString("N"));
        try
        {
            var archive = new MeetingArchive(root);
            var launch = Meeting("Launch sync", new DateTime(2026, 11, 16, 10, 0, 0),
                ("Ana", "Priya, can you update the pricing page before Friday?"), ("Priya", "Sure, I'll do it by Friday."),
                ("Ben", "I'll send the release notes tomorrow."), ("Ana", "Someone has to check the German translation."));
            var supplier = Meeting("Supplier call", new DateTime(2026, 11, 18, 9, 0, 0),
                ("You", "I'll send the signed contract on Friday."), ("Remote speaker", "We also need the spare parts list by Monday."));
            var weekly = Meeting("Weekly sync", new DateTime(2026, 11, 19, 15, 0, 0), ("You", "Nothing new this week."));
            foreach (var document in new[] { launch, supplier, weekly }) archive.Save(document);

            // Rule-based notes: text, owner, due date with its day, the cited rows and the first citation as the Notes tab shows it.
            var launchItems = ActionItems.Of(launch);
            var (pricing, release) = (launchItems.ElementAtOrDefault(0)!, launchItems.ElementAtOrDefault(1)!);
            Check(launchItems.Count == 3 && pricing is { Owner: "Priya", Due: "Friday", Citation: "[00:00 · Ana]" } && pricing.Text.Contains("update the pricing page") && pricing.DueDay == new DateOnly(2026, 11, 20)
                && pricing.Rows.SequenceEqual([launch.Segments[0].Id, launch.Segments[1].Id])
                && release is { Owner: "Ben", Due: "tomorrow", Text: "I'll send the release notes tomorrow." } && release.DueDay == new DateOnly(2026, 11, 17) && release.Rows.SequenceEqual([launch.Segments[2].Id])
                && launchItems[2] is { Owner: null, Due: null, DueDay: null, Text: "Someone has to check the German translation." },
                $"the action items of rule-based notes carry text, owner, the due date as said with its day, the cited rows and the first citation ({Listed(launchItems)})");
            Check(ActionItems.Of(weekly).Count == 0 && ActionItems.Of(new MeetingDocument()).Count == 0, "notes without action items, and a meeting without a transcript, list none");

            // Model-written notes are the notes the meeting shows and the Markdown export writes, so they replace the rule-based items.
            const string FirstAnswer = """
                {"summary": ["The supplier call."], "decisions": [], "actionItems": [{"text": "Send the signed contract.", "owner": "You", "due": "2026-11-20", "citations": ["00:00"]},
                 {"text": "Collect the spare parts list.", "owner": null, "due": null, "citations": ["00:10"]}], "openQuestions": [], "timesMentioned": []}
                """;
            var ruleSupplierItems = ActionItems.Of(supplier);
            ActionItems.SetDone(supplier, ruleSupplierItems[0], true); archive.Save(supplier);
            WriteNotes(supplier, FirstAnswer); archive.Save(supplier);
            var supplierItems = ActionItems.Of(supplier);
            var contract = supplierItems.ElementAtOrDefault(0)!;
            Check(ruleSupplierItems.Count == 1 && supplierItems.Count == 2 && contract is { Text: "Send the signed contract.", Owner: "You", Due: "2026-11-20" } && contract.DueDay == new DateOnly(2026, 11, 20)
                && contract.Rows.SequenceEqual([supplier.Segments[0].Id]) && supplierItems[1] is { Text: "Collect the spare parts list.", Owner: null, Due: null }
                && supplierItems.All(item => MeetingHistory.ExportedNotes(supplier).Contains(item.Text)) && !ActionItems.IsDone(supplier, contract),
                $"with notes a model wrote, the meeting lists their action items, the ones the Markdown export writes, and a mark set on a rule-based item does not carry over to them ({Listed(supplierItems)})");

            // A model may write blank lines and lines that start with "- " inside a point: the point goes on until its citations, and the
            // points after it are still read.
            var planning = Meeting("Planning", new DateTime(2026, 11, 16, 14, 0, 0), ("You", "I'll book the room by Friday."), ("Ben", "I'll order the cake."), ("Ana", "Fine."));
            WriteNotes(planning, """
                {"summary": [], "decisions": [], "actionItems": [{"text": "Book the room.\n\n- The big one, with a projector.", "owner": "You\n\nor Ana", "due": "Friday", "citations": ["00:00"]},
                 {"text": "Order the cake.", "owner": "Ben", "due": null, "citations": ["00:10"]}], "openQuestions": [], "timesMentioned": []}
                """);
            var planned = ActionItems.Of(planning);
            Check(planned.Count == 2 && planned[0] is { Text: "Book the room.\n\n- The big one, with a projector.", Owner: "You\n\nor Ana", Due: "Friday", Citation: "[00:00 · You]" }
                && planned[0].Rows.SequenceEqual([planning.Segments[0].Id]) && planned[1] is { Text: "Order the cake.", Owner: "Ben", Citation: "[00:10 · Ben]" } && planned[1].Rows.SequenceEqual([planning.Segments[1].Id]),
                $"a model-written action with blank lines inside keeps its citation and the actions after it ({Listed(planned)})");
            // The model's due date stays only where a cited row names it, so an open action whose row names no day is listed without one.
            var unnamed = Meeting("Room booking", new DateTime(2026, 11, 16, 9, 0, 0), ("You", "I'll book the room."));
            WriteNotes(unnamed, """{"summary": [], "decisions": [], "actionItems": [{"text": "Book the room.", "owner": "You", "due": "Friday", "citations": ["00:00"]}], "openQuestions": [], "timesMentioned": []}""");
            var unnamedItems = ActionItems.Across([unnamed], true);
            Check(unnamedItems is [{ Text: "Book the room.", Owner: "You", Due: null, DueDay: null, Done: false }],
                $"an open action whose cited row names no day is listed without the model's due date ({Listed(unnamedItems)})");
            // A due date in digits other than ASCII ones names no day, so no cited row supports it, and the items are still read.
            WriteNotes(planning, """
                {"summary": [], "decisions": [], "actionItems": [{"text": "Order the cake.", "owner": "Ben", "due": "２０２６-１１-２０", "citations": ["00:10"]}], "openQuestions": [], "timesMentioned": []}
                """);
            var fullWidth = ActionItems.Of(planning);
            Check(fullWidth is [{ Text: "Order the cake.", Due: null, DueDay: null }], $"a model's due date in full-width digits names no day and is left out, and the item is still listed ({Listed(fullWidth)})");
            // Brackets in the title, which every citation repeats: each point still ends at its citations and keeps its rows, and the
            // sections after the action items stay out of it.
            var draft = Meeting("[Draft] Design review", new DateTime(2026, 11, 16, 11, 0, 0), ("You", "I'll book the room by Friday."), ("Ben", "I'll order the cake."), ("Ana", "When do we start? At 10:30?"));
            const string DraftAnswer = """
                {"summary": [], "decisions": [], "actionItems": [{"text": "Book the room.", "owner": "You", "due": "Friday", "citations": ["00:00"]},
                 {"text": "Order the cake.", "owner": "Ben", "due": null, "citations": ["00:10"]}], "openQuestions": [{"text": "When do we start?", "citations": ["00:20"]}],
                 "timesMentioned": [{"time": "10:30", "text": "Start.", "citations": ["00:20"]}]}
                """;
            WriteNotes(draft, DraftAnswer);
            var sprint = Meeting("Sprint [12]", new DateTime(2026, 11, 16, 12, 0, 0), ("Ana", "Ben, can you fix the login bug by Friday?"), ("Ben", "Sure, I'll do it by Friday."), ("Ana", "Who reviews it? We meet at 10:30."));
            var (drafted, sprinted) = (ActionItems.Of(draft), ActionItems.Of(sprint));
            Check(drafted.Count == 2 && drafted[0] is { Text: "Book the room.", Owner: "You", Due: "Friday", Citation: "[00:00 · You]" } && drafted[0].Rows.SequenceEqual([draft.Segments[0].Id])
                && drafted[1] is { Text: "Order the cake.", Owner: "Ben", Due: null, Citation: "[00:10 · Ben]" } && drafted[1].Rows.SequenceEqual([draft.Segments[1].Id])
                && sprinted is [{ Owner: "Ben", Due: "Friday", Citation: "[00:00 · Ana]" } fix] && fix.Text.Contains("fix the login bug") && !fix.Text.Contains("10:30")
                && fix.Rows.SequenceEqual([sprint.Segments[0].Id, sprint.Segments[1].Id]),
                $"in a meeting titled with brackets each action ends at its citations, keeps its rows and leaves out the sections after it ({Listed(drafted)} | {Listed(sprinted)})");
            // A bracket without its pair keeps a citation from leading to its row, but not from ending its point.
            draft.Title = "Draft] Design review"; WriteNotes(draft, DraftAnswer);
            var unpaired = ActionItems.Of(draft);
            Check(unpaired.Count == 2 && !Listed(unpaired).Contains("Open questions") && !Listed(unpaired).Contains("Times mentioned"),
                $"in a meeting titled with an unpaired bracket each action still ends at its citations ({Listed(unpaired)})");

            // Every kept meeting together, read back from the files: those with a due day first, the soonest first, then by meeting date.
            var all = ActionItems.Across(archive.List(), false);
            Check(Listed(all) == "Launch sync: I'll send the release notes tomorrow. · Ben · tomorrow · 2026-11-17 · open"
                + $" | Launch sync: {pricing.Text} · Priya · Friday · 2026-11-20 · open"
                + " | Supplier call: Send the signed contract. · You · 2026-11-20 · 2026-11-20 · open"
                + " | Launch sync: Someone has to check the German translation. ·  ·  ·  · open"
                + " | Supplier call: Collect the spare parts list. ·  ·  ·  · open",
                $"the action items of every meeting are listed together, by due day and then by meeting date, items without a due day last ({Listed(all)})");

            // Done marks: stored in the meeting's own file, left out by the open filter, open again when unmarked.
            var stored = archive.Load(launch.Id); ActionItems.SetDone(stored, release, true); ActionItems.SetDone(stored, release, true); archive.Save(stored);
            var raw = JsonNode.Parse(File.ReadAllText(Path.Combine(archive.DirectoryFor(launch.Id), "meeting.json")))!["DoneActionItems"]!.AsArray();
            var open = ActionItems.Across(archive.List(), true);
            Check(raw.Count == 1 && raw[0]!["Text"]!.GetValue<string>() == release.Text && raw[0]!["Rows"]!.AsArray().Select(row => row!.GetValue<string>()).SequenceEqual(release.Rows)
                && open.Count == 4 && !open.Any(item => item.Text == release.Text) && ActionItems.Across(archive.List(), false).Single(item => item.Text == release.Text).Done,
                "a done mark is stored once in its meeting's meeting.json with the cited rows and the text, the open filter leaves the item out and All shows it as done");
            // The rule-based notes are built again from a longer transcript, and from the file after a restart: the same item keeps its mark.
            stored.Segments.Add(new() { Start = 40, End = 46, Speaker = "Ana", Channel = "mic", Text = "And Ben, please book the room for Thursday." });
            stored.Segments.Add(new() { Start = 50, End = 56, Speaker = "Ben", Channel = "mic", Text = "Sure." }); archive.Save(stored);
            var rebuilt = ActionItems.Across([archive.Load(launch.Id)], false);
            Check(rebuilt.Count == 4 && rebuilt.Single(item => item.Text == release.Text).Done && rebuilt.Where(item => item.Text != release.Text).All(item => !item.Done),
                $"after the transcript grows and the rule-based notes are built again, the same item keeps its done mark and the new one is open ({Listed(rebuilt)})");
            // Notes a model writes again: the same item, with another owner, another due date and in another place, keeps its mark; a reworded
            // item and one that cites other rows are other items.
            stored = archive.Load(supplier.Id); ActionItems.SetDone(stored, contract, true); archive.Save(stored);
            WriteNotes(stored, """
                {"summary": [], "decisions": [], "actionItems": [{"text": "Collect the spare parts list.", "owner": "Ben", "due": "Monday", "citations": ["00:10"]},
                 {"text": "send the  signed contract.", "owner": "Ben", "due": "Friday", "citations": ["00:00"]}], "openQuestions": [], "timesMentioned": []}
                """);
            archive.Save(stored);
            var rewritten = ActionItems.Across([archive.Load(supplier.Id)], false);
            WriteNotes(stored, """
                {"summary": [], "decisions": [], "actionItems": [{"text": "Send the contract.", "owner": "You", "due": null, "citations": ["00:00"]},
                 {"text": "Send the signed contract.", "owner": "You", "due": null, "citations": ["00:10"]}], "openQuestions": [], "timesMentioned": []}
                """);
            var reworded = ActionItems.Across([stored], false);
            Check(rewritten.Count == 2 && rewritten.Single(item => item.Owner == "Ben" && item.Due == "Friday").Done && !rewritten.Single(item => item.Due == "Monday").Done
                && reworded.Count == 2 && reworded.All(item => !item.Done),
                $"when a model writes the notes again, an item with the same text and cited rows keeps its mark whatever its owner, due date or place, and a reworded item or one citing other rows is open ({Listed(rewritten)}; {Listed(reworded)})");
            // Back to rule-based notes: the marks set on them hold again.
            stored.WrittenNotes = null;
            Check(ActionItems.Across([stored], false).Single().Done, "back to the rule-based notes, the mark set on their item before shows again");
            // Unmarked, the item is open; the marks of other items stay.
            stored = archive.Load(launch.Id); ActionItems.SetDone(stored, release, false); archive.Save(stored);
            Check(!ActionItems.IsDone(archive.Load(launch.Id), release) && archive.Load(launch.Id).DoneActionItems.Count == 0 && archive.Load(supplier.Id).DoneActionItems.Count == 2,
                "a mark removed leaves the item open and the marks of other meetings as they were");

            // Old and damaged files: without the field, with null, with damaged marks; a damaged meeting file hides only that meeting.
            var file = Path.Combine(archive.DirectoryFor(launch.Id), "meeting.json");
            var node = JsonNode.Parse(File.ReadAllText(file))!.AsObject(); node.Remove("DoneActionItems"); File.WriteAllText(file, node.ToJsonString());
            var older = archive.Load(launch.Id);
            node["DoneActionItems"] = null; File.WriteAllText(file, node.ToJsonString());
            var nulled = archive.Load(launch.Id);
            node["DoneActionItems"] = JsonNode.Parse($$"""[null, {"Rows": null, "Text": "x"}, {"Rows": ["{{release.Rows[0]}}"], "Text": null}, {"Rows": [null], "Text": "y"}, {"Rows": ["{{release.Rows[0]}}"], "Text": "{{release.Text}}"}]""");
            File.WriteAllText(file, node.ToJsonString());
            var damagedMarks = archive.Load(launch.Id);
            // Marks of another JSON type: the list an object, a mark's rows a string or its text a number. They cost the marks, not the meeting.
            node["DoneActionItems"] = JsonNode.Parse("""{"Rows": [], "Text": "x"}"""); File.WriteAllText(file, node.ToJsonString());
            var objectMarks = archive.List().SingleOrDefault(document => document.Id == launch.Id);
            node["DoneActionItems"] = JsonNode.Parse($$"""[{"Rows": "{{release.Rows[0]}}", "Text": "x"}, {"Rows": [7], "Text": "y"}, {"Rows": ["{{release.Rows[0]}}"], "Text": 5}, 3, {"Rows": ["{{release.Rows[0]}}"], "Text": "{{release.Text}}"}]""");
            File.WriteAllText(file, node.ToJsonString());
            var mistypedMarks = archive.List().SingleOrDefault(document => document.Id == launch.Id);
            Check(objectMarks is { DoneActionItems.Count: 0 } && objectMarks.Segments.Count == launch.Segments.Count + 2
                && mistypedMarks is { DoneActionItems.Count: 1 } && ActionItems.IsDone(mistypedMarks, release),
                "done marks of another JSON type are dropped and valid ones kept, and History still lists the meeting with its transcript");
            var broken = new MeetingDocument { Title = "Broken" }; archive.Save(broken);
            File.WriteAllText(Path.Combine(archive.DirectoryFor(broken.Id), "meeting.json"), "{\"Id\":\"" + broken.Id + "\",\"Segments\":[nul");
            var listed = ActionItems.Across(archive.List(), false);
            Check(older.DoneActionItems.Count == 0 && nulled.DoneActionItems.Count == 0 && damagedMarks.DoneActionItems.Count == 1 && ActionItems.IsDone(damagedMarks, release)
                && listed.Count == 6 && listed.All(item => item.MeetingTitle != "Broken") && listed.Single(item => item.Text == release.Text).Done,
                $"a meeting file without done marks or with null loads with none, damaged marks are dropped and valid ones kept, and a damaged meeting file leaves the items of the others listed ({Listed(listed)})");
            // Deleting a meeting deletes its items with it.
            archive.Delete(launch.Id);
            Check(ActionItems.Across(archive.List(), false).All(item => item.MeetingId != launch.Id) && ActionItems.Across(archive.List(), false).Count == 2, "a deleted meeting's action items are gone with it");

            // The key the History page keeps the items under: the same after a save and a load, another after a change to what the notes read.
            var keyed = archive.Load(supplier.Id); var key = ActionItems.SourceKey(keyed);
            var renamed = archive.Load(supplier.Id); renamed.Title = "Supplier call 2";
            var edited = archive.Load(supplier.Id); edited.Segments[1].Text += " Today.";
            var unwritten = archive.Load(supplier.Id); unwritten.WrittenNotes = null;
            var marked = archive.Load(supplier.Id); marked.DoneActionItems.Clear();
            archive.Save(keyed);
            Check(key == ActionItems.SourceKey(archive.Load(supplier.Id)) && key != ActionItems.SourceKey(renamed) && key != ActionItems.SourceKey(edited)
                && key != ActionItems.SourceKey(unwritten) && key == ActionItems.SourceKey(marked),
                "the key of a meeting's items survives a save and a load and changes with the title, a row or the written notes, not with the done marks");

            // The History page's cache: the items of a meeting read again are not listed meanwhile, and a read that a newer one replaced keeps
            // nothing even when it ends last.
            var cache = new ActionItemsCache();
            var cached = archive.Load(supplier.Id);
            var (firstRead, firstChanged) = cache.Begin([cached]); var keptFirst = cache.Keep(firstRead, ActionItemsCache.Read(firstChanged));
            var written = Listed(cache.Of(cached));
            cached.WrittenNotes = null;
            var (staleRead, staleChanged) = cache.Begin([cached]);
            var listedWhileRead = cache.Of(cached).Count;
            var stale = ActionItemsCache.Read(staleChanged);
            cached.Title = "Supplier call 3";
            var (newerRead, newerChanged) = cache.Begin([cached]);
            var keptNewer = cache.Keep(newerRead, ActionItemsCache.Read(newerChanged)); var keptStale = cache.Keep(staleRead, stale);
            var (_, againChanged) = cache.Begin([cached]);
            Check(keptFirst && written.Length > 0 && written == Listed(ActionItems.Of(archive.Load(supplier.Id))) && staleChanged.Length == 1 && listedWhileRead == 0
                && newerChanged.Length == 1 && keptNewer && !keptStale && cache.Of(cached).Count > 0 && cache.Of(cached).All(item => item.MeetingTitle == "Supplier call 3")
                && Listed(cache.Of(cached)) == Listed(ActionItems.Of(cached)) && againChanged.Length == 0,
                $"the cache lists no items of a meeting while they are read again and keeps only the newest read, also when an older one ends last ({Listed(cache.Of(cached))})");
            // A meeting whose notes cannot be read gives its reason; the others are kept, and it is read again next time.
            var failing = new ActionItemsCache();
            var (failingRead, failingChanged) = failing.Begin([archive.Load(supplier.Id), archive.Load(weekly.Id)]);
            var found = ActionItemsCache.Read(failingChanged, document => document.Id == weekly.Id ? throw new FormatException("Not a number.") : ActionItems.Of(document));
            var keptFound = failing.Keep(failingRead, found);
            var (_, retried) = failing.Begin([archive.Load(supplier.Id), archive.Load(weekly.Id)]);
            Check(keptFound && found.Single(meeting => meeting.MeetingId == weekly.Id) is { Items: null, Failure: "Not a number." } && found.Single(meeting => meeting.MeetingId == supplier.Id).Failure is null
                && failing.Of(supplier).Count == 2 && retried.Select(meeting => meeting.Document.Id).SequenceEqual([weekly.Id]),
                "a meeting whose notes fail to read gives the reason instead of stopping the read, the other meetings' items are kept, and it is read again next time");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    public static void VerifyDueDays()
    {
        var monday = new DateOnly(2026, 11, 16);
        var cases = new (string Due, DateOnly Meeting, DateOnly? Day)[]
        {
            ("Friday", monday, new(2026, 11, 20)), ("Monday", monday, new(2026, 11, 23)), ("Wed", monday, new(2026, 11, 18)), ("Monday, Monday noon", monday, new(2026, 11, 23)),
            ("Tuesday, Thursday", monday, new(2026, 11, 17)), ("Freitagabend", monday, new(2026, 11, 20)), ("Donnerstag", monday, new(2026, 11, 19)), ("viernes", monday, new(2026, 11, 20)),
            ("miércoles", monday, new(2026, 11, 18)), ("Friday", new(2026, 11, 20), new(2026, 11, 27)),
            ("today", monday, monday), ("end of the day", monday, monday), ("heute", monday, monday), ("hoy", monday, monday), ("esta mañana", monday, monday),
            ("4 pm", monday, monday), ("12:30", monday, monday), ("16 Uhr", monday, monday),
            ("tomorrow", monday, new(2026, 11, 17)), ("tomorrow morning", monday, new(2026, 11, 17)), ("morgen", monday, new(2026, 11, 17)), ("mañana", monday, new(2026, 11, 17)),
            ("day after tomorrow", monday, new(2026, 11, 18)), ("übermorgen", monday, new(2026, 11, 18)), ("pasado mañana", monday, new(2026, 11, 18)),
            ("this week", monday, new(2026, 11, 20)), ("end of the week", monday, new(2026, 11, 20)), ("Ende der Woche", monday, new(2026, 11, 20)), ("esta semana", monday, new(2026, 11, 20)),
            ("this week", new(2026, 11, 21), new(2026, 11, 21)),
            ("next week", monday, new(2026, 11, 27)), ("nächste Woche", monday, new(2026, 11, 27)), ("la semana que viene", monday, new(2026, 11, 27)),
            ("Tuesday next week", monday, new(2026, 11, 24)), ("nächste Woche Dienstag", monday, new(2026, 11, 24)),
            ("end of the month", monday, new(2026, 11, 30)), ("Ende des Monats", monday, new(2026, 11, 30)), ("fin de mes", monday, new(2026, 11, 30)), ("next month", monday, new(2026, 12, 31)),
            ("December 3", monday, new(2026, 12, 3)), ("3. Dezember", monday, new(2026, 12, 3)), ("3 de diciembre", monday, new(2026, 12, 3)), ("the 3rd of December", monday, new(2026, 12, 3)),
            ("November 10", monday, new(2026, 11, 10)), ("March 12", monday, new(2027, 3, 12)), ("12. März", monday, new(2027, 3, 12)),
            ("2026-11-25", monday, new(2026, 11, 25)), ("25.11.2026", monday, new(2026, 11, 25)), ("25/11/26", monday, new(2026, 11, 25)), ("3/25/2026", monday, new(2026, 3, 25)),
            ("early January", monday, new(2027, 1, 1)), ("mid-December", monday, new(2026, 12, 15)), ("end of February", monday, new(2027, 2, 28)), ("Anfang Dezember", monday, new(2026, 12, 1)),
            ("Ende Februar", new(2027, 11, 16), new(2028, 2, 29)), ("finales de enero", monday, new(2027, 1, 31)),
            ("December 3, 2027", monday, new(2027, 12, 3)), ("Dec 3rd 2027", monday, new(2027, 12, 3)), ("3. Dezember 2027", monday, new(2027, 12, 3)), ("3 de diciembre de 2027", monday, new(2027, 12, 3)),
            ("the 3rd of December, 2027", monday, new(2027, 12, 3)), ("November 10, 2025", monday, new(2025, 11, 10)), ("March 12, 2026", monday, new(2026, 3, 12)),
            ("end of February 2028", monday, new(2028, 2, 29)), ("Ende Februar 2027", monday, new(2027, 2, 28)), ("finales de enero de 2028", monday, new(2028, 1, 31)), ("December 3, 10:00", monday, new(2026, 12, 3)),
            ("soon", monday, null), ("after the release", monday, null), ("", monday, null), ("am Morgen", monday, null), ("por la mañana", monday, null), ("31.02.2026", monday, null),
        };
        var wrong = cases.Select(found => (found.Due, found.Day, Read: ActionItems.DueDay(found.Due, found.Meeting))).Where(found => found.Read != found.Day).ToArray();
        Check(wrong.Length == 0, $"a due date names its day counted from the meeting's day in English, German and Spanish, and none when it names no day ({cases.Length} cases; wrong: {string.Join("; ", wrong.Select(found => $"\"{found.Due}\" read {found.Read:yyyy-MM-dd}, not {found.Day:yyyy-MM-dd}"))})");
        // Other decimal digits than ASCII ones, as the full-width ones of East Asian input, name no day instead of failing.
        var otherDigits = new[] { "２０２６-１１-２０", "２５.１１.２０２６", "December ３", "٢٠٢٦-١١-٢٠" }.Select(due => (Due: due, Read: ActionItems.DueDay(due, monday))).ToArray();
        Check(otherDigits.All(found => found.Read is null), $"a due date in full-width or other non-ASCII digits names no day ({string.Join("; ", otherDigits.Select(found => $"\"{found.Due}\" read {found.Read:yyyy-MM-dd}"))})");
    }
}
