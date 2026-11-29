using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using PrivateFlow.Core;
using Button = System.Windows.Controls.Button;

namespace PrivateFlow.Windows;

// The notes template of a meeting: chosen on the Meetings page for the next meeting, or on the Notes tab for the meeting shown, where the
// change is saved at once, like a rename. The rule-based notes follow it at once; notes a model wrote keep their sections until written again.
internal sealed partial class MeetingsPanel
{
    // The page's choice for the meetings it starts or imports; it stays until changed.
    private string nextTemplate = NotesTemplates.GeneralId;
    private readonly TextBlock nextTemplateText = new(), shownTemplateText = new();
    private Button nextTemplateChip = null!, shownTemplateChip = null!;
    private const string TemplateNotSavedKey = "notes-template-not-saved";

    internal string NextTemplate => nextTemplate;

    private Button NextTemplateChip()
    {
        nextTemplateChip = WorkspacePages.Chip("IconNotes", "Meeting notes template", nextTemplateText);
        nextTemplateChip.Click += (_, _) => WorkspacePages.Choices(nextTemplateChip, TemplateChoices(nextTemplate, ChooseNextTemplate, meetingNotices));
        ShowTemplate(nextTemplateChip, nextTemplateText, "Meeting notes template", NotesTemplates.Find(nextTemplate)!);
        return nextTemplateChip;
    }
    internal void ChooseNextTemplate(string id)
    {
        if (NotesTemplates.Find(id) is not { } template) return;
        nextTemplate = template.Id;
        ShowTemplate(nextTemplateChip, nextTemplateText, "Meeting notes template", template);
    }

