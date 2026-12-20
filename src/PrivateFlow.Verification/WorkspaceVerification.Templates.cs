using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using PrivateFlow.Core;
using PrivateFlow.Windows;
using Button = System.Windows.Controls.Button;
using ContextMenu = System.Windows.Controls.ContextMenu;
using ListBox = System.Windows.Controls.ListBox;
using MenuItem = System.Windows.Controls.MenuItem;
using RadioButton = System.Windows.Controls.RadioButton;

namespace PrivateFlow.Verification;

internal static partial class WorkspaceVerification
{
    // The notes template in the window: chosen on the Meetings page and stored with the meeting it starts; changed on the Notes tab and
    // saved at once; the rule-based notes and the notes a stand-in model writes take its sections, and notes written with another template
    // say so. Nothing reaches a model, a microphone or the clipboard. It ends on the page it started on, where the next steps go on.
    private static async Task VerifyMeetingTemplatesAsync(MainWindow main, string output, Action<bool, string> check)
    {
        var panel = Descendants(main).OfType<MeetingsPanel>().Single();
        var pageBefore = ((TextBlock)main.FindName("PageTitle")).Text;
        var archive = new MeetingArchive(Path.Combine(Settings.Root, "meetings"));
        static void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Button Chip(string name) => Descendants(main).OfType<Button>().Single(button => AutomationProperties.GetName(button).StartsWith(name + ": ", StringComparison.Ordinal));
        // Picks a template from the chip's menu, which opens in its own popup, and returns the menu's entries.
        string[] Choose(Button chip, string template)
        {
            Press(chip);
            var menu = PresentationSource.CurrentSources.OfType<System.Windows.Interop.HwndSource>().Select(source => source.RootVisual).OfType<Visual>().SelectMany(VisualDescendants)
                .OfType<ContextMenu>().First(open => open.IsOpen);
            var items = menu.Items.OfType<MenuItem>().ToArray();
            items.First(item => ((TextBlock)item.Header).Text.StartsWith(template + " — ", StringComparison.Ordinal)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
            return [.. items.Select(item => ((TextBlock)item.Header).Text)];
        }

        main.ShowPage("Meetings"); await Task.Delay(150);
        var nextChip = Chip("Meeting notes template");
        var before = AutomationProperties.GetName(nextChip);
        var entries = Choose(nextChip, "Stand-up"); await Task.Delay(100);
        Capture(main, Path.Combine(output, "meetings-template.png"));
        check(before == "Meeting notes template: General notes" && entries.Select(entry => entry.Contains(" — ") ? entry[..entry.IndexOf(" — ", StringComparison.Ordinal)] : entry).SequenceEqual(["General", "Design review", "One-to-one", "Safety review", "Stand-up", "New template…"])
            && panel.NextTemplate == "stand-up" && AutomationProperties.GetName(nextChip) == "Meeting notes template: Stand-up notes",
            $"the Meetings page starts with the general notes and its chip offers every template with what its notes hold, then New template; the choice shows on the chip ({string.Join("; ", entries)})");
        // A meeting started now keeps the choice; it records generated silence and is stopped to finish later, so no pass runs.
        var known = archive.List().Select(document => document.Id).ToHashSet();
        await panel.BeginAsync(active => active.Start([(new SyntheticSource(new float[16000 * 2]), "mic", "Synthetic microphone")]));
        var chipLockedWhileRecording = !nextChip.IsEnabled;
        await panel.StopAsync(true);
        var recorded = archive.List().Single(document => !known.Contains(document.Id));
        check(chipLockedWhileRecording && recorded.Template == "stand-up" && nextChip.IsEnabled && panel.NextTemplate == "stand-up",
            "a meeting started on the Meetings page is stored with the template chosen there, the chip waits while it records, and the choice stays for the next meeting");
        check(recorded.Title == MeetingVocabulary.DefaultTitle && ((TextBlock)main.FindName("PageTitle")).Text == "Meetings",
            "a meeting stopped to finish later keeps the default title and the Meetings page stays shown, where it waits under Unfinished meetings");
        archive.Delete(recorded.Id); panel.ChooseNextTemplate(NotesTemplates.GeneralId); await panel.RefreshAsync();

        // On History: a meeting with the general notes changed to the stand-up template, then written by a stand-in model.
        var started = DateTimeOffset.Now.AddHours(-2);
        var standUp = new MeetingDocument
        {
            Title = "Team stand-up", Status = "Complete", Started = started, Ended = started.AddMinutes(6), Languages = "en",
            Segments = [.. new[] { ("You", "Yesterday I finished the export to the archive."), ("Remote speaker", "I'm blocked on the API keys, I'm waiting for IT."),
                ("You", "Today I'll write the release notes."), ("Remote speaker", "The migration script is merged."), ("You", "No blockers on my side.") }
                .Select((row, index) => new MeetingSegment { Start = 12 * index + 5, End = 12 * index + 10, Speaker = row.Item1, Channel = row.Item1 == "You" ? "mic" : "system", Text = row.Item2 })]
        };
        archive.Save(standUp); await panel.RefreshAsync();
        main.ShowPage("History"); await Task.Delay(150);
        var history = Descendants(main).OfType<ListBox>().Single(list => AutomationProperties.GetName(list) == "Past meetings");
        MeetingDocument StandUp() => history.Items.OfType<MeetingDocument>().Single(item => item.Id == standUp.Id);
        ListBoxItem Entry()
        {
            var document = StandUp();
            history.ScrollIntoView(document);
            history.UpdateLayout();
            return (ListBoxItem)history.ItemContainerGenerator.ContainerFromItem(document);
        }
        history.SelectedItem = StandUp(); await Task.Delay(150);
        Descendants(main).OfType<RadioButton>().Single(tab => tab.Content as string == "Notes").IsChecked = true; await Task.Delay(100);
        var shownChip = Chip("Notes template of this meeting");
        var generalShown = panel.NotesState.Text.StartsWith(ExtractiveNotes.SummaryHeading) && AutomationProperties.GetName(shownChip) == "Notes template of this meeting: General notes"
            && !AutomationProperties.GetName(Entry()).Contains("Stand-up");
        // With a notes folder set for this change only: the change runs at once, so no page sees the preference it does not show.
        var shared = main.SharedSettings;
        var folderBefore = (shared.WriteNotesToFolder, shared.NotesFolder);
        var templateNotesFolder = Directory.CreateDirectory(Path.Combine(output, "template-notes")).FullName;
        (shared.WriteNotesToFolder, shared.NotesFolder) = (true, templateNotesFolder);
        Choose(shownChip, "Stand-up");
        (shared.WriteNotesToFolder, shared.NotesFolder) = folderBefore;
        await Task.Delay(150);
        Capture(main, Path.Combine(output, "history-template-rules.png"));
        var template = NotesTemplates.Find("stand-up")!;
        var rules = panel.NotesState;
        var details = Descendants(main).OfType<TextBlock>().Any(block => block.IsVisible && block.Text == MeetingHistory.Describe(standUp, DateTimeOffset.Now) + " · Stand-up");
        check(generalShown && archive.Load(standUp.Id).Template == "stand-up" && rules.Text.StartsWith(template.Sections[0].RuleHeading + "\n- You: “Yesterday I finished the export to the archive.” [")
            && rules.Text.Contains("\n\nBlocker candidates — verify against the cited rows\n- Remote speaker: “I'm blocked on the API keys, I'm waiting for IT.” [") && !rules.Text.Contains("No blockers")
            && rules.Notices.Count == 0 && panel.NotesInstallState.Description == template.RuleNotice
            && AutomationProperties.GetName(shownChip) == "Notes template of this meeting: Stand-up notes" && AutomationProperties.GetName(Entry()).Contains("· Stand-up") && details
            && ((TextBlock)main.FindName("Outcome")).Text == "“Team stand-up” now has Stand-up notes.",
            "on the Notes tab, choosing the stand-up template saves it with the meeting at once, the rule-based notes show done items, next steps and blockers with each person and row, under the template's own caveat, and the list and the meeting's details name the template");
        var notesFile = Path.Combine(templateNotesFolder, NotesFolder.FileStem(standUp) + ".md");
        check(File.Exists(notesFile) && File.ReadAllText(notesFile) == NotesFolder.Content(archive.Load(standUp.Id)) && File.ReadAllText(notesFile).Contains(template.Sections[0].RuleHeading),
            $"with a notes folder set, a change of template writes the meeting's rule-based notes with the new sections there ({string.Join(", ", Directory.GetFiles(templateNotesFolder).Select(Path.GetFileName))})");

        string? system = null, request = null;
        panel.CompleteNotes = (prompt, sent, _) =>
        {
            system = prompt; request = sent;
            return Task.FromResult("""{"done": [{"text": "Finished the export to the archive", "person": "You", "citations": ["00:05"]}], "next": [{"text": "Write the release notes", "owner": "You", "due": "today", "citations": ["00:29"]}], "blockers": [{"text": "Waiting for IT to hand over the API keys", "person": "Remote speaker", "citations": ["00:17"]}]}""");
        };
        try
        {
            ChooseWriter(panel, ApiWriter);
            await WaitAsync(() => !panel.NotesState.Running, 10); await Task.Delay(150);
            Capture(main, Path.Combine(output, "history-template-model-notes.png"));
            var written = panel.NotesState;
            var stored = archive.Load(standUp.Id).WrittenNotes;
            check(system == ModelNotes.SystemFor(template) && request == ModelNotes.Request(new MeetingDocument { Title = standUp.Title, Languages = standUp.Languages, Vocabulary = standUp.Vocabulary, Segments = standUp.Segments })
                && stored is { Template: "stand-up" } && written.WrittenBy is not null && written.Notices.Count == 0
                && written.Text.Contains("\n\nDone\n- You: Finished the export to the archive [00:05 · You]") && written.Text.Contains("\n\nNext — check owner and due date against the cited rows\n- Write the release notes · Owner: You · Due: today [00:29 · You]")
                && written.Text.Contains("\n\nBlockers\n- Remote speaker: Waiting for IT to hand over the API keys [00:17 · Remote speaker]") && panel.NotesCitations.Count == 3,
                "Write notes sends the stand-up prompt with the same request as for the general notes, and the written notes show the template's sections with each person, owner, due date and a link to each cited row");

            // Another template with the written notes kept: a card says whose sections they have; going back shows the rules for the new one.
            Choose(shownChip, "Safety review"); await Task.Delay(150);
            Capture(main, Path.Combine(output, "history-template-other.png"));
            var other = panel.NotesState;
            check(other.WrittenBy is not null && other.Text == written.Text && other.Notices.Select(notice => notice.Key).SequenceEqual([NotesStatus.OtherTemplateKey])
                && other.Notices[0] is { Kind: NoticeKind.Note, Title: "Written as Stand-up notes" } && archive.Load(standUp.Id) is { Template: "safety-review", WrittenNotes.Template: "stand-up" },
                "changing the template of a meeting whose notes a model wrote keeps those notes and says in a note card that they have the stand-up sections");
            ChooseWriter(panel, RuleWriter); await Task.Delay(100);
            var question = Descendants(main).OfType<Border>().Single(border => AutomationProperties.GetName(border) == ConfirmationDialog.AutomationName);
            Press(Descendants(question).OfType<Button>().Single(button => button.Content as string == "Discard written notes"));
            await WaitAsync(() => panel.NotesState.WrittenBy == RulesAttribution, 5); await Task.Delay(150);
            Capture(main, Path.Combine(output, "history-template-safety.png"));
            var safety = NotesTemplates.Find("safety-review")!;
            var back = panel.NotesState;
            check(back.Text.StartsWith(safety.Sections[0].RuleHeading + "\n") && back.Text.Contains("\n\nOpen items — owner is the speaker or the person addressed, due date only as spoken\n- Today I'll write the release notes. · Owner: You · Due: Today [")
                && back.Notices.Count == 0 && panel.NotesInstallState.Description == safety.RuleNotice,
                "back to the rule-based notes, the meeting shows the safety review's hazards, mitigations and open items under that template's caveat");
        }
        finally { panel.CompleteNotes = null; }

        // A template of the user's: made in the editor from the Notes tab, chosen for the meeting, written by a stand-in model, deleted.
        string[] Pick(Button chip, string entry)
        {
            Press(chip);
            var menu = PresentationSource.CurrentSources.OfType<System.Windows.Interop.HwndSource>().Select(source => source.RootVisual).OfType<Visual>().SelectMany(VisualDescendants)
                .OfType<ContextMenu>().First(open => open.IsOpen);
            var items = menu.Items.OfType<MenuItem>().ToArray();
            items.First(item => ((TextBlock)item.Header).Text == entry).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
            return [.. items.Select(item => ((TextBlock)item.Header).Text)];
        }
        var offered = Pick(shownChip, "New template…"); await Task.Delay(150);
        var editor = NotesTemplateEditor.Shown;
        editor?.SaveForCheck(); await Task.Delay(50);
        var emptyRefused = editor is { Problem: "Give the template a name." } && NotesTemplateEditor.Shown == editor && !File.Exists(panel.TemplateStore.FilePath);
        Capture(main, Path.Combine(output, "history-template-editor-refused.png"));
        if (editor is not null)
        {
            editor.NameField.Text = "Retrospective";
            editor.AddSectionForCheck();
            var fields = editor.SectionFieldsShown;
            (fields[0].Heading.Text, fields[0].Instruction.Text, fields[0].Words.Text) = ("Went well", "what the team says went well.", "merged");
            (fields[1].Heading.Text, fields[1].Instruction.Text) = ("We change", "what the team takes on to change.");
            fields[1].Kind.SelectedItem = fields[1].Kind.Items.OfType<ComboBoxItem>().Single(item => (string)item.Tag == UserNotesTemplates.ActionsKind);
            await Task.Delay(100);
            Capture(main, Path.Combine(output, "history-template-editor.png"));
            editor.SaveForCheck(); await Task.Delay(200);
        }
        var own = NotesTemplates.All.SingleOrDefault(known => known.Name == "Retrospective");
        var ownRules = panel.NotesState;
        check(offered[^1] == "New template…" && emptyRefused && NotesTemplateEditor.Shown is null && own is not null && !NotesTemplates.IsBuiltIn(own.Id)
            && archive.Load(standUp.Id).Template == own.Id && AutomationProperties.GetName(shownChip) == "Notes template of this meeting: Retrospective notes"
            && ownRules.Text.StartsWith("Went well candidates — verify against the cited rows\n- Remote speaker: “The migration script is merged.” [")
            && ownRules.Notices.Count == 0 && panel.NotesInstallState.Description == own.RuleNotice
            && ownRules.Text.Contains("\n\nWe change — owner is the speaker or the person addressed, due date only as spoken\n- ")
            && new UserNotesTemplateStore(Settings.Root).Load().Templates.Select(stored => stored.Name).SequenceEqual(["Retrospective"]),
            "New template… on the Notes tab opens the editor, which refuses a template without a name and stays open with the reason; saved, the template is stored in the data folder, chosen for the meeting and its rule-based notes list the sentences with its words and the action items, under its own caveat card"
            + $" ({string.Join("; ", offered)} | refused: {emptyRefused} | {AutomationProperties.GetName(shownChip)} | {ownRules.Text})");
        if (own is not null)
        {
            // Edited with a notes folder set for this change only: the meeting's rule-based notes file there follows the new heading.
            var editedNotesFolder = Directory.CreateDirectory(Path.Combine(output, "template-edited-notes")).FullName;
            var folderSetting = (shared.WriteNotesToFolder, shared.NotesFolder);
            (shared.WriteNotesToFolder, shared.NotesFolder) = (true, editedNotesFolder);
            try
            {
                var editEntries = Pick(shownChip, "Edit “Retrospective”…"); await Task.Delay(150);
                if (NotesTemplateEditor.Shown is { } templateEditor)
                {
                    templateEditor.SectionFieldsShown[0].Heading.Text = "Wins";
                    templateEditor.SaveForCheck(); await Task.Delay(200);
                }
                var editedFile = Path.Combine(editedNotesFolder, NotesFolder.FileStem(standUp) + ".md");
                var editedNotes = File.Exists(editedFile) ? File.ReadAllText(editedFile) : "";
                check(editEntries.Contains("Edit “Retrospective”…") && NotesTemplateEditor.Shown is null && panel.NotesState.Text.StartsWith("Wins candidates — verify against the cited rows\n")
                    && editedNotes.Contains("Wins candidates — verify against the cited rows") && !editedNotes.Contains("Went well candidates"),
                    $"Edit changes the user's template at once: the meeting's rule-based notes and their file in the notes folder take the new heading ({string.Join(", ", Directory.GetFiles(editedNotesFolder).Select(Path.GetFileName))})");
            }
            finally { (shared.WriteNotesToFolder, shared.NotesFolder) = folderSetting; }
            own = NotesTemplates.Find(own.Id)!;

            string? ownSystem = null, ownRequest = null;
            panel.CompleteNotes = (prompt, sent, _) =>
            {
                ownSystem = prompt; ownRequest = sent;
                return Task.FromResult("""{"sectionA": [{"text": "The migration script is merged", "citations": ["00:41"]}], "sectionB": [{"text": "Write the release notes", "owner": "You", "due": "today", "citations": ["00:29"]}]}""");
            };
            try
            {
                ChooseWriter(panel, ApiWriter);
                await WaitAsync(() => !panel.NotesState.Running, 10); await Task.Delay(150);
                var ownWritten = panel.NotesState;
                check(ownSystem == ModelNotes.SystemFor(own) && ownSystem.Contains("- sectionA: what the team says went well.\n")
                    && ownRequest == ModelNotes.Request(new MeetingDocument { Title = standUp.Title, Languages = standUp.Languages, Vocabulary = standUp.Vocabulary, Segments = standUp.Segments })
                    && ownWritten.Text.Contains("\n\nWins\n- The migration script is merged [00:41 · Remote speaker]") && ownWritten.Text.Contains("\n\nWe change — check owner and due date against the cited rows\n- Write the release notes · Owner: You · Due: today [00:29 · You]"),
                    "Write notes sends the user's template's instructions with the same request as for the shipped templates, and the written notes have its sections");
            }
            finally { panel.CompleteNotes = null; }

            // notes-templates.json damaged after the start, while a shipped template is chosen: the menu reads the file on every open, so it
            // offers neither the user's template nor Edit or Delete, and the card names the file on the History page too. Repaired, the
            // template is back.
            Choose(shownChip, "General"); await Task.Delay(150);
            var storedTemplates = File.ReadAllText(panel.TemplateStore.FilePath);
            File.WriteAllText(panel.TemplateStore.FilePath, "{ damaged");
            var damagedEntries = Pick(shownChip, "New template…"); await Task.Delay(150);
            NotesTemplateEditor.Shown?.CancelForCheck(); await Task.Delay(50);
            var damagedCard = panel.HistoryNotices.Notices.Find("notes-templates-not-read");
            check(!damagedEntries.Any(entry => entry.Contains("Retrospective")) && damagedCard is { Kind: NoticeKind.Error } && (damagedCard.Detail ?? damagedCard.Text).Contains(UserNotesTemplateStore.FileName)
                && AutomationProperties.GetName(shownChip) == "Notes template of this meeting: General notes",
                $"with notes-templates.json damaged after the start while the general notes are chosen, the template menu lists neither the user's template nor Edit or Delete, the meeting shows the general notes and the History page's card names the file ({string.Join("; ", damagedEntries)} | {AutomationProperties.GetName(shownChip)} | {damagedCard?.Detail ?? damagedCard?.Text ?? "no card"})");
            File.WriteAllText(panel.TemplateStore.FilePath, storedTemplates);
            Choose(shownChip, "Retrospective"); await Task.Delay(150);
            var editing = Pick(shownChip, "Delete “Retrospective”…"); await Task.Delay(100);
            var confirm = Descendants(main).OfType<Border>().Single(border => AutomationProperties.GetName(border) == ConfirmationDialog.AutomationName);
            Press(Descendants(confirm).OfType<Button>().Single(button => button.Content as string == "Delete template")); await Task.Delay(200);
            check(editing.Contains("Edit “Retrospective”…") && NotesTemplates.Find(own.Id) is null && new UserNotesTemplateStore(Settings.Root).Load().Templates.Count == 0
                && AutomationProperties.GetName(shownChip) == "Notes template of this meeting: General notes",
                "while the user's template is chosen its menu offers Edit and Delete; deleted after the confirmation, it is gone from the data folder and the meeting shows the general notes");
        }
        archive.Delete(standUp.Id); await panel.RefreshAsync();
        main.ShowPage(pageBefore); await Task.Delay(150);
    }
}
