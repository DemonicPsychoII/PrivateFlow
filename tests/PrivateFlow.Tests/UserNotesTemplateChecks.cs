using System.Text.Json.Nodes;
using PrivateFlow.Core;
using static Harness;

// Notes templates the user makes (the owner, 2026-11-27): built into a template like the shipped ones, used by the rule-based notes,
// the prompt and answer schema of the local model and the API, and the list of action items; stored in notes-templates.json, a damaged
// file never written over.
static class UserNotesTemplateChecks
{
    private static UserNotesTemplate Retro(string id = "user-retrospective") => new(id, "Retrospective", "What went well, what did not, and what we change.", [
        new("Went well", UserNotesTemplates.PointsKind, "what the team says went well.", ["went well", "worked well", "lief gut"]),
        new("Did not go well", UserNotesTemplates.PersonPointsKind, "what someone says did not go well.", ["went badly", "frustrat*", "problem"]),
        new("Ideas", UserNotesTemplates.PointsKind, "ideas for the next sprint that someone proposed."),
        new("We change", UserNotesTemplates.ActionsKind, "what the team takes on to change."),
    ]);
    private static string? Refusal(UserNotesTemplate template, IEnumerable<NotesTemplate>? others = null)
    {
        try { UserNotesTemplates.ToTemplate(template, others ?? NotesTemplates.BuiltIn); return null; }
        catch (InvalidOperationException exception) { return exception.Message; }
    }