    private FrameworkElement ShownTemplateRow()
    {
        shownTemplateChip = WorkspacePages.Chip("IconNotes", "Notes template of this meeting", shownTemplateText);
        shownTemplateChip.Click += (_, _) => { if (selected is { } document) WorkspacePages.Choices(shownTemplateChip, TemplateChoices(NotesTemplates.Of(document).Id, ChooseShownTemplate, historyNotices, IsRecording)); };
        shownTemplateChip.Margin = new(0);
        return new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new(0, 0, 0, 12), Children = { shownTemplateChip } };
    }
    // Saved to the meeting on disk at once, not with Save edits; rows edited on the page and not saved stay unsaved.
    internal void ChooseShownTemplate(string id)
    {
        if (IsRecording || selected is not { } document || NotesTemplates.Find(id) is not { } template || NotesTemplates.Of(document).Id == template.Id) return;
        try
        {
            var stored = archive.Load(document.Id); stored.Template = template.Id; archive.Save(stored);
            foreach (var listed in documents.Where(listed => listed.Id == document.Id).Append(document)) listed.Template = template.Id;
            ListsOf(document).Notes.Clear(TemplateNotSavedKey);
            report($"“{document.Title}” now has {template.Name} notes.");
            // Notes a model wrote keep their sections, so only the rule-based notes in the notes folder change.
            if (stored.WrittenNotes is null) WriteToNotesFolder(stored);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException)
        { ListsOf(document).Notes.Report(new(TemplateNotSavedKey, NoticeKind.Error, "The notes template was not changed", ex.Message)); return; }
        selectedDetails.Text = Details(document);
        Search(false);
        UpdateNotes();
        FollowActionItems();
    }
    // The meeting's time and length, its template unless it has the general notes, the devices it recorded and the file it was imported from.
    private static string Details(MeetingDocument document)
    {
        var devices = new[] { document.MicrophoneDevice.Length > 0 ? $"the microphone “{document.MicrophoneDevice}”" : "", document.PlaybackDevice.Length > 0 ? $"the system audio of “{document.PlaybackDevice}”" : "" }.Where(part => part.Length > 0).ToArray();
        return MeetingHistory.Describe(document, DateTimeOffset.Now) + MeetingHistory.TemplateNote(document) + (devices.Length == 0 ? "" : " · recorded " + string.Join(" and ", devices))
            + (document.ImportedFrom.Length == 0 ? "" : $" · imported from “{document.ImportedFrom}”");
    }
    private void ShowShownTemplate(MeetingDocument document) =>
        ShowTemplate(shownTemplateChip, shownTemplateText, "Notes template of this meeting", NotesTemplates.Of(document));

    // Every template, then New template and, for a template of the user's, Edit and Delete. editOnly leaves out the choice, as during
    // a recording, when the meeting shown keeps its template. notices is the page's own stack, where a failed Delete is reported.
    private IEnumerable<(string Header, bool Selected, Action Choose)> TemplateChoices(string current, Action<string> choose, NoticeStack notices, bool editOnly = false)
    {
        // Read on every open, whichever template is chosen: a file changed or damaged since the start is listed as it is now, with its card.
        var before = JsonSerializer.Serialize(NotesTemplates.All);
        LoadTemplates();
        if (JsonSerializer.Serialize(NotesTemplates.All) != before) FollowTemplates();
        if (NotesTemplates.Find(current) is null) current = NotesTemplates.GeneralId;
        var user = NotesTemplates.IsBuiltIn(current) ? null : StoredTemplate(current);
        var choices = editOnly ? [] : NotesTemplates.All.Select(template => ($"{template.Name} — {template.Description}", template.Id == current, (Action)(() => choose(template.Id)))).ToList();
        choices.Add(("New template…", false, () => _ = EditTemplateAsync(null, choose)));
        if (user is not null && NotesTemplates.Find(current) is { } own)
        {
            choices.Add(($"Edit “{own.Name}”…", false, () => _ = EditTemplateAsync(user, choose)));
            choices.Add(($"Delete “{own.Name}”…", false, () => _ = DeleteTemplateAsync(own, notices)));
        }
        return choices;
    }

    // The user's templates in the data folder, after the shipped ones; one that cannot be used is named in a notice, not offered.
    private readonly UserNotesTemplateStore templates = new(Settings.Root);
    private const string TemplatesNotReadKey = "notes-templates-not-read", TemplateNotDeletedKey = "notes-template-not-deleted";
    internal UserNotesTemplateStore TemplateStore => templates;
    // The stored template to edit; a file damaged or unreadable since the start offers no Edit or Delete, and its card says why.
    private UserNotesTemplate? StoredTemplate(string id)
    {
        try { return templates.Stored().FirstOrDefault(stored => stored.Id == id); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { LoadTemplates(); FollowTemplates(); return null; }
    }
    internal void LoadTemplates()
    {
        var (loaded, problems) = templates.Load();
        NotesTemplates.UseUserTemplates(loaded);
        // On both pages that choose templates.
        foreach (var notices in new[] { meetingNotices, historyNotices })
            if (problems.Count == 0) notices.Clear(TemplatesNotReadKey);
            else notices.Report(new(TemplatesNotReadKey, NoticeKind.Error, "Some notes templates cannot be used", NoticeText.Short(problems[0]), string.Join("\n", problems)));
    }
    // New (user null) or edit: a saved template is offered at once and chosen where the editor was opened.
    internal async Task EditTemplateAsync(UserNotesTemplate? user, Action<string> choose)
    {
        var editing = user ?? UserNotesTemplates.Blank();
        string? Save(UserNotesTemplate changed)
        {
            try { templates.Save(changed); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { return ex.Message; }
            return null;
        }
        if (!await NotesTemplateEditor.EditAsync(this, editing, user is null, Save)) return;
        LoadTemplates();
        if (NotesTemplates.Find(editing.Id) is not { } saved) return;
        report(user is null ? $"The notes template “{saved.Name}” is saved." : $"The notes template “{saved.Name}” is changed.");
        if (user is null) choose(saved.Id);
        else WriteNotesOfTemplate(saved.Id);
        FollowTemplates();
    }
    private async Task DeleteTemplateAsync(NotesTemplate template, NoticeStack notices)
    {
        var users = documents.Count(document => document.Template == template.Id);
        var meetings = users == 0 ? "" : users == 1 ? " The meeting that uses it gets the General notes." : $" The {users} meetings that use it get the General notes.";
        if (!await ConfirmAsync("Delete notes template", $"Delete the notes template “{template.Name}”?{meetings} Notes a model already wrote stay as they are.", "Delete template")) return;
        try { templates.Delete(template.Id); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        { notices.Report(new(TemplateNotDeletedKey, NoticeKind.Error, "The notes template was not deleted", ex.Message)); return; }
        foreach (var stack in new[] { meetingNotices, historyNotices }) stack.Clear(TemplateNotDeletedKey);
        LoadTemplates();
        report($"The notes template “{template.Name}” is deleted.");
        WriteNotesOfTemplate(template.Id);
        FollowTemplates();
    }
    // The rule-based notes of a template's finished meetings follow it, so their files in the notes folder are written again after the
    // template is changed or deleted. Notes a model wrote keep their sections and their files.
    private void WriteNotesOfTemplate(string id)
    {
        if (!settings.WriteNotesToFolder) return;
        foreach (var listed in documents.Where(document => document.Template == id && document.Status == "Complete" && document.WrittenNotes is null).ToArray())
            try { WriteToNotesFolder(archive.Load(listed.Id)); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException)
            { ListsOf(listed).Meeting.Report(new(NotesFolderFailedKey, NoticeKind.Error, "The notes were not written to your notes folder", ex.Message)); }
    }
    // After a template was saved or deleted: the chips, the notes shown and the action items across meetings follow it.
    private void FollowTemplates()
    {
        if (NotesTemplates.Find(nextTemplate) is null) nextTemplate = NotesTemplates.GeneralId;
        ShowTemplate(nextTemplateChip, nextTemplateText, "Meeting notes template", NotesTemplates.Find(nextTemplate)!);
        if (selected is { } document) { ShowShownTemplate(document); selectedDetails.Text = Details(document); }
        Search(false);
        UpdateNotes();
        FollowActionItems();
    }
    private static void ShowTemplate(Button chip, TextBlock text, string name, NotesTemplate template)
    {
        text.Text = template.Name + " notes";
        chip.ToolTip = template.Description;
        AutomationProperties.SetName(chip, $"{name}: {text.Text}");
    }
}
