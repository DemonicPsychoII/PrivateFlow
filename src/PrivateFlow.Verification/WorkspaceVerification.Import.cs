using System.IO;
using System.Windows.Automation;
using System.Windows.Controls;
using NAudio.Wave;
using PrivateFlow.Core;
using PrivateFlow.Windows;
using Button = System.Windows.Controls.Button;
using ListBox = System.Windows.Controls.ListBox;
using RadioButton = System.Windows.Controls.RadioButton;
using TextBox = System.Windows.Controls.TextBox;

namespace PrivateFlow.Verification;

// Import recording in the window: generated speech written as a file is imported on the Meetings page, finished by the real final pass
// and shown in History with its transcript, search and notes. Files that cannot become a meeting are refused with a card. The file is
// only read.
internal static partial class WorkspaceVerification
{
    // notesFolder is the folder stored with Write notes to a folder on for these imports.
    private static async Task VerifyImportAsync(MainWindow main, MeetingsPanel meetings, MeetingArchive archive, string file, DateTime written, byte[] original, double seconds,
        string notesFolder, string output, Action<bool, string> check)
    {
        main.ShowPage("Meetings"); await Task.Delay(150);
        var transcript = Descendants(meetings).OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == "Meeting transcript");
        var importButton = Descendants(meetings).OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Import recording");
        var cancel = Descendants(meetings).OfType<Button>().Single(button => button.Content as string == "Stop; finish later");
        var buttonReady = importButton.IsVisible && importButton.IsEnabled;
        Capture(main, Path.Combine(output, "meetings-import-button.png"));
        var before = archive.List().Select(document => document.Id).ToHashSet();
        string? Progress() => Descendants(meetings).OfType<TextBlock>().Select(block => block.Text).FirstOrDefault(text => text.StartsWith("Importing the recording · "));
        var importing = meetings.ImportAsync(file);
        var reading = Progress() ?? "";
        await WaitAsync(() => Progress() is { } step && (step.Contains("Detecting speech") || step.Contains("Transcribing")), 120);
        var transcribing = Progress() ?? "";
        var cancelOffered = cancel.Content as string == "Cancel import" && cancel.IsEnabled;
        Capture(main, Path.Combine(output, "meetings-importing.png"));
        await importing;
        var imported = archive.List().SingleOrDefault(document => !before.Contains(document.Id)) ?? throw new InvalidOperationException("in the window, Import recording saves a meeting");
        check(buttonReady && imported is { Title: "Vendor call", ImportedFrom: "Vendor call.wav", Status: "Complete", RetainAudio: false } && imported.Segments.Count > 0
            && imported.Segments.All(segment => segment is { Speaker: MeetingImport.Speaker, Channel: "mic" }) && imported.Segments.Any(segment => segment.Text.Contains("not delete", StringComparison.OrdinalIgnoreCase))
            && imported.Ended == new DateTimeOffset(written) && Math.Abs((imported.Started - new DateTimeOffset(written).AddSeconds(-seconds)).TotalSeconds) < 0.01
            && archive.AudioBytes(imported.Id) == 0 && File.Exists(file) && File.ReadAllBytes(file).SequenceEqual(original) && File.GetLastWriteTimeUtc(file) == written
            && reading.StartsWith("Importing the recording · Reading “Vendor call.wav”") && transcribing.Contains("· Vendor call.wav") && cancelOffered
            && transcript.Text.Contains(MeetingImport.Speaker + ": ") && cancel.Content as string == "Stop; finish later",
            $"in the window, Import recording on the Meetings page reads a file into a meeting named after it, shows each step of the final pass with Cancel import, and saves the final transcript with its rows labelled Speaker and the time of the file, without keeping audio; the file is unchanged ({reading} | {transcribing} | {imported.Status} {imported.Started:O})");
        var notesFile = Path.Combine(notesFolder, NotesFolder.FileStem(imported) + ".md");
        var importedNotes = Directory.GetFiles(notesFolder).Select(Path.GetFileName).ToArray();
        check(importedNotes.SequenceEqual([Path.GetFileName(notesFile)]) && File.ReadAllText(notesFile) == NotesFolder.Content(archive.Load(imported.Id))
            && meetings.ListsOf(imported).Meeting.Find("notes-folder-failed") is null,
            $"in the window, with Write notes to a folder on, Import recording writes the notes of the imported meeting's saved final transcript to “{Path.GetFileName(notesFile)}” in the notes folder, as Stop and finish does ({string.Join(", ", importedNotes)})");

