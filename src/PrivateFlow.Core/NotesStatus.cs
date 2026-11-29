namespace PrivateFlow.Core;

// How the last press of Write notes for a meeting ended when it stored no new notes. Detail is the reason of a failure, or the model
// that found nothing to note; Template is the template that model wrote for, which the meeting may no longer have.
public enum NotesRunOutcome { Failed, Cancelled, NothingFound }
public sealed record NotesRun(NotesRunOutcome Outcome, string Detail, NotesTemplate? Template = null);

// The notice cards above the notes on the Notes tab, the newest condition in front: how the last run ended, why the meeting notes model
// was not installed, notes a model wrote for an older transcript or with the sections of another template, and the caveat of the
// rule-based notes. Each is one card with a short text; a long reason is cut after its first sentence and is whole in Detail.
public static class NotesStatus
{
    public const string FailedKey = "notes-failed", NothingFoundKey = "notes-nothing-found", CancelledKey = "notes-cancelled",
        InstallFailedKey = "notes-install-failed", StaleKey = "notes-stale", OtherTemplateKey = "notes-other-template", RuleBasedKey = "notes-rule-based";
    public static readonly string[] Keys = [FailedKey, NothingFoundKey, CancelledKey, InstallFailedKey, StaleKey, OtherTemplateKey, RuleBasedKey];
    // The caveat card of the general notes; each template has its own (NotesTemplate.RuleNotice).
    public static string RuleNotesCaveat => NotesTemplates.General.RuleNotice;
    public const string StaleNotes = MeetingHistory.StaleNotes + " Write them again or go back to the rule-based notes.";
    public const string ChooseHowNotesAreWritten = "Choose how notes are written";

    // modelNotesShown: notes a model wrote are shown, otherwise the rule-based ones (with a transcript). installFailure: why the meeting
    // notes model was not installed, while it is still missing. chooseNotesStyle opens where a model for the notes is chosen. template is
    // the meeting's, writtenWith the one of the notes a model wrote; both are the general notes when not given.
    public static IReadOnlyList<Notice> For(bool modelNotesShown, bool stale, NotesRun? lastRun, string? installFailure, Action chooseNotesStyle,
        NotesTemplate? template = null, NotesTemplate? writtenWith = null)
    {
        template ??= NotesTemplates.General; writtenWith ??= NotesTemplates.General;
        var notices = new List<Notice>();
        switch (lastRun)
        {
            case { Outcome: NotesRunOutcome.Failed, Detail: var reason }:
                var kept = modelNotesShown ? " The notes written before stay." : " The rule-based draft shows.";
                notices.Add(new(FailedKey, NoticeKind.Error, "Notes could not be written", NoticeText.Short(reason) + kept, NoticeText.Shortened(reason) ? reason + kept : null));
                break;
            case { Outcome: NotesRunOutcome.NothingFound, Detail: var model, Template: var ran }:
                notices.Add(new(NothingFoundKey, NoticeKind.Note, "Nothing to note", $"{model} found no {NotesTemplates.PointNames(ran ?? template, true, "or")} in this meeting."));
                break;
            case { Outcome: NotesRunOutcome.Cancelled }:
                notices.Add(new(CancelledKey, NoticeKind.Note, "Writing the notes was cancelled", "The notes shown are unchanged."));
                break;
        }
        if (installFailure is not null)
            notices.Add(new(InstallFailedKey, NoticeKind.Error, "The meeting notes model was not installed", NoticeText.Short(installFailure), NoticeText.Detail(installFailure)));
        if (modelNotesShown && stale) notices.Add(new(StaleKey, NoticeKind.Warning, "Notes are older than the transcript", StaleNotes));
        if (modelNotesShown && writtenWith.Id != template.Id)
            notices.Add(new(OtherTemplateKey, NoticeKind.Note, $"Written as {writtenWith.Name} notes",
                $"These notes have the sections of the {writtenWith.Name} template. Write them again for the {template.Name} sections, or go back to the rule-based notes, which have them."));
        if (!modelNotesShown) notices.Add(new(RuleBasedKey, NoticeKind.Warning, "Rule-based draft", template.RuleNotice, Action: new(ChooseHowNotesAreWritten, chooseNotesStyle), Standing: true));
        return notices;
    }
}