    public static void VerifyUserNotesTemplates()
    {
        var folder = Path.Combine(Path.GetTempPath(), "private-flow-templates-" + Guid.NewGuid().ToString("N"));
        try
        {
            var template = UserNotesTemplates.ToTemplate(Retro(), NotesTemplates.BuiltIn);
            Same(string.Join(" | ", template.Sections.Select(section => $"{section.Key} {section.Kind} {section.Rules}{(section.Person ? " person" : "")}")),
                "sectionA points cues | sectionB points cues person | sectionC points model | sectionD actions actions",
                "a user's sections become sections of points listed by their words, points with the person, a section only a model writes and the action items with the rules of the shipped templates");
            Check(template.Actions is { Heading: "We change — check owner and due date against the cited rows", RuleHeading: "We change — owner is the speaker or the person addressed, due date only as spoken" } && template.RuleCaveat.Contains("“Retrospective”") && template.RuleCaveat.Contains("“Ideas” are written only by a model")
                && template.RuleNotice.Contains("only by a model"), "the action items' headings end as every template's do, and the caveats of its rule-based notes name the template and the sections only a model writes");

            // The prompt and the schema of the local model and the API carry the user's sections and instructions.
            var system = ModelNotes.SystemFor(template);
            Check(system.Contains("- sectionA: what the team says went well.\n") && system.Contains("- sectionB: what someone says did not go well. person is who said it")
                && system.Contains("- sectionD: what the team takes on to change. Give owner and due only when the transcript says who does it and by when")
                && system.Contains("Every point of “Went well”, point of “Did not go well”, point of “Ideas” and action item cites at least one row.")
                && system.StartsWith("You write meeting notes from a speech-recognition transcript.", StringComparison.Ordinal),
                "the prompt keeps the shipped rules and asks for the user's sections with their instructions, the person and the owner and due date where the kind has them");
            var schema = JsonNode.Parse(ModelNotes.AnswerSchemaFor(template))!;
            Check(schema["required"]!.AsArray().Select(key => (string)key!).SequenceEqual(["sectionA", "sectionB", "sectionC", "sectionD"])
                && schema["properties"]!["sectionB"]!["items"]!["required"]!.AsArray().Select(field => (string)field!).SequenceEqual(["text", "person", "citations"])
                && schema["properties"]!["sectionD"]!["items"]!["required"]!.AsArray().Select(field => (string)field!).SequenceEqual(["text", "owner", "due", "citations"]),
                "the answer schema of the local model requires the user's sections, the person and the owner and due date");
            Check(system.Length <= UserNotesTemplates.MaximumPromptCharacters, "a template of four sections fits the prompt length of the shipped templates");

            NotesTemplates.UseUserTemplates([template]);
            Check(NotesTemplates.All.Select(known => known.Id).SequenceEqual(["general", "design-review", "one-to-one", "safety-review", "stand-up", "user-retrospective"]) && NotesTemplates.Find("user-retrospective") == template,
                "the user's templates are offered after the shipped ones");
            var meeting = new MeetingDocument
            {
                Id = "retro", Title = "Sprint retro", Template = template.Id, Segments = [
                    new MeetingSegment { Id = $"{1:x32}", Start = 0, End = 5, Speaker = "Ana", Text = "The release went well this time." },
                    new MeetingSegment { Id = $"{2:x32}", Start = 10, End = 15, Speaker = "Ben", Text = "The flaky tests were frustrating." },
                    new MeetingSegment { Id = $"{3:x32}", Start = 20, End = 25, Speaker = "Ana", Text = "Ben, can you fix the flaky tests by Friday?" },
                    new MeetingSegment { Id = $"{4:x32}", Start = 30, End = 35, Speaker = "Ben", Text = "Yes, I will fix them by Friday." }],
            };
            var notes = MeetingArchive.Notes(meeting);
            Check(notes.StartsWith(template.RuleCaveat, StringComparison.Ordinal) && notes.Contains("Went well candidates — verify against the cited rows\n- Ana: “The release went well this time.”")
                && notes.Contains("Did not go well candidates — verify against the cited rows\n- Ben: “The flaky tests were frustrating.”")
                && notes.Contains("Ideas — written only by a model\n" + ExtractiveNotes.ModelOnly)
                && notes.Contains("We change — owner is the speaker or the person addressed, due date only as spoken\n- "),
                $"the rule-based notes list the sentences with the user's words, say which section only a model writes and list the action items (got: {notes})");
            Check(ActionItems.Of(meeting) is [{ Owner: "Ben" }], $"the list of action items across meetings reads a user's template's action items ({string.Join(" | ", ActionItems.Of(meeting).Select(item => item.Text + " · " + item.Owner))})");
            var answer = """
                {"sectionA": [{"text": "The release", "citations": ["00:00"]}], "sectionB": [{"text": "Flaky tests", "person": "Ben", "citations": ["00:10"]}],
                "sectionC": [{"text": "Quarantine flaky tests", "citations": ["99:99"]}], "sectionD": [{"text": "Fix the flaky tests", "owner": "Ben", "due": "Friday", "citations": ["00:20", "00:30"]}]}
                """;
            var written = ModelNotes.Read(answer, meeting, "test-model");
            Check(written.Dropped == 1 && written.Text.Contains("\n\nWent well\n- The release ") && written.Text.Contains("\n\nDid not go well\n- Ben: Flaky tests ")
                && written.Text.Contains("\n\nIdeas\nNone identified.") && written.Text.Contains("\n\nWe change — check owner and due date against the cited rows\n- Fix the flaky tests · Owner: Ben · Due: Friday "),
                $"a model's answer is rendered in the user's sections, a point that cites no row is dropped (got: {written.Text})");
            Reject(() => ModelNotes.Read("""{"sectionA": [], "sectionB": []}""", meeting, "test-model"), "an answer that leaves out sections of a user's template is refused");
            // The answer is read with the template the request was written for, also when the template was edited meanwhile.
            var edited = UserNotesTemplates.ToTemplate(Retro() with { Sections = [.. Retro().Sections, new("Risks", UserNotesTemplates.PointsKind, "risks.")] }, NotesTemplates.BuiltIn);
            var keyBefore = ActionItems.SourceKey(meeting);
            NotesTemplates.UseUserTemplates([edited]);
            Check(ModelNotes.Read(answer, meeting, "test-model", template).Text == written.Text && ActionItems.SourceKey(meeting) != keyBefore,
                "an answer is read with the template its request was written for, though the template was edited since, and an edited template reads the meeting's action items again");
            meeting.WrittenNotes = new MeetingWrittenNotes { Text = written.Text, Model = "test-model", Template = template.Id };
            var keyWithNotes = ActionItems.SourceKey(meeting);
            NotesTemplates.UseUserTemplates([]);
            Check(ActionItems.Of(meeting) is [{ Owner: "Ben", Text: "Fix the flaky tests" }] && ActionItems.SourceKey(meeting) != keyWithNotes,
                "notes a model wrote with a user's template keep their action items in the list after the template is deleted, and the deletion reads them again");
            meeting.WrittenNotes = null;
            Check(NotesTemplates.Of(meeting).Id == NotesTemplates.GeneralId && NotesTemplates.All.Count == NotesTemplates.BuiltIn.Count, "a meeting whose template was deleted has the general notes");
            NotesTemplates.UseUserTemplates([template with { Id = "general", Name = "Other" }, template, template with { Name = "Twice" }]);
            Check(NotesTemplates.Find("general") == NotesTemplates.General && NotesTemplates.All.Count(known => known.Id == template.Id) == 1 && NotesTemplates.Find(template.Id)!.Name == "Retrospective",
                "a user's template never replaces a shipped one, and an identifier is offered once");
            NotesTemplates.UseUserTemplates([]);

            // What the editor refuses, with the reason it shows.
            var retro = Retro();
            var refusals = new (UserNotesTemplate Template, string Why)[]
            {
                (retro with { Name = " " }, "no name"),
                (retro with { Name = "Stand-up" }, "the name of a shipped template"),
                (retro with { Name = new string('n', UserNotesTemplates.MaximumNameLength + 1) }, "a name that is too long"),
                (retro with { Sections = [] }, "no sections"),
                (retro with { Sections = [.. Enumerable.Range(0, UserNotesTemplates.MaximumSections + 1).Select(index => new UserNotesSection($"Part {index}", UserNotesTemplates.PointsKind, "points."))] }, "too many sections"),
                (retro with { Sections = [new("", UserNotesTemplates.PointsKind, "points.")] }, "a section without a heading"),
                (retro with { Sections = [new("Points", UserNotesTemplates.PointsKind, " ")] }, "a section without an instruction"),
                (retro with { Sections = [new("Points", UserNotesTemplates.PointsKind, new string('i', UserNotesTemplates.MaximumInstructionLength + 1))] }, "an instruction that is too long"),
                (retro with { Sections = [new("Points", "list", "points.")] }, "an unknown kind"),
                (retro with { Sections = [new("Points", UserNotesTemplates.PointsKind, "points."), new("points", UserNotesTemplates.PointsKind, "more points.")] }, "two sections with the same heading"),
                (retro with { Sections = [new("Tasks", UserNotesTemplates.ActionsKind, "tasks."), new("Chores", UserNotesTemplates.ActionsKind, "chores.")] }, "two lists of action items"),
                (retro with { Sections = [new("About", UserNotesTemplates.SummaryKind, "about."), new("Gist", UserNotesTemplates.SummaryKind, "gist.")] }, "two summaries"),
                (retro with { Sections = [new("Points", UserNotesTemplates.PointsKind, "points.", ["Risk"])] }, "a word not in lower case"),
                (retro with { Sections = [new("Points", UserNotesTemplates.PointsKind, "points.", ["ri*sk"])] }, "a star inside a word"),
                (retro with { Sections = [new("Tasks", UserNotesTemplates.ActionsKind, "tasks.", ["task"])] }, "words for action items"),
                (retro with { Sections = [new("Action items — check owner and due date against the cited rows", UserNotesTemplates.PointsKind, "points.")] }, "points under the heading of the general notes' action items"),
                (retro with { Sections = [new("Risks — check owner and due date against the cited rows", UserNotesTemplates.PointsKind, "points.")] }, "a heading that ends as the headings of action items do"),
                (retro with { Sections = [new("Recap", UserNotesTemplates.SummaryKind, "recap.")] }, "a summary alone"),
                (retro with { Sections = [.. Enumerable.Range(0, UserNotesTemplates.MaximumSections).Select(index => new UserNotesSection($"Part {index}", UserNotesTemplates.PointsKind, new string('i', UserNotesTemplates.MaximumInstructionLength)))] }, "a prompt longer than the shipped ones"),
                (retro with { Id = "stand-up" }, "an identifier of a shipped template"),
            };
            Check(refusals.All(refusal => Refusal(refusal.Template) is not null), "a user's template is refused for " + string.Join(", ", refusals.Select(refusal => refusal.Why))
                + $" (not refused: {string.Join(", ", refusals.Where(refusal => Refusal(refusal.Template) is null).Select(refusal => refusal.Why))})");
            Same(Refusal(retro with { Sections = [new("Points", UserNotesTemplates.PointsKind, "points."), new("Points", UserNotesTemplates.PointsKind, "more points.")] })!,
                "Two sections are called “Points”.", "the reason names the repeated heading");
            Check(UserNotesTemplates.Words("Risk*, could fail ;\nGO  wrong,, risk*").SequenceEqual(["risk*", "could fail", "go wrong"]),
                "the words field takes one phrase per comma, semicolon or line, in lower case, with single spaces and each once");
            Check(Enumerable.Range(0, 50).Select(_ => UserNotesTemplates.NewId()).All(id => id.StartsWith("user-") && id.Length == 21 && !NotesTemplates.IsBuiltIn(id)),
                "a new template's identifier is user- and 16 letters, never one of a shipped template");

            // notes-templates.json: saved, changed, deleted; a damaged file is never written over.
            var store = new UserNotesTemplateStore(folder);
            Check(store.Load() is { Templates.Count: 0, Problems.Count: 0 } && !File.Exists(store.FilePath), "without notes-templates.json there are no user templates and nothing is written");
            store.Save(retro);
            store.Save(Retro("user-planning") with { Name = "Planning" });
            Reject(() => store.Save(Retro("user-other") with { Name = "retrospective" }), "a second template with the name of a stored one is refused");
            store.Save(retro with { Description = "Changed." });
            var loaded = new UserNotesTemplateStore(folder).Load();
            Check(loaded.Problems.Count == 0 && loaded.Templates.Select(known => known.Name + ": " + known.Description).SequenceEqual(["Retrospective: Changed.", "Planning: What went well, what did not, and what we change."]),
                "templates are saved, a saved one is changed in place, and both survive a restart in the order they were made");
            var leftover = Path.Combine(folder, UserNotesTemplateStore.FileName + "." + Guid.NewGuid().ToString("N") + ".partial");
            var lookalike = Path.Combine(folder, UserNotesTemplateStore.FileName + ".backup.partial");
            File.WriteAllText(leftover, "[{\"Id\": \"user-planning\"}]"); File.WriteAllText(lookalike, "kept");
            store.Load();
            Check(!File.Exists(leftover) && File.Exists(lookalike), "a partial file a crash left beside notes-templates.json, which may hold a deleted template, is removed at the next load, and a file merely named like one is left alone");
            File.Delete(lookalike);
            store.Delete("user-planning");
            Check(store.Load().Templates.Select(known => known.Id).SequenceEqual(["user-retrospective"]) && Directory.GetFiles(folder).Select(Path.GetFileName).SequenceEqual([UserNotesTemplateStore.FileName]),
                "Delete removes only that template, and every write leaves only notes-templates.json");
            var stored = File.ReadAllText(store.FilePath);
            File.WriteAllText(store.FilePath, stored.Replace("\"Retrospective\"", "\"Stand-up\""));
            Check(store.Load() is { Templates.Count: 0, Problems: [var problem] } && problem.Contains("Another template is already called “Stand-up”"),
                "a stored template the app cannot use is left out and named with the reason");
            File.WriteAllText(store.FilePath, "{ damaged");
            Check(store.Load() is { Templates.Count: 0, Problems: [var damaged] } && damaged.Contains("notes-templates.json in the data folder is damaged"), "a damaged file shows no templates and says which file to repair");
            Reject(() => store.Save(Retro("user-new") with { Name = "New" }), "nothing is saved over a damaged file");
            Reject(() => store.Delete("user-retrospective"), "nothing is deleted from a damaged file");
            Same(File.ReadAllText(store.FilePath), "{ damaged", "the damaged file is left as it was");
        }
        finally
        {
            NotesTemplates.UseUserTemplates([]);
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }
}