        main.ShowPage("History"); await Task.Delay(200);
        var history = Descendants(main).OfType<ListBox>().Single(list => AutomationProperties.GetName(list) == "Past meetings");
        var selected = history.SelectedItem is ListBoxItem { Tag: MeetingDocument shown } && shown.Id == imported.Id;
        var details = Descendants(main).OfType<TextBlock>().Any(block => block.IsVisible && block.Text.EndsWith(" · imported from “Vendor call.wav”"));
        Capture(main, Path.Combine(output, "history-imported-meeting.png"));
        var search = Descendants(main).OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == "Search meetings");
        search.Text = "delete the file"; await Task.Delay(150);
        var hits = meetings.SearchHitCount(imported.Id);
        search.Text = ""; await Task.Delay(100);
        Descendants(main).OfType<RadioButton>().Single(tab => tab.Content as string == "Notes").IsChecked = true; await Task.Delay(150);
        var notes = meetings.NotesState;
        Capture(main, Path.Combine(output, "history-imported-notes.png"));
        Descendants(main).OfType<RadioButton>().Single(tab => tab.Content as string == "Transcript").IsChecked = true; await Task.Delay(100);
        check(selected && details && hits > 0 && notes.Text.Length > 0 && notes.WriteButton is { Length: > 0 } && notes.Notices.Any(notice => notice.Key == NotesStatus.RuleBasedKey),
            $"in the window, the imported meeting is selected in History, says which file it came from, is found by the search and has notes on the Notes tab with Write notes like a recorded meeting ({hits} hits; {notes.WriteButton})");

        // Cancel import during the final pass leaves no meeting and writes no notes.
        main.ShowPage("Meetings"); await Task.Delay(100);
        var cancelledImport = meetings.ImportAsync(file);
        await WaitAsync(() => Progress() is { } step && (step.Contains("Detecting speech") || step.Contains("Transcribing")), 120);
        var cancelledAt = Progress() ?? "";
        cancel.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await cancelledImport;
        var cancelledCard = meetings.MeetingNotices.Notices.Find("meeting-ended");
        var notesAfterCancel = Directory.GetFiles(notesFolder).Select(Path.GetFileName).ToArray();
        check(cancelledCard is { Kind: NoticeKind.Note, Title: "Import cancelled" } && archive.List().All(document => document.Id == imported.Id || before.Contains(document.Id))
            && notesAfterCancel.SequenceEqual(importedNotes) && !meetings.IsRecording,
            $"in the window, Cancel import during the final pass says so, leaves no meeting and writes no notes to the notes folder ({cancelledAt} | {cancelledCard?.Title} | {string.Join(", ", notesAfterCancel)})");

        // Files that cannot become a meeting: each is refused with a card on the Meetings page and leaves no meeting and no notes.
        var folder = Path.GetDirectoryName(file)!;
        string Wave(string name, float[] samples)
        {
            var path = Path.Combine(folder, name);
            using (var writer = new WaveFileWriter(path, new WaveFormat(SpeechSegmentation.SampleRate, 16, 1))) writer.WriteSamples(samples, 0, samples.Length);
            return path;
        }
        var garbage = Path.Combine(folder, "Not audio.mp3"); await File.WriteAllTextAsync(garbage, "This is not audio.");
        var empty = Wave("Empty.wav", []);
        var silent = Wave("Silent.wav", new float[5 * SpeechSegmentation.SampleRate]);
        // A steady low hum above the silence level, without speech: Silero finds none, so the final pass writes no row.
        var hum = Wave("Hum.wav", Enumerable.Range(0, 5 * SpeechSegmentation.SampleRate).Select(index => 0.02f * MathF.Sin(2 * MathF.PI * 200 * index / SpeechSegmentation.SampleRate)).ToArray());
        var refusals = new List<string>();
        foreach (var refused in new[] { garbage, empty, silent, hum })
        {
            await meetings.ImportAsync(refused);
            refusals.Add(meetings.MeetingNotices.Notices.Find("meeting-import-refused") is { Kind: NoticeKind.Warning, Title: "Not imported" } card ? card.Detail ?? card.Text : "");
        }
        Capture(main, Path.Combine(output, "meetings-import-refused.png"));
        check(refusals[0].StartsWith("“Not audio.mp3” could not be read as audio: ") && refusals[1] == "“Empty.wav” holds no audio." && refusals[2] == "“Silent.wav” is silent, so there is nothing to transcribe."
            && refusals[3] == MeetingImport.NoSpeech(hum) && archive.List().All(document => document.Id == imported.Id || before.Contains(document.Id)) && !meetings.IsRecording
            && Directory.GetFiles(notesFolder).Select(Path.GetFileName).SequenceEqual(importedNotes),
            $"in the window, a file that cannot be read, one without audio, a silent one and one without speech are each refused with a card that says why, and none leaves a meeting or notes in the notes folder ({string.Join(" | ", refusals)})");
        meetings.MeetingNotices.Clear("meeting-import-refused");
        archive.Delete(imported.Id);
        meetings.Refresh();
        foreach (var path in new[] { file, garbage, empty, silent, hum }) File.Delete(path);
    }
}
