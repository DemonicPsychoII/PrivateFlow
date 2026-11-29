using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NAudio.Wave;
using PrivateFlow.Core;
using PrivateFlow.Windows;

namespace PrivateFlow.Verification;

internal static partial class WorkspaceVerification
{
    public static async Task RunAsync(string output)
    {
        Directory.CreateDirectory(output);
        var checks = new List<string>();
        void Check(bool condition, string name) { if (!condition) throw new InvalidOperationException(name); checks.Add(name); }
        var rescuedTimings = new List<string>();
        // Checks that could not run here, with the reason, named in the result and the log instead of passing unseen.
        var notChecked = new List<string>();
        try
        {
            var settings = Settings.Load();
            Check($"{0.42:P0} · {SpeechRuntime.Gigabytes(3_400_000_000)} GB · {12345:N0} · {new DateTime(2026, 11, 17):d MMM}" == "42% · 3.4 GB · 12,345 · 17 Nov",
                "numbers and dates in the English interface do not follow the region format of Windows");
            await VerifyPolishServerStopsAsync(output, Check);
            var health = await HealthChecks.SyntheticAsync(settings, CancellationToken.None); Check(health.Contains("passed"), "cold/warm synthetic ASR and VAD");
            var silence = await WhisperEngine.TranscribeChunkAsync(new float[32000], settings, CancellationToken.None);
            Check(silence.Segments.Count == 0, "Silero rejects generated silence");
            using (var cancel = new CancellationTokenSource())
            {
                var pending = WhisperEngine.TranscribeChunkAsync(new float[320000], settings, cancel.Token); cancel.Cancel();
                try { await pending; Check(false, "worker cancellation"); } catch (OperationCanceledException) { Check(true, "worker cancellation terminates request"); }
            }
            var wav = Path.Combine(output, "long-generated.wav");
            float[] speech = [];
            try
            {
                // Repeated generated speech exercises several chunk boundaries without a microphone.
                var sourceWav = Path.Combine(output, "source.wav");
                await GenerateAsync(sourceWav);
                using (var reader = new WaveFileReader(sourceWav))
                using (var writer = new WaveFileWriter(wav, reader.WaveFormat))
                {
                    var buffer = new byte[32000];
                    for (var i = 0; i < 5; i++) { reader.Position = 0; int read; while ((read = reader.Read(buffer, 0, buffer.Length)) > 0) writer.Write(buffer, 0, read); }
                }
                File.Delete(sourceWav);
                var (longResult, _) = await WhisperEngine.TranscribeSegmentsAsync(wav, settings, CancellationToken.None);
                Check(longResult.Seconds > 20 && longResult.Segments.Count > 1 && longResult.Text.Contains("not delete", StringComparison.OrdinalIgnoreCase), "long file uses bounded native chunks");
                var archive = new MeetingArchive(Path.Combine(Settings.Root, "verification-meetings"));
                var meeting = new MeetingDocument { Title = "Generated meeting", Status = "Interrupted" }; archive.Save(meeting);
                var chunk = new MeetingChunk { File = "mic-000000.wav", Channel = "mic", Offset = 0, Duration = longResult.Seconds };
                File.Copy(wav, archive.ChunkPath(meeting.Id, chunk.File)); meeting.Chunks.Add(chunk); archive.Save(meeting);
                await MeetingCapture.RetryAsync(archive, meeting, settings, CancellationToken.None);
                var restored = archive.Load(meeting.Id);
                Check(restored.Status == "Complete" && restored.Segments.Count > 1 && !File.Exists(archive.ChunkPath(meeting.Id, chunk.File)), "meeting recovery saves timestamps and removes processed audio when retention off");
                restored.Segments[0].Speaker = "Alex"; archive.Save(restored);
                Check(archive.Load(meeting.Id).Segments[0].Speaker == "Alex", "speaker edits persist"); archive.Delete(meeting.Id);
                MeetingDocument Saved(MeetingArchive target, MeetingDocument document)
                {
                    var chunk = new MeetingChunk { File = "mic-000000.wav", Channel = "mic", Offset = 0, Duration = longResult.Seconds };
                    target.Save(document); File.Copy(wav, target.ChunkPath(document.Id, chunk.File)); document.Chunks.Add(chunk); target.Save(document); return document;
                }
                // Stop on a capture that recorded nothing live: the same finalizing path a meeting takes after its recorders stop.
                var capture = new MeetingCapture(archive, settings, "Generated meeting", "en,es", "");
                Saved(archive, capture.Document);
                var reports = new List<(MeetingProgress Step, string Status)>();
                capture.Progressed += step => reports.Add((step, archive.Load(capture.Document.Id).Status));
                await capture.StopAsync(); capture.Dispose();
                var finalized = archive.Load(capture.Document.Id);
                var steps = reports.Select(report => report.Step.Step).Distinct().ToArray();
                Check(reports.Count > 0 && reports.Skip(1).All(report => report.Status == "Finalizing") && reports.Zip(reports.Skip(1)).All(pair => pair.Second.Step.Share >= pair.First.Step.Share)
                    && reports[^1].Step.Share == 1 && steps.First().StartsWith("Stopping capture") && steps.Any(step => step.StartsWith("Loading the model"))
                    && new[] { "Detecting speech · microphone", "Detecting languages · microphone", "Transcribing · microphone", "Saving the transcript" }.All(steps.Contains)
                    && finalized.Status == "Complete" && finalized.Segments.Count > 1 && archive.AudioBytes(finalized.Id) == 0,
                    $"Stop finalizes: named steps from stopping to saving ({string.Join(", ", steps)}), progress never falls and ends at 100 %, then Complete with the final transcript and no audio left");
                archive.Delete(finalized.Id);
                // The same Stop with Retain processed audio on: the final transcript is written and the audio stays with the meeting.
                var retainedSettings = settings.Snapshot(); retainedSettings.RetainMeetingAudio = true;
                var retainedCapture = new MeetingCapture(archive, retainedSettings, "Generated meeting", "en,es", "");
                Saved(archive, retainedCapture.Document);
                await retainedCapture.StopAsync(); retainedCapture.Dispose();
                var retained = archive.Load(retainedCapture.Document.Id);
                Check(retained is { Status: "Complete", RetainAudio: true } && retained.Segments.Count > 1 && archive.AudioBytes(retained.Id) > 0
                    && archive.Unfinished().All(document => document.Document.Id != retained.Id),
                    "with Retain processed audio on, Stop finalizes the same way and keeps the audio with the complete meeting, which is not offered as unfinished");
                archive.Delete(retained.Id);
                // Cancel while the final pass runs: at the microphone channel's first run, before the system channel.
                var cancelled = new MeetingCapture(archive, settings, "Generated meeting", "en,es", "");
                Saved(archive, cancelled.Document);
                File.Copy(wav, archive.ChunkPath(cancelled.Document.Id, "system-000000.wav"));
                cancelled.Document.Chunks.Add(new() { File = "system-000000.wav", Channel = "system", Offset = 0, Duration = longResult.Seconds });
                cancelled.Document.Segments.Add(new() { Start = 0, End = 2, Channel = "mic", Speaker = "You", Text = "Live preview line." }); archive.Save(cancelled.Document);
                cancelled.Progressed += step => { if (step.Step.StartsWith("Transcribing")) cancelled.CancelProcessing(MeetingArchive.FinishingCancelled); };
                await cancelled.StopAsync(); cancelled.Dispose();
                var kept = archive.Load(cancelled.Document.Id);
                Check(kept.Status == "Interrupted" && kept.Segments.Select(segment => segment.Text).SequenceEqual(["Live preview line."]) && kept.Chunks.All(chunk => File.Exists(archive.ChunkPath(kept.Id, chunk.File)))
                    && kept.UnfinishedReason == MeetingArchive.FinishingCancelled,
                    "Cancel during the final pass keeps the live preview and the audio for Re-transcribe and stores that finishing was cancelled");
                archive.Delete(kept.Id);
                // Cancel after the last decode, while the pass only has the transcript left to save.
                var late = new MeetingCapture(archive, settings, "Generated meeting", "en,es", "");
                Saved(archive, late.Document);
                late.Document.Segments.Add(new() { Start = 0, End = 2, Channel = "mic", Speaker = "You", Text = "Live preview line." }); archive.Save(late.Document);
                late.Progressed += step => { if (step.Step.StartsWith("Transcribing") && step.Share >= 1) late.CancelProcessing(MeetingArchive.FinishingCancelled); };
                await late.StopAsync(); late.Dispose();
                var keptLate = archive.Load(late.Document.Id);
                Check(keptLate.Status == "Interrupted" && keptLate.Segments.Select(segment => segment.Text).SequenceEqual(["Live preview line."]) && archive.AudioBytes(keptLate.Id) > 0,
                    "Cancel after the last decode still keeps the live preview and the audio");
                archive.Delete(keptLate.Id);
                var later = new MeetingCapture(archive, settings, "Generated meeting", "en,es", "");
                Saved(archive, later.Document);
                await later.StopAsync(true); later.Dispose();
                var keptForLater = archive.Load(later.Document.Id);
                Check(keptForLater.Status == "Interrupted" && keptForLater.UnfinishedReason == MeetingArchive.StoppedToFinishLater && archive.AudioBytes(keptForLater.Id) > 0,
                    "Stop; finish later keeps the audio and stores that the meeting was stopped to finish later");
                archive.Delete(keptForLater.Id);
                // A chunk whose write reached the disk but never the meeting's list.
                var unlisted = new MeetingCapture(archive, settings, "Generated meeting", "en,es", "");
                archive.Save(unlisted.Document); File.Copy(wav, archive.ChunkPath(unlisted.Document.Id, "mic-000000.wav") + ".partial");
                await unlisted.StopAsync(); unlisted.Dispose();
                var recoveredUnlisted = archive.Load(unlisted.Document.Id);
                Check(recoveredUnlisted.Status == "Complete" && recoveredUnlisted.Segments.Count > 1 && archive.AudioBytes(recoveredUnlisted.Id) == 0,
                    "Stop transcribes a saved chunk that is missing from the meeting's list before its audio is deleted");
                archive.Delete(recoveredUnlisted.Id);
                var unusable = Path.Combine(output, "unusable-meeting-model.bin"); await File.WriteAllTextAsync(unusable, "not a model");
                var speechModel = SpeechSetup.ModelName(settings.ModelPath);
                bool Transcribed(MeetingDocument document) => document.Status == "Complete" && document.Segments.Any(segment => segment.Text.Contains("not delete", StringComparison.OrdinalIgnoreCase));
                static bool Forward(IReadOnlyList<MeetingProgress> steps) => steps.Count > 0 && steps.Zip(steps.Skip(1)).All(pair => pair.Second.Share >= pair.First.Share) && steps[^1].Share == 1;
                var fallback = settings.Snapshot(); fallback.MeetingModelPath = unusable;
                var fallbackMeeting = Saved(archive, new MeetingDocument { Title = "Generated meeting", Status = "Interrupted" });
                var fallbackSteps = new List<MeetingProgress>();
                await MeetingCapture.RetryAsync(archive, fallbackMeeting, fallback, CancellationToken.None, new ProgressCallback<MeetingProgress>(fallbackSteps.Add));
                var fellBack = archive.Load(fallbackMeeting.Id);
                Check(Transcribed(fellBack) && fellBack.TranscriptModel == speechModel && fellBack.ModelFallback.StartsWith("The meeting model unusable-meeting-model.bin failed twice (Speech model could not load.")
                    && MeetingArchive.Notes(fellBack).StartsWith(fellBack.ModelFallback) && fallbackSteps.Count(step => step.Step == "Loading the model unusable-meeting-model.bin") == 2
                    && fallbackSteps.Any(step => step.Step.StartsWith("Trying unusable-meeting-model.bin again")) && fallbackSteps.Any(step => step.Step.StartsWith($"Finishing with {speechModel}")) && Forward(fallbackSteps),
                    $"a meeting model that cannot load is tried again, then the speech model finishes; the record and its notes say which model produced the transcript and why, and progress never falls ({fellBack.ModelFallback})");
                archive.Delete(fallbackMeeting.Id);
                var missing = settings.Snapshot(); missing.MeetingModelPath = Path.Combine(output, "missing-meeting-model.bin");
                var missingMeeting = Saved(archive, new MeetingDocument { Title = "Generated meeting", Status = "Interrupted" });
                await MeetingCapture.RetryAsync(archive, missingMeeting, missing, CancellationToken.None);
                Check(archive.Load(missingMeeting.Id) is { ModelFallback: "" } withoutMeetingModel && Transcribed(withoutMeetingModel) && withoutMeetingModel.TranscriptModel == speechModel,
                    "a missing meeting model leaves the final pass to the speech model, recorded without a fallback");
                archive.Delete(missingMeeting.Id);
                if (settings.EnginePath.Contains("cuda", StringComparison.OrdinalIgnoreCase))
                {
                    // A model larger than the GPU stands in for one that does not fit in the free GPU memory: the worker refuses it before
                    // reading it. Its length is set without writing data. Waiting for other programs to free memory is pointless for it, so the
                    // checks see the reason and the fallback without the wait; three final passes at once show the wait (docs/VALIDATION.md).
                    var oversized = Path.Combine(output, "oversized-model.bin");
                    using (var stream = File.Create(oversized)) stream.SetLength(16L << 30);
                    try
                    {
                        var shortSpeech = settings.Snapshot(); shortSpeech.ModelPath = oversized;
                        var dictationClock = System.Diagnostics.Stopwatch.StartNew(); var dictationError = "";
                        try { await DictationController.ConsumeAsync(System.Threading.Channels.Channel.CreateUnbounded<AudioChunk>().Reader, () => 0, shortSpeech, CancellationToken.None); }
                        catch (GpuMemoryException ex) { dictationError = ex.Message; }
                        Check(dictationError.StartsWith("Not enough free GPU memory for oversized-model.bin: ") && dictationError.EndsWith("The GPU has too little memory for this model.") && dictationClock.Elapsed.TotalSeconds < 20,
                            $"a dictation whose model does not fit in the free GPU memory ends while recording, within {dictationClock.Elapsed.TotalSeconds:0.0} s, and says why ({dictationError})");
                        var shortMeeting = settings.Snapshot(); shortMeeting.MeetingModelPath = oversized;
                        var memoryMeeting = Saved(archive, new MeetingDocument { Title = "Generated meeting", Status = "Interrupted" });
                        var memorySteps = new List<MeetingProgress>();
                        await MeetingCapture.RetryAsync(archive, memoryMeeting, shortMeeting, CancellationToken.None, new ProgressCallback<MeetingProgress>(memorySteps.Add));
                        var smaller = archive.Load(memoryMeeting.Id);
                        Check(Transcribed(smaller) && smaller.TranscriptModel == speechModel && smaller.ModelFallback.StartsWith("The meeting model oversized-model.bin needs about ")
                            && smaller.ModelFallback.Contains("GB of GPU memory, more than the ") && !memorySteps.Any(step => step.Step.StartsWith("Waiting for GPU memory"))
                            && memorySteps.Any(step => step.Step == $"Finishing with {speechModel}: not enough free GPU memory for oversized-model.bin") && Forward(memorySteps),
                            $"a meeting model larger than the GPU is refused before loading, without waiting, and the speech model finishes with the reason in the record, and progress never falls ({smaller.ModelFallback})");
                        archive.Delete(memoryMeeting.Id);
                        var nothingFits = settings.Snapshot(); nothingFits.ModelPath = oversized; nothingFits.MeetingModelPath = "";
                        var failedForMemory = Saved(archive, new MeetingDocument { Title = "Generated meeting", Status = "Interrupted" });
                        var memoryFailure = "";
                        try { await MeetingCapture.RetryAsync(archive, failedForMemory, nothingFits, CancellationToken.None); }
                        catch (InvalidOperationException ex) { memoryFailure = ex.Message; }
                        Check(memoryFailure.StartsWith("Not enough free GPU memory for oversized-model.bin") && memoryFailure.EndsWith("The GPU has too little memory for this model.") && archive.AudioBytes(failedForMemory.Id) > 0,
                            $"when no model fits, the final pass ends with the reason and keeps the audio ({memoryFailure})");
                        archive.Delete(failedForMemory.Id);
                    }
                    finally { File.Delete(oversized); }
                }
                var broken = settings.Snapshot(); broken.ModelPath = unusable; broken.MeetingModelPath = "";
                var failing = new MeetingCapture(archive, broken, "Generated meeting", "en,es", "");
                Saved(archive, failing.Document);
                var failureReported = "";
                try { await failing.StopAsync(); } catch (InvalidOperationException ex) { failureReported = ex.Message; }
                failing.Dispose();
                var failed = archive.Load(failing.Document.Id);
                Check(failed.Status == "Interrupted" && failed.UnfinishedReason.StartsWith("The final transcript failed: ") && failed.UnfinishedReason == failureReported && archive.AudioBytes(failed.Id) > 0,
                    $"a failing final pass keeps the audio and stores its message ({failed.UnfinishedReason})");
                archive.Delete(failed.Id);
                File.Delete(unusable);
                var panelArchive = new MeetingArchive(Path.Combine(Settings.Root, "meetings"));
                // Left by earlier runs: a complete meeting without retained audio that still has a chunk and an unfinished chunk write,
                // and an interrupted meeting.
                var leftover = Saved(panelArchive, new MeetingDocument { Title = "Generated meeting", Status = "Complete" });
                File.WriteAllBytes(panelArchive.ChunkPath(leftover.Id, "system-000003.wav") + ".partial", new byte[100]);
                var interrupted = Saved(panelArchive, new MeetingDocument { Title = "Generated meeting", Status = "Interrupted" });
                var messages = new List<string>(); var notifications = new List<string>();
                // The shared microphone and output selections of the audio settings, with synthetic devices.
                var microphoneChoice = new System.Windows.Controls.ComboBox { ItemsSource = new List<MicrophoneDevice> { new("", "Follow Windows default microphone"), new("synthetic-microphone", "Synthetic microphone") }, SelectedIndex = 0 };
                var outputChoice = new System.Windows.Controls.ComboBox { ItemsSource = new List<MicrophoneDevice> { new("", "Follow Windows default output"), new("synthetic-headset", "Synthetic headset") }, SelectedIndex = 0 };
                var shortcutSettingsOpened = 0; var meetingSettingsOpened = 0;
                // The notes model is never reached: completeNotes stands in for it, and behind it are an endpoint that cannot resolve and
                // a key variable that is not set. The settings file keeps them for the window opened further down.
                settings.RewriteEndpoint = "https://notes.invalid/v1"; settings.RewriteModel = "test-model";
                settings.RewriteKeyVariable = "PRIVATE_FLOW_VERIFICATION_KEY_" + Guid.NewGuid().ToString("N"); settings.MeetingNotesStyle = MeetingNotesStyle.Extractive; settings.SaveAs(settings);
                var notesCalls = 0; var notesRequest = ""; Func<CancellationToken, Task<string>> notesAnswer = _ => throw new InvalidOperationException("No notes answer is set.");
                // The install of the meeting notes model runs only in the window, under Settings → Models; checked there with a stand-in for the
                // setup script. Here its offers are inert, so nothing is downloaded.
                var notesInstall = new NotesModelInstall(new(new() { Content = MeetingsPanel.NotesInstallLabel }, new()), new(new() { Content = MeetingsPanel.NotesInstallLabel }, new()), () => false, () => null);
                // The page opens no real device here; the window owns the listener in the app.
                using var panelDevices = new MicrophoneDevices(System.Windows.Threading.Dispatcher.CurrentDispatcher);
                var panel = new MeetingsPanel(settings, panelDevices, microphoneChoice, outputChoice, messages.Add, notesInstall, (text, _) => notifications.Add(text), openShortcutSettings: () => shortcutSettingsOpened++,
                    openNotesSettings: () => meetingSettingsOpened++) { CompleteNotes = (_, user, token) => { notesCalls++; notesRequest = user; return notesAnswer(token); } };
                // Copy on the History page writes here instead of the clipboard of the desktop this runs on.
                var copied = new List<string>(); panel.WriteClipboard = copied.Add;
                // The Meetings page, the History page with its header search, the colour swatches and the meeting settings side by side, as one window shows them.
                var pagesGrid = new Grid();
                var historyColumn = new DockPanel(); DockPanel.SetDock(panel.HistorySearch, Dock.Top); historyColumn.Children.Add(panel.HistorySearch); historyColumn.Children.Add(panel.History);
                // The notes style, which the window shows under Models.
                var modelsColumn = panel.NotesStyleChoice;
                foreach (var (page, width) in new (FrameworkElement, double)[] { (panel, 420), (historyColumn, 860), (panel.SystemAudioColorChoice, 120), (panel.MeetingSettings.Content, 400), (modelsColumn, 400) })
                { pagesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) }); Grid.SetColumn(page, pagesGrid.Children.Count); pagesGrid.Children.Add(page); }
                var host = new Window { Content = pagesGrid, ShowActivated = false, Width = 1800, Height = 900, Left = SystemParameters.WorkArea.Left, Top = SystemParameters.WorkArea.Top };
                Check(panelArchive.AudioBytes(leftover.Id) == 0 && panelArchive.AudioBytes(interrupted.Id) > 0 && notifications.Count == 1 && notifications[0].StartsWith("1 meeting is not finished")
                    && panel.ShowsUnfinished && panel.UnfinishedText.Contains("of its audio is kept on this PC only to finish it"),
                    "at start, audio left in a complete meeting without retained audio is deleted; an unfinished meeting keeps its audio and is announced with its size");
                panelArchive.Delete(leftover.Id);
                host.Show();
                var pageWave = Descendants(host).OfType<MirroredWaveform>().Single();
                string Named(DependencyObject element) => System.Windows.Automation.AutomationProperties.GetName(element);
                // A chip's name carries its current choice, such as "Meeting languages: English only".
                System.Windows.Controls.Button Chip(string name) => Descendants(panel).OfType<System.Windows.Controls.Button>().Single(button => Named(button).StartsWith(name + ": "));
                // Picks an entry of a chip's menu, which opens in its own popup.
                void Choose(string chip, string entry)
                {
                    Press(Chip(chip));
                    var menu = PresentationSource.CurrentSources.OfType<System.Windows.Interop.HwndSource>().Select(source => source.RootVisual).OfType<Visual>().SelectMany(VisualDescendants)
                        .OfType<System.Windows.Controls.ContextMenu>().First(open => open.IsOpen);
                    menu.Items.OfType<System.Windows.Controls.MenuItem>().First(item => ((TextBlock)item.Header).Text == entry).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
                    menu.IsOpen = false;
                }
                string ChipText(string name) => Descendants(Chip(name)).OfType<TextBlock>().First().Text;
                var meetingTitle = Descendants(panel).OfType<System.Windows.Controls.TextBox>().Single(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Meeting title");
                var meetingTranscript = Descendants(panel).OfType<System.Windows.Controls.TextBox>().Single(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Meeting transcript");
                var shortcutLink = Descendants(panel).OfType<System.Windows.Documents.Hyperlink>().Single(link => Named(link) == "Set a meeting shortcut");
                var hintWithoutShortcut = System.Windows.Automation.AutomationProperties.GetName(panel.ShortcutHint);
                shortcutLink.RaiseEvent(new RoutedEventArgs(System.Windows.Documents.Hyperlink.ClickEvent));
                panel.ShowShortcut(["Ctrl", "Alt", "M"]);
                var hintWithShortcut = System.Windows.Automation.AutomationProperties.GetName(panel.ShortcutHint); var linkHiddenWithShortcut = !((FrameworkElement)shortcutLink.Parent).IsVisible;
                panel.ShowShortcut(null);
                Check(hintWithoutShortcut == "Start a meeting below" && shortcutSettingsOpened == 1 && hintWithShortcut == "Press Ctrl + Alt + M to start a meeting" && linkHiddenWithShortcut,
                    "the Meetings hint spells a set meeting shortcut as key caps; without one it links to the shortcut settings");
                Check(pageWave.IsVisible && pageWave.MicrophoneHeight == 0 && pageWave.SystemAudioHeight == 0 && meetingTitle.Text == MeetingVocabulary.DefaultTitle && meetingTranscript.IsReadOnly
                    && ChipText("Meeting microphone") == "Default microphone" && ChipText("Meeting system audio") == "Default output" && ChipText("Meeting audio") == "Audio deleted when final"
                    && ChipText("Meeting languages") == "English, German, Spanish" && Descendants(panel).OfType<System.Windows.Controls.Button>().Single(button => button.Content as string == "Start meeting").IsEnabled,
                    "the idle Meetings page shows the title, the read-only transcript, a flat wave, Start meeting and chips with the shared microphone, the output device, the languages and the audio choice");
                Check(Named(Chip("Meeting languages")) == "Meeting languages: English, German, Spanish" && Named(Chip("Meeting microphone")) == "Meeting microphone: Default microphone"
                    && Named(Chip("Meeting audio")) == "Meeting audio: Audio deleted when final", "the Meetings chips announce their current choice with their name");
                outputChoice.SelectedIndex = 1;
                var chosenOutputChip = ChipText("Meeting system audio"); var chosenOutput = panel.PlaybackChoice;
                outputChoice.SelectedIndex = 0;
                Check(new Settings().PlaybackDeviceId == "" && JsonSerializer.Deserialize<Settings>("{\"MicrophoneId\":\"older\"}")!.PlaybackDeviceId == "" && panel.PlaybackChoice == ""
                    && chosenOutputChip == "Synthetic headset" && chosenOutput == "synthetic-headset"
                    && MeetingCapture.PlaybackFallbackNotice("", "default-output", "Speakers") is null && MeetingCapture.PlaybackFallbackNotice("synthetic-headset", "synthetic-headset", "Synthetic headset") is null,
                    "the output device follows the Windows default by default and in older settings files; a chosen output shows on its chip and is recorded without a notice while connected");
                var indicator = Descendants(host).OfType<TextBlock>().First(block => block.Text.StartsWith("Meeting recorder idle"));
                var texts = new List<(double Seconds, string Text)>(); var clock = System.Diagnostics.Stopwatch.StartNew();
                System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock)).AddValueChanged(indicator, (_, _) => texts.Add((clock.Elapsed.TotalSeconds, indicator.Text)));
                void Click(string content)
                {
                    var button = Descendants(host).OfType<System.Windows.Controls.Button>().First(button => button.Content as string == content);
                    if (!button.IsEnabled) throw new InvalidOperationException($"“{content}” is not available.");
                    button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                }
                // What Save preferences in the window does with the meeting defaults and the colour this panel shows.
                void SaveMeetingPreferences()
                {
                    var shown = settings.Snapshot(); foreach (var control in panel.PreferenceControls) control.Read(shown);
                    var changed = PreferenceSections.Changed(shown, settings);
                    settings.SaveAs(shown); panel.PreferencesStored(changed);
                }
                var meetingList = Descendants(host).OfType<System.Windows.Controls.ListBox>().Single(list => Named(list) == "Past meetings");
                System.Windows.Controls.ListBoxItem Listed(string id) => meetingList.Items.OfType<System.Windows.Controls.ListBoxItem>().First(item => ((MeetingDocument)item.Tag).Id == id);
                // Selected by its id: a complete meeting left in the folder would ask for confirmation before Re-transcribe.
                void SelectMeeting(string id) => meetingList.SelectedItem = Listed(id);
                void Menu(string entry)
                {
                    var more = Descendants(host).OfType<System.Windows.Controls.Button>().Single(button => Named(button) == "More meeting actions");
                    if (!more.IsEnabled) throw new InvalidOperationException($"“{entry}” is not available.");
                    more.ContextMenu.Items.OfType<System.Windows.Controls.MenuItem>().First(item => ((TextBlock)item.Header).Text == entry).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
                }
                SelectMeeting(interrupted.Id);
                // A choice changed on the Meetings page before the pass, and defaults saved under Settings while it runs.
                Choose("Meeting audio", "Keep the audio to re-transcribe later");
                Menu("Re-transcribe");
                var finishingOlder = panel.IsRecording;
                System.Windows.Controls.ComboBox Selector(string name) => Descendants(host).OfType<System.Windows.Controls.ComboBox>().Single(box => Named(box) == name);
                Selector("Default meeting languages").SelectedItem = Selector("Default meeting languages").Items.OfType<ComboBoxItem>().Single(item => (string)item.Tag == "en");
                SaveMeetingPreferences();
                var chipDuringPass = ChipText("Meeting languages");
                await WaitAsync(() => !panel.IsRecording, 600);
                Check(texts.Any(text => text.Text.StartsWith("Finishing the transcript · ")) && panelArchive.Load(interrupted.Id).Status == "Complete" && panelArchive.AudioBytes(interrupted.Id) == 0
                    && indicator.Text.StartsWith("Meeting recorder idle") && !panel.ShowsUnfinished, "Re-transcribe on the History page shows its progress on the Meetings page, completes an interrupted meeting and deletes its audio");
                Check(panel.SelectedMeeting is { Status: "Complete" } shownAfterPass && shownAfterPass.Id == interrupted.Id
                    && meetingList.Items.OfType<System.Windows.Controls.ListBoxItem>().Where(item => item.Tag is MeetingDocument listed && listed.Id == interrupted.Id).All(item => ReferenceEquals(item.Tag, shownAfterPass)),
                    "after a final pass the History list holds the same finished meeting the page shows, not an older copy that could be saved over it");
                Check(finishingOlder && chipDuringPass == "English, German, Spanish" && Settings.Load().MeetingLanguages == "en" && ChipText("Meeting languages") == "English only" && panel.SelectedLanguages == "en"
                    && ChipText("Meeting audio") == "Audio kept for re-transcribe",
                    "defaults saved under Settings while an older meeting is finished become the Meetings page's choices when the pass ends, and a choice changed on the page before stays");
                Choose("Meeting audio", "Delete the audio once the transcript is final");
                panelArchive.Delete(interrupted.Id);

                // The History page: two meetings that say the searched time, one that does not and one past its retention.
                MeetingDocument Archived(string title, DateTimeOffset ended, params string[] lines)
                {
                    var document = new MeetingDocument
                    {
                        Title = title, Status = "Complete", Started = ended.AddMinutes(-25), Ended = ended, MicrophoneDevice = "Synthetic headset microphone", PlaybackDevice = "Synthetic speakers",
                        // Chunks with sound, as a recorded meeting has; their audio was deleted once the transcript was final.
                        Chunks = [new() { File = "mic-000000.wav", Channel = "mic", Offset = 0, Duration = 1500, Transcribed = true, Peak = .5 }, new() { File = "system-000000.wav", Channel = "system", Offset = 0, Duration = 1500, Transcribed = true, Peak = .5 }],
                        Segments = [.. lines.Select((text, index) => new MeetingSegment { Start = 10 * index + 250, End = 10 * index + 256, Speaker = index % 2 == 0 ? "You" : "Remote speaker", Channel = index % 2 == 0 ? "mic" : "system", Text = text })]
                    };
                    panelArchive.Save(document); return document;
                }
                var design = Archived("Design review", DateTimeOffset.UtcNow.AddMinutes(-5), "Can we do the demo before lunch?", "Lunch is at 12:30, so eleven would be safer.", "Eleven then. I will send the invite.",
                    "Do we need the lab?", "Yes, book room 4 for the demo.", "The train leaves at twelve thirty, I have to go.", "Fine, we continue on Thursday.");
                var supplier = Archived("Supplier call", DateTimeOffset.UtcNow.AddDays(-1), "The parts arrive on Friday.", "Call me back at 1230 about the invoice.", "Will do.");
                var weekly = Archived("Weekly sync", DateTimeOffset.UtcNow.AddDays(-2), "Nothing new this week.");
                var expired = Archived("Old planning", DateTimeOffset.UtcNow.AddDays(-400), "That was long ago.");
                // History names the day of a start as of when it lists it, so a run that crosses midnight lists "Design review" as Today
                // or as Yesterday; a label read now was made at some moment since this one.
                var listedFrom = DateTimeOffset.Now;
                bool NamesDesignStart(string text, string prefix) => new[] { listedFrom, DateTimeOffset.Now }.Any(now => text.StartsWith(prefix + MeetingHistory.When(design.Started, now) + " "));
                panel.Refresh();
                System.Windows.Controls.RadioButton Tab(string name) => Descendants(host).OfType<System.Windows.Controls.RadioButton>().Single(tab => tab.Content as string == name);
                var transcriptRows = Descendants(host).OfType<System.Windows.Controls.DataGrid>().Single(grid => Named(grid) == "Meeting transcript rows");
                SelectMeeting(design.Id); await Task.Delay(100);
                Check(panel.SelectedMeeting?.Id == design.Id && transcriptRows.Items.Count == 7 && Tab("Transcript").IsChecked == true && !transcriptRows.IsReadOnly
                    && new[] { design, supplier, weekly, expired }.All(document => meetingList.Items.OfType<System.Windows.Controls.ListBoxItem>().Any(item => ((MeetingDocument)item.Tag).Id == document.Id))
                    && NamesDesignStart(Named(Listed(design.Id)), "Design review, ") && Named(Listed(design.Id)).Contains(" · 25 min"),
                    "the History page lists past meetings with date and length and shows the selected one's editable transcript on the Transcript tab");
                var searchBox = Descendants(host).OfType<System.Windows.Controls.TextBox>().Single(box => Named(box) == "Search meetings");
                var onlySelected = Descendants(host).OfType<System.Windows.Controls.CheckBox>().Single(box => Named(box) == "Search only the selected meeting");
                Tab("Notes").IsChecked = true;
                searchBox.Text = "twelve thirty"; await Task.Delay(100);
                bool Highlighted(MeetingSegment segment) => transcriptRows.ItemContainerGenerator.ContainerFromItem(segment) is DataGridRow row && row.Background == WorkspacePages.Theme<System.Windows.Media.Brush>("HitRow");
                // The page's own copies of the rows, loaded from the archive.
                var shownRows = panel.SelectedMeeting!.Segments.OrderBy(segment => segment.Start).ToArray();
                var designHits = shownRows.Where(segment => segment.Text.Contains("12:30") || segment.Text.Contains("twelve thirty")).ToArray();
                Check(meetingList.Items.Count == 2 && Named(Listed(design.Id)).Contains(" · 2 hits") && Named(Listed(supplier.Id)).Contains(" · 1 hit") && panel.SearchHitCount(weekly.Id) == 0
                    && panel.HighlightedRows.OrderBy(segment => segment.Start).SequenceEqual(designHits) && designHits.All(Highlighted) && !Highlighted(shownRows[0]) && Tab("Transcript").IsChecked == true
                    && onlySelected.Visibility == Visibility.Visible,
                    $"a search lists only the meetings that say it with their hit counts, and the transcript highlights the hit rows (listed {string.Join(" | ", meetingList.Items.OfType<System.Windows.Controls.ListBoxItem>().Select(Named))}; highlighted {string.Join(", ", panel.HighlightedRows.Select(segment => segment.Start))}; shown {string.Join(", ", designHits.Select(Highlighted))}; first row {Highlighted(shownRows[0])}; transcript tab {Tab("Transcript").IsChecked}; toggle {onlySelected.Visibility})");
                var firstHit = shownRows[1];
                Check(new[] { shownRows[0], firstHit, shownRows[2] }.All(segment => transcriptRows.ItemContainerGenerator.ContainerFromItem(segment) is DataGridRow { IsVisible: true }),
                    "the first hit is in view with the row before and the row after it");
                onlySelected.IsChecked = true; await Task.Delay(50);
                var limited = (Count: meetingList.Items.Count, Supplier: panel.SearchHitCount(supplier.Id), Design: panel.SearchHitCount(design.Id));
                onlySelected.IsChecked = false;
                var unlimited = meetingList.Items.Count;
                searchBox.Text = ""; await Task.Delay(50);
                Check(limited == (1, 0, 2) && unlimited == 2 && meetingList.Items.Count >= 4 && panel.HighlightedRows.Count == 0 && !shownRows.Any(Highlighted) && onlySelected.Visibility == Visibility.Collapsed,
                    "Only this meeting limits the search to the selected meeting, and clearing the search lists every meeting again without highlights");
                searchBox.Text = "twelve thirty"; onlySelected.IsChecked = true; searchBox.Text = ""; await Task.Delay(50);
                Check(onlySelected.IsChecked == false && onlySelected.Visibility == Visibility.Collapsed, "clearing the search also clears Only this meeting, so it never limits a later search while hidden");
                // A row edited on the page and not saved. Unsaved edits are compared with the meeting on disk, so no way of leaving the meeting and
                // coming back makes them look saved.
                var saveEditsButton = Descendants(host).OfType<System.Windows.Controls.Button>().Single(button => button.Content as string == "Save edits");
                bool SaveEditsProminent() => ReferenceEquals(saveEditsButton.Style, WorkspacePages.Theme("Primary"));
                var quietWithoutEdits = !SaveEditsProminent();
                var editedRow = panel.SelectedMeeting!.Segments.OrderBy(segment => segment.Start).First(); var originalText = editedRow.Text;
                editedRow.Text = originalText + " Edited on the page.";
                SelectMeeting(supplier.Id); await Task.Delay(50);
                var askedToLeave = Question() is { } leaveQuestion && Descendants(leaveQuestion).OfType<TextBlock>().Any(block => block.Text == "“Design review” has edits you have not saved. Discard them and open “Supplier call”?");
                if (Question() is not null) Press(Answer("Cancel"));
                await WaitAsync(() => Question() is null, 5);
                var editsKeptAfterCancel = panel.SelectedMeeting?.Id == design.Id && editedRow.Text.EndsWith("Edited on the page.") && meetingList.SelectedItem == Listed(design.Id) && SaveEditsProminent();
                Check(quietWithoutEdits && askedToLeave && editsKeptAfterCancel,
                    "Save edits is quiet without changes and prominent with them; choosing another meeting with unsaved edits asks first, and Cancel keeps the meeting and its edits");
                searchBox.Text = "invoice"; await Task.Delay(50);
                var keptWithEdits = panel.SelectedMeeting?.Id == design.Id && meetingList.Items.Count == 1 && Named(Listed(supplier.Id)).Contains(" · 1 hit")
                    && panel.SelectedNotices.Shown.Any(notice => notice.Key == "history-unsaved-edits" && notice.Text.StartsWith("“Design review” stays open."));
                searchBox.Text = ""; panel.Refresh(); await Task.Delay(50);
                var keptAfterRefresh = panel.SelectedMeeting?.Id == design.Id && panel.SelectedMeeting.Segments.Any(segment => segment.Text.EndsWith("Edited on the page."))
                    && !panelArchive.Load(design.Id).Segments.Any(segment => segment.Text.EndsWith("Edited on the page."));
                searchBox.Text = "invoice"; await Task.Delay(50);
                Click("Save edits"); await Task.Delay(50);
                var savedDuringSearch = panel.SelectedMeeting?.Id == design.Id && panelArchive.Load(design.Id).Segments.Any(segment => segment.Text.EndsWith("Edited on the page.")) && !SaveEditsProminent();
                editedRow.Text = originalText; Click("Save edits"); searchBox.Text = "";
                Check(keptWithEdits && keptAfterRefresh && savedDuringSearch,
                    "a search that leaves out a meeting with unsaved edits keeps it shown and says why, a refresh keeps the edits, and saving during the search keeps the meeting shown");
                editedRow.Text = originalText + " Edited on the page.";
                SelectMeeting(supplier.Id); await Task.Delay(50);
                if (Question() is not null) Press(Answer("Discard edits"));
                await WaitAsync(() => panel.SelectedMeeting?.Id == supplier.Id, 5);
                var leftAfterDiscard = panel.SelectedMeeting?.Id == supplier.Id;
                SelectMeeting(design.Id); await Task.Delay(50);
                var reopenedSaved = Question() is null && panel.SelectedMeeting?.Id == design.Id && panel.SelectedMeeting.Segments.OrderBy(segment => segment.Start).First().Text == originalText && !SaveEditsProminent();
                searchBox.Text = "invoice"; await Task.Delay(50);
                var switchedWithoutEdits = panel.SelectedMeeting?.Id == supplier.Id;
                searchBox.Text = ""; SelectMeeting(design.Id); await Task.Delay(50);
                Check(leftAfterDiscard && reopenedSaved && switchedWithoutEdits,
                    "Discard edits opens the other meeting and reopening shows the saved transcript; without edits a search opens the first meeting with hits");
                // Rename, with a row edited on the page and not saved: the title is saved at once on its own, the row stays unsaved.
                var renameButton = Descendants(host).OfType<System.Windows.Controls.Button>().Single(button => Named(button) == "Rename meeting");
                var titleBox = Descendants(host).OfType<System.Windows.Controls.TextBox>().Single(box => Named(box) == "Title of the selected meeting");
                void Key(UIElement element, System.Windows.Input.Key key) =>
                    element.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(element)!, 0, key) { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
                var transcriptColumn = transcriptRows.Columns.Single(column => column.Header as string == "Transcript");
                string ShownText(MeetingSegment segment) => (transcriptColumn.GetCellContent(segment) as TextBlock)?.Text ?? "";
                Task EditRow(MeetingSegment segment, string text) => EditTranscriptRowAsync(transcriptRows, segment, text);
                var unsavedRow = panel.SelectedMeeting!.Segments.OrderBy(segment => segment.Start).First();
                await EditRow(unsavedRow, originalText + " Not saved yet.");
                var rowEdited = unsavedRow.Text == originalText + " Not saved yet." && ShownText(unsavedRow) == unsavedRow.Text && SaveEditsProminent();
                Press(renameButton); await Task.Delay(50);
                var editorOpened = titleBox.IsVisible && !renameButton.IsVisible && titleBox.Text == "Design review" && titleBox.SelectedText == "Design review";
                titleBox.Text = "Discarded title"; Key(titleBox, System.Windows.Input.Key.Escape); await Task.Delay(50);
                var escapeKeeps = !titleBox.IsVisible && renameButton.IsVisible && panelArchive.Load(design.Id).Title == "Design review" && panel.SelectedMeeting!.Title == "Design review";
                Press(renameButton); titleBox.Text = "Discarded title";
                Press(Descendants(host).OfType<System.Windows.Controls.Button>().Single(button => Named(button) == "Cancel renaming")); await Task.Delay(50);
                var cancelKeeps = !titleBox.IsVisible && panelArchive.Load(design.Id).Title == "Design review";
                Press(renameButton); titleBox.Text = "  Design review with Acme  ";
                Click("Rename"); await Task.Delay(50);
                var renamedOnDisk = panelArchive.Load(design.Id);
                var renamedSaved = renamedOnDisk.Title == "Design review with Acme" && panel.SelectedMeeting!.Title == "Design review with Acme" && !titleBox.IsVisible
                    && NamesDesignStart(Named(Listed(design.Id)), "Design review with Acme, ") && messages[^1] == "Meeting renamed to “Design review with Acme”.";
                var rowOnDisk = renamedOnDisk.Segments.OrderBy(segment => segment.Start).First().Text == originalText;
                var rowShown = unsavedRow.Text == originalText + " Not saved yet." && ShownText(unsavedRow) == unsavedRow.Text;
                var rowUnsaved = SaveEditsProminent();
                searchBox.Text = "twelve thirty"; await Task.Delay(50);
                var searchNamesIt = Named(Listed(design.Id)).StartsWith("Design review with Acme, ") && panel.SelectedMeeting?.Id == design.Id;
                searchBox.Text = ""; await Task.Delay(50);
                var promptNamesIt = MeetingTranscriber.Prompt(panelArchive.Load(design.Id), settings).Contains("Design review with Acme");
                Check(rowEdited && editorOpened && escapeKeeps && cancelKeeps && renamedSaved && rowOnDisk && rowShown && rowUnsaved && searchNamesIt && promptNamesIt,
                    $"Rename edits the title in place; Escape and Cancel keep it; Rename saves the trimmed title at once and the list, a search and the prompt of the next Re-transcribe name it, while a row edited and not saved stays unsaved (row edited {rowEdited}, opened {editorOpened}, Escape {escapeKeeps}, Cancel {cancelKeeps}, saved {renamedSaved}, row on disk {rowOnDisk}, row shown {rowShown}, Save edits {rowUnsaved}, search {searchNamesIt}, prompt {promptNamesIt})");
                // Copy takes what the tab shows, as the export writes it, without saving; the notes cite their rows with the new title.
                var copyTranscriptButton = Descendants(host).OfType<System.Windows.Controls.Button>().Single(button => button.Content as string == "Copy transcript");
                Click("Copy transcript");
                var transcriptCopied = copied.Count == 1 && copied[0] == MeetingArchive.ExportText(panel.SelectedMeeting!) && copied[0].Contains("] You: " + originalText + " Not saved yet.")
                    && messages[^1] == "Transcript copied. Paste it into the app you choose." && panelArchive.Load(design.Id).Segments.OrderBy(segment => segment.Start).First().Text == originalText;
                Tab("Notes").IsChecked = true; await Task.Delay(50);
                var notesLabelled = copyTranscriptButton.Content as string == "Copy notes" && Named(copyTranscriptButton) == "Copy notes";
                Click("Copy notes");
                var notesCopied = copied.Count == 2 && copied[1] == MeetingHistory.ExportedNotes(panel.SelectedMeeting!) && copied[1].StartsWith(ExtractiveNotes.Header) && copied[1].Contains("[Design review with Acme · 00:0")
                    && messages[^1] == "Notes copied. Paste them into the app you choose.";
                panel.WriteClipboard = _ => throw new System.Runtime.InteropServices.COMException("The clipboard is held by another program.");
                Click("Copy notes");
                var busyCard = panel.SelectedNotices.Shown.Any(notice => notice is { Key: "history-copy-failed", Kind: NoticeKind.Error, Title: "Not copied" });
                panel.WriteClipboard = copied.Add; Click("Copy notes");
                var busyCleared = !panel.SelectedNotices.Shown.Any(notice => notice.Key == "history-copy-failed") && copied.Count == 3;
                Check(transcriptCopied && notesLabelled && notesCopied && busyCard && busyCleared,
                    $"Copy transcript copies the TXT export's text with the rows as shown and saves nothing; on the Notes tab it is Copy notes and copies the Markdown export, citing the new title; a busy clipboard is an error card that the next Copy ends (transcript {transcriptCopied}, label {notesLabelled}, notes {notesCopied}, busy {busyCard}, cleared {busyCleared})");
                Tab("Transcript").IsChecked = true;
                await EditRow(unsavedRow, originalText);
                Press(renameButton); titleBox.Text = "Design review"; Key(titleBox, System.Windows.Input.Key.Enter); await Task.Delay(50);
                Check(panelArchive.Load(design.Id).Title == "Design review" && !titleBox.IsVisible && panel.SelectedMeeting?.Title == "Design review", "Enter in the title saves the rename too");
                // Export with unsaved edits asks first; a stand-in for the Save dialog of Windows names a file in the data folder.
                var exportFile = Path.Combine(Settings.Root, "export-check.txt"); var exportPicks = 0;
                panel.ChooseExportFile = _ => { exportPicks++; return exportFile; };
                var exportedRow = panel.SelectedMeeting!.Segments.OrderBy(segment => segment.Start).First();
                exportedRow.Text = originalText + " Edited before export.";
                bool SavedWithExportEdit() => panelArchive.Load(design.Id).Segments.Any(segment => segment.Text.EndsWith("Edited before export."));
                ChooseExport(host, "Transcript (.txt)"); await Task.Delay(50);
                var exportQuestion = Question() is { } askedExport ? Descendants(askedExport).OfType<TextBlock>().Select(block => block.Text).ToList() : [];
                if (Question() is not null) RaiseKey(Answer("Save"), System.Windows.Input.Key.Escape);
                await WaitAsync(() => Question() is null, 5);
                var backExportsNothing = exportPicks == 0 && !File.Exists(exportFile) && panel.HasUnsavedEdits() && !SavedWithExportEdit();
                ChooseExport(host, "Transcript (.txt)"); await Task.Delay(50);
                if (Question() is not null) Press(Answer("Don't save"));
                await WaitAsync(() => File.Exists(exportFile), 5);
                var exportedWithoutSaving = File.Exists(exportFile) ? File.ReadAllText(exportFile) : "";
                var keptUnsavedAfterExport = panel.HasUnsavedEdits() && panel.SelectedMeeting?.Id == design.Id && exportedRow.Text.EndsWith("Edited before export.") && !SavedWithExportEdit();
                File.Delete(exportFile);
                ChooseExport(host, "Transcript (.txt)"); await Task.Delay(50);
                if (Question() is not null) Press(Answer("Save"));
                await WaitAsync(() => File.Exists(exportFile), 5);
                var exportedAfterSaving = File.Exists(exportFile) ? File.ReadAllText(exportFile) : "";
                Check(exportQuestion.SequenceEqual(["Save your changes?", "Your edits to the transcript of “Design review” are not saved yet. Don't save exports the saved transcript and keeps your edits on this page."])
                    && backExportsNothing && exportedWithoutSaving.Contains(originalText) && !exportedWithoutSaving.Contains("Edited before export.") && keptUnsavedAfterExport
                    && exportedAfterSaving.Contains(originalText + " Edited before export.") && SavedWithExportEdit() && !SaveEditsProminent() && exportPicks == 2,
                    $"Export with unsaved edits asks “Save your changes?” first: Escape exports nothing, Don't save exports the saved transcript and keeps the edits unsaved, Save saves and exports them ({string.Join(" | ", exportQuestion)})");
                File.Delete(exportFile);
                exportedRow.Text = originalText; Click("Save edits");
                var silentHeadset = Archived("Silent headset", DateTimeOffset.UtcNow.AddMinutes(-40), "The parts arrive on Friday.");
                silentHeadset.Chunks[0].Peak = 0; panelArchive.Save(silentHeadset); panel.Refresh();
                SelectMeeting(silentHeadset.Id); Tab("Notes").IsChecked = true; await Task.Delay(50);
                var silentNotes = panel.NotesState.Text;
                Check(silentNotes.StartsWith("The microphone “Synthetic headset microphone” delivered no sound") && !silentNotes.Contains(ExtractiveNotes.Header) && silentNotes.Contains(ExtractiveNotes.SummaryHeading),
                    "the Notes tab drops the header of the rule-based notes also after a line about a silent channel, and keeps that line");
                // The card that the notes list no action items ends only when a calendar export finds some and writes its file.
                var calendarExport = Path.Combine(Settings.Root, "no-action-items-check"); string? exportTo = calendarExport;
                panel.ChooseExportFile = _ => exportTo;
                bool NoActionItemsCard() => panel.SelectedNotices.Shown.Any(notice => notice.Key == "history-no-action-items");
                ChooseExport(host, "Action items as calendar tasks (.ics)"); await Task.Delay(50);
                var cardWithoutItems = NoActionItemsCard() && !File.Exists(calendarExport);
                ChooseExport(host, "Transcript (.txt)"); await Task.Delay(50);
                var cardAfterTranscript = NoActionItemsCard() && File.Exists(calendarExport); File.Delete(calendarExport);
                Tab("Transcript").IsChecked = true; panel.SelectedMeeting!.Segments[0].Text = "I'll send the report tomorrow."; Click("Save edits");
                exportTo = null; ChooseExport(host, "Action items as calendar tasks (.ics)"); await Task.Delay(50);
                var cardWhenNotChosen = NoActionItemsCard();
                exportTo = calendarExport; ChooseExport(host, "Action items as calendar tasks (.ics)"); await Task.Delay(50);
                Check(cardWithoutItems && cardAfterTranscript && cardWhenNotChosen && !NoActionItemsCard() && File.Exists(calendarExport) && File.ReadAllText(calendarExport).Contains("BEGIN:VTODO"),
                    $"the card that a meeting has no action items stays through another export and a calendar export without a file, and ends with the calendar export that writes the tasks (no items {cardWithoutItems}, transcript {cardAfterTranscript}, no file {cardWhenNotChosen})");
                File.Delete(calendarExport); panel.ChooseExportFile = null;
                panelArchive.Delete(silentHeadset.Id); panel.Refresh(); SelectMeeting(design.Id);
                Tab("Notes").IsChecked = true;
                static string Readable(string notes, string title) => string.Concat(MeetingHistory.ReadableNotes(notes, title).Select(piece => piece.Text));
                static string RuleNotesShown(MeetingDocument document) => Readable(MeetingHistory.RuleNotesOnPage(document), document.Title);
                var extractiveNotes = panel.NotesState;
                var notesLink = Descendants(host).OfType<System.Windows.Documents.Hyperlink>().Single(link => Named(link) == "Choose how notes are written");
                notesLink.RaiseEvent(new RoutedEventArgs(System.Windows.Documents.Hyperlink.ClickEvent));
                Check(KeysOf(extractiveNotes.Notices).SequenceEqual([NotesStatus.RuleBasedKey]) && extractiveNotes.Notices[0] is { Kind: NoticeKind.Warning } && extractiveNotes.Notices[0].Text == NotesStatus.RuleNotesCaveat
                    && Descendants(panel.NotesNotices).Contains(notesLink) && panel.NotesNotices.Toggle is null
                    && extractiveNotes.Text == RuleNotesShown(design) && extractiveNotes.WriteButton is null && extractiveNotes.WrittenBy is null && meetingSettingsOpened == 1 && notesCalls == 0,
                    "the Notes tab shows the rule-based notes at once under one warning card with a link that opens the notes setting, and offers no model by default");
                // Dismissed, the caveat stays away while the page is redrawn and comes back when the meeting is opened again; the notes stay as they are.
                panel.NotesNotices.DismissButtons[0].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                var caveatDismissed = panel.NotesState.Notices.Count == 0 && panel.NotesState.Text == RuleNotesShown(design);
                Tab("Transcript").IsChecked = true; Tab("Notes").IsChecked = true; panel.Refresh();
                var caveatStaysAway = panel.NotesState.Notices.Count == 0;
                SelectMeeting(supplier.Id); SelectMeeting(design.Id); Tab("Notes").IsChecked = true;
                Check(caveatDismissed && caveatStaysAway && KeysOf(panel.NotesState.Notices).SequenceEqual([NotesStatus.RuleBasedKey]),
                    "the x of the rule-based caveat hides it without changing the notes, a redraw keeps it away, and opening the meeting again shows it again");
                Descendants(host).OfType<System.Windows.Controls.RadioButton>().Single(option => Named(option) == "Meeting notes: API").IsChecked = true;
                SaveMeetingPreferences();
                var apiNotes = panel.NotesState;
                const string WriteWithApi = "Write notes with test-model at notes.invalid";
                Check(Settings.Load().MeetingNotesStyle == MeetingNotesStyle.Api && apiNotes.WriteButton == WriteWithApi && KeysOf(apiNotes.Notices).SequenceEqual([NotesStatus.RuleBasedKey]) && notesCalls == 0,
                    "with the API style chosen under Meeting defaults, the button names the model and the host the transcript would go to, and nothing is sent before it is pressed");
                notesAnswer = _ => Task.FromException<string>(new InvalidOperationException("The stub endpoint refused the request."));
                Click(WriteWithApi);
                await WaitAsync(() => !panel.NotesState.Running, 10);
                var failedNotes = panel.NotesState;
                Check(notesCalls == 1 && KeysOf(failedNotes.Notices).SequenceEqual([NotesStatus.FailedKey, NotesStatus.RuleBasedKey])
                    && failedNotes.Notices[0] is { Kind: NoticeKind.Error, Title: "Notes could not be written", Text: "The stub endpoint refused the request. The rule-based draft shows." }
                    && failedNotes.Text == RuleNotesShown(design) && panelArchive.Load(design.Id).WrittenNotes is null
                    && messages[^1] == "Writing the notes for “Design review” ended; its Notes tab says how." && panel.NotesNotices.Toggle?.Content as string == "1 more · show all",
                    "a failing model call keeps the rule-based notes and puts an error card with the reason in front of the caveat, piled with “1 more · show all”; the status line names no error, and nothing is stored");
                // The model finds nothing to note, as in a short test meeting: a result, said in one neutral line, not a failure.
                notesAnswer = _ => Task.FromResult("""{"summary": ["A short test of the recording."], "decisions": [], "actionItems": [], "openQuestions": [], "timesMentioned": []}""");
                Click(WriteWithApi);
                await WaitAsync(() => !panel.NotesState.Running, 10);
                var nothingFound = panel.NotesState;
                Check(notesCalls == 2 && KeysOf(nothingFound.Notices).SequenceEqual([NotesStatus.NothingFoundKey, NotesStatus.RuleBasedKey])
                    && nothingFound.Notices[0] is { Kind: NoticeKind.Note, Text: "test-model through the API found no decisions, action items, open questions or times in this meeting." }
                    && nothingFound.Text == RuleNotesShown(design) && panelArchive.Load(design.Id).WrittenNotes is null,
                    "an answer without points is a result: a note card says the model found nothing to note, the rule-based notes keep their caveat card, and a summary alone is not stored");
                notesAnswer = async token => { await Task.Delay(Timeout.Infinite, token); return ""; };
                Click(WriteWithApi);
                var runningNotes = panel.NotesState;
                SelectMeeting(supplier.Id);
                var usableWhileWriting = panel.SelectedMeeting?.Id == supplier.Id && !panel.IsRecording && panel.NotesState.Running;
                SelectMeeting(design.Id);
                Press(Descendants(host).OfType<System.Windows.Controls.Button>().Single(button => Named(button) == "Cancel writing notes"));
                await WaitAsync(() => !panel.NotesState.Running, 5);
                Check(notesCalls == 3 && runningNotes.Running && runningNotes.WriteButton is not null && usableWhileWriting
                    && KeysOf(panel.NotesState.Notices).SequenceEqual([NotesStatus.CancelledKey, NotesStatus.RuleBasedKey]) && panel.NotesState.Notices[0].Kind == NoticeKind.Note,
                    "while notes are written the page shows the progress and stays usable, and Cancel stops them with a note card");
                const string FullAnswer = """
                    {"summary": ["The team planned the demo and booked the lab."], "decisions": [{"text": "The demo is at eleven.", "citations": ["04:30"]}],
                     "actionItems": [{"text": "Send the invite.", "owner": "You", "due": null, "citations": ["04:30"]}, {"text": "Book room 4.", "owner": null, "due": null, "citations": ["04:50"]}],
                     "openQuestions": [], "timesMentioned": [{"time": "12:30", "text": "Lunch.", "citations": ["04:20"]}]}
                    """;
                notesAnswer = _ => Task.FromResult(FullAnswer);
                Click(WriteWithApi);
                await WaitAsync(() => !panel.NotesState.Running, 10);
                var storedNotes = panelArchive.Load(design.Id).WrittenNotes;
                var writtenNotes = panel.NotesState;
                Check(notesCalls == 4 && storedNotes is { Model: "test-model through the API" } && storedNotes.Text.Contains("The demo is at eleven.") && writtenNotes.Text == Readable(MeetingHistory.WrittenNotesOnPage(storedNotes), design.Title)
                    && storedNotes.Text.Contains("Written by the model test-model through the API") && !writtenNotes.Text.Contains("Written by")
                    && writtenNotes.WrittenBy!.StartsWith("Written by test-model through the API on ") && writtenNotes.Notices.Count == 0 && !panel.NotesNotices.IsVisible,
                    "notes the model wrote are shown and stored with the meeting together with the model and the time; the Notes tab says once who wrote them");
                Click("Back to rule-based notes");
                var askedRules = Question() is not null;
                if (askedRules) Press(Answer("Cancel"));
                await WaitAsync(() => Question() is null, 5);
                var keptWritten = panelArchive.Load(design.Id).WrittenNotes is not null;
                Click("Back to rule-based notes");
                if (Question() is not null) Press(Answer("Discard written notes"));
                await WaitAsync(() => panel.NotesState.WrittenBy is null, 5);
                Check(askedRules && keptWritten && panelArchive.Load(design.Id).WrittenNotes is null && KeysOf(panel.NotesState.Notices).SequenceEqual([NotesStatus.RuleBasedKey]) && panel.NotesState.Text == RuleNotesShown(design),
                    "Back to rule-based notes asks first and then shows the rule-based notes again with their caveat");
                Click(WriteWithApi);
                await WaitAsync(() => !panel.NotesState.Running, 10);
                var writtenAgain = panelArchive.Load(design.Id).WrittenNotes;
                Check(notesCalls == 5 && writtenAgain is not null, "the notes can be written again with the button for this meeting");
                // Writing again fails: the notes written before stay on screen, with one line about the new run above them.
                notesAnswer = _ => Task.FromException<string>(new InvalidOperationException("The stub endpoint refused the request."));
                Click(WriteWithApi);
                await WaitAsync(() => !panel.NotesState.Running, 10);
                var failedAgain = panel.NotesState;
                Check(notesCalls == 6 && failedAgain.Text == Readable(MeetingHistory.WrittenNotesOnPage(writtenAgain!), design.Title) && failedAgain.WrittenBy is not null
                    && KeysOf(failedAgain.Notices).SequenceEqual([NotesStatus.FailedKey]) && failedAgain.Notices[0].Text == "The stub endpoint refused the request. The notes written before stay."
                    && panelArchive.Load(design.Id).WrittenNotes?.Text == writtenAgain!.Text,
                    "a failed attempt to write notes again keeps showing the notes written before, under one error card with the reason that says they stay, without reopening the meeting");
                // Nothing found on a second run: the notes written before stay too, with the neutral line.
                notesAnswer = _ => Task.FromResult("""{"summary": [], "decisions": [], "actionItems": [], "openQuestions": [], "timesMentioned": []}""");
                Click(WriteWithApi);
                await WaitAsync(() => !panel.NotesState.Running, 10);
                var nothingAgain = panel.NotesState;
                Listed(supplier.Id).IsSelected = true; Listed(design.Id).IsSelected = true;
                Tab("Notes").IsChecked = true;
                var keptWithItsMeeting = KeysOf(panel.NotesState.Notices).SequenceEqual([NotesStatus.NothingFoundKey]);
                panel.NotesNotices.DismissButtons[0].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Listed(supplier.Id).IsSelected = true; Listed(design.Id).IsSelected = true;
                Check(notesCalls == 7 && nothingAgain.Text == failedAgain.Text && KeysOf(nothingAgain.Notices).SequenceEqual([NotesStatus.NothingFoundKey])
                    && nothingAgain.Notices[0].Text.StartsWith("test-model through the API found no decisions")
                    && panelArchive.Load(design.Id).WrittenNotes?.Text == writtenAgain!.Text && panel.NotesState.WrittenBy is not null && keptWithItsMeeting && panel.NotesState.Notices.Count == 0,
                    "a model that finds nothing on a later run keeps the notes written before on screen and stored; the card about the run stays with its meeting while another is opened, and its x ends it");
                // The transcript changed after the notes were written and writing them again fails: the line says both, stale first.
                var originalRow = panel.SelectedMeeting!.Segments[0].Text;
                panel.SelectedMeeting!.Segments[0].Text = "The demo moved to noon."; Click("Save edits");
                notesAnswer = _ => Task.FromException<string>(new InvalidOperationException("The stub endpoint refused the request."));
                Click(WriteWithApi);
                await WaitAsync(() => !panel.NotesState.Running, 10);
                var staleFailed = panel.NotesState;
                panel.SelectedMeeting!.Segments[0].Text = originalRow; Click("Save edits");
                Check(KeysOf(staleFailed.Notices).SequenceEqual([NotesStatus.FailedKey, NotesStatus.StaleKey]) && staleFailed.Notices[1] is { Kind: NoticeKind.Warning, Text: NotesStatus.StaleNotes }
                    && staleFailed.Notices[0].Kind == NoticeKind.Error && staleFailed.WrittenBy is not null && MeetingHistory.WrittenNotesMatchTranscript(panelArchive.Load(design.Id)),
                    "notes written for an older transcript and a failed run to write them again are two cards, the newer failure in front of the stale warning");
                // A row edited on the page and not saved: Write notes asks before it saves the edit, and the notes are written from the saved text only.
                var savedRow = panelArchive.Load(design.Id).Segments[0].Text;
                panel.SelectedMeeting!.Segments[0].Text = "Can we do the demo at noon?";
                Click(WriteWithApi);
                var askedToSave = Question() is { } saveQuestion && Descendants(saveQuestion).OfType<TextBlock>().Any(block => block.Text == "“Design review” has edits you have not saved. Save them and write the notes from the saved transcript?");
                if (Question() is not null) Press(Answer("Cancel"));
                await WaitAsync(() => Question() is null, 5);
                var nothingSentUnsaved = notesCalls == 8 && !panel.NotesState.Running && panelArchive.Load(design.Id).Segments[0].Text == savedRow && panel.SelectedMeeting!.Segments[0].Text == "Can we do the demo at noon?";
                // Refused, so the notes written before stay as written from the saved transcript, which is restored below.
                notesAnswer = _ => Task.FromException<string>(new InvalidOperationException("The stub endpoint refused the request."));
                Click(WriteWithApi);
                if (Question() is not null) Press(Answer("Save and write notes"));
                await WaitAsync(() => notesCalls == 9 && !panel.NotesState.Running, 10);
                Check(askedToSave && nothingSentUnsaved && notesCalls == 9 && notesRequest.Contains("Can we do the demo at noon?") && panelArchive.Load(design.Id).Segments[0].Text == "Can we do the demo at noon?",
                    $"Write notes with unsaved edits asks first; Cancel saves and sends nothing, Save and write notes saves the edits and writes the notes from that text (asked {askedToSave}, calls {notesCalls})");
                panel.SelectedMeeting!.Segments[0].Text = savedRow; var restoredDesign = panelArchive.Load(design.Id); restoredDesign.Segments[0].Text = savedRow; panelArchive.Save(restoredDesign);
                // The local model style with the meeting notes model in place, as its install under Models leaves it; the install itself is
                // checked in the window, where Settings → Models runs it.
                Descendants(host).OfType<System.Windows.Controls.RadioButton>().Single(option => Named(option) == "Meeting notes: Local model").IsChecked = true;
                foreach (var file in new[] { settings.MeetingNotesEnginePath, settings.MeetingNotesModelPath }) { Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, ""); }
                SaveMeetingPreferences();
                SelectMeeting(supplier.Id); Tab("Notes").IsChecked = true;
                notesAnswer = async token => { await Task.Delay(Timeout.Infinite, token); return ""; };
                Click("Write notes with the local model");
                await Task.Delay(50);
                var localProgress = panel.NotesProgressText;
                Press(Descendants(host).OfType<System.Windows.Controls.Button>().Single(button => Named(button) == "Cancel writing notes"));
                await WaitAsync(() => !panel.NotesState.Running, 5);
                Check(localProgress.StartsWith("Writing notes for “Supplier call” with the local model") && localProgress.EndsWith(". You can keep using Private Flow. " + MeetingsPanel.LocalNotesBlockDictation)
                    && MeetingsPanel.LocalNotesBlockDictation.Contains("Cancel on the Dictate page"),
                    "while the local model writes notes, the progress says that a Local polish dictation waits for them, locks the page meanwhile and is cancelled on the Dictate page");
                foreach (var file in new[] { settings.MeetingNotesEnginePath, settings.MeetingNotesModelPath }) File.Delete(file);
                Descendants(host).OfType<System.Windows.Controls.RadioButton>().Single(option => Named(option) == "Meeting notes: API").IsChecked = true;
                SaveMeetingPreferences();
                // Notes being written for an expired meeting: Delete expired meetings refuses and says why, so the notes are saved, not lost.
                SelectMeeting(expired.Id); Tab("Notes").IsChecked = true; await Task.Delay(50);
                var expiredNotesReleased = new TaskCompletionSource<string>();
                notesAnswer = _ => expiredNotesReleased.Task;
                Click(WriteWithApi);
                // The notes being written cite their rows with the title they were asked with, so Rename waits for them too.
                Press(renameButton); titleBox.Text = "Older planning"; Click("Rename");
                var renameRefusedWhileWriting = panelArchive.Load(expired.Id).Title == "Old planning" && titleBox.IsVisible
                    && panel.HistoryNotices.Shown.Any(notice => notice is { Key: "notes-being-written", Text: "Wait for the notes of “Old planning” or cancel them on its Notes tab first." });
                Press(Descendants(host).OfType<System.Windows.Controls.Button>().Single(button => Named(button) == "Cancel renaming"));
                panel.HistoryNotices.Clear("notes-being-written");
                Click("Delete expired meetings");
                var refusedExpired = Question() is null && panel.NotesState.Running && Directory.Exists(panelArchive.DirectoryFor(expired.Id))
                    && panel.HistoryNotices.Shown.Any(notice => notice is { Key: "notes-being-written", Text: "Wait for the notes of “Old planning” or cancel them on its Notes tab first." });
                // The page's own card is not part of the meeting shown: choosing another meeting keeps it in view.
                SelectMeeting(design.Id); await Task.Delay(50);
                var pageCardKept = panel.HistoryNotices.Shown.Any(notice => notice.Key == "notes-being-written") && panel.HistoryNotices.IsVisible;
                SelectMeeting(expired.Id); Tab("Notes").IsChecked = true;
                expiredNotesReleased.SetResult("""{"summary": ["An old plan."], "decisions": [{"text": "The old plan is done.", "citations": ["04:10"]}], "actionItems": [], "openQuestions": [], "timesMentioned": []}""");
                await WaitAsync(() => !panel.NotesState.Running, 10);
                Check(refusedExpired && panelArchive.Load(expired.Id).WrittenNotes?.Text.Contains("The old plan is done.") == true,
                    "Delete expired meetings refuses while notes are written for an expired meeting and says why in a card, so the notes are saved with it");
                Check(renameRefusedWhileWriting && panelArchive.Load(expired.Id).Title == "Old planning",
                    "Rename refuses while notes are written for the meeting and says why in the same card, so the notes never cite an older title than the meeting's");
                Check(pageCardKept && !panel.HistoryNotices.Shown.Any(notice => notice.Key == "notes-being-written"),
                    "the History page's own card stays in view when another meeting is chosen, and the refusal ends when the notes it waited for are done");
                // Notes for one meeting fail while another is selected: the failure stays with its meeting, is pointed to with that meeting's
                // title, and shows when it is selected again, also after choosing a third.
                SelectMeeting(supplier.Id); Tab("Notes").IsChecked = true;
                var supplierReleased = new TaskCompletionSource<string>();
                notesAnswer = _ => supplierReleased.Task;
                Click(WriteWithApi);
                SelectMeeting(design.Id); await Task.Delay(50);
                var designBefore = panel.NotesState.Notices;
                supplierReleased.SetException(new InvalidOperationException("Supplier call's stub endpoint refused the request."));
                await WaitAsync(() => !panel.NotesState.Running, 10);
                var designWithout = panel.NotesState.Notices.SequenceEqual(designBefore) && !panel.NotesState.Notices.Any(notice => notice.Text.StartsWith("Supplier call's"));
                var pointedTo = panel.Board.Pointer;
                SelectMeeting(weekly.Id); SelectMeeting(supplier.Id); await Task.Delay(50);
                Check(designWithout && pointedTo == "“Supplier call”: Notes could not be written. See History."
                    && panel.NotesState.Notices.FirstOrDefault() is { Key: NotesStatus.FailedKey, Kind: NoticeKind.Error } failure && failure.Text.StartsWith("Supplier call's"),
                    $"notes that fail for a meeting while another is selected stay with their meeting: not shown under the other, pointed to with the meeting's title, and shown when it is selected again ({pointedTo})");
                SelectMeeting(design.Id);
                SelectMeeting(design.Id);
                Tab("Transcript").IsChecked = true;
                Click("Delete expired meetings");
                var askedExpired = Question() is not null;
                if (askedExpired) Press(Answer("Cancel"));
                await WaitAsync(() => Question() is null, 5);
                var expiredKept = Directory.Exists(panelArchive.DirectoryFor(expired.Id));
                Click("Delete expired meetings");
                if (Question() is not null) Press(Answer("Delete expired meetings"));
                await WaitAsync(() => !Directory.Exists(panelArchive.DirectoryFor(expired.Id)), 5);
                Check(askedExpired && expiredKept && !Directory.Exists(panelArchive.DirectoryFor(expired.Id)) && new[] { design, supplier, weekly }.All(document => Directory.Exists(panelArchive.DirectoryFor(document.Id)))
                    && !meetingList.Items.OfType<System.Windows.Controls.ListBoxItem>().Any(item => ((MeetingDocument)item.Tag).Id == expired.Id),
                    "Delete expired meetings on the History page asks first and then deletes only completed meetings past the retention period");

                // The action items of every meeting, shown on the History page in place of a meeting: from the notes each meeting shows (the
                // stand-in model's for "Design review", rule-based ones for the others), with done marks saved in each meeting's own file.
                var review = Archived("Action review", DateTimeOffset.UtcNow.AddHours(-3), "Priya, can you update the pricing page before Friday?", "Sure, I'll do it by Friday.",
                    "I'll send the release notes tomorrow.");
                panel.Refresh();
                static string ItemsOf(IEnumerable<ActionItem> items) => string.Join(" | ", items.Select(item => $"{item.MeetingTitle}: {item.Text} · {item.Owner} · {item.Due} · {(item.Done ? "done" : "open")}"));
                static void Toggle(System.Windows.Controls.CheckBox box) => ((System.Windows.Automation.Provider.IToggleProvider)new System.Windows.Automation.Peers.CheckBoxAutomationPeer(box)).Toggle();
                int Position(string text) => panel.ActionItemsState.Items.ToList().FindIndex(item => item.Text == text);
                // A file changed behind the page's back: the list is built from the meetings the page holds, so the change shows after a refresh.
                var weeklyOnDisk = panelArchive.Load(weekly.Id);
                weeklyOnDisk.Segments.Add(new() { Start = 300, End = 305, Speaker = "You", Channel = "mic", Text = "I'll call the supplier on Monday." }); panelArchive.Save(weeklyOnDisk);
                panel.ShowActionItems(); await WaitAsync(() => panel.ActionItemsRead, 10);
                var openItems = panel.ActionItemsState;
                panel.Refresh(); await WaitAsync(() => panel.ActionItemsRead, 10);
                var readAfterRefresh = panel.ActionItemsState.Items.Any(item => item is { MeetingTitle: "Weekly sync", Text: "I'll call the supplier on Monday.", Owner: "You", Due: "Monday" });
                weeklyOnDisk.Segments.RemoveAt(weeklyOnDisk.Segments.Count - 1); panelArchive.Save(weeklyOnDisk); panel.Refresh(); await WaitAsync(() => panel.ActionItemsRead, 10);
                Check(openItems.Shown && meetingList.SelectedItem is null && panel.SelectedMeeting?.Id == design.Id && ItemsOf(openItems.Items) == ItemsOf(ActionItems.Across(panelArchive.List(), true).Where(item => item.MeetingId != weekly.Id))
                    && openItems.Items.Any(item => item is { MeetingTitle: "Design review", Text: "Book room 4." }) && openItems.Items.Any(item => item is { MeetingTitle: "Action review", Owner: "Priya", Due: "Friday" })
                    && panel.ActionItemMarks.Count == openItems.Items.Count && panel.ActionItemLinks.Count == openItems.Items.Count && panel.ActionItemMarks.All(mark => mark.IsEnabled && mark.IsChecked == false)
                    && !openItems.Items.Any(item => item.MeetingId == weekly.Id) && readAfterRefresh && ItemsOf(panel.ActionItemsState.Items) == ItemsOf(openItems.Items),
                    $"the Action items entry of the History page shows the open action items of every meeting in place of a meeting, from the notes each meeting shows, built from the meetings the page holds and read again after a refresh ({ItemsOf(openItems.Items)}; {openItems.Summary})");
                Toggle(panel.ActionItemMarks[Position("Book room 4.")]);
                var hiddenWhenDone = Position("Book room 4.") < 0 && panel.ActionItemsState.Items.Count == openItems.Items.Count - 1;
                panel.FilterActionItems(false);
                var allItems = panel.ActionItemsState;
                Check(panelArchive.Load(design.Id).DoneActionItems is [{ Text: "Book room 4." } doneMark] && doneMark.Rows.Count == 1 && hiddenWhenDone && allItems.Items.Count == openItems.Items.Count
                    && allItems.Items.Single(item => item.Text == "Book room 4.").Done && panel.ActionItemMarks[Position("Book room 4.")].IsChecked == true && panel.SelectedMeeting!.DoneActionItems.Count == 1,
                    "a done mark is saved in its meeting's file at once; the open filter, the default, leaves the item out and All shows it marked done");
                var bookLink = panel.ActionItemLinks[Position("Book room 4.")];
                var bookLinkText = new System.Windows.Documents.TextRange(bookLink.ContentStart, bookLink.ContentEnd).Text;
                bookLink.RaiseEvent(new RoutedEventArgs(System.Windows.Documents.Hyperlink.ClickEvent)); await Task.Delay(100);
                Check(!panel.ActionItemsState.Shown && panel.SelectedMeeting?.Id == design.Id && panel.SelectedRow is { Start: 290 } && Tab("Transcript").IsChecked == true && meetingList.SelectedItem == Listed(design.Id)
                    && NamesDesignStart(bookLinkText, "Design review · ") && bookLinkText.EndsWith(" [04:50 · You]"),
                    $"the link of an action item names its meeting, the meeting's date and the cited row, and opens the meeting on the Transcript tab at that row ({bookLinkText})");
                // The model writes the notes again with the same items: the mark holds.
                Tab("Notes").IsChecked = true;
                var callsBefore = notesCalls; var writtenBefore = panelArchive.Load(design.Id).WrittenNotes!.Written;
                notesAnswer = _ => Task.FromResult(FullAnswer);
                Click(WriteWithApi);
                await WaitAsync(() => !panel.NotesState.Running, 10);
                panel.ShowActionItems(); await WaitAsync(() => panel.ActionItemsRead, 10);
                Check(notesCalls == callsBefore + 1 && panelArchive.Load(design.Id).WrittenNotes!.Written > writtenBefore && panel.ActionItemsState.Items.Single(item => item.Text == "Book room 4.").Done,
                    "notes the model writes again for a meeting keep the done mark of the same item");
                // A mark set while the shown meeting has unsaved edits: the edits stay shown and unsaved, and saving them keeps the mark.
                SelectMeeting(design.Id); await Task.Delay(50);
                var designRow = panel.SelectedMeeting!.Segments.OrderBy(segment => segment.Start).First(); var designText = designRow.Text;
                designRow.Text = designText + " Edited on the page.";
                panel.ShowActionItems(); await WaitAsync(() => panel.ActionItemsRead, 10);
                Toggle(panel.ActionItemMarks[Position("Send the invite.")]);
                var editStaysUnsaved = !panelArchive.Load(design.Id).Segments.Any(segment => segment.Text.EndsWith("Edited on the page.")) && panelArchive.Load(design.Id).DoneActionItems.Count == 2;
                SelectMeeting(design.Id); await Task.Delay(50);
                var editShown = panel.SelectedMeeting!.Segments.Any(segment => segment.Text.EndsWith("Edited on the page.")) && Question() is null;
                Click("Save edits");
                var bothSaved = panelArchive.Load(design.Id) is { } savedDesign && savedDesign.Segments.Any(segment => segment.Text.EndsWith("Edited on the page.")) && savedDesign.DoneActionItems.Count == 2;
                designRow.Text = designText; Click("Save edits");
                Check(editStaysUnsaved && editShown && bothSaved && MeetingHistory.WrittenNotesMatchTranscript(panelArchive.Load(design.Id)),
                    "a done mark set while the shown meeting has unsaved edits leaves them shown and unsaved, and Save edits afterwards keeps the mark");
                panel.ShowActionItems(); await WaitAsync(() => panel.ActionItemsRead, 10);
                Toggle(panel.ActionItemMarks[Position("Send the invite.")]);
                Check(panelArchive.Load(design.Id).DoneActionItems is [{ Text: "Book room 4." }] && !panel.ActionItemsState.Items.Single(item => item.Text == "Send the invite.").Done,
                    "unmarked, an item is open again and the other marks stay");
                SelectMeeting(review.Id); await Task.Delay(50);
                Menu("Delete meeting");
                if (Question() is not null) Press(Answer("Delete meeting"));
                await WaitAsync(() => !Directory.Exists(panelArchive.DirectoryFor(review.Id)), 5);
                panel.ShowActionItems(); await WaitAsync(() => panel.ActionItemsRead, 10);
                Check(!Directory.Exists(panelArchive.DirectoryFor(review.Id)) && panel.ActionItemsState.Items.All(item => item.MeetingId != review.Id) && panel.ActionItemsState.Items.Any(item => item.MeetingId == design.Id),
                    "a deleted meeting's action items go with it; those of the others stay");
                SelectMeeting(design.Id);

                // A complete meeting with kept audio and a row edited on the page: a cancelled Re-transcribe keeps the edit shown and unsaved.
                var keptAudio = Saved(panelArchive, new MeetingDocument { Title = "Edited meeting", Status = "Complete", Started = DateTimeOffset.UtcNow.AddHours(-3), Ended = DateTimeOffset.UtcNow.AddHours(-3).AddMinutes(1),
                    Segments = [new() { Start = 1, End = 3, Speaker = "You", Channel = "mic", Text = "This is a private voice test." }] });
                panel.Refresh(); SelectMeeting(keptAudio.Id); await Task.Delay(50);
                panel.SelectedMeeting!.Segments[0].Text = "This is a corrected voice test.";
                Menu("Re-transcribe");
                var askedWithEdits = Question() is { } retranscribeQuestion && Descendants(retranscribeQuestion).OfType<TextBlock>().Any(block => block.Text.EndsWith("including the edits you have not saved."));
                if (Question() is not null) Press(Answer("Re-transcribe"));
                await WaitAsync(() => panel.IsRecording, 5);
                Click("Cancel finishing");
                await WaitAsync(() => !panel.IsRecording, 120);
                Check(askedWithEdits && panel.SelectedMeeting is { } stillEdited && stillEdited.Id == keptAudio.Id && stillEdited.Segments[0].Text == "This is a corrected voice test."
                    && panelArchive.Load(keptAudio.Id).Segments[0].Text == "This is a private voice test." && panel.SelectedNotices.Shown.Any(notice => notice is { Key: "history-edits-kept", Kind: NoticeKind.Note }),
                    "Re-transcribe asks before replacing unsaved edits, and a cancelled pass keeps them shown and unsaved with a notice");
                panelArchive.Delete(keptAudio.Id); panel.Refresh();

                // A meeting wave whose bars rest asks for no redraw.
                var restingWave = new MirroredWaveform(System.Windows.Media.Colors.Blue);
                for (var frame = 0; frame < 30; frame++) restingWave.Advance(1 / 60.0);
                var restingRedraws = restingWave.Redraws;
                restingWave.PushMicrophone(.05f); for (var frame = 0; frame < 6; frame++) restingWave.Advance(1 / 60.0);
                var movingRedraws = restingWave.Redraws;
                for (var frame = 0; frame < 300; frame++) restingWave.Advance(1 / 60.0);
                var settledRedraws = restingWave.Redraws;
                for (var frame = 0; frame < 30; frame++) restingWave.Advance(1 / 60.0);
                Check(restingRedraws == 0 && movingRedraws > 0 && restingWave.Redraws == settledRedraws && restingWave.MicrophoneHeight == 0,
                    $"the meeting wave redraws only while a bar moves, not on every frame while both channels are flat ({movingRedraws} redraws while moving)");

                // A meeting from synthetic sources: a microphone that delivers only zeros and system audio with speech.
                speech = ReadSamples(wav);
                // A row of the meeting shown on History, edited before the meeting starts and not saved.
                SelectMeeting(design.Id); await Task.Delay(50);
                var editedBeforeMeeting = panel.SelectedMeeting!.Segments.OrderBy(segment => segment.Start).First(); var textBeforeMeeting = editedBeforeMeeting.Text;
                editedBeforeMeeting.Text = textBeforeMeeting + " Edited before the meeting.";
                SyntheticSource silentMicrophone = new(new float[speech.Length]), playback = new(speech);
                var captureStates = new List<bool>(); panel.CaptureChanged += captureStates.Add;
                var beginning = panel.BeginAsync(active => active.Start([(silentMicrophone, "mic", "Synthetic microphone"), (playback, "system", "Synthetic playback")]));
                // A second start while the pill shows and the devices open starts nothing; once the meeting records, the second click
                // of a double click on Start meeting lands on Stop and finish.
                await panel.BeginAsync(_ => throw new InvalidOperationException("A second meeting started while the first one started."));
                await beginning;
                Click("Stop and finish");
                var recordingEntries = meetingList.Items.OfType<System.Windows.Controls.ListBoxItem>().Where(item => !item.IsEnabled).ToArray();
                Check(recordingEntries.Length == 1 && Named(recordingEntries[0]).Contains("Recording now") && !Named(recordingEntries[0]).Contains("ended unexpectedly") && meetingList.IsEnabled
                    && !Descendants(host).OfType<System.Windows.Controls.Button>().Single(button => Named(button) == "More meeting actions").IsEnabled,
                    "the meeting recording now is listed on the History page, named without a crash reason, but cannot be selected; other meetings stay readable while their actions wait");
                SelectMeeting(design.Id); await Task.Delay(50);
                Press(renameButton);
                Check(panel.SelectedMeeting?.Id == design.Id && !renameButton.IsEnabled && !titleBox.IsVisible && copyTranscriptButton.IsEnabled && panelArchive.Load(design.Id).Title == "Design review",
                    "while a meeting records, Rename waits with the other actions that change a meeting, and Copy, which only reads, stays available");
                Check(panel.IsCapturing && panel.PlaybackWarning is null && !Chip("Meeting microphone").IsEnabled && !Chip("Meeting languages").IsEnabled && !meetingTitle.IsEnabled,
                    $"a double click on Start meeting does not also stop it; while recording, the title and the chips are disabled and a meeting on the Windows default output shows no notice (capturing {panel.IsCapturing}, notice {panel.PlaybackWarning ?? "none"}, last status {messages.LastOrDefault()})");
                panel.ShowActionItems(); await WaitAsync(() => panel.ActionItemsRead, 10);
                Check(panel.ActionItemMarks.Count > 0 && panel.ActionItemMarks.All(mark => !mark.IsEnabled) && panel.ActionItemsState.Items.All(item => item.MeetingId != ((MeetingDocument)recordingEntries[0].Tag).Id),
                    "while a meeting records, the done marks wait, as the other actions that change a meeting do, and the meeting recording now lists no action items");
                SelectMeeting(design.Id);
                var recording = new DispatcherWatchdog(); var buttonPeaks = new WavePeaks(pageWave);
                await WaitAsync(() => panel.ShowsSilenceWarning, 30);
                var warnedWhileRecording = panel.ShowsSilenceWarning;
                await WaitAsync(() => silentMicrophone.Played && playback.Played, 60); await Task.Delay(1500);
                recording.Dispose(); buttonPeaks.Dispose();
                Check(buttonPeaks.PillSeen && pageWave.IsVisible && buttonPeaks.Pill is { System: > .3, Microphone: < .02 } && buttonPeaks.Page is { System: > .3, Microphone: < .02 } && captureStates.SequenceEqual([true]),
                    $"a meeting started with the button shows the pill and the page wave while it records; only the system half reacts to system audio, a silent microphone stays flat (pill {buttonPeaks.Pill}, page {buttonPeaks.Page})");
                var silenceCard = panel.MeetingNotices.Shown.FirstOrDefault();
                var freeWarnings = FreeWarningText(panel);
                Capture(host, Path.Combine(output, "cards-meetings-silent-microphone-host.png"));
                Check(warnedWhileRecording && panel.ShowsSilenceWarning && notifications.Count(text => text.StartsWith("No sound from the microphone “Synthetic microphone”")) == 1
                    && silenceCard is { Kind: NoticeKind.Warning, Title: "No sound from the microphone" } && panel.MeetingNotices.Cards.Count == 1 && freeWarnings.Length == 0,
                    $"a silent microphone is a warning card on the Meetings page while it lasts, with no free yellow text, and is announced once in the tray ({string.Join(" | ", freeWarnings)})");
                // Quit while the meeting records asks about the edits; Save edits waits for the meeting, so Save keeps Private Flow running
                // and brings the card that says why into view.
                var refusalsShown = 0;
                var settlingWhileRecording = panel.SettleUnsavedEditsAsync(() => refusalsShown++); await Task.Delay(50);
                var askedWhileRecording = Question() is not null;
                if (askedWhileRecording) Press(Answer("Save"));
                var savedWhileRecording = await settlingWhileRecording;
                Check(askedWhileRecording && !savedWhileRecording && refusalsShown == 1 && panel.IsCapturing && editedBeforeMeeting.Text.EndsWith("Edited before the meeting.")
                    && !panelArchive.Load(design.Id).Segments.Any(segment => segment.Text.EndsWith("Edited before the meeting."))
                    && panel.SelectedNotices.Shown.Any(notice => notice is { Key: "history-not-saved", Kind: NoticeKind.Error } && notice.Text.StartsWith("A meeting is being recorded or finished")),
                    $"while a meeting records, Save in the question about unsaved edits keeps them unsaved and Private Flow running, and brings the card that says why into view (shown {refusalsShown} times)");
                var stopIndex = texts.Count; var watchdog = new DispatcherWatchdog(); var stopClicked = clock.Elapsed.TotalSeconds;
                Click("Stop and finish");
                var pillClosedOnStop = !PillShown() && pageWave.MicrophoneHeight == 0 && pageWave.SystemAudioHeight == 0 && captureStates.SequenceEqual([true, false]);
                await WaitAsync(() => !panel.IsRecording, 600);
                watchdog.Dispose();
                Check(pillClosedOnStop, "Stop and finish closes the pill, flattens the page wave at once and ends the recording state");
                var finishing = texts.Skip(stopIndex).Where(text => text.Text.StartsWith("Finishing the transcript · ")).ToArray();
                var percentages = finishing.Select(text => int.Parse(System.Text.RegularExpressions.Regex.Match(text.Text, @"(\d+)\s*%").Groups[1].Value)).ToArray();
                Check(finishing.Length > 0 && finishing[0].Seconds - stopClicked < 1 && finishing[0].Text.Contains("Stopping capture")
                    && new[] { "Loading the model", "Detecting speech · microphone", "Detecting speech · system audio", "Detecting languages · system audio", "Transcribing · system audio", "Saving the transcript" }
                        .All(step => finishing.Any(text => text.Text.Contains(step)))
                    && percentages.Zip(percentages.Skip(1)).All(pair => pair.Second >= pair.First) && percentages[^1] == 100,
                    $"Stop and finish shows named steps from the first second ({finishing[0].Seconds - stopClicked:0.00} s), with a percentage that never falls and ends at 100 % ({finishing.Length} updates)");
                var silentMeeting = panelArchive.List().First(document => document.MicrophoneDevice == "Synthetic microphone");
                Check(silentMeeting is { Status: "Complete", PlaybackDevice: "Synthetic playback" } && panelArchive.AudioBytes(silentMeeting.Id) == 0 && silentMeeting.Segments.Any(segment => segment.Channel == "system")
                    && messages[^1].StartsWith("Meeting saved with a problem; see Meetings.") && !panel.ShowsSilenceWarning
                    && panel.MeetingNotices.Shown.Any(notice => notice.Title == "No sound from the microphone" && notice.Text.StartsWith("The microphone “Synthetic microphone” delivered no sound during the whole meeting"))
                    && MeetingArchive.Notes(silentMeeting).StartsWith(FewerBeamsCaveat(silentMeeting) + "The microphone “Synthetic microphone” delivered no sound")
                    && meetingTranscript.Text.Contains("Remote speaker: ") && meetingTranscript.Text.Contains("not delete", StringComparison.OrdinalIgnoreCase),
                    "the meeting stores its capture and playback devices, ends Complete without audio, a warning card and its notes say the microphone stayed silent, the status line says it was saved with a problem instead of a bare success, and the composer shows the final transcript");
                var unsavedCard = panel.SelectedNotices.Shown.FirstOrDefault(notice => notice.Key == "history-unsaved-edits");
                Check(messages[^1] == "Meeting saved with a problem; see Meetings. “Design review” stays open on History with unsaved edits." && panel.SelectedMeeting?.Id == design.Id
                    && unsavedCard is { Standing: true } && !panel.Board.Unseen(panel.ListsOf(design).Meeting, "history-unsaved-edits") && editedBeforeMeeting.Text.EndsWith("Edited before the meeting."),
                    $"after Stop and finish, a meeting with unsaved edits stays shown on History and the status line says so after the outcome, which no pointer to the card replaces ({messages[^1]})");
                panelArchive.Delete(silentMeeting.Id);
                // The second try of a timing that missed its bound (TimingTries): the same sources recorded and finished the same way,
                // with the window shown and the same unsaved edit on History, at most once for both timings.
                Task<(double Recording, double Finishing)>? meetingAgain = null;
                async Task<(double Recording, double Finishing)> MeetingTimingsAgainAsync()
                {
                    SyntheticSource silentAgain = new(new float[speech.Length]), playbackAgain = new(speech);
                    var againId = "";
                    await panel.BeginAsync(active => { againId = active.Document.Id; active.Start([(silentAgain, "mic", "Synthetic microphone"), (playbackAgain, "system", "Synthetic playback")]); });
                    SelectMeeting(design.Id);
                    double recordingGap, finishingGap;
                    using (var recordingAgain = new DispatcherWatchdog())
                    using (new WavePeaks(pageWave))
                    {
                        await WaitAsync(() => silentAgain.Played && playbackAgain.Played, 60); await Task.Delay(1500);
                        recordingGap = recordingAgain.LongestGap;
                    }
                    using (var finishingAgain = new DispatcherWatchdog())
                    {
                        Click("Stop and finish");
                        await WaitAsync(() => !panel.IsRecording, 600);
                        finishingGap = finishingAgain.LongestGap;
                    }
                    if (againId.Length > 0) panelArchive.Delete(againId);
                    panel.Refresh(); SelectMeeting(design.Id);
                    return (recordingGap, finishingGap);
                }
                var recordingTimes = await TimingTries.MeasureAsync(recording.LongestGap, ResponsiveBound, async () => (await (meetingAgain ??= MeetingTimingsAgainAsync())).Recording);
                var finishingTimes = await TimingTries.MeasureAsync(watchdog.LongestGap, ResponsiveBound, async () => (await (meetingAgain ??= MeetingTimingsAgainAsync())).Finishing);
                static string Gap(double gap) => $"{gap:0.00} s";
                rescuedTimings.AddRange(new[] { recordingTimes.Rescue("the interface thread stays responsive while recording", ResponsiveBound, Gap),
                    finishingTimes.Rescue("the interface thread stays responsive during stop and finish", ResponsiveBound, Gap) }.OfType<string>());
                Check(recordingTimes.Within(ResponsiveBound), $"the interface thread stays responsive while recording with a live preview (longest gap {recordingTimes.Describe(Gap)}, bound {ResponsiveBound} s)");
                Check(finishingTimes.Within(ResponsiveBound), $"the interface thread stays responsive during stop and finish (longest gap {finishingTimes.Describe(Gap)}, bound {ResponsiveBound} s)");
                editedBeforeMeeting.Text = textBeforeMeeting; Click("Save edits");

                // Finishing in the background, cancelled with its labelled button, then finished from Unfinished meetings in one action.
                // A device slow to confirm the stop keeps finishing at its first step past the double click guard.
                var spoken = new SyntheticSource(speech, 1500);
                HeldStep? detecting = null;
                await panel.BeginAsync(active => { detecting = new(active, "Detecting speech"); active.Start([(spoken, "mic", "Synthetic microphone")]); });
                await WaitAsync(() => spoken.Played, 60); await Task.Delay(500);
                Click("Stop and finish"); Click("Continue in background");
                var hiddenByDoubleClick = !host.IsVisible;
                await Task.Delay(600);
                Click("Continue in background");
                await WaitAsync(ProgressWindowShown, 5);
                var progressWhileHidden = !host.IsVisible && ProgressWindowShown();
                await WaitAsync(() => detecting!.Reached, 120);
                Click("Cancel finishing"); detecting!.Release();
                await WaitAsync(() => !panel.IsRecording, 120);
                var unfinished = panelArchive.Unfinished();
                Check(!hiddenByDoubleClick, "a double click on Stop and finish does not also continue in the background");
                Check(progressWhileHidden && !ProgressWindowShown() && unfinished.Count == 1 && unfinished[0].Document.Status == "Interrupted" && unfinished[0].AudioBytes > 0 && panel.ShowsUnfinished
                    && notifications[^1].StartsWith("Finishing cancelled") && unfinished[0].Document.UnfinishedReason == MeetingArchive.FinishingCancelled
                    && panel.UnfinishedText.Contains(MeetingArchive.DescribeUnfinished(unfinished[0].Document)) && panel.UnfinishedText.Contains(MeetingArchive.FinishingCancelled),
                    "Continue in background hides the window and a progress window takes over; Cancel finishing keeps the audio, says so in the tray and offers the meeting under Unfinished meetings with why it ended unfinished");
                host.Show();
                // A second unfinished meeting whose notes are being written: the final pass would save its older copy over the notes.
                var withNotes = Saved(panelArchive, new MeetingDocument { Title = "Unfinished with notes", Status = "Interrupted", Started = DateTimeOffset.UtcNow.AddMinutes(-30),
                    Segments = [new() { Start = 1, End = 3, Speaker = "You", Channel = "mic", Text = "This is a private voice test." }] });
                panel.Refresh(); SelectMeeting(withNotes.Id); Tab("Notes").IsChecked = true; await Task.Delay(50);
                var notesReleased = new TaskCompletionSource<string>();
                notesAnswer = _ => notesReleased.Task;
                Click(WriteWithApi);
                Click("Finish transcripts");
                var refusedWhileWriting = !panel.IsRecording && panel.NotesState.Running
                    && panel.MeetingNotices.Shown.Any(notice => notice is { Key: "notes-being-written", Text: "Wait for the notes of “Unfinished with notes” or cancel them on its Notes tab first." })
                    && panelArchive.Load(withNotes.Id).Status == "Interrupted";
                notesReleased.SetResult("""{"summary": ["A voice test."], "decisions": [{"text": "The voice test stays private.", "citations": ["00:01"]}], "actionItems": [], "openQuestions": [], "timesMentioned": []}""");
                await WaitAsync(() => !panel.NotesState.Running, 10);
                var notesBeforePass = panelArchive.Load(withNotes.Id).WrittenNotes;
                Check(refusedWhileWriting && notesBeforePass is not null && notesBeforePass.Text.Contains("The voice test stays private."),
                    "Finish transcripts refuses while notes are written for one of the unfinished meetings and says why in a card, so the pass cannot save over the notes");
                Click("Finish transcripts");
                var writeDuringPass = Descendants(host).OfType<System.Windows.Controls.Button>().First(button => button.Content as string == WriteWithApi);
                var writeRefusedDuringPass = panel.IsRecording && !writeDuringPass.IsEnabled;
                await WaitAsync(() => !panel.IsRecording, 600);
                var finishedWithNotes = panelArchive.Load(withNotes.Id);
                Check(writeRefusedDuringPass && finishedWithNotes.Status == "Complete" && finishedWithNotes.WrittenNotes?.Text == notesBeforePass!.Text && panelArchive.AudioBytes(withNotes.Id) == 0,
                    "while Finish transcripts runs, Write notes waits; the pass keeps the notes written before it and finishes the transcript");
                panelArchive.Delete(withNotes.Id); panel.Refresh();
                var finished = panelArchive.Load(unfinished[0].Document.Id);
                Check(finished.Status == "Complete" && finished.UnfinishedReason == "" && panelArchive.AudioBytes(finished.Id) == 0 && !panel.ShowsUnfinished && finished.Segments.Any(segment => segment.Text.Contains("not delete", StringComparison.OrdinalIgnoreCase)),
                    "Finish transcripts completes an unfinished meeting in one action, clears why it was unfinished and deletes its audio");
                SelectMeeting(finished.Id);
                Border? Question() => Descendants(host).OfType<Border>().FirstOrDefault(border => System.Windows.Automation.AutomationProperties.GetName(border) == ConfirmationDialog.AutomationName);
                System.Windows.Controls.Button Answer(string content) => Descendants(Question()!).OfType<System.Windows.Controls.Button>().First(button => button.Content as string == content);
                void Press(System.Windows.Controls.Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Menu("Delete meeting");
                var asked = Question() is not null && DockPanel.GetDock(Answer("Cancel")) == Dock.Right && DockPanel.GetDock(Answer("Delete meeting")) == Dock.Left && Answer("Cancel").IsCancel;
                if (asked) Press(Answer("Cancel"));
                await WaitAsync(() => Question() is null, 5);
                var keptAfterCancel = Directory.Exists(panelArchive.DirectoryFor(finished.Id));
                Menu("Delete meeting");
                if (Question() is not null) Press(Answer("Delete meeting"));
                await WaitAsync(() => !Directory.Exists(panelArchive.DirectoryFor(finished.Id)), 5);
                Check(asked && keptAfterCancel && Question() is null && !Directory.Exists(panelArchive.DirectoryFor(finished.Id)),
                    "Delete meeting asks inside the window with Cancel on the right; Cancel keeps the meeting and the action on the left deletes it");
                if (Directory.Exists(panelArchive.DirectoryFor(finished.Id))) panelArchive.Delete(finished.Id);
                // With no meeting selected, the History page's own cards still show, and choosing a meeting keeps them. The card stands in for
                // a failed Delete expired meetings, whose disk error cannot be caused here.
                var noSelection = panel.SelectedMeeting is null;
                panel.HistoryNotices.Report(new("history-expired-not-deleted", NoticeKind.Error, "Expired meetings were not deleted", "Access to the folder was denied."));
                await Task.Delay(50);
                var shownWithoutSelection = panel.HistoryNotices.IsVisible && panel.HistoryNotices.Cards.Count == 1;
                SelectMeeting(design.Id); await Task.Delay(50);
                Check(noSelection && shownWithoutSelection && panel.HistoryNotices.Shown.Any(notice => notice.Key == "history-expired-not-deleted"),
                    "the History page's own error shows while no meeting is selected and stays when one is chosen");
                panel.HistoryNotices.Clear("history-expired-not-deleted");
                // Finish transcripts writes the notes of only those meetings whose final transcript it saved to the notes folder. Another
                // program holding the file it saves through stands in for a failing save; the hold starts once the meeting's pass reports
                // a step, after the save that lists its audio, so only the save of its final transcript fails.
                var folderBefore = (settings.WriteNotesToFolder, settings.NotesFolder);
                var finishedNotesFolder = Directory.CreateDirectory(Path.Combine(output, "finished-notes")).FullName;
                (settings.WriteNotesToFolder, settings.NotesFolder) = (true, finishedNotesFolder);
                var notSaved = Saved(panelArchive, new MeetingDocument { Title = "Not saved", Status = "Interrupted", Started = DateTimeOffset.UtcNow.AddMinutes(-20) });
                var savedMeeting = Saved(panelArchive, new MeetingDocument { Title = "Saved", Status = "Interrupted", Started = DateTimeOffset.UtcNow.AddMinutes(-10) });
                panel.Refresh();
                var finishOrder = panelArchive.Unfinished().Select(found => found.Document.Id).ToList();
                var notSavedStep = $"Meeting {finishOrder.IndexOf(notSaved.Id) + 1} of {finishOrder.Count} · ";
                Click("Finish transcripts");
                await WaitAsync(() => indicator.Text.Contains(notSavedStep), 300);
                using (new FileStream(Path.Combine(panelArchive.DirectoryFor(notSaved.Id), "meeting.json.partial"), FileMode.Create, FileAccess.Write, FileShare.None))
                    await WaitAsync(() => !panel.IsRecording, 600);
                await Task.Delay(100);
                var finishedNotes = Directory.GetFiles(finishedNotesFolder).Select(Path.GetFileName).ToArray();
                Check(panelArchive.Load(notSaved.Id).Status == "Interrupted" && panelArchive.Load(savedMeeting.Id).Status == "Complete"
                    && panel.MeetingNotices.Shown.Any(notice => notice is { Key: "meeting-ended", Title: "Finishing failed" }) && finishedNotes.SequenceEqual([NotesFolder.FileStem(savedMeeting) + ".md"]),
                    $"when the final transcript of one meeting cannot be saved, Finish transcripts says so and writes the notes of only the meeting it saved to the notes folder ({string.Join(", ", finishedNotes)})");
                panelArchive.Delete(notSaved.Id); panelArchive.Delete(savedMeeting.Id); panel.MeetingNotices.Clear("meeting-ended"); panel.Refresh();
                (settings.WriteNotesToFolder, settings.NotesFolder) = folderBefore;

                // The meeting shortcut with the window hidden: a gated microphone (zeros, then speech) and system audio that plays nothing.
                var refused = panel.PressShortcut(false, false);
                Check(refused.Action == MeetingShortcutAction.Refuse && refused.Reason.StartsWith("Diagnostic") && !panel.IsRecording && !PillShown(),
                    "in diagnostic mode the meeting shortcut starts nothing and gives the reason for the tray");
                host.Hide(); captureStates.Clear();
                SyntheticSource gated = new([.. new float[32000], .. speech[..(16000 * 6)]]), quietPlayback = new(new float[16000 * 8]);
                // The chosen output is gone when the meeting starts: the Windows default is recorded instead, and the notice reaches the tray.
                outputChoice.SelectedIndex = 1;
                var meetingPress = System.Diagnostics.Stopwatch.StartNew(); double devicesOpenAt = 0; var meetingPillBeforeDevices = false;
                var started = panel.PressShortcut(false, false, false, active =>
                {
                    devicesOpenAt = meetingPress.Elapsed.TotalMilliseconds;
                    meetingPillBeforeDevices = System.Windows.Application.Current.Windows.OfType<MeetingHud>().Any(window => window.IsVisible && window.Starting);
                    active.Start([(gated, "mic", "Synthetic microphone"), (quietPlayback, "system", "Synthetic default output")],
                        MeetingCapture.PlaybackFallbackNotice(panel.PlaybackChoice!, "synthetic-default-output", "Synthetic default output"));
                });
                var meetingPillAtPress = PillShown();
                await WaitAsync(() => panel.IsCapturing && !panel.IsStarting, 5);
                var meetingPillRecording = System.Windows.Application.Current.Windows.OfType<MeetingHud>().Any(window => window.IsVisible && !window.Starting);
                var fallbackShown = panel.PlaybackWarning;
                outputChoice.SelectedIndex = 0;
                var shortcutPeaks = new WavePeaks(pageWave);
                await WaitAsync(PillShown, 5);
                var pillWhileHidden = PillShown() && !host.IsVisible && panel.IsCapturing && captureStates.SequenceEqual([true]);
                await WaitAsync(() => gated.Played && quietPlayback.Played, 60); await Task.Delay(300);
                var green = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#3FB950");
                Press(Descendants(host).OfType<System.Windows.Controls.Button>().First(button => System.Windows.Automation.AutomationProperties.GetName(button) == "Green system audio colour"));
                var colourWaited = settings.SystemAudioColor != "#3FB950" && Settings.Load().SystemAudioColor != "#3FB950" && pageWave.SystemColor != green
                    && System.Windows.Application.Current.Windows.OfType<MeetingHud>().Single().Wave.SystemColor != green;
                SaveMeetingPreferences();
                var colourApplied = colourWaited && settings.SystemAudioColor == "#3FB950" && Settings.Load().SystemAudioColor == "#3FB950" && pageWave.SystemColor == green
                    && System.Windows.Application.Current.Windows.OfType<MeetingHud>().Single().Wave.SystemColor == green;
                shortcutPeaks.Dispose();
                var stopped = panel.PressShortcut(false, false, false, _ => throw new InvalidOperationException("The shortcut started a second meeting."));
                var pillClosed = !PillShown() && captureStates.SequenceEqual([true, false]);
                await WaitAsync(ProgressWindowShown, 5);
                var progressWhileFinishing = ProgressWindowShown();
                var refusedWhileFinishing = panel.PressShortcut(false, false, false, _ => throw new InvalidOperationException("The shortcut started a meeting while finishing."));
                await WaitAsync(() => !panel.IsRecording, 600);
                var shortcutMeeting = panelArchive.List().First(document => document.MicrophoneDevice == "Synthetic microphone");
                Check(started.Action == MeetingShortcutAction.Start && pillWhileHidden, "the meeting shortcut starts a meeting with the page's choices and shows the pill without showing the window");
                Check(fallbackShown is not null && fallbackShown.Contains("records the Windows default “Synthetic default output” instead") && notifications.Contains(fallbackShown)
                    && !messages.Any(message => message.Contains(fallbackShown)) && shortcutMeeting.PlaybackDevice == "Synthetic default output",
                    "a chosen output device that is gone at meeting start falls back to the Windows default, says so in a card on the page and in the tray but not in the status line, and the meeting stores the device it recorded");
                Check(shortcutPeaks.Pill is { Microphone: > .3, System: < .02 } && shortcutPeaks.Page == (0, 0) && !pageWave.Running,
                    $"a gated microphone moves the upper half of the pill once it delivers speech, system audio that plays nothing stays flat, and the page wave of the hidden window stays still (pill {shortcutPeaks.Pill}, page {shortcutPeaks.Page})");
                Check(colourApplied, "a chosen system audio colour waits for Save preferences, then is stored and applies to the pill and the page wave while recording");
                Check(stopped.Action == MeetingShortcutAction.Stop && pillClosed && progressWhileFinishing && refusedWhileFinishing.Action == MeetingShortcutAction.Refuse
                    && shortcutMeeting.Status == "Complete" && shortcutMeeting.Segments.Any(segment => segment.Channel == "mic") && !host.IsVisible,
                    "pressed again, the meeting shortcut stops and finishes like Stop and finish: the pill closes, progress shows while the window stays hidden, a press while finishing is refused");
                panelArchive.Delete(shortcutMeeting.Id);
                // The second try of the press, should the first miss its bound (TimingTries): the shortcut again with the window hidden,
                // the chosen output gone and the same sources, stopped by the shortcut once it records.
                async Task<double> ShortcutPressAgainAsync()
                {
                    outputChoice.SelectedIndex = 1;
                    var pressAgain = System.Diagnostics.Stopwatch.StartNew(); double openedAt = double.PositiveInfinity; var againId = "";
                    panel.PressShortcut(false, false, false, active =>
                    {
                        var at = pressAgain.Elapsed.TotalMilliseconds;
                        if (System.Windows.Application.Current.Windows.OfType<MeetingHud>().Any(window => window.IsVisible && window.Starting)) openedAt = at;
                        againId = active.Document.Id;
                        active.Start([(new SyntheticSource([.. new float[32000], .. speech[..(16000 * 6)]]), "mic", "Synthetic microphone"), (new SyntheticSource(new float[16000 * 8]), "system", "Synthetic default output")],
                            MeetingCapture.PlaybackFallbackNotice(panel.PlaybackChoice!, "synthetic-default-output", "Synthetic default output"));
                    });
                    await WaitAsync(() => panel.IsCapturing && !panel.IsStarting, 5);
                    outputChoice.SelectedIndex = 0;
                    panel.PressShortcut(false, false, false, _ => throw new InvalidOperationException("The shortcut started a second meeting."));
                    await WaitAsync(() => !panel.IsRecording, 600);
                    if (againId.Length > 0) panelArchive.Delete(againId);
                    return openedAt;
                }
                var shortcutPressTimes = await TimingTries.MeasureAsync(devicesOpenAt, PressToPillBound * 1000, ShortcutPressAgainAsync);
                static string Milliseconds(double milliseconds) => $"{milliseconds:0} ms";
                if (shortcutPressTimes.Rescue("the meeting shortcut shows the pill before the devices open", PressToPillBound * 1000, Milliseconds) is { } pressRescue) rescuedTimings.Add(pressRescue);
                Check(meetingPillAtPress && meetingPillBeforeDevices && shortcutPressTimes.Within(PressToPillBound * 1000) && meetingPillRecording,
                    $"the meeting shortcut shows the pill at the press, dimmed as starting and drawn before the devices open {shortcutPressTimes.Describe(Milliseconds)} after the press (bound {PressToPillBound * 1000:0} ms), and as recording once they do");
                // Marks with the window still hidden. The screenshot is the host's own fixture window, read by its handle as the window in
                // front would be, so nothing needs the foreground. The mark shortcut of this diagnostic instance marks nothing, so the marks
                // are set as the shortcut sets them in the app (Mark), each with another screenshot outcome. A PC that Windows has locked, as
                // in an unattended run, gives the input to the sign-in screen, where the app takes no screenshot: there every mark is checked
                // to be refused for it, by the app's own test of the input desktop, and the checks that read the fixture window are named as
                // not checked instead.
                var sessionLocked = SessionLocked();
                using (var markFixture = new MarkFixture())
                {
                    var gone = new Window(); var goneHandle = new System.Windows.Interop.WindowInteropHelper(gone).EnsureHandle(); gone.Close();
                    if (sessionLocked)
                        notChecked.Add("the mark fixture's window facts, the pictures of a changed, an unchanged and a closed window, a picture written through a planted link, and the marks' pictures in a recording meeting: Windows had the PC locked, so the sign-in screen took the input; run again with the PC unlocked to check them");
                    else
                    {
                        string? AsOtherApp(ForegroundWindow facts) => MeetingMarks.ScreenshotRefusal(facts with { OwnProcess = false, ProcessName = "OtherApp", InFront = true });
                        await Task.Delay(300);
                        var shownFacts = WindowCapture.Facts(markFixture.Handle, false);
                        markFixture.Minimize(true); await Task.Delay(300);
                        var minimizedFacts = WindowCapture.Facts(markFixture.Handle, false);
                        markFixture.Minimize(false); markFixture.Window.Hide(); await Task.Delay(300);
                        var hiddenFacts = WindowCapture.Facts(markFixture.Handle, false);
                        markFixture.Window.Show(); markFixture.Cloak(true); await Task.Delay(300);
                        var cloakedFacts = WindowCapture.Facts(markFixture.Handle, false);
                        markFixture.Cloak(false); markFixture.ExcludeFromCapture(true); await Task.Delay(300);
                        var excludedFacts = WindowCapture.Facts(markFixture.Handle, false);
                        markFixture.ExcludeFromCapture(false); await Task.Delay(300);
                        var goneFacts = WindowCapture.Facts(goneHandle, false);
                        Check(shownFacts is { Exists: true, OwnProcess: true, Minimized: false, Hidden: false, Hung: false, ExcludedFromCapture: false } && (shownFacts.Width, shownFacts.Height) == markFixture.Pixels
                            && shownFacts.ProcessId == Environment.ProcessId && shownFacts.ProcessStarted != 0 && MeetingMarks.ScreenshotRefusal(shownFacts) == "Private Flow itself is in front." && AsOtherApp(shownFacts) is null
                            && minimizedFacts.Minimized && hiddenFacts is { Hidden: true, Minimized: false } && cloakedFacts is { Hidden: true, Minimized: false } && goneFacts is { Width: 0, Height: 0, ProcessId: 0 }
                            && new[] { minimizedFacts, hiddenFacts, cloakedFacts }.All(facts => AsOtherApp(facts) == "the window in front cannot be read.")
                            && AsOtherApp(goneFacts) == "the app of the window in front cannot be identified." && excludedFacts.ExcludedFromCapture && AsOtherApp(excludedFacts) == "the window in front does not allow screenshots.",
                            $"read from a real window, Private Flow's own window is never captured, a window that keeps itself out of screenshots is refused, and a minimized, hidden, cloaked or closed window would not be captured either, were it another app's ({shownFacts}; {hiddenFacts}; {excludedFacts})");
                        // The picture is bound to the window checked at the mark: hidden, minimized or closed by the time it is read, it is not kept.
                        var changedPicture = Path.Combine(Path.GetTempPath(), "mark-changed-" + Guid.NewGuid().ToString("N") + ".png");
                        markFixture.Window.Hide(); await Task.Delay(300);
                        var afterHiding = await WindowCapture.SaveAsync(markFixture.Handle, shownFacts, changedPicture);
                        markFixture.Window.Show(); markFixture.Minimize(true); await Task.Delay(300);
                        var afterMinimizing = await WindowCapture.SaveAsync(markFixture.Handle, shownFacts, changedPicture);
                        markFixture.Minimize(false); await Task.Delay(300);
                        var closingWindow = new Window { ShowActivated = false, ShowInTaskbar = false, Width = 200, Height = 100, Left = -32000 }; closingWindow.Show();
                        var closingHandle = new System.Windows.Interop.WindowInteropHelper(closingWindow).Handle; var closingFacts = WindowCapture.Facts(closingHandle, false); closingWindow.Close();
                        var afterClosing = await WindowCapture.SaveAsync(closingHandle, closingFacts, changedPicture);
                        // An unchanged window is captured in whatever state it is, so its restore is checked on its own: the marks below read it.
                        var restoredFacts = WindowCapture.Facts(markFixture.Handle, false);
                        Check(!restoredFacts.Minimized, $"the mark fixture window is no longer minimized once restored, before the marks take its picture ({restoredFacts})");
                        var unchanged = await WindowCapture.SaveAsync(markFixture.Handle, restoredFacts, changedPicture);
                        Check(new[] { afterHiding, afterMinimizing, afterClosing }.All(reason => reason == MeetingMarks.WindowChanged) && unchanged is null && File.Exists(changedPicture),
                            $"a window hidden, minimized or closed between the mark and its picture is not captured, an unchanged one is ({afterHiding} | {afterMinimizing} | {afterClosing} | {unchanged ?? "saved"})");
                        File.Delete(changedPicture);
                        // A link planted at the unfinished file of a picture, here a hard link, which needs no rights, does not carry the picture
                        // out of its folder: the picture is written as a new file.
                        var outsideFile = Path.Combine(Path.GetTempPath(), "mark-outside-" + Guid.NewGuid().ToString("N") + ".bin"); File.WriteAllBytes(outsideFile, [7]);
                        var linkedPicture = Path.Combine(Path.GetTempPath(), "mark-linked-" + Guid.NewGuid().ToString("N") + ".png");
                        var planted = CreateHardLink(linkedPicture + ".partial", outsideFile, 0);
                        string linkedResult;
                        try { linkedResult = await WindowCapture.SaveAsync(markFixture.Handle, linkedPicture) ?? "saved"; }
                        catch (IOException) { linkedResult = "refused"; }
                        Check(planted && linkedResult == "refused" && File.ReadAllBytes(outsideFile) is [7] && !File.Exists(linkedPicture),
                            $"a picture is never written through a link planted at its unfinished file ({linkedResult}, {File.ReadAllBytes(outsideFile).Length} bytes outside)");
                        foreach (var file in new[] { outsideFile, linkedPicture + ".partial", linkedPicture }) File.Delete(file);
                    }
                    var screenshotToggle = Descendants(host).OfType<System.Windows.Controls.CheckBox>().Single(box => Named(box) == "Take a screenshot of the window in front with each mark");
                    var refusedIdle = panel.Mark(false);
                    var toggleOff = screenshotToggle.IsChecked == false && !settings.MarkScreenshots;
                    screenshotToggle.IsChecked = true; SaveMeetingPreferences();
                    var markSource = new SyntheticSource(speech[..(16000 * 6)]);
                    await panel.BeginAsync(active => active.Start([(markSource, "mic", "Synthetic microphone")]));
                    await WaitAsync(() => panel.IsCapturing && !panel.IsStarting, 5);
                    var refusedShortcut = panel.PressMarkShortcut();
                    var trayBeforeMarks = notifications.Count;
                    var pill = System.Windows.Application.Current.Windows.OfType<MeetingHud>().Single(window => window.IsVisible);
                    var flashes = new List<bool>();
                    async Task<string> MarkWith(Func<string, Task<string?>> screenshot)
                    {
                        panel.TakeScreenshot = screenshot; var before = notifications.Count;
                        var decision = panel.Mark(false);
                        flashes.Add(decision.Action == MarkAction.Mark && pill.Flashing && Named(pill) == "Private Flow meeting recording, moment marked");
                        await WaitAsync(() => notifications.Count > before, 10);
                        return notifications.Count > before ? notifications[^1] : "no tray notice";
                    }
                    // Locked, each mark takes the app's own path, whose test of the input desktop must find the sign-in screen.
                    Func<string, Task<string?>> Locked(nint window) => file => WindowCapture.SaveIfAllowedAsync(window, WindowCapture.FactsNow(window).SecureDesktop, file);
                    string[] trayMarks = sessionLocked
                        ? [await MarkWith(Locked(markFixture.Handle)), await MarkWith(Locked(markFixture.Handle)), await MarkWith(Locked(goneHandle))]
                        : [await MarkWith(file => WindowCapture.SaveAsync(markFixture.Handle, file)),
                            await MarkWith(file => WindowCapture.SaveIfAllowedAsync(markFixture.Handle, false, file)), await MarkWith(file => WindowCapture.SaveAsync(goneHandle, file))];
                    var marksShown = indicator.Text;
                    await WaitAsync(() => !pill.Flashing, 3);
                    var flashEnded = !pill.Flashing && Named(pill) == "Private Flow meeting recording";
                    Click("Stop and finish");
                    await WaitAsync(() => !panel.IsRecording, 600);
                    var markedMeeting = panelArchive.List().Single(document => document.Marks.Count > 0);
                    var clocks = markedMeeting.Marks.Select(mark => MeetingMarks.Clock(mark.Time)).ToArray();
                    var pictures = Directory.GetFiles(panelArchive.DirectoryFor(markedMeeting.Id), "mark-*").Select(Path.GetFileName).ToArray();
                    var picture = pictures.Length == 1 ? PictureOf(panelArchive.ScreenshotPath(markedMeeting.Id, pictures[0]!), MarkFixture.Colour) : default;
                    Check(refusedIdle is { Action: MarkAction.Refuse, Reason: "No meeting is recording. The mark shortcut marks a moment while a meeting records." } && refusedShortcut.Reason.StartsWith("Diagnostic")
                        && notifications.Count(text => text.StartsWith("Marked ")) == 3 && notifications.Skip(trayBeforeMarks).Count(text => text.StartsWith("Marked ")) == 3,
                        "Mark refuses while no meeting records, and the mark shortcut of a diagnostic instance marks nothing and gives the reason for the tray");
                    const string SignInScreen = "No screenshot: a secure desktop, such as the sign-in screen or a Windows security prompt, is in front.";
                    string[] expectedTray = sessionLocked ? [.. clocks.Select(clock => $"Marked {clock}. {SignInScreen}")]
                        : [$"Marked {clocks[0]} with a screenshot of the window in front.", $"Marked {clocks[1]}. No screenshot: Private Flow itself is in front.",
                            $"Marked {clocks[2]}. No screenshot: the window in front cannot be read."];
                    Check(toggleOff && Settings.Load().MarkScreenshots && flashes.SequenceEqual([true, true, true]) && flashEnded && !host.IsVisible
                        && trayMarks.SequenceEqual(expectedTray) && marksShown.Contains(" · 3 marks · "),
                        $"with the screenshot turned on under Meeting defaults (off by default) and the window hidden, each mark flashes the pill, the tray gives its time and the screenshot's outcome{(sessionLocked ? ", with the PC locked the sign-in screen for each" : "")}, and the page counts the marks ({string.Join(" | ", trayMarks)}; {marksShown})");
                    Check(markedMeeting.Status == "Complete" && markedMeeting.Marks.Zip(markedMeeting.Marks.Skip(1)).All(pair => pair.First.Time <= pair.Second.Time)
                        && (sessionLocked ? markedMeeting.Marks.All(mark => mark.Screenshot == "") && pictures.Length == 0
                            : markedMeeting.Marks.Select(mark => mark.Screenshot).SequenceEqual(["mark-001.png", "", ""]) && pictures.SequenceEqual(["mark-001.png"])
                                && (picture.Width, picture.Height) == markFixture.Pixels && picture.Plain),
                        sessionLocked ? "with the PC locked, the finished meeting stores the three marks in order and no picture"
                            : $"the finished meeting stores the three marks in order, the first with its screenshot: a PNG of the fixture window alone at its size in pixels ({picture.Width} × {picture.Height}), without the window over it, and no picture for the refused ones");
                    panel.Refresh(); SelectMeeting(markedMeeting.Id); Tab("Notes").IsChecked = true; await Task.Delay(100);
                    var notesOfMarks = panel.NotesState.Text;
                    Check(MeetingArchive.Notes(markedMeeting).EndsWith(MeetingMarks.Section(markedMeeting)) && notesOfMarks.Contains("\n\n" + MeetingMarks.SectionHeading + "\n- ")
                        && clocks.All(clock => notesOfMarks.Contains("\n- " + clock + " · "))
                        && panel.NotesScreenshots.Select(Named).SequenceEqual(sessionLocked ? [] : [$"Open the screenshot marked at {clocks[0]}"]),
                        "the notes on the History page end with the marked moments, one line per mark, and a thumbnail for the one with a screenshot");
                    panelArchive.Delete(markedMeeting.Id); panel.Refresh();
                }
                // A starting meeting ends as a recording one does. BeginAsync is held at its yield, the pill on screen and no
                // device open, while each event is sent; or the event comes from inside the device open; or the open fails.
                async Task<string> StartingMeeting(string name, Action send, bool fromInsideOpen = false, bool openFails = false)
                {
                    var opens = 0; HeldBackSource? source = null; var documentsBefore = panelArchive.List().Count;
                    var beginning = panel.BeginAsync(active =>
                    {
                        opens++;
                        if (openFails) throw new InvalidOperationException("Stand-in microphone failed to open.");
                        source = new HeldBackSource();
                        active.Start([(source, "mic", "Held-back microphone")]);
                        if (fromInsideOpen) send();
                    });
                    var startingShown = panel.IsStarting && panel.IsCapturing && PillShown() && System.Windows.Application.Current.Windows.OfType<MeetingHud>().Any(window => window.IsVisible && window.Starting);
                    if (!fromInsideOpen && !openFails) send();
                    await beginning; await Task.Delay(150);
                    var ended = !panel.IsRecording && !panel.IsStarting && !PillShown() && panelArchive.List().Count == documentsBefore;
                    var deviceUntouched = fromInsideOpen ? opens == 1 && source is { Started: true, Disposed: true } : openFails ? opens == 1 : opens == 0;
                    return $"{name}: {(startingShown && ended && deviceUntouched ? "ended" : "NOT ended")} (starting shown {startingShown}, opens {opens}, closed {source?.Disposed ?? false}, meetings {panelArchive.List().Count - documentsBefore:+0;-0;0})";
                }
                MeetingShortcutDecision? stopDuringStart = null;
                var startingMeeting = new List<string>
                {
                    await StartingMeeting("meeting shortcut", () => stopDuringStart = panel.PressShortcut(false, false, false, _ => throw new InvalidOperationException("The shortcut started a second meeting."))),
                    await StartingMeeting("Stop; finish later", () => Click("Stop; finish later")),
                    await StartingMeeting("Quit", () => _ = panel.StopOperationsAsync()),
                    await StartingMeeting("meeting shortcut while the devices open", () => panel.PressShortcut(false, false, false, _ => throw new InvalidOperationException("The shortcut started a second meeting.")), fromInsideOpen: true),
                    await StartingMeeting("devices fail to open", () => { }, openFails: true),
                };
                var meetingOpenFailure = panel.MeetingNotices.Notices.Find("meeting-could-not-start");
                var startAgain = Descendants(host).OfType<System.Windows.Controls.Button>().Any(button => button.Content as string == "Start meeting" && button.IsEnabled);
                Check(startingMeeting.All(result => result.Contains(": ended")) && stopDuringStart is { Action: MeetingShortcutAction.Stop } && meetingOpenFailure is { Kind: NoticeKind.Error } && startAgain,
                    $"a starting meeting, which counts as capturing so closing the window is refused, ends without opening a device or leaving a meeting on the meeting shortcut, Stop; finish later and Quit; ended while its devices open they are closed at once and its record removed; a failed open removes the pill with the error card and Start meeting is offered again ({string.Join("; ", startingMeeting)})");
                panel.MeetingNotices.Notices.Clear("meeting-could-not-start");
                Selector("Default meeting languages").SelectedItem = Selector("Default meeting languages").Items.OfType<ComboBoxItem>().Single(item => (string)item.Tag == "de");
                SaveMeetingPreferences();
                Check(Settings.Load().MeetingLanguages == "de" && panel.SelectedLanguages == "de" && ChipText("Meeting languages") == "German only"
                    && !Descendants(host).OfType<System.Windows.Controls.TextBox>().Any(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Meeting vocabulary"),
                    "Save preferences stores the default languages and the Meetings page starts with them; the Meetings page has no vocabulary of its own");
                panel.Dispose(); host.Close();
            }
            finally { File.Delete(wav); }
            var pipeline = settings.Snapshot(); pipeline.OutputStyle = OutputStyle.LocalPolish;
            var rewritten = await DictationPipeline.ProcessAsync("We should review the build. Please do not delete the file. The voltage is 42 V.", pipeline, CancellationToken.None);
            Check(rewritten.Final.Contains("42") && rewritten.Final.Contains("not", StringComparison.OrdinalIgnoreCase), "local polish preserves critical facts or visibly falls back");
            if (File.Exists(settings.LocalRewriteModelPath)) Check(rewritten.Notice is null, "installed local polish runs successfully");
            var german = await DictationPipeline.ProcessAsync("Wir sollten den Build prüfen. Bitte nicht die Datei löschen. Die Spannung beträgt 42 V.", pipeline, CancellationToken.None);
            Check(german.Final.Contains("42") && german.Final.Contains("nicht", StringComparison.OrdinalIgnoreCase), "German local polish preserves facts or visibly falls back");
            var diagnostic = JsonSerializer.Serialize(HealthChecks.Metadata(settings));
            Check(!diagnostic.Contains(Settings.Root) && !diagnostic.Contains("42 V") && !diagnostic.Contains(settings.RewriteEndpoint), "diagnostics exclude private paths, transcript and endpoint");
            // The meetings the History checks above left, with the notes the stand-in model wrote, for the History screenshots.
            var screenshotArchive = new MeetingArchive(Path.Combine(Settings.Root, "meetings"));
            string[] historyTitles = ["Design review", "Supplier call", "Weekly sync"];
            // A realistic saved state for the screenshots: the default meeting choices with a screenshot for each mark, two profiles, names,
            // corrections and a snippet.
            settings.MeetingLanguages = SpeechLanguages.Offered; settings.SystemAudioColor = SystemAudioColors.Default; settings.RetainMeetingAudio = false; settings.MarkScreenshots = true;
            settings.Vocabulary = "Private Flow,Qwen ; Lumen";
            settings.Profiles = [new() { Name = "Code", Applications = "Code.exe, WindowsTerminal.exe", Language = "en", OutputStyle = OutputStyle.Exact, Technical = true, ShortcutModifiers = 3, ShortcutKey = 0x50 },
                new() { Name = "Mails", Applications = "OUTLOOK.EXE", Language = "de", OutputStyle = OutputStyle.LocalPolish }];
            settings.Corrections = [new() { Original = "private flow", Replacement = "Private Flow", Language = "auto" }, new() { Original = "lumen app", Replacement = "Lumen", Language = "en" }];
            settings.Snippets = [new() { Original = "my signature", Replacement = "Best regards, Alex", Language = "en" }];
            settings.SaveAs(settings);
            var main = new MainWindow(); main.Show(); await Task.Delay(200);
            Check(main.FindName("OutputLocal") is System.Windows.Controls.RadioButton, "local output control initializes");
            // Press to pill (the owner, 2026-11-17: "on first use it takes about one whole second until the pill comes up"): the pill shows, dimmed
            // as starting, before the microphone opens, and leaves the foreground where it was. A synthetic source stands in for the microphone;
            // the dictation is cancelled before anything could be pasted. Twice: the first and a later press of this instance.
            var pressTimes = new List<string>();
            // The window's timer ticks every 50 ms only while a dictation runs, and every 2 s while idle (DictationTable.TimerInterval).
            var windowTimer = (System.Windows.Threading.DispatcherTimer)typeof(MainWindow).GetField("timer", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(main)!;
            var timerIntervals = new List<double> { windowTimer.Interval.TotalMilliseconds };
            for (var press = 1; press <= 2; press++)
            {
                var foreground = Native.GetForegroundWindow();
                var pressClock = System.Diagnostics.Stopwatch.StartNew();
                double pillAt = 0, recordingAt = 0;
                var pillBeforeMicrophone = false; var foregroundKept = false;
                await main.Dictation.StartAsync(false, null, _ =>
                {
                    var pill = System.Windows.Application.Current.Windows.OfType<RecordingHud>().SingleOrDefault(window => window.IsVisible);
                    pillBeforeMicrophone = pill is { Starting: true } && System.Windows.Automation.AutomationProperties.GetName(pill) == "Private Flow starting";
                    foregroundKept = pill is not null && Native.GetForegroundWindow() == foreground && new System.Windows.Interop.WindowInteropHelper(pill).Handle != foreground;
                    if (press == 1 && pill is not null) Capture(pill, Path.Combine(output, "pill-starting.png"));
                    return new SyntheticSource(press == 1 ? speech : new float[speech.Length]);
                }, stage => { if (stage == "pill") pillAt = pressClock.Elapsed.TotalMilliseconds; else recordingAt = pressClock.Elapsed.TotalMilliseconds; });
                var recordingPill = System.Windows.Application.Current.Windows.OfType<RecordingHud>().SingleOrDefault(window => window.IsVisible);
                await Task.Delay(300);
                if (recordingPill is not null) Capture(recordingPill, Path.Combine(output, press == 1 ? "pill-recording.png" : "pill-recording-silent.png"));
                var listening = recordingPill is { Starting: false } && System.Windows.Automation.AutomationProperties.GetName(recordingPill) == "Private Flow recording" && main.Dictation.IsRecording;
                timerIntervals.Add(windowTimer.Interval.TotalMilliseconds);
                await main.Dictation.CancelAsync();
                timerIntervals.Add(windowTimer.Interval.TotalMilliseconds);
                var closed = !System.Windows.Application.Current.Windows.OfType<RecordingHud>().Any(window => window.IsVisible) && !main.Dictation.IsRecording;
                pressTimes.Add($"press {press}: pill drawn {pillAt:0} ms, recording {recordingAt:0} ms");
                Check(pillBeforeMicrophone && foregroundKept && listening && closed && pillAt > 0 && pillAt < PressToPillBound * 1000 && recordingAt >= pillAt,
                    $"a dictation press shows the pill within {PressToPillBound * 1000:0} ms, dimmed as starting before the microphone opens and without taking the foreground, then as recording; cancelled, it closes ({string.Join("; ", pressTimes)})");
            }
            Check(timerIntervals.SequenceEqual([2000, 50, 2000, 50, 2000]),
                $"the window's timer ticks every 2 s while idle, every 50 ms while a dictation records, and every 2 s again once it is cancelled ({string.Join(", ", timerIntervals)} ms)");
            await VerifyDeviceRefreshAsync(main, Check);
            T Element<T>(string name) where T : class => (T)main.FindName(name);
            void SavePreferencesInWindow() => Element<System.Windows.Controls.Button>("SavePreferencesButton").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            // A starting dictation ends as a recording does: each event is sent while the microphone open is held back, from
            // the stage "pill", which comes after the yield and before the start checks whether it was ended; or from inside the open; or
            // the open fails. Nothing may open, start recording or stay on screen.
            var startingCancel = Element<System.Windows.Controls.Button>("CancelButton");
            var startingNotices = Element<NoticeStack>("DictateNotices");
            async Task<string> StartingDictation(string name, Action send, bool fromInsideOpen = false, bool openFails = false, ActivationShortcut? held = null, bool endedByTimer = false)
            {
                var opens = 0; HeldBackSource? source = null; var armed = false;
                IAudioSource Open(string _)
                {
                    opens++;
                    if (openFails) throw new InvalidOperationException("Stand-in microphone failed to open.");
                    source = new HeldBackSource();
                    if (fromInsideOpen) send();
                    return source;
                }
                await main.Dictation.StartAsync(false, held, Open, stage =>
                {
                    if (stage != "pill") return;
                    armed = main.Dictation.IsStarting && main.Dictation.EscapeRegistered && startingCancel.IsEnabled && main.Dictation.IsRecording;
                    if (!fromInsideOpen && !openFails) send();
                });
                await Task.Delay(150);
                var pillGone = !System.Windows.Application.Current.Windows.OfType<RecordingHud>().Any(window => window.IsVisible);
                var ended = !main.Dictation.IsRecording && !main.Dictation.IsStarting && !main.Dictation.EscapeRegistered && !startingCancel.IsEnabled;
                var deviceUntouched = fromInsideOpen ? opens == 1 && source is { Started: false, Disposed: true } : openFails ? opens == 1 : opens == 0;
                var passed = (armed || endedByTimer) && pillGone && ended && deviceUntouched;
                return $"{name}: {(passed ? "ended" : "NOT ended")} (armed {armed}, opens {opens}, started {source?.Started ?? false}, closed {source?.Disposed ?? false}, pill gone {pillGone})";
            }
            var startingDictation = new List<string>
            {
                await StartingDictation("second press", () => main.Dictation.Toggle()),
                await StartingDictation("Escape", () => _ = main.Dictation.CancelAsync()),
                await StartingDictation("Cancel", () => startingCancel.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent))),
                await StartingDictation("Escape while the microphone opens", () => _ = main.Dictation.CancelAsync(), fromInsideOpen: true),
            };
            var cancelledStatus = Element<TextBlock>("Status").Text;
            // Hold to talk, shown and not saved: the shortcut is not held, so the window's timer (FollowHeldShortcut every 50 ms) reads a release
            // during the yield, usually before the stage, and ends the start as a tap; the stage sends the same check in case it did not.
            var behaviorChoice = Element<System.Windows.Controls.ComboBox>("ShortcutBehaviorChoice");
            behaviorChoice.SelectedItem = Element<System.Windows.Controls.ComboBoxItem>("HoldToTalkOption");
            startingDictation.Add(await StartingDictation("hold-to-talk release", () => main.Dictation.FollowHeldShortcut(), held: new ActivationShortcut(0, 0x77), endedByTimer: true));
            var releasedNote = startingNotices.Notices.Find(DictationController.OutcomeKey)?.Title;
            behaviorChoice.SelectedItem = Element<System.Windows.Controls.ComboBoxItem>("ToggleOption");
            startingDictation.Add(await StartingDictation("microphone fails to open", () => { }, openFails: true));
            var openFailure = startingNotices.Notices.Find(DictationController.FailedKey);
            // A start ended at its pill, then a new one before the first resumes: the first opens nothing, the second records.
            HeldBackSource? second = null; var firstOpens = 0; Task? secondStart = null;
            await main.Dictation.StartAsync(false, null, _ => { firstOpens++; return new HeldBackSource(); }, stage =>
            {
                if (stage != "pill") return;
                _ = main.Dictation.CancelAsync();
                secondStart = main.Dictation.StartAsync(false, null, _ => second = new HeldBackSource());
            });
            if (secondStart is not null) await secondStart;
            var secondRecords = firstOpens == 0 && second is { Started: true, Disposed: false } && main.Dictation.IsRecording && !main.Dictation.IsStarting;
            await main.Dictation.CancelAsync(); await Task.Delay(150);
            startingNotices.Notices.Clear(DictationController.FailedKey); startingNotices.Notices.Clear(DictationController.OutcomeKey);
            Check(startingDictation.All(result => result.Contains(": ended")) && cancelledStatus == "Cancelled. No pending insertion." && releasedNote == "Released too soon"
                && openFailure is { Kind: NoticeKind.Error, Title: "The microphone could not start" } && secondRecords && main.UnsavedPreferenceSections.Count == 0,
                $"a starting dictation, with Escape registered and Cancel enabled before its pill yields, ends without recording on a second press, Escape, Cancel, a hold-to-talk release (a tap) and a cancel while the microphone opens (closed at once); a failed open removes the pill with the error card; a start ended at its pill does not complete a newer one ({string.Join("; ", startingDictation)}; second start records {secondRecords})");
            await VerifyPolishStartsWhileRecordingAsync(main, output, Check);
            var navigation = Element<System.Windows.Controls.ListBox>("Navigation");
            var sidebar = Element<System.Windows.Controls.TextBox>("SearchBox");
            Check(navigation.Items.Cast<object>().Select(item => item.ToString()).SequenceEqual(["Dictate", "Meetings", "History", "Vocabulary"]), "the sidebar lists Dictate, Meetings, History and Vocabulary");
            Check(Descendants(Element<System.Windows.Controls.Button>("SettingsButton")).OfType<System.Windows.Shapes.Path>().Single().Data == main.FindResource("IconGear"), "the settings button in the sidebar shows the gear");
            Capture(main, Path.Combine(output, "workspace.png"));
            // A dictation result as review-first shows it, for the screenshot.
            var dictationView = (IDictationView)main;
            dictationView.ShowResult("um so the demo is at eleven, no wait, at twelve thirty in room four", "So the demo is at 12:30 in room 4.");
            dictationView.ShowStatus("Ready to review • 1.4s");
            await Task.Delay(150); Capture(main, Path.Combine(output, "dictate-result.png"));
            Check(Element<System.Windows.Controls.TextBox>("Transcript").Text == "So the demo is at 12:30 in room 4.", "the Dictate page shows a result in its composer");
            // A voice memo of one sentence from a synthetic source, ended with the memo button as a click does. Copy goes to a stand-in, never
            // the real clipboard.
            var memoButton = Element<System.Windows.Controls.Button>("MemoButton");
            var memoList = Element<System.Windows.Controls.ItemsControl>("MemoList");
            var memoCount = Element<TextBlock>("MemoCount");
            var composerBefore = (Element<System.Windows.Controls.TextBox>("Transcript").Text, Element<System.Windows.Controls.TextBox>("Diff").Text);
            var lastResultBefore = main.Dictation.LastResult;
            var memoSpeech = new SyntheticSource(speech[..(speech.Length / 5)]);
            await main.Dictation.StartAsync(false, null, _ => memoSpeech, asMemo: true);
            await WaitAsync(() => memoSpeech.Played, 30);
            var memoRecording = main.Dictation.IsRecording && memoButton.Content as string == "Stop" && Element<TextBlock>("Status").Text.StartsWith("Recording a memo");
            // As from the Transcribe file picker, which stays open while the memo shortcut starts a memo.
            await main.Dictation.TranscribeFileAsync(Path.Combine(output, "chosen-while-recording.wav"));
            memoButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await WaitAsync(() => !main.Dictation.IsRecording && !main.Dictation.IsBusy, 60); await Task.Delay(150);
            var savedMemos = main.Dictation.Memos.List();
            var memoStatus = Element<TextBlock>("Status").Text;
            var memoRows = memoList.Items.OfType<MemoRow>().ToArray();
            var memoListed = savedMemos is [{ } onlyMemo] && onlyMemo.Text.Contains("not delete", StringComparison.OrdinalIgnoreCase) && memoRows is [{ } onlyRow] && onlyRow.Memo == onlyMemo
                && memoCount.Text == $"1 of {VoiceMemos.Capacity} kept, newest first" && Element<System.Windows.Controls.Button>("DeleteAllMemosButton").IsEnabled;
            var composerKept = (Element<System.Windows.Controls.TextBox>("Transcript").Text, Element<System.Windows.Controls.TextBox>("Diff").Text) == composerBefore
                && ReferenceEquals(main.Dictation.LastResult, lastResultBefore);
            Capture(main, Path.Combine(output, "dictate-memo.png"));
            System.Windows.Controls.Button MemoRowButton(string action) =>
                VisualDescendants(memoList).OfType<System.Windows.Controls.Button>().Single(button => System.Windows.Automation.AutomationProperties.GetName(button).StartsWith(action + " the memo of "));
            var copiedMemos = new List<string>(); main.CopyMemoText = copiedMemos.Add;
            MemoRowButton("Copy").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            var copyStatus = Element<TextBlock>("Status").Text;
            MemoRowButton("Delete").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); await Task.Delay(100);
            var memoFileAfterDelete = File.ReadAllText(main.Dictation.Memos.FilePath).Trim();
            Check(memoRecording && memoListed && composerKept && memoStatus == "Memo saved." && copiedMemos.SequenceEqual(savedMemos.Select(memo => memo.Text))
                && copyStatus == "Memo copied. Paste it into the app you choose." && memoFileAfterDelete == "[]" && memoList.Items.Count == 0
                && memoCount.Text == $"No memos yet. The newest {VoiceMemos.Capacity} are kept." && !Element<System.Windows.Controls.Button>("DeleteAllMemosButton").IsEnabled,
                $"a voice memo records with its own status, stays a memo when a file is chosen meanwhile, is saved to memos.json and listed on the Dictate page while the composer and the last result stay as they were; Copy hands over its text, Delete empties the file and the list (recording {memoRecording}, listed {memoListed}, composer kept {composerKept}, status “{memoStatus}”, copied {copiedMemos.Count}, file after delete {memoFileAfterDelete})");
            main.ShowPage("Meetings"); await Task.Delay(150); Capture(main, Path.Combine(output, "meetings.png"));
            var meetingShortcutLink = Descendants(main).OfType<System.Windows.Documents.Hyperlink>().Single(link => System.Windows.Automation.AutomationProperties.GetName(link) == "Set a meeting shortcut");
            meetingShortcutLink.RaiseEvent(new RoutedEventArgs(System.Windows.Documents.Hyperlink.ClickEvent)); await Task.Delay(150);
            Check(main.SettingsOpen && main.SettingsSection == MainWindow.ShortcutsTitle, "the link on the Meetings page opens the settings popup at the shortcuts");
            main.CloseSettings(); await Task.Delay(150);
            main.ShowPage("History"); await Task.Delay(150);
            var windowPanel = Descendants(main).OfType<MeetingsPanel>().Single();
            var history = Descendants(main).OfType<System.Windows.Controls.ListBox>().Single(list => System.Windows.Automation.AutomationProperties.GetName(list) == "Past meetings");
            void Open(string title) => history.SelectedItem = history.Items.OfType<System.Windows.Controls.ListBoxItem>().Single(item => ((MeetingDocument)item.Tag).Title == title);
            Open("Design review"); await Task.Delay(150);
            Capture(main, Path.Combine(output, "history.png"));
            var historySearch = Descendants(main).OfType<System.Windows.Controls.TextBox>().Single(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Search meetings");
            historySearch.Text = "twelve thirty"; await Task.Delay(150);
            Capture(main, Path.Combine(output, "history-search.png"));
            var searchedInWindow = history.Items.Count == 2 && windowPanel.HighlightedRows.Count == 2 && Element<ContentControl>("PageActions").Content is FrameworkElement header && Descendants(header).Contains(historySearch);
            historySearch.Text = "";
            Descendants(main).OfType<System.Windows.Controls.RadioButton>().Single(tab => tab.Content as string == "Notes").IsChecked = true;
            Open("Supplier call"); await Task.Delay(150);
            Capture(main, Path.Combine(output, "history-notes.png"));
            var noticeInWindow = windowPanel.NotesState is { WriteButton: "Write notes with test-model at notes.invalid", WrittenBy: null } state && KeysOf(state.Notices).SequenceEqual([NotesStatus.RuleBasedKey]);
            Open("Design review"); await Task.Delay(150);
            Capture(main, Path.Combine(output, "history-model-notes.png"));
            // The Export menu with the calendar choice, and the export of the shown meeting's action items to a local file.
            var exportButton = Descendants(main).OfType<System.Windows.Controls.Button>().Single(button => button.Content as string == "Export" && button.ContextMenu is not null);
            exportButton.ContextMenu.IsOpen = true; await Task.Delay(150);
            CaptureElement(exportButton.ContextMenu, Path.Combine(output, "history-export-menu.png"));
            var exportLabels = exportButton.ContextMenu.Items.OfType<System.Windows.Controls.MenuItem>().Select(item => (item.Header as TextBlock)?.Text).ToArray();
            exportButton.ContextMenu.IsOpen = false; await Task.Delay(150);
            Check(exportLabels.SequenceEqual(MeetingsPanel.ExportChoices.Select(choice => choice.Label)) && exportLabels.Contains("Action items as calendar tasks (.ics)"),
                "the Export menu on the History page offers the action items as calendar tasks beside the other exports");
            var calendarFile = Path.Combine(output, "design-review.ics");
            var expectedTasks = ActionItems.Of(windowPanel.SelectedMeeting!).Count;
            windowPanel.ChooseExportFile = _ => calendarFile; ChooseExport(main, "Action items as calendar tasks (.ics)"); await Task.Delay(150); windowPanel.ChooseExportFile = null;
            Check(expectedTasks == 0 ? !File.Exists(calendarFile) && KeysOf(windowPanel.SelectedNotices.Shown).Contains("history-no-action-items")
                : File.ReadAllText(calendarFile) is var calendarText && calendarText.StartsWith("BEGIN:VCALENDAR\r\n", StringComparison.Ordinal)
                    && System.Text.RegularExpressions.Regex.Count(calendarText, "BEGIN:VTODO") == expectedTasks,
                $"in the window, the calendar export writes one task per action item of the notes shown, or says that there are none ({expectedTasks})");
            // A citation on the Notes tab reads as time and speaker and leads to its row on the Transcript tab.
            var citations = windowPanel.NotesCitations;
            var citedText = citations.Count == 0 ? "" : new System.Windows.Documents.TextRange(citations[0].ContentStart, citations[0].ContentEnd).Text;
            if (citations.Count > 0) citations[0].RaiseEvent(new RoutedEventArgs(System.Windows.Documents.Hyperlink.ClickEvent));
            await Task.Delay(200);
            Capture(main, Path.Combine(output, "history-citation-opened.png"));
            var transcriptShown = Descendants(main).OfType<System.Windows.Controls.RadioButton>().Single(tab => tab.Content as string == "Transcript").IsChecked == true;
            Check(citedText == "[04:30 · You]" && transcriptShown && windowPanel.SelectedRow is { Start: 270, Speaker: "You" } && !windowPanel.NotesState.Text.Contains("Design review ·"),
                $"a citation on the Notes tab shows only time and speaker, and pressing it opens the Transcript tab at that row ({citedText})");
            // A re-transcription gives every row a new identifier; the citation then leads to the row at its time and speaker.
            var rowCitedBefore = windowPanel.SelectedRow?.Id;
            var renumbered = screenshotArchive.Load(windowPanel.SelectedMeeting!.Id);
            foreach (var row in renumbered.Segments) row.Id = Guid.NewGuid().ToString("N");
            screenshotArchive.Save(renumbered);
            Open("Supplier call"); windowPanel.Refresh(); Open("Design review"); await Task.Delay(100);
            Descendants(main).OfType<System.Windows.Controls.RadioButton>().Single(tab => tab.Content as string == "Notes").IsChecked = true; await Task.Delay(100);
            var renumberedCitations = windowPanel.NotesCitations;
            if (renumberedCitations.Count > 0) renumberedCitations[0].RaiseEvent(new RoutedEventArgs(System.Windows.Documents.Hyperlink.ClickEvent));
            await Task.Delay(150);
            Check(windowPanel.SelectedRow is { Start: 270, Speaker: "You" } renumberedRow && renumberedRow.Id != rowCitedBefore && renumbered.Segments.Any(row => row.Id == renumberedRow.Id)
                && !windowPanel.NotesNotices.Shown.Any(notice => notice.Key == "notes-row-gone"),
                "after a re-transcription gave the rows new identifiers, a citation leads to the row at its time and speaker instead of saying the row is gone");
            Descendants(main).OfType<System.Windows.Controls.RadioButton>().Single(tab => tab.Content as string == "Notes").IsChecked = true; await Task.Delay(100);
            Check(searchedInWindow && noticeInWindow && windowPanel.NotesState.WrittenBy is { } writtenBy && writtenBy.StartsWith("Written by test-model through the API on ") && windowPanel.NotesState.Notices.Count == 0,
                "in the window, the History page searches from its header, shows the notice with rule-based notes and the stored model notes after a restart");
            // Rename and Copy in the window, for the screenshots, with a title too long for the heading. Copy writes to a stand-in, not to
            // the clipboard of this desktop.
            var windowCopied = new List<string>(); windowPanel.WriteClipboard = windowCopied.Add;
            void PressOnHistory(System.Windows.Controls.Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            System.Windows.Controls.Button HistoryButton(string name) => Descendants(main).OfType<System.Windows.Controls.Button>().Single(button => System.Windows.Automation.AutomationProperties.GetName(button) == name || button.Content as string == name);
            var windowTitleBox = Descendants(main).OfType<System.Windows.Controls.TextBox>().Single(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Title of the selected meeting");
            const string LongTitle = "Design review with the supplier: demo date, lab booking, the invoice follow-up and the launch plan for the spring release";
            var renamedId = windowPanel.SelectedMeeting!.Id;
            PressOnHistory(HistoryButton("Rename meeting")); windowTitleBox.Text = LongTitle; await Task.Delay(150);
            Capture(main, Path.Combine(output, "history-rename.png"));
            PressOnHistory(HistoryButton("Rename")); await Task.Delay(150);
            Capture(main, Path.Combine(output, "history-renamed.png"));
            var renamedInWindow = screenshotArchive.Load(renamedId).Title == LongTitle && windowPanel.SelectedMeeting?.Title == LongTitle
                && history.Items.OfType<System.Windows.Controls.ListBoxItem>().Count(item => ((MeetingDocument)item.Tag).Title == LongTitle) == 1 && Element<TextBlock>("Status").Text == $"Meeting renamed to “{LongTitle}”.";
            PressOnHistory(HistoryButton("Copy notes")); await Task.Delay(150);
            Capture(main, Path.Combine(output, "history-copied.png"));
            var copiedInWindow = windowCopied.Count == 1 && windowCopied[0] == MeetingHistory.ExportedNotes(windowPanel.SelectedMeeting!) && windowCopied[0].Contains($"[{LongTitle} · 00:04:30 · You · ")
                && Element<TextBlock>("Status").Text == "Notes copied. Paste them into the app you choose.";
            PressOnHistory(HistoryButton("Rename meeting")); windowTitleBox.Text = "Design review"; PressOnHistory(HistoryButton("Rename")); await Task.Delay(150);
            Check(renamedInWindow && copiedInWindow && screenshotArchive.Load(renamedId).Title == "Design review",
                $"in the window, Rename saves a long title that the heading cuts before the edit button, the list shows it, and Copy notes copies the written notes citing it (renamed {renamedInWindow}, copied {copiedInWindow})");
            // The confirmation before deleting a meeting, for the screenshot; Cancel keeps the meeting.
            var moreInWindow = Descendants(main).OfType<System.Windows.Controls.Button>().Single(button => System.Windows.Automation.AutomationProperties.GetName(button) == "More meeting actions");
            moreInWindow.ContextMenu.Items.OfType<System.Windows.Controls.MenuItem>().First(item => ((TextBlock)item.Header).Text == "Delete meeting").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
            await Task.Delay(200);
            Capture(main, Path.Combine(output, "confirmation.png"));
            var windowQuestion = Descendants(main).OfType<Border>().Single(border => System.Windows.Automation.AutomationProperties.GetName(border) == ConfirmationDialog.AutomationName);
            Descendants(windowQuestion).OfType<System.Windows.Controls.Button>().Single(button => button.Content as string == "Cancel").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await Task.Delay(150);
            Check(windowPanel.SelectedMeeting?.Title == "Design review" && screenshotArchive.List().Any(document => document.Title == "Design review"), "in the window, Cancel in the confirmation keeps the meeting");
            // The action items of every meeting in the window, with a meeting whose rule-based notes name owners and due dates, for the screenshots.
            var launchStarted = new DateTimeOffset(DateTime.Today.AddDays(-1).AddHours(10));
            var launch = new MeetingDocument
            {
                Title = "Launch sync", Status = "Complete", Started = launchStarted, Ended = launchStarted.AddMinutes(30), Vocabulary = "Priya, Ben", MicrophoneDevice = "Synthetic headset microphone", PlaybackDevice = "Synthetic speakers",
                Segments = [.. new[] { ("Ana", "Priya, can you update the pricing page before Friday?"), ("Priya", "Sure, I'll do it by Friday."), ("Ben", "I'll send the release notes tomorrow."),
                    ("Ana", "Someone has to check the German translation."), ("Ben", "And I'll book the room for the launch party next week.") }
                    .Select((row, index) => new MeetingSegment { Start = 30 * index + 60, End = 30 * index + 70, Speaker = row.Item1, Channel = index % 2 == 0 ? "mic" : "system", Text = row.Item2 })]
            };
            screenshotArchive.Save(launch); windowPanel.Refresh();
            windowPanel.ShowActionItems(); await WaitAsync(() => windowPanel.ActionItemsRead, 10); await Task.Delay(150);
            Capture(main, Path.Combine(output, "history-action-items.png"));
            var windowOpenItems = windowPanel.ActionItemsState;
            var releaseMark = windowPanel.ActionItemMarks[windowOpenItems.Items.ToList().FindIndex(item => item.Text == "I'll send the release notes tomorrow.")];
            ((System.Windows.Automation.Provider.IToggleProvider)new System.Windows.Automation.Peers.CheckBoxAutomationPeer(releaseMark)).Toggle();
            windowPanel.FilterActionItems(false); await Task.Delay(150);
            Capture(main, Path.Combine(output, "history-action-items-all.png"));
            var windowAllItems = windowPanel.ActionItemsState;
            windowPanel.ActionItemLinks[windowAllItems.Items.ToList().FindIndex(item => item.Owner == "Priya")].RaiseEvent(new RoutedEventArgs(System.Windows.Documents.Hyperlink.ClickEvent));
            await Task.Delay(200);
            Capture(main, Path.Combine(output, "history-action-item-opened.png"));
            Check(windowOpenItems.Shown && windowOpenItems.Items.Count(item => item.MeetingTitle == "Launch sync") == 4 && !windowOpenItems.Items.Any(item => item.Text == "Book room 4.")
                && windowAllItems.Items.Single(item => item.Text == "I'll send the release notes tomorrow.").Done && windowAllItems.Items.Single(item => item.Text == "Book room 4.").Done
                && screenshotArchive.Load(launch.Id).DoneActionItems.Count == 1 && windowPanel.SelectedMeeting?.Title == "Launch sync" && windowPanel.SelectedRow is { Start: 60 } && !windowPanel.ActionItemsState.Shown,
                $"in the window, the History page lists the action items of every meeting, keeps a done mark in its meeting's file and under All, and opens a meeting at an item's row ({windowOpenItems.Summary})");
            windowPanel.FilterActionItems(true);
            screenshotArchive.Delete(launch.Id); windowPanel.Refresh();
            // A meeting file with a row at a time no clock can show, as a damaged or hand-edited file can have it, lists and opens: the row keeps
            // its text, last and without a time, under a card that says so. Without an end time, the list takes the meeting's length from its rows.
            var damagedTimes = new MeetingDocument { Title = "Damaged times", Status = "Complete", Started = DateTimeOffset.UtcNow.AddHours(-2),
                Segments = [new() { Start = 5, End = 8, Speaker = "You", Channel = "mic", Text = "We ship on Friday." },
                    new() { Start = 1e12, End = 1e12, Speaker = "Remote speaker", Channel = "system", Text = "Alex will send the report by Monday." }] };
            screenshotArchive.Save(damagedTimes); windowPanel.Refresh();
            Open(damagedTimes.Title); await Task.Delay(150);
            Capture(main, Path.Combine(output, "history-damaged-times.png"));
            var timeColumn = Descendants(main).OfType<System.Windows.Controls.DataGrid>().Single(grid => System.Windows.Automation.AutomationProperties.GetName(grid) == "Meeting transcript rows")
                .Columns.Single(column => column.Header as string == "Time");
            var shownTimes = windowPanel.SelectedMeeting?.Segments.OrderBy(segment => segment.Start).Select(segment => (timeColumn.GetCellContent(segment) as TextBlock)?.Text).ToArray() ?? [];
            Check(windowPanel.SelectedMeeting?.Id == damagedTimes.Id && shownTimes.SequenceEqual(["00:05", ""])
                && windowPanel.SelectedNotices.Shown.Any(notice => notice is { Key: "history-damaged", Kind: NoticeKind.Warning } && notice.Text == MeetingArchive.DescribeDamage(1)),
                $"in the window, a meeting with a row at a time no clock can show is listed and opens, the row last without a time, under a card that says so ({string.Join(" | ", shownTimes)})");
            screenshotArchive.Delete(damagedTimes.Id); windowPanel.Refresh();
            // The item opened its meeting on the Transcript tab; the notes steps below press the Notes tab's actions.
            Open("Supplier call"); Descendants(main).OfType<System.Windows.Controls.RadioButton>().Single(tab => tab.Content as string == "Notes").IsChecked = true; await Task.Delay(150);
            Descendants(main).OfType<System.Windows.Documents.Hyperlink>().Single(link => System.Windows.Automation.AutomationProperties.GetName(link) == "Choose how notes are written")
                .RaiseEvent(new RoutedEventArgs(System.Windows.Documents.Hyperlink.ClickEvent));
            await Task.Delay(300);
            Capture(main, Path.Combine(output, "settings-meeting-notes.png"));
            Check(main.SettingsOpen && main.SettingsSection == MainWindow.ModelsTitle, "the link with the notice opens the settings popup at Models with the notes setting");
            // The local model style without its model: the install action on the Notes tab and under Models. Nothing is pressed.
            Descendants(main).OfType<System.Windows.Controls.RadioButton>().Single(option => System.Windows.Automation.AutomationProperties.GetName(option) == "Meeting notes: Local model").IsChecked = true;
            SavePreferencesInWindow();
            main.CloseSettings(); await Task.Delay(150);
            Capture(main, Path.Combine(output, "history-install.png"));
            Check(windowPanel.NotesInstallState.Button == $"Install the meeting notes model ({SpeechRuntime.Gigabytes(MeetingNotesModel.DownloadBytes)} GB)" && windowPanel.NotesState.WriteButton is null && !MeetingNotesModel.IsInstalled(Settings.Load()),
                "in the window, the Notes tab offers to install the meeting notes model with its size while the local model style lacks it");
            // The install runs under Settings → Models like every other one, here with a stand-in for the setup script: it names its size,
            // shows its progress on the bar of the meeting progress, can be cancelled, says why it failed and, once done, turns into the write
            // button. Nothing is downloaded.
            var installLabel = MeetingsPanel.NotesInstallLabel;
            var notesSetups = new List<string>();
            Func<IProgress<string>, CancellationToken, Task<string?>> notesSetup = (_, _) => throw new InvalidOperationException("No install answer is set.");
            main.Workspace.RunSetup = (script, arguments, token, progress) =>
            {
                notesSetups.Add(script + " " + string.Join(" ", arguments.TakeWhile(argument => argument != "-ResultFile")));
                return notesSetup(progress!, token);
            };
            var offered = windowPanel.NotesInstallState;
            Check(offered.Button == installLabel && windowPanel.NotesChoiceInstall.Button.Content as string == installLabel && offered.Description!.Contains("nothing is downloaded before you press it") && offered.Progress is null
                && notesSetups.Count == 0 && !MeetingNotesModel.IsInstalled(main.SharedSettings),
                "with the local model style and no model, the Notes tab and the Local model choice under Models offer the install with its download size, and nothing is downloaded before the press");
            System.Windows.Controls.Button WindowButton(string label) => Descendants(main).OfType<System.Windows.Controls.Button>().First(button => button.IsVisible && button.Content as string == label);
            void PressInWindow(string label) => WindowButton(label).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            notesSetup = (progress, _) => { progress.Report("Downloading Qwen3.5-4B-Q4_K_M.gguf..."); return Task.FromResult<string?>(SpeechSetup.FailureMessage("Checksum mismatch; nothing installed.")); };
            PressInWindow(installLabel);
            await WaitAsync(() => main.Workspace.NotesInstallInModels.Failure is not null, 5);
            var installCard = windowPanel.NotesState.Notices.FirstOrDefault();
            var settingsInstallCard = main.Workspace.ModelsNotices.Notices.Find(NotesStatus.InstallFailedKey);
            Check(notesSetups.SequenceEqual(["setup-rewrite.ps1 -Part notes"]) && windowPanel.NotesInstallState.Button == installLabel && KeysOf(windowPanel.NotesState.Notices).SequenceEqual([NotesStatus.InstallFailedKey, NotesStatus.RuleBasedKey])
                && installCard is { Kind: NoticeKind.Error, Title: "The meeting notes model was not installed", Text: "Setup failed: Checksum mismatch; nothing installed." }
                && installCard.Detail!.EndsWith("Check network, available disk space and pinned download availability.")
                && main.Workspace.NotesInstallInModels.Failure == "Setup failed: Checksum mismatch; nothing installed." && settingsInstallCard?.Detail == installCard.Detail && settingsInstallCard.Action?.Label == "Try again"
                && Element<TextBlock>("Status").Text == "Installing the meeting notes model ended; Models and the Notes tab say how.",
                "a failed installation is an error card on the Notes tab, shortened with the whole reason as its detail, and under Models with Try again; the install is offered again");
            var notesFiles = new[] { main.SharedSettings.MeetingNotesEnginePath, main.SharedSettings.MeetingNotesModelPath };
            notesSetup = (progress, _) =>
            {
                progress.Report("Meeting notes model ready.");
                foreach (var file in notesFiles) { Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, ""); }
                return Task.FromResult<string?>(null);
            };
            PressInWindow(installLabel);
            await WaitAsync(() => windowPanel.NotesState.WriteButton is not null, 5);
            var installedNotes = windowPanel.NotesState; var installedOffer = windowPanel.NotesInstallState;
            bool Hidden(UIElement element) => Ancestors(element).Prepend(element).OfType<UIElement>().Any(shown => shown.Visibility == Visibility.Collapsed);
            Check(notesSetups.Count == 2 && installedNotes.WriteButton == "Write notes with the local model" && installedOffer.Button is null && installedOffer.Progress is null && KeysOf(installedNotes.Notices).SequenceEqual([NotesStatus.RuleBasedKey])
                && main.Workspace.NotesInstallInModels is { Progress: null, Failure: null } && Hidden(main.Workspace.ModelInstall(ModelCatalogue.NotesModel)) && Hidden(windowPanel.NotesChoiceInstall.Button)
                && Element<TextBlock>("Status").Text == "The meeting notes model is installed. Write notes with it on the Notes tab of a meeting.",
                "once installed, the Notes tab offers to write notes with the local model and Models no longer offers the install");
            foreach (var file in notesFiles) File.Delete(file);
            main.SharedSettings.SaveAs(main.SharedSettings); await Task.Delay(100);
            var releaseNotesInstall = new TaskCompletionSource();
            notesSetup = async (progress, token) =>
            {
                progress.Report("Downloading Qwen3.5-4B-Q4_K_M.gguf..."); progress.Report("Local model download: 42%");
                await releaseNotesInstall.Task.WaitAsync(token);
                progress.Report("Local model download: 30%"); progress.Report("Expanding the runtime...");
                await Task.Delay(Timeout.Infinite, token); return null;
            };
            PressInWindow(installLabel);
            await WaitAsync(() => windowPanel.NotesInstallState.Share == .42, 5); await Task.Delay(200);
            Capture(main, Path.Combine(output, "notes-install-progress.png"));
            var notesTabInstalling = windowPanel.NotesInstallState;
            main.ShowSettings(MainWindow.ModelsTitle); await Task.Delay(150);
            // With room below, so the screenshot shows the whole row around the bar.
            var settingsBar = Descendants(main).OfType<SetupProgressView>().First(view => view.Shown && !Descendants(windowPanel.History).Contains(view));
            settingsBar.BringIntoView(new Rect(0, 0, settingsBar.ActualWidth, settingsBar.ActualHeight + 120)); await Task.Delay(300);
            Capture(main, Path.Combine(output, "settings-install-progress.png"));
            var settingsInstallingInWindow = main.Workspace.NotesInstallInModels;
            releaseNotesInstall.SetResult();
            await WaitAsync(() => windowPanel.NotesInstallState.Progress?.Contains("Expanding the runtime") == true, 5);
            var laterStep = windowPanel.NotesInstallState;
            PressInWindow("Cancel installing");
            await WaitAsync(() => main.Workspace.NotesInstallInModels.Failure is not null, 5);
            main.Workspace.RunSetup = SpeechSetup.RunAsync;
            Check(notesTabInstalling is { Button: "Cancel installing", Share: .42 } && notesTabInstalling.Progress!.StartsWith("Installing the meeting notes model · Downloading Qwen3.5-4B-Q4_K_M.gguf · 42%")
                && settingsInstallingInWindow.Progress == notesTabInstalling.Progress && settingsInstallingInWindow.Share == .42 && main.Workspace.NotesInstallInModels.Failure!.Contains("Installing was cancelled."),
                "in the window, the install shows its step and share on the bar of the meeting progress next to Cancel installing, on the Notes tab and under Models");
            Check(notesTabInstalling.Description is null && laterStep.Progress!.StartsWith("Installing the meeting notes model · Expanding the runtime · 42%") && laterStep.Share == .42
                && windowPanel.NotesState.Notices[0] is { Key: NotesStatus.InstallFailedKey, Text: "Installing was cancelled." } && windowPanel.NotesInstallState.Button == installLabel
                && windowPanel.NotesInstallState.Progress is null && notesSetups.Count == 3,
                "while it installs, both places show the step and its share on the bar of the meeting progress next to Cancel installing; the bar never falls and holds its value through a step without a percentage, and Cancel says so");
            // The Notes tab in its states, with a stand-in for the notes model: rule-based with the caveat, nothing found, and a failed run
            // over notes written before. At most one yellow line in each.
            Descendants(main).OfType<System.Windows.Controls.RadioButton>().Single(option => System.Windows.Automation.AutomationProperties.GetName(option) == "Meeting notes: API").IsChecked = true;
            SavePreferencesInWindow();
            main.CloseSettings(); await Task.Delay(150);
            Open("Supplier call"); await Task.Delay(150);
            Capture(main, Path.Combine(output, "notes-rule-based.png"));
            Capture(main, Path.Combine(output, "cards-notes-one.png"));
            var ruleBasedInWindow = windowPanel.NotesState;
            windowPanel.CompleteNotes = (_, _, _) => Task.FromResult("""{"summary": ["A short test of the recording."], "decisions": [], "actionItems": [], "openQuestions": [], "timesMentioned": []}""");
            PressInWindow("Write notes with test-model at notes.invalid");
            await WaitAsync(() => !windowPanel.NotesState.Running, 10); await Task.Delay(150);
            Capture(main, Path.Combine(output, "notes-nothing-found.png"));
            var nothingInWindow = windowPanel.NotesState;
            windowPanel.CompleteNotes = (_, _, _) => Task.FromException<string>(new TimeoutException("The API did not answer within 60 s."));
            Open("Design review"); await Task.Delay(150);
            PressInWindow("Write notes with test-model at notes.invalid");
            await WaitAsync(() => !windowPanel.NotesState.Running, 10); await Task.Delay(150);
            Capture(main, Path.Combine(output, "notes-failed-earlier-kept.png"));
            var failedInWindow = windowPanel.NotesState;
            Check(ruleBasedInWindow is { WrittenBy: null } && KeysOf(ruleBasedInWindow.Notices).SequenceEqual([NotesStatus.RuleBasedKey]) && nothingInWindow is { WrittenBy: null }
                && KeysOf(nothingInWindow.Notices).SequenceEqual([NotesStatus.NothingFoundKey, NotesStatus.RuleBasedKey])
                && nothingInWindow.Notices[0] is { Kind: NoticeKind.Note, Text: "test-model through the API found no decisions, action items, open questions or times in this meeting." }
                && failedInWindow.WrittenBy is not null && KeysOf(failedInWindow.Notices).SequenceEqual([NotesStatus.FailedKey])
                && failedInWindow.Notices[0] is { Kind: NoticeKind.Error, Text: "The API did not answer within 60 s. The notes written before stay." } && failedInWindow.Text.Contains("The demo is at eleven."),
                "in the window, the Notes tab shows the rule-based notes under one warning card, says in a note card that the model found nothing, and keeps the notes written before under an error card when a new run fails");
            // Three cards on the Notes tab: notes older than the transcript, a failed run over them and the install of the local model that
            // was cancelled above. Piled with the newest in front, spread out and piled again, dismissed one by one; a redraw keeps a
            // dismissed card away and opening the meeting again brings it back.
            var notesStack = windowPanel.NotesNotices;
            var designShown = windowPanel.SelectedMeeting!; var designFirstRow = designShown.Segments.OrderBy(segment => segment.Start).First(); var designRowText = designFirstRow.Text;
            Descendants(main).OfType<System.Windows.Controls.RadioButton>().Single(tab => tab.Content as string == "Transcript").IsChecked = true; await Task.Delay(100);
            designFirstRow.Text = "The demo moved to noon."; PressInWindow("Save edits");
            Descendants(main).OfType<System.Windows.Controls.RadioButton>().Single(tab => tab.Content as string == "Notes").IsChecked = true; await Task.Delay(100);
            windowPanel.CompleteNotes = (_, _, _) => Task.FromException<string>(new TimeoutException("The API did not answer within 60 s."));
            PressInWindow("Write notes with test-model at notes.invalid");
            await WaitAsync(() => !windowPanel.NotesState.Running, 10); await Task.Delay(150);
            var staleAndFailed = KeysOf(windowPanel.NotesState.Notices);
            Capture(main, Path.Combine(output, "cards-notes-two-piled.png"));
            main.ShowSettings(MainWindow.ModelsTitle); await Task.Delay(150);
            Descendants(main).OfType<System.Windows.Controls.RadioButton>().Single(option => System.Windows.Automation.AutomationProperties.GetName(option) == "Meeting notes: Local model").IsChecked = true;
            SavePreferencesInWindow(); main.CloseSettings(); await Task.Delay(150);
            var threePiled = (Keys: KeysOf(windowPanel.NotesState.Notices), Toggle: notesStack.Toggle?.Content as string, notesStack.Cards.Count, Dismiss: notesStack.DismissButtons.Count, notesStack.Spread);
            var pileDepth = notesStack.Children.OfType<Grid>().SingleOrDefault()?.Children.Count;
            Capture(main, Path.Combine(output, "cards-notes-three-piled.png"));
            notesStack.Toggle!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); await Task.Delay(150);
            var spreadOut = (Toggle: notesStack.Toggle?.Content as string, notesStack.Cards.Count, Dismiss: notesStack.DismissButtons.Count, notesStack.Spread,
                Tabbable: notesStack.Cards.All(card => card.Focusable) && notesStack.DismissButtons.All(button => button.Focusable && System.Windows.Automation.AutomationProperties.GetName(button).StartsWith("Dismiss: ")));
            Capture(main, Path.Combine(output, "cards-notes-spread.png"));
            notesStack.Toggle!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); await Task.Delay(100);
            var piledAgain = !notesStack.Spread && notesStack.Cards.Count == 1;
            Check(staleAndFailed.SequenceEqual([NotesStatus.FailedKey, NotesStatus.StaleKey])
                && threePiled.Keys.SequenceEqual([NotesStatus.InstallFailedKey, NotesStatus.FailedKey, NotesStatus.StaleKey]) && (threePiled.Toggle, threePiled.Count, threePiled.Dismiss, threePiled.Spread) == ("2 more · show all", 1, 1, false) && pileDepth == 3
                && spreadOut == ("Pile up", 3, 3, true, true) && piledAgain && System.Windows.Automation.AutomationProperties.GetName(notesStack) == "Notes notices",
                $"in the window, three notices pile with the newest in front, two edges peeking and “2 more · show all”; it spreads them one under the other, each with its x reachable by Tab, and “Pile up” piles them again ({string.Join(", ", threePiled.Keys)})");
            notesStack.DismissButtons[0].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); await Task.Delay(100);
            var afterDismiss = (Keys: KeysOf(notesStack.Shown), Toggle: notesStack.Toggle?.Content as string);
            Descendants(main).OfType<System.Windows.Controls.RadioButton>().Single(tab => tab.Content as string == "Transcript").IsChecked = true;
            Descendants(main).OfType<System.Windows.Controls.RadioButton>().Single(tab => tab.Content as string == "Notes").IsChecked = true; await Task.Delay(100);
            var afterRedraw = KeysOf(notesStack.Shown);
            Open("Supplier call"); await Task.Delay(100); Open("Design review"); await Task.Delay(150);
            var afterReopen = KeysOf(notesStack.Shown);
            Check(afterDismiss.Keys.SequenceEqual([NotesStatus.FailedKey, NotesStatus.StaleKey]) && afterDismiss.Toggle == "1 more · show all" && afterRedraw.SequenceEqual(afterDismiss.Keys)
                && afterReopen.SequenceEqual([NotesStatus.InstallFailedKey, NotesStatus.FailedKey, NotesStatus.StaleKey]) && !MeetingHistory.WrittenNotesMatchTranscript(windowPanel.SelectedMeeting!),
                $"in the window, the x of the front card reveals the next one, the dismissed card stays away when the page is redrawn and returns when the meeting is opened again; the notes stay stale ({string.Join(", ", afterReopen)})");
            main.ShowSettings(MainWindow.ModelsTitle); await Task.Delay(150);
            Descendants(main).OfType<System.Windows.Controls.RadioButton>().Single(option => System.Windows.Automation.AutomationProperties.GetName(option) == "Meeting notes: API").IsChecked = true;
            SavePreferencesInWindow(); main.CloseSettings(); await Task.Delay(100);
            windowPanel.CompleteNotes = null;
            Descendants(main).OfType<System.Windows.Controls.RadioButton>().Single(tab => tab.Content as string == "Transcript").IsChecked = true; await Task.Delay(100);
            windowPanel.SelectedMeeting!.Segments.OrderBy(segment => segment.Start).First().Text = designRowText; PressInWindow("Save edits");
            Descendants(main).OfType<System.Windows.Controls.RadioButton>().Single(tab => tab.Content as string == "Transcript").IsChecked = true;
            // Write notes to a folder under Meeting defaults, with a stand-in for the folder dialog: a folder inside the data folder is refused
            // with its card and nothing is stored, one outside it is stored, Save edits of a synthetic meeting then writes the meeting's own
            // file there, and a folder gone since shows the card on the meeting.
            var notesFolderBefore = Settings.Load();
            var refusedNotesFolder = Directory.CreateDirectory(Path.Combine(Settings.Root, "notes-inside-data")).FullName;
            var chosenNotesFolder = Directory.CreateDirectory(Path.Combine(output, "notes-folder")).FullName;
            var foldersOffered = new List<string>(); var folderToChoose = refusedNotesFolder;
            windowPanel.ChooseNotesFolder = current => { foldersOffered.Add(current); return folderToChoose; };
            main.ShowSettings(PreferenceSections.MeetingDefaults); await Task.Delay(100);
            Switch("Write notes to a folder").IsChecked = true; PressLabelled(main, "Choose folder"); await Task.Delay(100);
            SavePreferencesInWindow(); await Task.Delay(150);
            var folderRefusal = main.Workspace.MeetingSettingsNotices.Notices.Find("preferences-not-saved");
            var refusedNotStored = Settings.Load() is var afterFolderRefusal && afterFolderRefusal.WriteNotesToFolder == notesFolderBefore.WriteNotesToFolder
                && afterFolderRefusal.NotesFolder == notesFolderBefore.NotesFolder && main.UnsavedPreferenceSections.SequenceEqual([PreferenceSections.MeetingDefaults]);
            main.Workspace.MeetingSettingsNotices.BringIntoView(); await Task.Delay(150);
            Capture(main, Path.Combine(output, "settings-notes-folder-refused.png"));
            folderToChoose = chosenNotesFolder; PressLabelled(main, "Choose folder"); await Task.Delay(100);
            SavePreferencesInWindow(); await Task.Delay(150);
            var meetingDefaultsPage = (ScrollViewer)main.Workspace.MeetingSettings.Content;
            meetingDefaultsPage.ScrollToEnd(); await Task.Delay(150);
            Capture(main, Path.Combine(output, "settings-notes-folder.png"));
            meetingDefaultsPage.ScrollToTop();
            var folderStored = Settings.Load() is { WriteNotesToFolder: true } storedWithFolder && storedWithFolder.NotesFolder == chosenNotesFolder
                && main.UnsavedPreferenceSections.Count == 0 && main.Workspace.MeetingSettingsNotices.Notices.Find("preferences-not-saved") is null;
            Check(folderRefusal is { Kind: NoticeKind.Error, Title: "Preferences not saved", Text: "Notes folder: This folder is inside Private Flow's own data folder." } && refusedNotStored
                && foldersOffered.SequenceEqual([notesFolderBefore.NotesFolder, refusedNotesFolder]) && folderStored,
                $"under Meeting defaults, Choose folder fills in the chosen folder; Save refuses one inside the data folder with its card and stores nothing, and stores one outside it ({folderRefusal?.Text})");
            main.CloseSettings(); await Task.Delay(150);
            var folderMeeting = new MeetingDocument { Title = "Notes folder check", Status = "Complete", Started = DateTimeOffset.UtcNow.AddMinutes(-5), Ended = DateTimeOffset.UtcNow,
                Segments = [new() { Start = 0, End = 4, Speaker = "You", Text = "Anna sends the budget by Friday." }] };
            screenshotArchive.Save(folderMeeting); windowPanel.Refresh(); Open(folderMeeting.Title); await Task.Delay(150);
            windowPanel.SelectedMeeting!.Segments[0].Text = "Anna sends the budget by Friday, as agreed."; PressInWindow("Save edits"); await Task.Delay(150);
            var notesFile = Path.Combine(chosenNotesFolder, NotesFolder.FileStem(folderMeeting) + ".md");
            var folderFiles = Directory.GetFiles(chosenNotesFolder).Select(Path.GetFileName).ToArray();
            var fileWritten = File.Exists(notesFile) && File.ReadAllText(notesFile) == NotesFolder.Content(screenshotArchive.Load(folderMeeting.Id))
                && !KeysOf(windowPanel.SelectedNotices.Shown).Contains("notes-folder-failed");
            var goneNotesFolder = chosenNotesFolder + "-moved"; Directory.Move(chosenNotesFolder, goneNotesFolder);
            windowPanel.SelectedMeeting!.Segments[0].Text = "Anna sends the budget on Friday."; PressInWindow("Save edits"); await Task.Delay(150);
            var folderFailure = windowPanel.SelectedNotices.Shown.FirstOrDefault(notice => notice.Key == "notes-folder-failed");
            Capture(main, Path.Combine(output, "history-notes-folder-failed.png"));
            Directory.Move(goneNotesFolder, chosenNotesFolder);
            Check(fileWritten && folderFiles.SequenceEqual([Path.GetFileName(notesFile)]) && folderFailure is { Kind: NoticeKind.Error, Title: "The notes were not written to your notes folder" },
                $"with a notes folder stored, Save edits of a meeting writes its notes to “{Path.GetFileName(notesFile)}” there and nothing else; once the folder is gone, Save edits shows the card on the meeting ({string.Join(", ", folderFiles)}; {folderFailure?.Text})");
            var withWrittenNotes = screenshotArchive.Load(folderMeeting.Id);
            withWrittenNotes.WrittenNotes = new() { Text = "Notes by a stand-in.", Model = "stand-in model", Written = DateTimeOffset.UtcNow, Transcript = MeetingHistory.TranscriptFingerprint(withWrittenNotes) };
            // A refresh keeps the shown meeting as the page holds it, so another one is shown while the file changes.
            Open("Design review"); await Task.Delay(100);
            screenshotArchive.Save(withWrittenNotes); windowPanel.Refresh(); Open(folderMeeting.Title); await Task.Delay(150);
            windowPanel.SelectedMeeting!.Segments[0].Text = "I'll send the invoice tomorrow.";
            PressLabelled(main, "Back to rule-based notes"); await Task.Delay(100);
            if (OpenQuestion() is { } rulesQuestion) PressLabelled(rulesQuestion, "Discard written notes");
            await Task.Delay(150);
            var savedCopyWritten = File.ReadAllText(notesFile) == NotesFolder.Content(screenshotArchive.Load(folderMeeting.Id)) && !File.ReadAllText(notesFile).Contains("invoice", StringComparison.Ordinal);
            File.AppendAllText(notesFile, "\nA line of my own.\n"); var changedOutside = File.ReadAllText(notesFile);
            windowPanel.SelectedMeeting!.Segments[0].Text = "Anna sends the budget on Monday."; PressInWindow("Save edits"); await Task.Delay(150);
            var leftAsItIs = windowPanel.SelectedNotices.Shown.FirstOrDefault(notice => notice.Key == "notes-folder-failed");
            Check(savedCopyWritten && File.ReadAllText(notesFile) == changedOutside && leftAsItIs is { Kind: NoticeKind.Warning, Title: "The notes file was left as it is" },
                $"Back to rule-based notes writes the saved transcript to the notes file, not edits shown but not saved; a notes file changed since Private Flow wrote it is left as it is, with a card ({leftAsItIs?.Text})");
            screenshotArchive.Delete(folderMeeting.Id); windowPanel.Refresh(); windowPanel.ChooseNotesFolder = null;
            main.ShowSettings(PreferenceSections.MeetingDefaults); await Task.Delay(100);
            Switch("Write notes to a folder").IsChecked = notesFolderBefore.WriteNotesToFolder; FieldNamed("Notes folder").Text = notesFolderBefore.NotesFolder;
            SavePreferencesInWindow(); main.CloseSettings(); await Task.Delay(100);
            Directory.Delete(refusedNotesFolder);
            string[] FoundBySidebar(string words) { sidebar.Text = words; return [.. navigation.Items.Cast<object>().Select(item => item.ToString()!)]; }
            var foundByObsidian = FoundBySidebar("obsidian"); var foundByCalendar = FoundBySidebar("calendar"); sidebar.Text = "";
            Check(foundByObsidian.SequenceEqual(["Meeting defaults"]) && foundByCalendar.SequenceEqual(["History"]),
                $"a sidebar search for “obsidian” finds Meeting defaults with the notes folder, and one for “calendar” the History page with its export ({string.Join(", ", foundByObsidian)}; {string.Join(", ", foundByCalendar)})");
            Open("Design review"); await Task.Delay(150);
            main.ShowPage("Vocabulary"); await Task.Delay(150); Capture(main, Path.Combine(output, "vocabulary.png"));
            await VerifyVocabularyListAsync(main, output, Check);
            await VerifyTermPacksAsync(main, output, Check);
            // A name corrected in a saved transcript is offered for the vocabulary: a synthetic meeting where the recognizer wrote "Mariano", an
            // edit to Mariana and Save edits. The card's link stores the name at once and nothing else, while a term added on the Vocabulary
            // page and not saved stays unsaved.
            var offeredMeeting = new MeetingDocument
            {
                Title = "Partner call", Status = "Complete", Started = DateTimeOffset.UtcNow.AddMinutes(-30), Ended = DateTimeOffset.UtcNow.AddMinutes(-2), MicrophoneDevice = "Synthetic headset microphone", PlaybackDevice = "Synthetic speakers",
                Segments = [new() { Start = 250, End = 256, Speaker = "You", Channel = "mic", Text = "I spoke with Mariano about the offer." }, new() { Start = 260, End = 266, Speaker = "Remote speaker", Channel = "system", Text = "Good, then we send it on Thursday." }]
            };
            screenshotArchive.Save(offeredMeeting); windowPanel.Refresh();
            var vocabularyActions = Element<FrameworkElement>("PreferenceActions");
            var vocabularyList = Element<System.Windows.Controls.ListBox>("VocabularyList");
            string[] VocabularyShown() => vocabularyList.Items.Cast<VocabularyRow>().Select(row => row.Text).ToArray();
            Element<System.Windows.Controls.TextBox>("VocabularyEntry").Text = "Hollis";
            Element<System.Windows.Controls.Button>("AddTermsButton").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            var storedBeforeOffer = Settings.Load();
            main.ShowPage("History"); await Task.Delay(150);
            Descendants(main).OfType<System.Windows.Controls.RadioButton>().Single(tab => tab.Content as string == "Transcript").IsChecked = true;
            Open("Partner call"); await Task.Delay(150);
            var windowTranscriptRows = Descendants(main).OfType<System.Windows.Controls.DataGrid>().Single(grid => System.Windows.Automation.AutomationProperties.GetName(grid) == "Meeting transcript rows");
            var misheardRow = windowPanel.SelectedMeeting!.Segments.OrderBy(segment => segment.Start).First();
            async Task<bool> SavedWithOffer(string text)
            {
                await EditTranscriptRowAsync(windowTranscriptRows, misheardRow, text); PressInWindow("Save edits"); await Task.Delay(150);
                return windowPanel.SelectedNotices.Shown.Any(notice => notice.Key == TranscriptTerms.OfferKey);
            }
            var offeredThenClosed = await SavedWithOffer("I spoke with Mariana about the offer.") && !await SavedWithOffer("I spoke with Mariano about the offer.");
            await SavedWithOffer("I spoke with Mariana about the offer.");
            var rowShownEdited = (windowTranscriptRows.Columns.Single(column => column.Header as string == "Transcript").GetCellContent(misheardRow) as TextBlock)?.Text == "I spoke with Mariana about the offer.";
            const string offerLink = "Add Mariana to the vocabulary";
            var offerCard = windowPanel.SelectedNotices.Shown.FirstOrDefault(notice => notice.Key == TranscriptTerms.OfferKey);
            Capture(main, Path.Combine(output, "cards-history-vocabulary-offer.png"));
            var storedBeforePress = Settings.Differences(storedBeforeOffer, Settings.Load());
            Check(offerCard is { Kind: NoticeKind.Note, Title: "Mariana is not in the vocabulary", Text: "In the vocabulary, it helps later meetings and dictations spell it as your edit does. With the Concise style, the vocabulary goes to your API with each dictation and transcribed file.", Action.Label: offerLink }
                && storedBeforePress.Count == 0 && rowShownEdited && offeredThenClosed,
                $"in the window, Save edits that write Mariana over “Mariano” in the row show a note card offering the name alone, saving the row back closes it, and nothing is stored before the press ({offerCard?.Title}; {offerCard?.Text}; row shown {rowShownEdited}; closed when saved back {offeredThenClosed}; stored {string.Join(", ", storedBeforePress)})");
            Descendants(main).OfType<System.Windows.Documents.Hyperlink>().Single(link => System.Windows.Automation.AutomationProperties.GetName(link) == offerLink)
                .RaiseEvent(new RoutedEventArgs(System.Windows.Documents.Hyperlink.ClickEvent));
            await Task.Delay(150);
            var storedAfterOffer = Settings.Load();
            var storedByOffer = Settings.Differences(storedBeforeOffer, storedAfterOffer);
            var offerStatus = Element<TextBlock>("Status").Text;
            var offerCardGone = windowPanel.SelectedNotices.Shown.All(notice => notice.Key != TranscriptTerms.OfferKey);
            main.ShowPage("Vocabulary"); await Task.Delay(150);
            vocabularyList.ScrollIntoView(vocabularyList.Items[vocabularyList.Items.Count - 1]); vocabularyList.UpdateLayout();
            (vocabularyList.ItemContainerGenerator.ContainerFromIndex(vocabularyList.Items.Count - 1) as FrameworkElement)?.BringIntoView(); await Task.Delay(150);
            Capture(main, Path.Combine(output, "vocabulary-offer-added.png"));
            var correctionsGrid = Descendants(main).OfType<System.Windows.Controls.DataGrid>().First(grid => grid.Columns.Any(column => column.Header as string == "Spoken phrase"));
            var shownCorrections = correctionsGrid.Items.OfType<PhraseRule>().ToList();
            var noCorrectionShown = shownCorrections.Any(rule => rule.Original == "private flow") && shownCorrections.All(rule => !string.Equals(rule.Original, "Mariano", StringComparison.OrdinalIgnoreCase));
            var shownWithUnsaved = VocabularyShown();
            var unsavedKept = vocabularyActions.IsVisible && main.UnsavedPreferenceSections.SequenceEqual([PreferenceSections.Vocabulary]);
            var sharedMatchesStored = Settings.Differences(main.SharedSettings, storedAfterOffer);
            Descendants(vocabularyActions).OfType<System.Windows.Controls.Button>().Single(button => button.Content as string == "Discard").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            var shownAfterDiscard = VocabularyShown();
            Check(storedAfterOffer.Vocabulary == storedBeforeOffer.Vocabulary + ", Mariana" && storedByOffer.SequenceEqual([nameof(Settings.Vocabulary)]) && sharedMatchesStored.Count == 0
                && offerStatus == "Mariana added to the vocabulary." && offerCardGone && noCorrectionShown
                && shownWithUnsaved.SequenceEqual([.. VocabularyTerms.Split(storedBeforeOffer.Vocabulary), "Hollis", "Mariana"]) && unsavedKept
                && shownAfterDiscard.SequenceEqual(VocabularyTerms.Split(storedAfterOffer.Vocabulary)) && Settings.Load().Vocabulary == storedAfterOffer.Vocabulary && !vocabularyActions.IsVisible,
                $"in the window, the card's link stores Mariana in the vocabulary and no other setting, so no correction or snippet, and closes the card; the Vocabulary page shows Mariana beside its unsaved Hollis, which stays unsaved, and no correction of “Mariano”, and Discard keeps what the link stored (\"{storedAfterOffer.Vocabulary}\"; stored {string.Join(", ", storedByOffer)}; {offerStatus}; {string.Join(", ", sharedMatchesStored)})");
            screenshotArchive.Delete(offeredMeeting.Id); windowPanel.Refresh();
            await VerifyMeetingTemplatesAsync(main, output, Check);
            sidebar.Text = "retention";
            var found = navigation.Items.Cast<object>().Select(item => item.ToString()).ToArray();
            navigation.SelectedItem = navigation.Items.Cast<object>().Single(item => item.ToString() == "Meeting defaults");
            await Task.Delay(150);
            Check(found.SequenceEqual(["History", "Meeting defaults"]) && main.SettingsOpen && main.SettingsSection == "Meeting defaults" && sidebar.Text == "" && Element<TextBlock>("PageTitle").Text == "Vocabulary",
                $"a sidebar search finds settings, and choosing one opens the settings popup at its section over the open page ({string.Join(", ", found)})");
            var settingsDialog = Element<Border>("SettingsDialog");
            var behind = ((System.Windows.Controls.Panel)main.Content).Children.OfType<UIElement>().Where(element => !Descendants(element).Contains(settingsDialog)).ToArray();
            Check(WindowOverlay.IsShown(main, MainWindow.SettingsAutomationName) && behind.All(element => element.Effect is System.Windows.Media.Effects.BlurEffect && !element.IsEnabled)
                && Descendants(main).OfType<System.Windows.Controls.ComboBox>().Count(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Microphone") == 1,
                "the settings popup covers the blurred, disabled window, and one microphone selector serves dictation and meetings");
            // A question over the open settings, and the settings closed underneath it, as a tray entry or a finished dictation does.
            var questionOverSettings = ConfirmationDialog.AskAsync(main, "Question", "Asked over the open settings.", "Confirm");
            main.CloseSettings();
            var hostChildren = ((System.Windows.Controls.Panel)main.Content).Children.OfType<UIElement>().ToArray();
            Check(questionOverSettings.IsCompleted && !await questionOverSettings && !main.SettingsOpen && !WindowOverlay.IsShown(main, ConfirmationDialog.AutomationName)
                && hostChildren.All(element => element.Effect is null && element.IsEnabled),
                "closing the settings under an open question cancels the question and leaves the window enabled and unblurred");
            string[] sectionTitles = ["Microphone and speakers", MainWindow.ShortcutsTitle, "Language and pasting", "Text style", MainWindow.ProfilesTitle, "Meeting defaults", MainWindow.ModelsTitle, "Speech recognition", "About and updates"];
            var breadcrumbs = new List<string>();
            foreach (var section in sectionTitles)
            {
                main.ShowSettings(section); await Task.Delay(150);
                if (section == MainWindow.ProfilesTitle)
                {
                    var profileRows = Descendants(main).OfType<System.Windows.Controls.DataGrid>().Single(grid => grid.Columns.Any(column => column.Header as string == "Applications"));
                    profileRows.SelectedIndex = 0; await Task.Delay(150);
                    var profileShortcut = Descendants(main).OfType<System.Windows.Controls.TextBox>().Single(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Selected profile shortcut");
                    Check(profileShortcut.Text == "Ctrl + Alt + P", $"a profile shortcut is shown with the key names the shortcut settings use ({profileShortcut.Text})");
                }
                breadcrumbs.Add(Element<TextBlock>("SettingsTitle").Text);
                Capture(main, Path.Combine(output, $"settings-{section.ToLowerInvariant().Replace(' ', '-')}.png"));
            }
            var versionLine = Element<TextBlock>("VersionText").Text; var buildLine = Element<TextBlock>("BuildText");
            var buildCommit = SpeechSetup.BuildIdentity.Split('+') is [_, var commit] ? commit : "";
            Check(versionLine.StartsWith($"Version {typeof(App).Assembly.GetName().Version!.ToString(3)} (beta).") && buildCommit.Length >= 7
                && buildLine.Text == $"Build {typeof(App).Assembly.GetName().Version!.ToString(3)}+{buildCommit[..7]}" && buildLine.ToolTip as string == SpeechSetup.BuildIdentity,
                $"About and updates names the version as a beta and the build with its commit, all of the build identity in the tooltip ({versionLine[..Math.Min(22, versionLine.Length)]} | {buildLine.Text} | {buildLine.ToolTip})");
            Check(Element<System.Windows.Controls.ListBox>("SettingsNavigation").Items.Cast<object>().Select(item => item.ToString()).SequenceEqual(sectionTitles) && breadcrumbs.SequenceEqual(sectionTitles),
                $"the settings popup lists its sections by what is set there, and the breadcrumb names the open one ({string.Join(", ", breadcrumbs)})");
            Check(Element<System.Windows.Controls.ComboBox>("PlaybackDevices") is { SelectedItem: MicrophoneDevice { Id: "" } } outputs && outputs.Items.OfType<MicrophoneDevice>().First().Name == "Follow Windows default output"
                && System.Windows.Automation.AutomationProperties.GetName(outputs) == "Playback device",
                "the audio settings offer the meeting output device next to the microphone and follow the Windows default when none was chosen");
            // One value changed in every section of the settings popup: the unsaved state shows at once, Discard restores the stored value
            // and Save preferences stores it. Each value is changed back and saved afterwards.
            var preferenceActions = Element<FrameworkElement>("PreferenceActions"); var unsavedDot = Element<FrameworkElement>("SettingsUnsavedDot");
            void PressLabelled(DependencyObject scope, string label) => Descendants(scope).OfType<System.Windows.Controls.Button>().Single(button => button.Content as string == label)
                .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            void PressNamed(string name) => Descendants(main).OfType<System.Windows.Controls.Button>().Single(button => System.Windows.Automation.AutomationProperties.GetName(button) == name)
                .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            System.Windows.Controls.Primitives.ToggleButton Switch(string name) => Descendants(main).OfType<System.Windows.Controls.Primitives.ToggleButton>().Single(toggle => System.Windows.Automation.AutomationProperties.GetName(toggle) == name);
            System.Windows.Controls.TextBox FieldNamed(string name) => Descendants(main).OfType<System.Windows.Controls.TextBox>().Single(box => System.Windows.Automation.AutomationProperties.GetName(box) == name);
            var languages = Element<System.Windows.Controls.ComboBox>("Languages");
            void ChooseLanguage(string tag) => languages.SelectedItem = languages.Items.OfType<ComboBoxItem>().Single(item => (string)item.Tag == tag);
            void ChooseIn(string name, string tag)
            {
                var box = Descendants(main).OfType<System.Windows.Controls.ComboBox>().Single(choice => System.Windows.Automation.AutomationProperties.GetName(choice) == name);
                box.SelectedItem = box.Items.OfType<ComboBoxItem>().Single(item => (string)item.Tag == tag);
            }
            var profileGrid = Descendants(main).OfType<System.Windows.Controls.DataGrid>().Single(grid => grid.Columns.Any(column => column.Header as string == "Applications"));
            Check(main.PreferenceControlProblem is null, $"every setting of a settings section in the table of stored settings has exactly one control in the window, and no other setting has one ({main.PreferenceControlProblem})");
            var before = Settings.Load();
            var sectionChanges = new (string Section, Action Change, Action Restore, Func<Settings, bool> IsStored)[]
            {
                (PreferenceSections.Audio, () => PressNamed("Green system audio colour"), () => PressNamed("Blue system audio colour"), storedNow => storedNow.SystemAudioColor == "#3FB950"),
                (PreferenceSections.Shortcuts, () => Element<System.Windows.Controls.ComboBox>("ShortcutBehaviorChoice").SelectedIndex = 1, () => Element<System.Windows.Controls.ComboBox>("ShortcutBehaviorChoice").SelectedIndex = 0,
                    storedNow => storedNow.ShortcutBehavior == ShortcutBehavior.HoldToTalk),
                (PreferenceSections.LanguageAndPasting, () => ChooseLanguage("de"), () => ChooseLanguage(before.Language), storedNow => storedNow.Language == "de"),
                (PreferenceSections.TextStyle, () => Element<System.Windows.Controls.TextBox>("RewriteModel").Text = "other-model", () => Element<System.Windows.Controls.TextBox>("RewriteModel").Text = before.RewriteModel,
                    storedNow => storedNow.RewriteModel == "other-model"),
                (PreferenceSections.Profiles, () => { profileGrid.SelectedIndex = 0; Switch("Profile literal mode").IsChecked = true; }, () => { profileGrid.SelectedIndex = 0; Switch("Profile literal mode").IsChecked = false; },
                    storedNow => storedNow.Profiles[0].Literal),
                (PreferenceSections.MeetingDefaults, () => FieldNamed("Meeting retention days").Text = "45", () => FieldNamed("Meeting retention days").Text = before.MeetingRetentionDays.ToString(), storedNow => storedNow.MeetingRetentionDays == 45),
                (PreferenceSections.Models, () => ChooseIn("Local polish model", nameof(LocalPolishModel.MeetingNotesModel)), () => ChooseIn("Local polish model", before.LocalPolishModel.ToString()),
                    storedNow => storedNow.LocalPolishModel == LocalPolishModel.MeetingNotesModel),
                (PreferenceSections.SpeechRecognition, () => Switch("Keep speech model warm").IsChecked = !before.KeepModelWarm, () => Switch("Keep speech model warm").IsChecked = before.KeepModelWarm,
                    storedNow => storedNow.KeepModelWarm != before.KeepModelWarm),
                (PreferenceSections.SpeechRecognition, () => ChooseIn("Keep Local polish warm", nameof(KeepPolishWarm.UntilQuit)), () => ChooseIn("Keep Local polish warm", before.KeepPolishWarm.ToString()),
                    storedNow => storedNow.KeepPolishWarm == KeepPolishWarm.UntilQuit),
            };
            // The keep-warm times beside Keep speech model warm, five minutes as stored by default.
            main.ShowSettings(MainWindow.SpeechRecognitionTitle); await Task.Delay(100);
            var polishWarmChoice = Descendants(main).OfType<System.Windows.Controls.ComboBox>().Single(choice => System.Windows.Automation.AutomationProperties.GetName(choice) == "Keep Local polish warm");
            var speechWarmSwitch = Switch("Keep speech model warm");
            polishWarmChoice.BringIntoView(new Rect(0, -220, polishWarmChoice.ActualWidth, polishWarmChoice.ActualHeight + 300)); await Task.Delay(300);
            Capture(main, Path.Combine(output, "settings-keep-polish-warm.png"));
            var polishWarmOffered = polishWarmChoice.Items.OfType<ComboBoxItem>().Select(item => $"{item.Tag}={item.Content}").ToList();
            Check(polishWarmOffered.SequenceEqual(["FiveMinutes=For 5 minutes", "ThirtyMinutes=For 30 minutes", "UntilQuit=Until Quit"])
                && (polishWarmChoice.SelectedItem as ComboBoxItem)?.Tag as string == before.KeepPolishWarm.ToString() && before.KeepPolishWarm == KeepPolishWarm.FiveMinutes
                && polishWarmChoice.IsVisible && speechWarmSwitch.IsVisible && System.Windows.Media.VisualTreeHelper.GetParent(polishWarmChoice) is { } polishRow
                && Descendants(polishRow).OfType<TextBlock>().Any(text => text.Text.Contains("about 3.7 GB (estimated)") && text.Text.Contains("about 3.1 GB of GPU memory (measured)")),
                $"Speech recognition offers Keep Local polish warm beside Keep speech model warm: for 5 minutes, as stored by default, for 30 minutes or until Quit, with the memory it costs ({string.Join(", ", polishWarmOffered)}; screenshot settings-keep-polish-warm.png)");
            var sectionResults = new List<string>(); var everySection = true;
            foreach (var (section, change, restore, isStored) in sectionChanges)
            {
                main.ShowSettings(section); await Task.Delay(100);
                change(); await Task.Delay(150);
                var shownUnsaved = preferenceActions.IsVisible && unsavedDot.IsVisible && main.UnsavedPreferenceSections.SequenceEqual([section]) && !isStored(Settings.Load());
                if (section == PreferenceSections.MeetingDefaults) Capture(main, Path.Combine(output, "settings-unsaved-meeting-defaults.png"));
                PressLabelled(preferenceActions, "Discard"); await Task.Delay(150);
                var discarded = main.UnsavedPreferenceSections.Count == 0 && !preferenceActions.IsVisible && !unsavedDot.IsVisible;
                change(); await Task.Delay(150);
                SavePreferencesInWindow(); await Task.Delay(150);
                var saved = isStored(Settings.Load()) && main.UnsavedPreferenceSections.Count == 0 && !preferenceActions.IsVisible;
                restore(); await Task.Delay(150); SavePreferencesInWindow(); await Task.Delay(100);
                var restored = !isStored(Settings.Load()) && main.UnsavedPreferenceSections.Count == 0;
                everySection &= shownUnsaved && discarded && saved && restored;
                sectionResults.Add($"{section}: unsaved {shownUnsaved}, discarded {discarded}, saved {saved}, restored {restored}");
            }
            Check(everySection, "in every settings section a changed value shows Unsaved changes and the dot at once, Discard restores the stored value and Save preferences stores it (" + string.Join("; ", sectionResults) + ")");
            // Leaving the popup with an unsaved change asks first: Escape in the question keeps the popup and the change, Don't save discards and
            // closes, Save stores and closes, and a value that cannot be stored keeps the popup open at its section with the reason.
            var storedLanguage = Settings.Load().Language;
            Border? OpenQuestion() => Descendants(main).OfType<Border>().SingleOrDefault(border => System.Windows.Automation.AutomationProperties.GetName(border) == ConfirmationDialog.AutomationName);
            void RaiseKey(UIElement element, System.Windows.Input.Key key) => element.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(element), 0, key) { RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent });
            main.ShowSettings(PreferenceSections.LanguageAndPasting); await Task.Delay(100);
            ChooseLanguage("es"); await Task.Delay(100);
            var closing = main.CloseSettingsAsync(); await Task.Delay(200);
            var question = OpenQuestion();
            var questionTexts = question is null ? [] : Descendants(question).OfType<TextBlock>().Select(text => text.Text).ToList();
            var saveButton = question is null ? null : Descendants(question).OfType<System.Windows.Controls.Button>().Single(button => button.Content as string == "Save");
            var dontSaveButton = question is null ? null : Descendants(question).OfType<System.Windows.Controls.Button>().Single(button => button.Content as string == "Don't save");
            Capture(main, Path.Combine(output, "settings-save-question.png"));
            var askedBeforeClosing = question is not null && main.SettingsOpen && !closing.IsCompleted && questionTexts.SequenceEqual(["Save your changes?", "Your changes under Language and pasting are not saved yet."])
                && saveButton is { IsDefault: true, IsFocused: true } && saveButton.Style == WorkspacePages.Theme("Primary") && DockPanel.GetDock(saveButton) == Dock.Right
                && dontSaveButton is not null && dontSaveButton.Style == WorkspacePages.Theme("Ghost") && dontSaveButton.Foreground == WorkspacePages.Theme<System.Windows.Media.Brush>("DangerText") && DockPanel.GetDock(dontSaveButton) == Dock.Left;
            if (saveButton is not null) RaiseKey(saveButton, System.Windows.Input.Key.Escape);
            await Task.Delay(150);
            var keptByEscape = closing.IsCompleted && !await closing && main.SettingsOpen && OpenQuestion() is null && main.UnsavedPreferenceSections.SequenceEqual([PreferenceSections.LanguageAndPasting])
                && Settings.Load().Language == storedLanguage;
            Check(askedBeforeClosing && keptByEscape, $"closing Settings with an unsaved change asks “Save your changes?” over the blurred window, naming the section, with Save prominent at the bottom right and focused and a red “Don't save” at the bottom left; Escape returns to Settings with the change pending ({string.Join(" | ", questionTexts)})");
            var searchField = Element<System.Windows.Controls.TextBox>("SettingsSearchBox");
            RaiseKey(searchField, System.Windows.Input.Key.Escape); await Task.Delay(200);
            var askedByEscape = OpenQuestion() is not null;
            if (OpenQuestion() is { } escapeQuestion) PressLabelled(escapeQuestion, "Don't save");
            await Task.Delay(150);
            Check(askedByEscape && !main.SettingsOpen && OpenQuestion() is null && main.UnsavedPreferenceSections.Count == 0 && (string)((ComboBoxItem)languages.SelectedItem).Tag == storedLanguage
                && Settings.Load().Language == storedLanguage && behind.All(element => element.Effect is null && element.IsEnabled),
                "Escape in Settings asks too; Don't save discards the change, closes Settings and restores the window");
            main.ShowSettings(PreferenceSections.LanguageAndPasting); await Task.Delay(100);
            ChooseLanguage("es"); await Task.Delay(100);
            PressNamed("Close settings"); await Task.Delay(200);
            if (OpenQuestion() is { } closeQuestion) PressLabelled(closeQuestion, "Save");
            await Task.Delay(150);
            Check(!main.SettingsOpen && OpenQuestion() is null && Settings.Load().Language == "es" && main.UnsavedPreferenceSections.Count == 0,
                "the close button asks too; Save stores the change and closes Settings");
            ChooseLanguage(storedLanguage); SavePreferencesInWindow(); await Task.Delay(100);
            main.ShowSettings(PreferenceSections.LanguageAndPasting); await Task.Delay(100);
            var storedDays = Settings.Load().MeetingRetentionDays;
            FieldNamed("Meeting retention days").Text = "0"; ChooseLanguage("es"); await Task.Delay(100);
            main.ShowPage("History"); await Task.Delay(200);
            if (OpenQuestion() is { } pageQuestion) PressLabelled(pageQuestion, "Save");
            await Task.Delay(150);
            var refusedCard = main.Workspace.MeetingSettingsNotices.Notices.Find("preferences-not-saved");
            main.Workspace.MeetingSettingsNotices.BringIntoView(); await Task.Delay(150);
            Capture(main, Path.Combine(output, "settings-save-refused.png"));
            Check(main.SettingsOpen && main.SettingsSection == PreferenceSections.MeetingDefaults && refusedCard is { Kind: NoticeKind.Error, Title: "Preferences not saved", Text: "Keep completed meetings for: choose 1 to 3650 days." }
                && main.Workspace.MeetingSettingsNotices.Shown.Any(notice => notice.Key == "preferences-not-saved")
                && Settings.Load() is { } afterRefusal && afterRefusal.MeetingRetentionDays == storedDays && afterRefusal.Language == storedLanguage && Element<TextBlock>("PageTitle").Text != "History"
                && main.UnsavedPreferenceSections.SequenceEqual([PreferenceSections.LanguageAndPasting, PreferenceSections.MeetingDefaults]),
                $"opening a page from outside asks as well; when Save cannot store a value, Settings stays open at its section with the reason on an error card and nothing is stored ({refusedCard?.Text})");
            PressLabelled(preferenceActions, "Discard"); await Task.Delay(100);
            main.CloseSettings(); await Task.Delay(150);
            // Quit and an update ask about unsaved transcript edits on History too, after unsaved preferences. Quit would end this instance,
            // so the check runs the decision both take before they exit or restart.
            main.ShowPage("History"); await Task.Delay(150);
            Open("Design review"); await Task.Delay(100);
            Descendants(main).OfType<System.Windows.Controls.RadioButton>().Single(tab => tab.Content as string == "Transcript").IsChecked = true;
            var designBeforeQuit = windowPanel.SelectedMeeting!;
            MeetingSegment FirstRow() => windowPanel.SelectedMeeting!.Segments.OrderBy(segment => segment.Start).First();
            string StoredFirstRow() => screenshotArchive.Load(designBeforeQuit.Id).Segments.OrderBy(segment => segment.Start).First().Text;
            string[] QuestionTexts() => OpenQuestion() is { } open ? [.. Descendants(open).OfType<TextBlock>().Select(text => text.Text)] : [];
            string[] editsQuestion = ["Save your changes?", "Your edits to the transcript of “Design review” are not saved yet."];
            var rowBeforeQuit = FirstRow().Text;
            FirstRow().Text = rowBeforeQuit + " Edited before quitting.";
            // Export asks the same question with what Don't save does there, for the screenshot; no file is chosen in any case.
            windowPanel.ChooseExportFile = _ => null;
            ChooseExport(main, "Transcript (.txt)"); await Task.Delay(200);
            var exportAskedInWindow = QuestionTexts() is [_, var exportLine] && exportLine.EndsWith("Don't save exports the saved transcript and keeps your edits on this page.");
            Capture(main, Path.Combine(output, "history-export-question.png"));
            if (OpenQuestion() is { } exportQuestionInWindow) RaiseKey(Descendants(exportQuestionInWindow).OfType<System.Windows.Controls.Button>().Single(button => button.Content as string == "Save"), System.Windows.Input.Key.Escape);
            await Task.Delay(150);
            ChooseLanguage("es"); await Task.Delay(100);
            var exitDecision = main.SettleBeforeExitAsync(); await Task.Delay(200);
            var preferencesAskedFirst = QuestionTexts().SequenceEqual(["Save your changes?", "Your changes under Language and pasting are not saved yet."]);
            if (OpenQuestion() is { } preferencesQuestion) PressLabelled(preferencesQuestion, "Don't save");
            await Task.Delay(200);
            var editsAsked = QuestionTexts();
            Capture(main, Path.Combine(output, "history-save-edits-question.png"));
            var editsSave = OpenQuestion() is { } editsQuestionShown ? Descendants(editsQuestionShown).OfType<System.Windows.Controls.Button>().Single(button => button.Content as string == "Save") : null;
            // Keyboard focus moves only while the window is active; another program in front leaves it with the element focused before.
            var editsSaveFocused = main.IsActive ? editsSave?.IsFocused : null;
            if (editsSave is not null) RaiseKey(editsSave, System.Windows.Input.Key.Escape);
            await Task.Delay(150);
            var keptByEscapeBeforeExit = (Answered: exitDecision.IsCompleted && !await exitDecision && OpenQuestion() is null, Preferences: main.UnsavedPreferenceSections.Count,
                Edits: windowPanel.HasUnsavedEdits() && FirstRow().Text.EndsWith("Edited before quitting.") && StoredFirstRow() == rowBeforeQuit);
            Check(exportAskedInWindow && preferencesAskedFirst && editsAsked.SequenceEqual(editsQuestion) && editsSave is { IsDefault: true } && editsSaveFocused != false && keptByEscapeBeforeExit == (true, 0, true),
                $"Quit and Update ask “Save your changes?” about unsaved transcript edits after the unsaved preferences, naming the meeting, with Save the default button, focused while the window is active; Escape keeps the edits and Private Flow running; Export in the window asks it too ({string.Join(" | ", editsAsked)}; export {exportAskedInWindow}, preferences first {preferencesAskedFirst}, Save default {editsSave?.IsDefault} focused {editsSaveFocused?.ToString() ?? "not checked, window inactive"}, after Escape {keptByEscapeBeforeExit})");
            exitDecision = main.SettleBeforeExitAsync(); await Task.Delay(200);
            var onlyEditsAsked = QuestionTexts().SequenceEqual(editsQuestion);
            if (OpenQuestion() is { } dontSaveEdits) PressLabelled(dontSaveEdits, "Don't save");
            var exitsAfterDontSave = await exitDecision && !windowPanel.HasUnsavedEdits() && FirstRow().Text == rowBeforeQuit && StoredFirstRow() == rowBeforeQuit;
            FirstRow().Text = rowBeforeQuit + " Saved before quitting.";
            exitDecision = main.SettleBeforeExitAsync(); await Task.Delay(200);
            if (OpenQuestion() is { } saveEdits) PressLabelled(saveEdits, "Save");
            var exitsAfterSave = await exitDecision && !windowPanel.HasUnsavedEdits() && StoredFirstRow() == rowBeforeQuit + " Saved before quitting.";
            var nothingToAsk = main.SettleBeforeExitAsync();
            var exitsWithoutQuestion = nothingToAsk.IsCompleted && await nothingToAsk && OpenQuestion() is null;
            Check(onlyEditsAsked && exitsAfterDontSave && exitsAfterSave && exitsWithoutQuestion,
                "with only transcript edits unsaved, Don't save discards them and lets Quit and Update go on, Save stores them first, and with nothing unsaved nothing is asked");
            // Words moved from the text to the speaker leave the line "speaker: text" the same, yet both fields changed.
            var speakerBeforeQuit = FirstRow().Speaker;
            MeetingSegment StoredFirst() => screenshotArchive.Load(designBeforeQuit.Id).Segments.OrderBy(segment => segment.Start).First();
            FirstRow().Speaker = "Room"; FirstRow().Text = "Alex: Approved."; PressInWindow("Save edits"); await Task.Delay(100);
            var savedBeforeMove = StoredFirst() is { Speaker: "Room", Text: "Alex: Approved." };
            FirstRow().Speaker = "Room: Alex"; FirstRow().Text = "Approved.";
            exitDecision = main.SettleBeforeExitAsync(); await Task.Delay(200);
            var movedWordsAsked = QuestionTexts().SequenceEqual(editsQuestion);
            if (OpenQuestion() is { } movedWords) PressLabelled(movedWords, "Save");
            var movedWordsSaved = await exitDecision && StoredFirst() is { Speaker: "Room: Alex", Text: "Approved." };
            FirstRow().Speaker = "Room";
            exitDecision = main.SettleBeforeExitAsync(); await Task.Delay(200);
            var speakerOnlyAsked = QuestionTexts().SequenceEqual(editsQuestion);
            if (OpenQuestion() is { } speakerOnly) PressLabelled(speakerOnly, "Don't save");
            var speakerOnlyDiscarded = await exitDecision && FirstRow() is { Speaker: "Room: Alex", Text: "Approved." } && StoredFirst().Speaker == "Room: Alex";
            Check(savedBeforeMove && movedWordsAsked && movedWordsSaved && speakerOnlyAsked && speakerOnlyDiscarded,
                $"Quit and Update ask about words moved from the text to the speaker and Save stores both fields; a changed speaker alone is asked about too, and Don't save takes the saved one back (saved before {savedBeforeMove}, moved asked {movedWordsAsked} saved {movedWordsSaved}, speaker asked {speakerOnlyAsked} discarded {speakerOnlyDiscarded})");
            FirstRow().Speaker = speakerBeforeQuit; FirstRow().Text = rowBeforeQuit; PressInWindow("Save edits"); await Task.Delay(100);
            // Save cannot store a row without a speaker label. Asked from Settings, where the update starts, the card that says why would
            // stay behind it.
            FirstRow().Speaker = "";
            main.ShowSettings("About and updates"); await Task.Delay(150);
            exitDecision = main.SettleBeforeExitAsync(); await Task.Delay(200);
            if (OpenQuestion() is { } failingSave) PressLabelled(failingSave, "Save");
            await Task.Delay(150);
            var refusalInView = (Kept: exitDecision.IsCompleted && !await exitDecision, SettingsOpen: main.SettingsOpen,
                Card: windowPanel.SelectedNotices.Shown.Any(notice => notice is { Key: "history-not-saved", Kind: NoticeKind.Error }),
                Unseen: windowPanel.Board.Unseen(windowPanel.ListsOf(windowPanel.SelectedMeeting!).Meeting, "history-not-saved"));
            Capture(main, Path.Combine(output, "history-save-refused.png"));
            Check(refusalInView == (true, false, true, false) && StoredFirstRow() == rowBeforeQuit && windowPanel.HasUnsavedEdits(),
                $"when Save in that question cannot store the edits, Quit and Update stay, the edits stay unsaved, and Settings closes so that History shows the card that says why ({refusalInView})");
            FirstRow().Speaker = speakerBeforeQuit; PressInWindow("Save edits"); await Task.Delay(100);
            // Quit then waits for running work to stop under a notice that covers the window, so nothing changed after its question is lost
            // without one; Settings closes first and does not open over the notice. Quit itself would end this instance.
            main.ShowSettings(); await Task.Delay(150);
            var quitNotice = main.CoverWhileQuitting(); main.ShowSettings(); await Task.Delay(150);
            var transcriptInWindow = Descendants(main).OfType<System.Windows.Controls.DataGrid>().Single(grid => System.Windows.Automation.AutomationProperties.GetName(grid) == "Meeting transcript rows");
            var noticeTexts = Descendants(main).OfType<Border>().Where(border => System.Windows.Automation.AutomationProperties.GetName(border) == ConfirmationDialog.NoticeAutomationName)
                .SelectMany(border => Descendants(border).OfType<TextBlock>().Select(text => text.Text)).ToArray();
            var coveredWhileQuitting = (SettingsOpen: main.SettingsOpen, TranscriptEnabled: transcriptInWindow.IsEnabled);
            Capture(main, Path.Combine(output, "quit-notice.png"));
            quitNotice.Close(); await Task.Delay(100);
            Check(noticeTexts.FirstOrDefault() == "Quitting Private Flow" && coveredWhileQuitting == (false, false) && transcriptInWindow.IsEnabled && !main.SettingsOpen,
                $"while Quit waits for running work to stop, a notice covers the window: the transcript on History cannot be edited and Settings does not open over it ({string.Join(" | ", noticeTexts)}; {coveredWhileQuitting})");
            // Changes made outside Settings, on the Dictate page, show the same unsaved state there.
            main.ShowPage("Dictate"); await Task.Delay(150);
            var autoInsert = Element<System.Windows.Controls.CheckBox>("AutoInsert");
            autoInsert.IsChecked = !autoInsert.IsChecked; await Task.Delay(100);
            Check(!main.SettingsOpen && main.Workspace.MeetingSettingsNotices.Notices.Find("preferences-not-saved") is null && autoInsert.IsChecked == !Settings.Load().AutoInsert && preferenceActions.IsVisible && unsavedDot.IsVisible,
                "a change from the Dictate page is offered with Save preferences and Discard on that page and marked on the settings button");
            Capture(main, Path.Combine(output, "dictate-unsaved.png"));
            PressLabelled(preferenceActions, "Discard");
            Check(autoInsert.IsChecked == Settings.Load().AutoInsert && !preferenceActions.IsVisible && !unsavedDot.IsVisible, "Discard returns the change to the saved preference");
            // The invariant of MainWindow.settings: the object the whole app reads holds exactly what settings.json stores, field by field.
            var notStored = new List<string>();
            void ExpectStored(string step) => notStored.AddRange(Settings.Differences(main.SharedSettings, Settings.Load()).Select(name => $"{step}: {name}"));
            System.Windows.Controls.RadioButton NotesOption(string name) => Descendants(main).OfType<System.Windows.Controls.RadioButton>().Single(option => System.Windows.Automation.AutomationProperties.GetName(option) == "Meeting notes: " + name);
            // (a) The reviewer's case: one retention day, a notes style, a profile switch and keep warm pending, a Save whose write fails, then
            // Discard. A completed meeting five days old must survive Delete expired meetings while 30 days are stored.
            var storedBefore = Settings.Load();
            var fiveDaysOld = new MeetingDocument { Title = "Five days old", Status = "Complete", Started = DateTimeOffset.UtcNow.AddDays(-5).AddMinutes(-1), Ended = DateTimeOffset.UtcNow.AddDays(-5) };
            screenshotArchive.Save(fiveDaysOld);
            main.ShowSettings(PreferenceSections.MeetingDefaults); await Task.Delay(100);
            FieldNamed("Meeting retention days").Text = "1"; NotesOption("Local model").IsChecked = true;
            profileGrid.SelectedIndex = 0; Switch("Profile literal mode").IsChecked = true; Switch("Keep speech model warm").IsChecked = !storedBefore.KeepModelWarm;
            await Task.Delay(150);
            // A folder in place of settings.json makes the write fail; the stored file waits beside it.
            var storedFile = Path.Combine(Settings.Root, "settings.json"); var asideFile = storedFile + ".aside";
            File.Move(storedFile, asideFile); Directory.CreateDirectory(storedFile);
            SavePreferencesInWindow(); await Task.Delay(150);
            var failedSave = (Text: main.Workspace.MeetingSettingsNotices.Notices.Find("preferences-not-saved")?.Text ?? "", main.SettingsOpen, main.UnsavedPreferenceSections.ToList());
            var ownWritesLeft = Directory.EnumerateFiles(Settings.Root).Count(Settings.IsOwnPartial);
            Directory.Delete(storedFile); File.Move(asideFile, storedFile);
            ExpectStored("failed save");
            PressLabelled(preferenceActions, "Discard"); await Task.Delay(150);
            ExpectStored("discard after the failed save");
            main.CloseSettings(); await Task.Delay(150);
            main.ShowPage("History"); await Task.Delay(150);
            PressInWindow("Delete expired meetings"); await Task.Delay(200);
            if (Descendants(main).OfType<Border>().FirstOrDefault(border => System.Windows.Automation.AutomationProperties.GetName(border) == ConfirmationDialog.AutomationName) is { } expiryQuestion)
                PressLabelled(expiryQuestion, "Delete expired meetings");
            await Task.Delay(300);
            var fiveDaysKept = Directory.Exists(screenshotArchive.DirectoryFor(fiveDaysOld.Id));
            if (fiveDaysKept) screenshotArchive.Delete(fiveDaysOld.Id);
            Check(failedSave.Text.StartsWith("Nothing was saved, so nothing changed: ") && failedSave.SettingsOpen && ownWritesLeft == 0
                && failedSave.Item3.SequenceEqual([PreferenceSections.Profiles, PreferenceSections.MeetingDefaults, PreferenceSections.Models, PreferenceSections.SpeechRecognition])
                && fiveDaysKept && Settings.Load().MeetingRetentionDays == storedBefore.MeetingRetentionDays && notStored.Count == 0,
                $"a Save whose write fails changes nothing and keeps the changes unsaved, Discard leaves only stored values in the shared settings, and Delete expired meetings then keeps a five-day-old meeting under the stored {storedBefore.MeetingRetentionDays} days ({failedSave.Text}; {string.Join(", ", notStored)})");
            // (b) Don't save, and Write notes with a pending notes style and API model: the Notes tab still offers the stored destination.
            main.ShowSettings(PreferenceSections.MeetingDefaults); await Task.Delay(100);
            NotesOption("Local model").IsChecked = true; Element<System.Windows.Controls.TextBox>("RewriteModel").Text = "pending-model"; ChooseLanguage("es");
            await Task.Delay(100);
            Open("Supplier call"); await Task.Delay(150);
            var writeWhilePending = windowPanel.NotesState.WriteButton;
            var leaving = main.CloseSettingsAsync(); await Task.Delay(200);
            if (OpenQuestion() is { } unsavedQuestion) PressLabelled(unsavedQuestion, "Don't save");
            var leftWithoutSaving = await leaving;
            ExpectStored("don't save");
            Check(writeWhilePending == "Write notes with test-model at notes.invalid" && leftWithoutSaving && main.UnsavedPreferenceSections.Count == 0 && notStored.Count == 0,
                $"while another notes style and API model are only shown, Write notes offers the stored style and destination; Don't save leaves only stored values ({writeWhilePending}; {string.Join(", ", notStored)})");
            // (d) A profile chosen in the tray, and one whose shortcut starts a dictation, apply to the next dictations on their own copy:
            // nothing becomes unsaved, and Save leaves the global vocabulary, language, style and paste option as stored.
            var globalBefore = Settings.Load();
            var codeProfile = globalBefore.Profiles.Single(profile => profile.Name == "Code");
            bool GlobalKept(Settings stored) => stored.Vocabulary == globalBefore.Vocabulary && stored.Language == globalBefore.Language
                && stored.OutputStyle == globalBefore.OutputStyle && stored.AutoInsert == globalBefore.AutoInsert;
            main.SelectProfile(codeProfile); await Task.Delay(100);
            var trayPick = (Next: main.DictationSettings(), Unsaved: main.UnsavedPreferenceSections.Count, Shown: (string)((ComboBoxItem)languages.SelectedItem).Tag, Chip: main.ActiveProfileShown);
            // The chips show what the next dictation uses, the profile's, read-only and named as the profile's.
            var outputChip = Element<System.Windows.Controls.Button>("OutputChip");
            var chipsOfProfile = (Text: Element<TextBlock>("OutputChipText").Text, outputChip.IsEnabled, Name: System.Windows.Automation.AutomationProperties.GetName(outputChip));
            SavePreferencesInWindow(); await Task.Delay(100);
            var afterTraySave = Settings.Load();
            ExpectStored("tray profile");
            main.EndProfile(); await Task.Delay(100);
            var ended = (main.DictationSettings().Language, main.ActiveProfileShown);
            var chipsAfter = (Text: Element<TextBlock>("OutputChipText").Text, outputChip.IsEnabled);
            var storedStyle = globalBefore.OutputStyle switch { OutputStyle.Exact => "Exact", OutputStyle.Concise => "Concise (API)", OutputStyle.LocalPolish => "Local polish", _ => "Clean" };
            Check(trayPick.Next is { Language: "en", TechnicalMode: true, OutputStyle: OutputStyle.Exact } && trayPick.Unsaved == 0 && trayPick.Shown == globalBefore.Language
                && trayPick.Chip == "Profile Code active" && GlobalKept(afterTraySave) && ended == (globalBefore.Language, null) && notStored.Count == 0
                && chipsOfProfile == ("Exact", false, "Text style of the profile Code: Exact") && chipsAfter == (storedStyle, true),
                $"a profile chosen in the tray applies to the next dictation, named by its chip on Dictate, leaves nothing unsaved and the shown choices as they were; the text style chip shows the profile's style read-only; Save keeps the global vocabulary, language, style and paste option; the chip ends it ({trayPick.Chip}; {chipsOfProfile}; {chipsAfter}; {string.Join(", ", notStored)})");
            // As its shortcut starts one: the profile, then the dictation. A synthetic source stands in for the microphone, and the dictation
            // is cancelled before anything could be pasted.
            main.SelectProfile(codeProfile);
            await main.Dictation.StartAsync(true, null, _ => new SyntheticSource(new float[speech.Length]));
            await WaitAsync(() => main.Dictation.IsRecording, 3);
            var profileDictationRecorded = main.Dictation.IsRecording;
            await main.Dictation.CancelAsync(); await Task.Delay(100);
            var unsavedAfterDictation = main.UnsavedPreferenceSections.Count;
            SavePreferencesInWindow(); await Task.Delay(100);
            var afterDictationSave = Settings.Load();
            ExpectStored("profile dictation");
            main.EndProfile();
            Check(profileDictationRecorded && unsavedAfterDictation == 0 && GlobalKept(afterDictationSave) && notStored.Count == 0,
                $"after a dictation started with a profile, nothing is unsaved and Save keeps the global vocabulary, language, style and paste option ({string.Join(", ", notStored)})");
            // (c) A dictation with a pending language, then a meeting started and finished by the meeting shortcut's path while Settings
            // shows other, unsaved meeting defaults.
            main.ShowSettings(PreferenceSections.MeetingDefaults); await Task.Delay(100);
            ChooseLanguage("de");
            var defaultKeepBox = Descendants(main).OfType<System.Windows.Controls.CheckBox>().Single(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Retain processed audio by default");
            defaultKeepBox.IsChecked = !storedBefore.RetainMeetingAudio;
            var defaultLanguagesBox = Descendants(main).OfType<System.Windows.Controls.ComboBox>().Single(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Default meeting languages");
            defaultLanguagesBox.SelectedItem = defaultLanguagesBox.Items.OfType<ComboBoxItem>().Single(item => (string)item.Tag == "es");
            await Task.Delay(100);
            var dictationUses = main.DictationSettings().Language;
            ExpectStored("dictation snapshot");
            var pendingMeetingPanel = Descendants(main).OfType<MeetingsPanel>().Single();
            void StartPendingMeeting(MeetingCapture active) => active.Start([(new SyntheticSource(speech), "mic", "Pending defaults microphone")]);
            var pendingStarted = pendingMeetingPanel.PressShortcut(false, false, false, StartPendingMeeting);
            await WaitAsync(() => pendingMeetingPanel.IsCapturing && !pendingMeetingPanel.IsStarting, 5);
            ExpectStored("meeting start");
            var pendingAfterStart = main.UnsavedPreferenceSections.ToList();
            var keptPending = defaultKeepBox.IsChecked == !storedBefore.RetainMeetingAudio && (string)((ComboBoxItem)defaultLanguagesBox.SelectedItem).Tag == "es";
            await Task.Delay(1500);
            pendingMeetingPanel.PressShortcut(false, false, false, StartPendingMeeting);
            await WaitAsync(() => !pendingMeetingPanel.IsRecording, 300);
            var startedMeeting = screenshotArchive.List().First(document => document.MicrophoneDevice == "Pending defaults microphone");
            var storedAfterMeeting = Settings.Load();
            screenshotArchive.Delete(startedMeeting.Id);
            Check(pendingStarted.Action == MeetingShortcutAction.Start && dictationUses == "de" && storedAfterMeeting.Language == storedBefore.Language
                && storedAfterMeeting.RetainMeetingAudio == storedBefore.RetainMeetingAudio && storedAfterMeeting.MeetingLanguages == storedBefore.MeetingLanguages
                && startedMeeting.RetainAudio == storedBefore.RetainMeetingAudio && startedMeeting.Languages == storedBefore.MeetingLanguages
                && keptPending && pendingAfterStart.SequenceEqual([PreferenceSections.LanguageAndPasting, PreferenceSections.MeetingDefaults]) && notStored.Count == 0,
                $"a dictation uses the shown language without storing it, and a meeting started meanwhile records with the page's stored choices, stores only those and keeps the unsaved defaults shown as unsaved ({string.Join(", ", pendingAfterStart)}; {string.Join(", ", notStored)})");
            PressLabelled(preferenceActions, "Discard"); await Task.Delay(100);
            main.CloseSettings(); await Task.Delay(150);
            // The Meetings page of the window while a synthetic meeting records and while its transcript is finished, for the screenshots.
            main.ShowPage("Meetings"); await Task.Delay(150);
            var windowMeetings = Descendants(main).OfType<MeetingsPanel>().Single();
            var windowWave = Descendants(windowMeetings).OfType<MirroredWaveform>().Single();
            var windowTranscript = Descendants(windowMeetings).OfType<System.Windows.Controls.TextBox>().Single(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Meeting transcript");
            // Long enough that both channels still play when the live preview shows, so both halves of the wave move in the screenshot.
            var longSpeech = Enumerable.Repeat(speech, 12).SelectMany(samples => samples).ToArray();
            SyntheticSource screenshotMicrophone = new(longSpeech), screenshotPlayback = new([.. new float[16000], .. longSpeech]);
            // Started while History is shown, as the meeting shortcut does: the fallback card on the Meetings page is pointed to from where the user is.
            main.ShowPage("History"); await Task.Delay(100);
            bool NotesInstallEnabled() => windowMeetings.NotesChoiceInstall.Button.IsEnabled && main.Workspace.ModelInstall(ModelCatalogue.NotesModel).IsEnabled;
            bool NotesInstallDisabled() => !windowMeetings.NotesChoiceInstall.Button.IsEnabled && !main.Workspace.ModelInstall(ModelCatalogue.NotesModel).IsEnabled;
            var notesInstallBeforeMeeting = NotesInstallEnabled();
            HeldStep? finishingShown = null;
            await windowMeetings.BeginAsync(active =>
            {
                finishingShown = new(active, "Detecting speech");
                active.Start([(screenshotMicrophone, "mic", "Synthetic microphone"), (screenshotPlayback, "system", "Synthetic playback")],
                    MeetingCapture.PlaybackFallbackNotice("synthetic-headset", "synthetic-playback", "Synthetic playback"));
            });
            await WaitAsync(() => windowTranscript.Text.Length > 0, 60);
            Check(notesInstallBeforeMeeting && windowMeetings.IsCapturing && NotesInstallDisabled(),
                "in the window, the install of the meeting notes model under Models is enabled before a meeting and disabled while it records");
            var fallbackPointer = main.StatusPointerShown; var meetingsMarker = main.MarkerOf("Meetings");
            var statusHidden = !Element<TextBlock>("Status").IsVisible;
            // Transcribe file while the meeting records is refused on Dictate; History is in view, so the status line points there.
            Element<System.Windows.Controls.Button>("ImportButton").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); await Task.Delay(100);
            var refusalPointer = main.StatusPointerShown; var dictateMarker = main.MarkerOf("Dictate");
            Capture(main, Path.Combine(output, "cards-status-pointer.png"));
            main.ShowPage("Dictate"); await Task.Delay(100);
            var dictateSeen = main.MarkerOf("Dictate") is null && !(main.StatusPointerShown?.Contains("See Dictate") ?? false);
            Check(fallbackPointer == "System audio from the Windows default. See Meetings." && meetingsMarker is not null && statusHidden
                && refusalPointer == "No file transcribed. See Dictate." && dictateMarker is not null && dictateSeen,
                $"in the window, a warning raised on a page not in view takes the place of the status line with its page and marks that page in the sidebar; seeing the page ends both ({fallbackPointer} | {refusalPointer})");
            main.ShowPage("History"); await Task.Delay(100);
            var hiddenWaveStopped = !windowWave.Running;
            main.ShowPage("Meetings"); await Task.Delay(100);
            var shownWaveRuns = windowWave.Running;
            // Mark moment on the page, with the fixture window as the screenshot, for the screenshots of the page, the notes and the viewer.
            // The fixture is drawn before the mark; a window not drawn yet gives a black picture.
            var windowMarkFixture = new MarkFixture(); await Task.Delay(300);
            windowMeetings.TakeScreenshot = file => WindowCapture.SaveAsync(windowMarkFixture.Handle, file);
            Descendants(windowMeetings).OfType<System.Windows.Controls.Button>().Single(button => button.Content as string == "Mark moment").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await WaitAsync(() => Descendants(windowMeetings).OfType<TextBlock>().Any(block => block.Text.Contains(" · 1 mark · ")), 10);
            var markedInWindow = Element<TextBlock>("Status").Text;
            var screenshotPeaks = new WavePeaks(windowWave);
            // The bars can already be up when sampling starts (a warm speech model shows the preview sooner); sample for a moment anyway.
            await Task.Delay(300);
            await WaitAsync(() => windowWave.MicrophoneHeight > .25 && windowWave.SystemAudioHeight > .25, 10);
            Capture(main, Path.Combine(output, "meetings-recording.png"));
            Capture(main, Path.Combine(output, "cards-meetings-warning.png"));
            var meetingsWarning = windowMeetings.MeetingNotices.Shown.SingleOrDefault();
            var meetingsFree = FreeWarningText(main);
            screenshotPeaks.Dispose();
            Check(meetingsWarning is { Kind: NoticeKind.Warning, Title: "System audio from the Windows default" } && meetingsFree.Length == 0
                && !Element<TextBlock>("Status").Text.Contains("Windows default"),
                $"in the window, a fallback to the Windows default output is a warning card above the composer while the meeting records; no warning text stands outside a card and the status line does not carry it ({string.Join(" | ", meetingsFree)})");
            Check(hiddenWaveStopped && shownWaveRuns, "the page wave stops while another page is shown during a meeting and moves again on the Meetings page");
            // Closing the window is refused while the meeting records.
            main.Close();
            await WaitAsync(() => windowMeetings.MeetingNotices.Notices.Find("meeting-close-refused") is not null && Element<TextBlock>("PageTitle").Text == "Meetings", 5);
            var closeRefused = windowMeetings.MeetingNotices.Notices.Find("meeting-close-refused") is not null;
            // Import recording while the meeting records and while it is finished: refused with a card each time, without reading the file.
            var importFile = Path.Combine(output, "Vendor call.wav");
            using (var importWriter = new WaveFileWriter(importFile, new WaveFormat(SpeechSegmentation.SampleRate, 16, 1))) importWriter.WriteSamples(speech, 0, speech.Length);
            var importWritten = new DateTime(2026, 11, 20, 9, 45, 0, DateTimeKind.Utc); File.SetLastWriteTimeUtc(importFile, importWritten);
            var importBytes = File.ReadAllBytes(importFile);
            string? ImportBusy() => windowMeetings.MeetingNotices.Notices.Find("meeting-import-busy")?.Text;
            await windowMeetings.ImportAsync(importFile);
            var importWhileRecording = ImportBusy();
            Descendants(windowMeetings).OfType<System.Windows.Controls.Button>().Single(button => button.Content as string == "Stop and finish").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            // The page shows the step through the dispatcher's queue, so the step held may not be drawn yet when the hold is reached.
            await WaitAsync(() => finishingShown!.Reached && Descendants(windowMeetings).OfType<TextBlock>().Any(block => block.Text.Contains("Detecting speech")), 120);
            Capture(main, Path.Combine(output, "meetings-finishing.png"));
            await windowMeetings.ImportAsync(importFile);
            var importWhileFinishing = ImportBusy();
            finishingShown!.Release();
            await WaitAsync(() => !windowMeetings.IsRecording, 600);
            // The cards end when the meeting does; the wait is bounded, so a stalled interface thread fails the check instead of hiding it.
            await WaitAsync(() => windowMeetings.MeetingNotices.Notices.Find("meeting-close-refused") is null && Element<NoticeStack>("DictateNotices").Notices.Find(DictationController.RefusedKey) is null
                && ImportBusy() is null, 5);
            Capture(main, Path.Combine(output, "meetings-finished.png"));
            Check(closeRefused && windowMeetings.MeetingNotices.Notices.Find("meeting-close-refused") is null && Element<NoticeStack>("DictateNotices").Notices.Find(DictationController.RefusedKey) is null
                && main.MarkerOf("Meetings") is null && main.MarkerOf("Dictate") is null,
                $"closing the window while a meeting records says “A meeting is recording”; once the meeting has ended, that card and the refused file transcription are gone, as their reason is (refused {closeRefused}; Meetings {string.Join(", ", windowMeetings.MeetingNotices.Shown.Select(notice => notice.Key))}; Dictate {string.Join(", ", Element<NoticeStack>("DictateNotices").Shown.Select(notice => notice.Key))}; markers {main.MarkerOf("Meetings")}/{main.MarkerOf("Dictate")}; pointer {main.StatusPointerShown})");
            Check(screenshotPeaks.Page.Microphone > .3 && windowTranscript.Text.Contains("You: ") && !windowMeetings.IsRecording,
                $"in the window, the Meetings page shows the live preview and a moving wave while recording, then the final transcript (page {screenshotPeaks.Page})");
            Check(importWhileRecording == MeetingImport.Refusal(true, false, false, false, false) && importWhileFinishing == MeetingImport.Refusal(false, true, false, false, false) && ImportBusy() is null
                && File.ReadAllBytes(importFile).SequenceEqual(importBytes) && screenshotArchive.List().All(document => document.ImportedFrom.Length == 0),
                $"in the window, Import recording while a meeting records and while it is finished is refused with a card on the Meetings page that names the reason and ends with the meeting; nothing is imported ({importWhileRecording} | {importWhileFinishing})");
            // A dictation started while the file picker was open: the import the picker hands its file to is refused, as the meeting shortcut is.
            var dictationActive = windowMeetings.DictationActive; windowMeetings.DictationActive = () => true;
            await windowMeetings.ImportAsync(importFile);
            var importWhileDictating = ImportBusy(); windowMeetings.DictationActive = dictationActive;
            Check(importWhileDictating == MeetingImport.Refusal(false, false, true, false, false) && !windowMeetings.IsRecording && screenshotArchive.List().All(document => document.ImportedFrom.Length == 0),
                $"in the window, Import recording while a dictation runs is refused with a card that says why, and nothing is imported ({importWhileDictating})");
            windowMeetings.MeetingNotices.Clear("meeting-import-busy");
            // The imports run with Write notes to a folder on, stored under Meeting defaults with a folder outside the data folder.
            var importNotesBefore = Settings.Load();
            var importNotesFolder = Directory.CreateDirectory(Path.Combine(output, "import-notes")).FullName;
            main.ShowSettings(PreferenceSections.MeetingDefaults); await Task.Delay(100);
            Switch("Write notes to a folder").IsChecked = true; FieldNamed("Notes folder").Text = importNotesFolder;
            SavePreferencesInWindow(); main.CloseSettings(); await Task.Delay(100);
            Check(Settings.Load() is { WriteNotesToFolder: true } storedForImports && storedForImports.NotesFolder == importNotesFolder && main.UnsavedPreferenceSections.Count == 0,
                "under Meeting defaults, Write notes to a folder is stored with the folder for the imports");
            await VerifyImportAsync(main, windowMeetings, screenshotArchive, importFile, importWritten, importBytes, speech.Length / (double)SpeechSegmentation.SampleRate, importNotesFolder, output, Check);
            main.ShowSettings(PreferenceSections.MeetingDefaults); await Task.Delay(100);
            Switch("Write notes to a folder").IsChecked = importNotesBefore.WriteNotesToFolder; FieldNamed("Notes folder").Text = importNotesBefore.NotesFolder;
            SavePreferencesInWindow(); main.CloseSettings(); await Task.Delay(100);
            // The marked moment on the History page with its thumbnail, and its picture opened over the window.
            var windowMarked = new MeetingArchive(Path.Combine(Settings.Root, "meetings")).List().Single(document => document.Marks.Count > 0);
            main.ShowPage("History"); await Task.Delay(150);
            history.SelectedItem = history.Items.OfType<System.Windows.Controls.ListBoxItem>().Single(item => ((MeetingDocument)item.Tag).Id == windowMarked.Id);
            Descendants(main).OfType<System.Windows.Controls.RadioButton>().Single(tab => tab.Content as string == "Notes").IsChecked = true; await Task.Delay(150);
            var thumbnails = windowMeetings.NotesScreenshots;
            // The marked moments come last; the notes scroll on the Notes tab, not in their text box.
            var notesBox = Descendants(main).OfType<System.Windows.Controls.RichTextBox>().Single(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Meeting notes");
            Ancestors(notesBox).OfType<ScrollViewer>().First().ScrollToEnd(); await Task.Delay(150);
            Capture(main, Path.Combine(output, "history-notes-marked.png"));
            var windowPicture = PictureOf(new MeetingArchive(Path.Combine(Settings.Root, "meetings")).ScreenshotPath(windowMarked.Id, "mark-001.png"), MarkFixture.Colour);
            thumbnails.FirstOrDefault()?.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); await Task.Delay(150);
            var viewerShown = WindowOverlay.IsShown(main, MeetingsPanel.ScreenshotViewerName);
            Capture(main, Path.Combine(output, "history-screenshot-viewer.png"));
            var viewer = ((Grid)main.Content).Children.OfType<Border>().SingleOrDefault(border => System.Windows.Automation.AutomationProperties.GetName(border) == MeetingsPanel.ScreenshotViewerName);
            var viewerPicture = viewer is null ? null : Descendants(viewer).OfType<System.Windows.Controls.Image>().SingleOrDefault()?.Source as BitmapSource;
            if (viewer is not null) Descendants(viewer).OfType<System.Windows.Controls.Button>().Single(button => button.Content as string == "Close").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await Task.Delay(100);
            Check(markedInWindow == $"Marked {MeetingMarks.Clock(windowMarked.Marks[0].Time)} with a screenshot of the window in front." && windowMarked.Marks is [{ Screenshot: "mark-001.png" }]
                && windowPicture.Plain && (windowPicture.Width, windowPicture.Height) == windowMarkFixture.Pixels
                && thumbnails.Count == 1 && viewerShown && (viewerPicture?.PixelWidth, viewerPicture?.PixelHeight) == windowMarkFixture.Pixels && !WindowOverlay.IsShown(main, MeetingsPanel.ScreenshotViewerName),
                $"in the window, Mark moment marks the meeting with its screenshot of the fixture window and says so in the status line; History shows the marked moment with a thumbnail that opens the picture at full size over the window, and Close ends the viewer ({markedInWindow})");
            windowMarkFixture.Dispose();
            // The mark shortcut field, below the dictation and meeting shortcuts, for its screenshot.
            main.ShowSettings(MainWindow.ShortcutsTitle); await Task.Delay(150);
            var markShortcutBox = Element<System.Windows.Controls.TextBox>("MarkShortcutBox");
            markShortcutBox.BringIntoView(); await Task.Delay(150);
            Capture(main, Path.Combine(output, "settings-mark-shortcut.png"));
            Ancestors(markShortcutBox).OfType<ScrollViewer>().FirstOrDefault()?.ScrollToTop();
            main.CloseSettings(); await Task.Delay(150);
            // The shortcut fields in the settings popup. Each field gets the keyboard focus a click gives it (a click raised in-process does
            // not focus it, as WPF reads the real mouse button state), and each key is routed through WPF to the field as a press is, without
            // SendInput. Modifiers come from the real keyboard state, so the combinations are function keys.
            main.ShowSettings(MainWindow.ShortcutsTitle); await Task.Delay(150);
            var shortcutBox = Element<System.Windows.Controls.TextBox>("ShortcutBox"); var meetingShortcutBox = Element<System.Windows.Controls.TextBox>("MeetingShortcutBox");
            var shortcutFeedback = Element<TextBlock>("ShortcutFeedback");
            // What a field is doing shows as a note card above the fields; the field's own line keeps its help.
            string? Hint(string key) => Element<NoticeStack>("ShortcutsNotices").Notices.Find(key) is { Kind: NoticeKind.Note } card ? card.Text : null;
            bool PressKey(System.Windows.Controls.TextBox field, System.Windows.Input.Key key)
            {
                var focused = field.Focus();
                field.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(field), Environment.TickCount, key) { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
                return focused && field.IsEnabled && field.IsVisible;
            }
            // A field that cannot be changed while a dictation runs looks locked and the section says why.
            dictationView.ShowRecording(); await Task.Delay(150);
            var shortcutsNotices = Element<NoticeStack>("ShortcutsNotices");
            bool LockedShown() => shortcutsNotices.Shown.Any(notice => notice is { Key: "shortcuts-locked", Kind: NoticeKind.Note });
            var lockedShown = !shortcutBox.IsEnabled && !meetingShortcutBox.IsEnabled && LockedShown() && !shortcutBox.Focus();
            Capture(main, Path.Combine(output, "settings-shortcuts-locked.png"));
            dictationView.ShowIdle(); await Task.Delay(150);
            Check(lockedShown && shortcutBox.IsEnabled && meetingShortcutBox.IsEnabled && !LockedShown(),
                "while a dictation runs the shortcut fields are locked, look it, and a note card in the Shortcuts section says why; afterwards they take keys again");
            // A registered shortcut pressed in a field arrives as its hotkey, not as keys of the field: the field says what it already is.
            var statusBefore = Element<TextBlock>("Status").Text;
            shortcutBox.Focus(); main.DictationShortcutPressed();
            var ownShortcut = Hint("shortcut-dictation-hint");
            main.ProfileShortcutPressed(Settings.Load().Profiles.Single(profile => profile.Name == "Code"));
            var profileShortcutTaken = shortcutsNotices.Shown.FirstOrDefault() is { } takenCard ? takenCard.Title + " " + takenCard.Text : "";
            Check(ownShortcut == "Ctrl + Alt + Space is the current dictation shortcut."
                && profileShortcutTaken == "Ctrl + Alt + P is already in use It is the shortcut of the profile “Code”. Choose a different combination for dictation."
                && shortcutBox.Text == "Ctrl + Alt + Space" && Element<TextBlock>("Status").Text == statusBefore && !main.Workspace.MeetingActive,
                $"a registered shortcut pressed in the dictation shortcut field says what it is and starts nothing ({ownShortcut} | {profileShortcutTaken})");
            // A key that cannot be a shortcut on its own: a warning card above the fields, while the field's line keeps its help.
            PressKey(shortcutBox, System.Windows.Input.Key.A); await Task.Delay(100);
            var rejected = shortcutsNotices.Shown.FirstOrDefault(); var helpKept = shortcutFeedback.Text.StartsWith("Starts and ends recording.");
            Capture(main, Path.Combine(output, "cards-shortcut-rejected.png"));
            var reachable = PressKey(shortcutBox, System.Windows.Input.Key.LeftCtrl);
            var modifierEcho = Hint("shortcut-dictation-hint"); var unchangedByModifier = shortcutBox.Text == "Ctrl + Alt + Space";
            reachable &= PressKey(shortcutBox, System.Windows.Input.Key.F8);
            var dictationCaptured = shortcutBox.Text == "F8" && Hint("shortcut-dictation-hint")?.StartsWith("Press Save preferences") == true && shortcutFeedback.Text.StartsWith("Starts and ends recording.") && !shortcutsNotices.Shown.Any(notice => notice.Key == "shortcut-dictation-rejected");
            Check(rejected is { Kind: NoticeKind.Warning, Title: "That combination cannot be the shortcut", Text: "A: Add Ctrl, Alt or Win, or use a function key; Shift alone is for typing." } && helpKept,
                $"a combination the dictation shortcut field cannot take is a warning card above the fields, the field's line keeps its help, and a valid combination clears the card ({rejected?.Text})");
            reachable &= PressKey(meetingShortcutBox, System.Windows.Input.Key.F9);
            var meetingCaptured = meetingShortcutBox.Text == "F9";
            // The memo field refuses the dictation shortcut it would share, then takes F7.
            var memoShortcutBox = Element<System.Windows.Controls.TextBox>("MemoShortcutBox");
            main.ChooseMemoShortcut(new ActivationShortcut(0, 0x77));
            var dictationTakenInMemoField = shortcutsNotices.Notices.Find("shortcut-memo-rejected") is { } memoCard ? memoCard.Title + " " + memoCard.Text : "";
            reachable &= PressKey(memoShortcutBox, System.Windows.Input.Key.F7);
            var memoCaptured = memoShortcutBox.Text == "F7" && Hint("shortcut-memo-hint")?.StartsWith("Press Save preferences") == true && shortcutsNotices.Notices.Find("shortcut-memo-rejected") is null
                && dictationTakenInMemoField == "F8 is already in use It is the dictation shortcut. Choose a different combination for memos.";
            var saveInPopup = preferenceActions.IsVisible && Descendants(settingsDialog).Contains(preferenceActions);
            // The memo shortcut's whole card, with its help line, not only the field.
            Ancestors(memoShortcutBox).OfType<Border>().ElementAt(1).BringIntoView(); await Task.Delay(150);
            Capture(main, Path.Combine(output, "settings-shortcuts-captured.png"));
            // The mark field refuses the memo shortcut F7 and takes F6; the memo field then refuses F6 as the mark shortcut and keeps F7.
            main.ChooseMarkShortcut(new ActivationShortcut(0, 0x76));
            var memoTakenInMarkField = shortcutsNotices.Notices.Find("shortcut-mark-rejected") is { } markCard ? markCard.Title + " " + markCard.Text : "";
            reachable &= PressKey(markShortcutBox, System.Windows.Input.Key.F6);
            var markCaptured = markShortcutBox.Text == "F6" && shortcutsNotices.Notices.Find("shortcut-mark-rejected") is null;
            main.ChooseMemoShortcut(new ActivationShortcut(0, 0x75));
            var markTakenInMemoField = shortcutsNotices.Notices.Find("shortcut-memo-rejected") is { } markInMemoCard ? markInMemoCard.Title + " " + markInMemoCard.Text : "";
            Check(memoTakenInMarkField == "F7 is already in use It is the memo shortcut. Choose a different combination for marks." && markCaptured
                && markTakenInMemoField == "F6 is already in use It is the mark shortcut. Choose a different combination for memos." && memoShortcutBox.Text == "F7",
                $"the mark shortcut field refuses the memo shortcut and the memo shortcut field the mark shortcut, each naming the other ({memoTakenInMarkField} | {markTakenInMemoField})");
            Element<System.Windows.Controls.Button>("SavePreferencesButton").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); await Task.Delay(150);
            var stored = Settings.Load();
            main.CloseSettings(); main.ShowPage("Dictate"); await Task.Delay(150);
            var dictateCaps = System.Windows.Automation.AutomationProperties.GetName(Element<WrapPanel>("ShortcutHint"));
            main.ShowPage("Meetings"); await Task.Delay(150);
            var meetingCaps = System.Windows.Automation.AutomationProperties.GetName(windowMeetings.ShortcutHint);
            // The verification instance registers no shortcut of its own; the stored ones are registered here and released at once.
            var registrable = new GlobalShortcuts(); registrable.Attach(new System.Windows.Interop.WindowInteropHelper(main).Handle);
            var registered = new[] { new ActivationShortcut(stored.ShortcutModifiers, stored.ShortcutKey), new ActivationShortcut(stored.MeetingShortcutModifiers, stored.MeetingShortcutKey),
                new ActivationShortcut(stored.MarkShortcutModifiers, stored.MarkShortcutKey), new ActivationShortcut(stored.MemoShortcutModifiers, stored.MemoShortcutKey) }
                .Select(shortcut => registrable.Register(shortcut, () => { }) is not null).ToArray();
            registrable.Dispose();
            Check(reachable && unchangedByModifier && modifierEcho == "… Keep holding and press the last key of the combination." && dictationCaptured && meetingCaptured && memoCaptured && saveInPopup
                && stored is { ShortcutModifiers: 0, ShortcutKey: 0x77, MeetingShortcutModifiers: 0, MeetingShortcutKey: 0x78, MarkShortcutModifiers: 0, MarkShortcutKey: 0x75, MemoShortcutModifiers: 0, MemoShortcutKey: 0x76 }
                && dictateCaps == "Press F8 to dictate" && meetingCaps == "Press F9 to start a meeting" && registered.All(done => done),
                $"in the settings popup, each shortcut field takes the focus and a pressed combination, the memo field refuses the dictation shortcut, Save preferences stores all four, and Dictate and Meetings show theirs as key caps; all four register on this PC (dictate “{dictateCaps}”, meeting “{meetingCaps}”, memo refused “{dictationTakenInMemoField}”, registered {string.Join(", ", registered)})");
            main.ShowSettings(MainWindow.ShortcutsTitle); await Task.Delay(150);
            meetingShortcutBox.Focus(); main.DictationShortcutPressed();
            var dictationTakenInMeetingField = shortcutsNotices.Notices.Find("shortcut-meeting-rejected") is { } meetingCard ? meetingCard.Title + " " + meetingCard.Text : "";
            main.MeetingShortcutPressed();
            var ownMeetingShortcut = Hint("shortcut-meeting-hint");
            main.CloseSettings(); await Task.Delay(150);
            Check(dictationTakenInMeetingField == "F8 is already in use It is the dictation shortcut. Choose a different combination for meetings." && ownMeetingShortcut == "F9 is the current meeting shortcut."
                && !main.Workspace.MeetingActive,
                $"in the meeting shortcut field, the dictation shortcut and the meeting shortcut themselves are named instead of doing nothing ({dictationTakenInMeetingField} | {ownMeetingShortcut})");
            // Ctrl + Alt + M as the dictation shortcut, the owner's wish. Real modifiers cannot be held in-process, so the combination is passed
            // to the field as a press would; the warning asks the keyboard layouts of this PC through ToUnicodeEx.
            var germanLayout = WindowsKeyboardLayout.Installed(0x0407);
            Check(germanLayout is not null && new ActivationShortcut(3, 0x4d).AltGrCharacter(germanLayout) == "µ" && new ActivationShortcut(3, 0x51).AltGrCharacter(germanLayout) == "@"
                && new ActivationShortcut(3, 0x45).AltGrCharacter(germanLayout) == "€" && new ActivationShortcut(3, 0x41).AltGrCharacter(germanLayout) is null && ActivationShortcut.Default.AltGrCharacter(germanLayout) is null,
                "Windows' German layout says AltGr types µ with M, @ with Q and € with E, and nothing with A or Space");
            var activeTypesMicro = new ActivationShortcut(3, 0x4d).AltGrCharacter(WindowsKeyboardLayout.Current) == "µ";
            main.ShowSettings(MainWindow.ShortcutsTitle); await Task.Delay(150);
            main.ChooseShortcut(new ActivationShortcut(3, 0x4d)); await Task.Delay(100);
            var shortcutsCards = Element<NoticeStack>("ShortcutsNotices");
            string? AltGrCard() => shortcutsCards.Notices.Find("shortcut-dictation-altgr")?.Text;
            var altGrWarning = AltGrCard(); var fieldNote = Hint("shortcut-dictation-hint");
            var pendingCardStanding = shortcutsCards.Notices.Find("shortcut-dictation-altgr")?.Standing;
            shortcutsCards.BringIntoView(); await Task.Delay(150);
            Capture(main, Path.Combine(output, "settings-shortcut-altgr-warning.png"));
            SavePreferencesInWindow(); await Task.Delay(150);
            var warningAfterSave = AltGrCard(); var hintAfterSave = Hint("shortcut-dictation-hint");
            var savedCard = shortcutsCards.Notices.Find("shortcut-dictation-altgr");
            // As at the next start, the saved combination's card is raised while Settings is closed: no pointer and no dot (the owner, 2026-11-17:
            // "the altgr + m warning shows up again and settings has a yellow dot indicating the warning").
            main.CloseSettings(); main.ShowPage("Dictate"); await Task.Delay(150);
            if (savedCard is not null) { shortcutsCards.Notices.Clear(savedCard.Key); shortcutsCards.Notices.Raise(savedCard); await Task.Delay(100); }
            var quietAtStart = main.MarkerOf(MainWindow.ShortcutsTitle) is null && !(main.StatusPointerShown?.Contains("See " + MainWindow.ShortcutsTitle) ?? false)
                && (savedCard is null || shortcutsCards.Notices.Visible.Contains(savedCard));
            main.ShowSettings(MainWindow.ShortcutsTitle); await Task.Delay(150);
            Check(activeTypesMicro ? pendingCardStanding == false && savedCard is { Standing: true } && quietAtStart : savedCard is null,
                $"the AltGr card of a combination still pending is a warning; once saved it stays under Shortcuts as a standing card, which raised at start with Settings closed points nowhere and marks nothing (pending standing {pendingCardStanding}, saved standing {savedCard?.Standing})");
            const string MicroWarning = "Ctrl + Alt + M also is AltGr + M, which types µ on this keyboard; while Private Flow runs, that character cannot be typed with it.";
            var droppedMessage = MainWindow.DroppedShortcutsMessage([("the profile “Code”", new ActivationShortcut(1, 0x73)), ("the dictation shortcut", new ActivationShortcut(8, 0x4c))]);
            Check(droppedMessage == "Alt + F4 was removed from the profile “Code”: Alt + F4 closes the window in front; it cannot be a shortcut. Win + L was removed from the dictation shortcut: Windows reserves Win + L to lock the PC. Choose another one under Settings.",
                $"a shortcut cleared at start is named with its owner and the reason in the message the status line and the tray show ({droppedMessage})");
            Check(Settings.Load() is { ShortcutModifiers: 3, ShortcutKey: 0x4d } && main.UnsavedPreferenceSections.Count == 0
                && fieldNote == "Press Save preferences to apply. Your previous shortcut stays active until then." && hintAfterSave is null
                && (activeTypesMicro ? altGrWarning == MicroWarning && warningAfterSave == MicroWarning : altGrWarning is null && warningAfterSave is null),
                $"Ctrl + Alt + M is accepted and saved as the dictation shortcut; with a layout where AltGr + M types µ a warning card under Shortcuts says so before and after saving (active layout types µ: {activeTypesMicro}; {altGrWarning})");
            main.ChooseShortcut(ActivationShortcut.Default); SavePreferencesInWindow(); await Task.Delay(100);
            var altGrCardGone = AltGrCard() is null;
            main.CloseSettings(); await Task.Delay(150);
            Check(altGrCardGone, "the AltGr card ends once the dictation shortcut is one AltGr types nothing with");
            // The update notice covers the window with its own name, so the question Quit asks about unsaved preferences shows over it.
            var updateNotice = ConfirmationDialog.ShowNotice(main, "Updating Private Flow", "Stand-in notice; nothing is updated.");
            var questionOverNotice = ConfirmationDialog.AskToSaveAsync(main, "Your changes under Language and pasting are not saved yet.");
            await Task.Delay(150);
            var askedOverNotice = WindowOverlay.IsShown(main, ConfirmationDialog.AutomationName) && !questionOverNotice.IsCompleted;
            if (Descendants(main).OfType<Border>().FirstOrDefault(border => System.Windows.Automation.AutomationProperties.GetName(border) == ConfirmationDialog.AutomationName) is { } overNotice)
                PressLabelled(overNotice, "Don't save");
            var answeredOverNotice = await questionOverNotice;
            updateNotice.Close(); await Task.Delay(100);
            Check(askedOverNotice && answeredOverNotice == UnsavedChoice.DontSave && !WindowOverlay.IsShown(main, ConfirmationDialog.NoticeAutomationName),
                "while the update notice covers the window, the question about unsaved preferences can still be asked over it and answered");
            // Learn correction gives the correction the language of the dictation it came from, also when that language was only shown.
            var correctionsBefore = Settings.Load().Corrections.Count;
            main.ShowPage("Dictate"); await Task.Delay(100);
            ChooseLanguage("de"); ((IDictationView)main).DictationPreferences(); ChooseLanguage(Settings.Load().Language);
            main.ShowPage("Vocabulary"); await Task.Delay(150);
            FieldNamed("Mistaken phrase").Text = "flow privat"; FieldNamed("Corrected phrase").Text = "Private Flow";
            PressInWindow("Learn correction"); await Task.Delay(150);
            var learnt = Settings.Load().Corrections.LastOrDefault();
            ExpectStored("learn correction");
            Check(Settings.Load().Corrections.Count == correctionsBefore + 1 && learnt is { Original: "flow privat", Language: "de" } && notStored.Count == 0,
                $"Learn correction gives the correction the language the last dictation started with, here German shown but not saved, and stores only the corrections ({learnt?.Language}; {string.Join(", ", notStored)})");
            // Speech recognition is not set up while the engine path names no file, and is again once valid paths are entered by hand and saved.
            main.ShowSettings(MainWindow.SpeechRecognitionTitle); await Task.Delay(150);
            var enginePathField = Descendants(main).OfType<System.Windows.Controls.TextBox>().Single(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Speech engine path");
            var realEngine = enginePathField.Text;
            enginePathField.Text = Path.Combine(output, "missing-whisper-cli.exe"); SavePreferencesInWindow(); await Task.Delay(100);
            var notSetUp = main.Workspace.SpeechNotices.Notices.Find("speech-not-set-up") is { Dismissable: false };
            enginePathField.Text = realEngine; SavePreferencesInWindow(); await Task.Delay(100);
            Check(notSetUp && main.Workspace.SpeechNotices.Notices.Find("speech-not-set-up") is null,
                "“Speech recognition is not set up” follows the files: it shows without an x while the engine path names no file, and goes once valid paths are entered by hand and saved");
            // Local polish setup with a stand-in for the script: the same bar as the meeting progress. Nothing is downloaded.
            var releaseSetup = new TaskCompletionSource();
            main.Workspace.RunSetup = async (_, _, token, progress) =>
            {
                progress?.Report("Downloading Qwen3-4B-Q4_K_M.gguf..."); progress?.Report("Local model download: 64%");
                await releaseSetup.Task.WaitAsync(token); return "Stand-in setup stopped; nothing was installed.";
            };
            PressInWindow("Set up Local polish");
            await WaitAsync(() => Descendants(main).OfType<SetupProgressView>().Any(view => view.Shown && view.Share == .64), 5);
            var polishView = Descendants(main).OfType<SetupProgressView>().FirstOrDefault(view => view.Shown);
            polishView?.BringIntoView(new Rect(0, 0, polishView.ActualWidth, polishView.ActualHeight + 120)); await Task.Delay(300);
            Capture(main, Path.Combine(output, "settings-polish-setup-progress.png"));
            var polishText = polishView?.Text;
            releaseSetup.SetResult();
            await WaitAsync(() => polishView?.Shown != true, 5);
            var speechNotices = main.Workspace.SpeechNotices;
            speechNotices.BringIntoView(new Rect(0, -28, speechNotices.ActualWidth, speechNotices.ActualHeight + 28)); await Task.Delay(300);
            Capture(main, Path.Combine(output, "cards-settings-setup-failure.png"));
            var setupFailure = speechNotices.Shown.FirstOrDefault();
            var settingsFree = FreeWarningText(main);
            main.Workspace.RunSetup = SpeechSetup.RunAsync; main.CloseSettings();
            Check(polishText?.StartsWith("Setting up Local polish · Downloading Qwen3-4B-Q4_K_M.gguf · 64%") == true && polishView?.Shown == false,
                $"Set up Local polish shows the script's step and share on the bar of the meeting progress and hides it when the setup ends ({polishText})");
            Check(setupFailure is { Kind: NoticeKind.Error, Title: "Local polish was not set up", Text: "Stand-in setup stopped; nothing was installed." } && Element<TextBlock>("Status").Text == "Ready" && settingsFree.Length == 0,
                $"a setup that fails is an error card under Speech recognition, the status line goes back to Ready instead of carrying the error, and the section has no free warning text ({string.Join(" | ", settingsFree)})");
            // One owner of settings.json: a setup the app runs hands back what it installed in its result file, and the window stores exactly
            // that like every other save. A save while the setup runs, and a save while its result waits to be stored, both keep the saved
            // paste option, retention and notes style and the installed paths, in the shared settings, the file and a fresh load.
            {
                var beforeSetups = Settings.Load();
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var resultFirst = false; var round = 0;
                string StandInEngine(int number) => Path.Combine(Settings.Root, "runtime", $"stand-in-round-{number}", "llama-server.exe");
                main.Workspace.RunSetup = async (_, arguments, token, _) =>
                {
                    var resultFile = arguments.SkipWhile(argument => argument != "-ResultFile").Skip(1).First();
                    var engine = StandInEngine(++round);
                    var installed = JsonSerializer.Serialize(new { LocalRewriteEnginePath = engine, LocalRewriteModelPath = Path.ChangeExtension(engine, ".gguf") });
                    if (resultFirst) File.WriteAllText(resultFile, installed);
                    await release.Task.WaitAsync(token);
                    if (!resultFirst) File.WriteAllText(resultFile, installed);
                    return null;
                };
                var autoInsertBox = Element<System.Windows.Controls.CheckBox>("AutoInsert");
                void ChangePreferences(bool autoInsert, int days, string notes)
                { autoInsertBox.IsChecked = autoInsert; FieldNamed("Meeting retention days").Text = days.ToString(); NotesOption(notes).IsChecked = true; }
                bool Holds(bool autoInsert, int days, MeetingNotesStyle notes, int number) =>
                    new[] { main.SharedSettings, Settings.Load() }.All(each => each.AutoInsert == autoInsert && each.MeetingRetentionDays == days && each.MeetingNotesStyle == notes
                        && each.LocalRewriteEnginePath == StandInEngine(number)) && Settings.Differences(main.SharedSettings, Settings.Load()).Count == 0;
                bool ResultWaiting() => Directory.EnumerateFiles(Settings.Root, "setup-result-*.json").Any();
                // (1) Saved while the setup runs; its result comes afterwards.
                main.ShowSettings(MainWindow.SpeechRecognitionTitle); await Task.Delay(100);
                PressInWindow("Set up Local polish");
                await WaitAsync(() => main.Workspace.OperationActive, 5);
                main.ShowSettings(PreferenceSections.MeetingDefaults); await Task.Delay(100);
                ChangePreferences(!beforeSetups.AutoInsert, 7, "API"); SavePreferencesInWindow(); await Task.Delay(100);
                release.SetResult();
                await WaitAsync(() => !main.Workspace.OperationActive, 5); await Task.Delay(100);
                var saveDuringSetup = Holds(!beforeSetups.AutoInsert, 7, MeetingNotesStyle.Api, 1) && main.UnsavedPreferenceSections.Count == 0;
                // (2) The result is written and waits to be stored on the window's thread while a save runs there.
                release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); resultFirst = true;
                main.ShowSettings(MainWindow.SpeechRecognitionTitle); await Task.Delay(100);
                PressInWindow("Set up Local polish");
                await WaitAsync(() => main.Workspace.OperationActive && ResultWaiting(), 5);
                main.ShowSettings(PreferenceSections.MeetingDefaults); await Task.Delay(100);
                ChangePreferences(beforeSetups.AutoInsert, 9, "Rules on this PC");
                release.SetResult(); SavePreferencesInWindow();
                await WaitAsync(() => !main.Workspace.OperationActive, 5); await Task.Delay(100);
                var saveDuringResult = Holds(beforeSetups.AutoInsert, 9, MeetingNotesStyle.Extractive, 2) && main.UnsavedPreferenceSections.Count == 0;
                var resultLeft = ResultWaiting();
                main.Workspace.RunSetup = SpeechSetup.RunAsync;
                main.SharedSettings.SaveAs(beforeSetups); main.Workspace.RefreshSpeechEngine(); await Task.Delay(100);
                PressLabelled(preferenceActions, "Discard"); main.CloseSettings(); await Task.Delay(100);
                Check(saveDuringSetup && saveDuringResult && !resultLeft && Settings.Differences(main.SharedSettings, Settings.Load()).Count == 0,
                    "a setup run by the app writes no settings itself: preferences saved while it runs, and a save while its result waits to be stored, keep the saved paste option, retention and notes style and the installed paths in the shared settings, the file and a fresh load; the result file is removed");
            }
            // Settings → Models with stand-ins for the setup script and empty stand-in model files in the isolated data folder; nothing is downloaded
            // and nothing outside the data folder is written or removed.
            {
                var workspace = main.Workspace;
                var original = Settings.Load();
                ListedModel Listed(string key) => ModelList.Find(key);
                string Touch(string path) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, ""); return path; }
                (string Key, string State, string RunsOn, bool InstallShown, bool RemoveShown) RowOf(string key) => workspace.ModelRowsShown.Single(row => row.Key == key);
                void PressModel(string name) => Descendants(main).OfType<System.Windows.Controls.Button>().First(button => System.Windows.Automation.AutomationProperties.GetName(button) == name)
                    .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Border? ModelQuestion() => Descendants(main).OfType<Border>().FirstOrDefault(border => System.Windows.Automation.AutomationProperties.GetName(border) == ConfirmationDialog.AutomationName);
                void AnswerQuestion(string label) { if (ModelQuestion() is { } open) Descendants(open).OfType<System.Windows.Controls.Button>().Single(button => button.Content as string == label).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); }
                // Nothing installed: speech paths that name no file, and no language model in the data folder.
                var nothing = original.Snapshot();
                nothing.EnginePath = Path.Combine(Settings.Root, "missing", "whisper-cli.exe"); nothing.ModelPath = Path.Combine(Settings.Root, "missing", "ggml-base.bin");
                nothing.MeetingModelPath = ""; nothing.VadModelPath = Path.Combine(Settings.Root, "missing", "ggml-silero-v6.2.0.bin");
                // Saved here directly, as a setup script's result would be mirrored, so the speech fields are shown again from the stored values.
                void Store(Settings next) { main.SharedSettings.SaveAs(next); workspace.RefreshSpeechEngine(); }
                var modelsPage = (ScrollViewer)workspace.Models.Content;
                Store(nothing);
                // The install of the notes model cancelled further up stays a card here; dismissed, so the screenshot shows the list.
                workspace.ModelsNotices.Notices.Dismiss(NotesStatus.InstallFailedKey);
                main.ShowSettings(MainWindow.ModelsTitle); modelsPage.ScrollToTop(); await Task.Delay(300);
                Capture(main, Path.Combine(output, "models-nothing-installed.png"));
                var nothingRows = workspace.ModelRowsShown;
                var nvidia = SpeechSetup.HasNvidiaGpu;
                Check(nothingRows.Count == ModelCatalogue.Models.Count && main.UnsavedPreferenceSections.Count == 0 && nothingRows.All(row => row.State == "Not installed" && row.InstallShown && !row.RemoveShown)
                    && nothingRows.All(row => row.RunsOn == ModelList.RunsOn(main.SharedSettings, Listed(row.Key), nvidia))
                    && RowOf(ModelCatalogue.SpeechTurbo).RunsOn.Contains("as Apply under Speech recognition sets up") && RowOf(ModelCatalogue.PolishModel).RunsOn.StartsWith("Runs on: processor"),
                    $"with nothing installed, Models lists all {nothingRows.Count} models of the catalogue as not installed, each with Install and where it would run");
                // "Recommended for this PC": the real detection and the real setup script's -Recommend answer, nothing downloaded.
                await workspace.RefreshRecommendationAsync();
                var direct = await WorkspacePages.ScriptRecommendationAsync([]);
                var shownRecommendation = workspace.RecommendedShown;
                var expectedSpeech = nvidia ? new SpeechRecommendation("cuda12", ModelCatalogue.SpeechTurbo, ModelCatalogue.SpeechFinalPass, ModelCatalogue.VoiceDetection, false)
                    : new SpeechRecommendation("cpu", ModelCatalogue.SpeechBase, "", ModelCatalogue.VoiceDetection, false);
                Check(direct == expectedSpeech && shownRecommendation.Recommendation?.Speech == direct
                    && shownRecommendation.Recommendation!.Transcription.Select(model => model.Key).SequenceEqual(new[] { direct.Model, direct.MeetingModel, direct.VoiceDetection }.Where(key => key.Length > 0))
                    && shownRecommendation.Facts is { Nvidia: var detectedNvidia, Memory: > 0, LogicalProcessors: > 0 } && detectedNvidia == nvidia && shownRecommendation.FactsText.Contains("Processor: "),
                    $"the card recommends exactly what setup-engine.ps1 with Automatic installs on this PC ({direct}), from facts read on this PC ({shownRecommendation.FactsText.Replace('\n', ' ')})");
                long Bytes(params string[] keys) => keys.Sum(key => ModelCatalogue.Model(key).Bytes);
                var engineBytes = ModelCatalogue.Runtime("whisper-" + direct!.Backend).Bytes;
                var transcriptionBytes = engineBytes + Bytes(new[] { direct.Model, direct.MeetingModel, direct.VoiceDetection }.Where(key => key.Length > 0).ToArray());
                // Below 8 GB of memory no local processing model is recommended (ModelList.LocalProcessingMemory), as on a small test VM.
                var localRecommended = shownRecommendation.Facts is not { Memory: > 0 and < ModelList.LocalProcessingMemory };
                var localBytes = localRecommended ? ModelList.DownloadBytes(Listed(ModelCatalogue.NotesModel), nvidia) : 0;
                Check(shownRecommendation.All == ($"Install recommended ({ModelList.Size(transcriptionBytes + localBytes)})", true)
                    && shownRecommendation.Transcription == ($"Install transcription models ({ModelList.Size(transcriptionBytes)})", true)
                    && shownRecommendation.Local == (localRecommended ? ($"Install local processing models ({ModelList.Size(localBytes)})", true) : ("No local processing model recommended", false)),
                    $"with nothing installed, Install recommended, Install transcription models and Install local processing models are offered with their sizes ({shownRecommendation.All.Label}; {shownRecommendation.Transcription.Label}; {shownRecommendation.Local.Label})");
                Capture(main, Path.Combine(output, "models-recommended-gpu.png"));
                Check(workspace.ModelCards.Where(card => card.Card == "Transcription models").Select(card => card.Key).SequenceEqual([ModelCatalogue.SpeechTurbo, ModelCatalogue.SpeechMedium, ModelCatalogue.SpeechBase, ModelCatalogue.SpeechFinalPass, ModelCatalogue.VoiceDetection])
                    && workspace.ModelCards.Where(card => card.Card == "Local processing models").Select(card => card.Key).SequenceEqual([ModelCatalogue.PolishModel, ModelCatalogue.NotesModel]),
                    "the model list stands in two cards: transcription models (speech, final pass, voice detection) and local processing models (Local polish, meeting notes)");
                // Partly installed: the recommended transcription files and the engine build's marker, not the notes model.
                foreach (var key in new[] { direct.Model, direct.MeetingModel, direct.VoiceDetection }.Where(key => key.Length > 0)) Touch(ModelList.OwnFile(Listed(key)));
                var directEngineMarker = Path.Combine(Settings.Root, "runtime", direct.Backend, ".archive-sha256");
                var directEngineFile = Path.Combine(Path.GetDirectoryName(directEngineMarker)!, "stand-in.dll");
                // The engine build's marker as setup-engine.ps1 writes it: the archive's hash and the file it unpacked, here an empty stand-in.
                void MarkEngineInPlace() { Touch(directEngineFile); File.WriteAllText(directEngineMarker, ModelCatalogue.Runtime("whisper-" + direct.Backend).Sha256 + "\n0 stand-in.dll\n"); }
                MarkEngineInPlace();
                await workspace.RefreshRecommendationAsync();
                var partly = workspace.RecommendedShown;
                Touch(original.MeetingNotesEnginePath); Touch(original.MeetingNotesModelPath);
                Store(nothing); await Task.Delay(100);
                var complete = workspace.RecommendedShown;
                Check(partly.Transcription == ("Transcription models installed", false) && partly.Local == ($"Install local processing models ({ModelList.Size(localBytes)})", true)
                    && partly.All == ($"Install recommended ({ModelList.Size(localBytes)})", true)
                    && complete.All == ("Recommended models installed", false) && complete.Transcription == ("Transcription models installed", false) && complete.Local == ("Local processing model installed", false),
                    "partly installed, only the missing group and its size are offered; with everything installed, all three say so and are disabled");
                // Install recommended with stand-ins: the transcription group through Apply with Automatic, then the notes model, one after the other.
                foreach (var key in new[] { direct.Model, direct.MeetingModel, direct.VoiceDetection }.Where(key => key.Length > 0)) File.Delete(ModelList.OwnFile(Listed(key)));
                File.Delete(directEngineMarker); File.Delete(original.MeetingNotesEnginePath); File.Delete(original.MeetingNotesModelPath);
                await workspace.RefreshRecommendationAsync();
                // Notes by rules and Local polish on its own model, as after a first start, so the install ends with its offers.
                var (notesStyleBefore, localPolishBefore) = (main.SharedSettings.MeetingNotesStyle, main.SharedSettings.LocalPolishModel);
                var firstStart = main.SharedSettings.Snapshot(); firstStart.MeetingNotesStyle = MeetingNotesStyle.Extractive; firstStart.LocalPolishModel = LocalPolishModel.PolishModel;
                Store(firstStart); PressLabelled(preferenceActions, "Discard"); await Task.Delay(100);
                var order = new List<string>();
                var releaseTranscription = new TaskCompletionSource();
                workspace.RunSetup = async (script, arguments, token, progress) =>
                {
                    if (script == "setup-rewrite.ps1")
                    {
                        order.Add(script + " " + string.Join(" ", arguments.Take(2))); progress?.Report("Local model download: 50%");
                        // The CUDA build of llama.cpp, as the setup installs it on a PC with an NVIDIA GPU.
                        Touch(original.MeetingNotesEnginePath); Touch(original.MeetingNotesModelPath);
                        if (nvidia) Touch(Path.Combine(Path.GetDirectoryName(original.MeetingNotesEnginePath)!, "ggml-cuda.dll"));
                        return null;
                    }
                    order.Add(script + " " + string.Join(" ", arguments.Take(4)));
                    progress?.Report("Downloading " + ModelCatalogue.Model(direct.Model).File + "...");
                    await releaseTranscription.Task.WaitAsync(token);
                    foreach (var key in new[] { direct.Model, direct.MeetingModel, direct.VoiceDetection }.Where(key => key.Length > 0)) Touch(ModelList.OwnFile(Listed(key)));
                    MarkEngineInPlace();
                    return null;
                };
                // The missing speech paths stored above leave an unseen error under Speech recognition; the offers, notes, must not change its pointer.
                var pointerBeforeInstall = main.StatusPointerShown;
                PressInWindow($"Install recommended ({ModelList.Size(transcriptionBytes + localBytes)})");
                // The verification's speech paths were entered by hand, so the press first asks before Automatic replaces them.
                await Task.Delay(300);
                var switchQuestion = ModelQuestion() is { } askedSwitch ? Descendants(askedSwitch).OfType<TextBlock>().Select(text => text.Text).ToList() : [];
                var startedBeforeAnswer = order.Count;
                AnswerQuestion("Switch and install");
                await WaitAsync(() => workspace.RecommendedShown.Progress is not null, 5); await Task.Delay(300);
                modelsPage.ScrollToTop(); await Task.Delay(200);
                Capture(main, Path.Combine(output, "models-recommended-installing.png"));
                var during = workspace.RecommendedShown;
                releaseTranscription.SetResult();
                await WaitAsync(() => workspace.RecommendedShown.All.Label == "Recommended models installed", 10);
                var after = workspace.RecommendedShown;
                workspace.RunSetup = SpeechSetup.RunAsync;
                Check(switchQuestion.FirstOrDefault() == "Switch speech recognition to Automatic?" && switchQuestion.Skip(1).FirstOrDefault()?.Contains("the engine and model paths entered by hand") == true && startedBeforeAnswer == 0
                    && order.Count == 2 && order[0] == "setup-engine.ps1 -Backend auto -Model auto" && order[1] == "setup-rewrite.ps1 -Part notes"
                    && during.All == ("Cancel installing", true) && !during.Transcription.Enabled && !during.Local.Enabled
                    && during.Progress!.StartsWith("Installing the recommended models, 1 of 2, transcription · Setting up speech recognition · Downloading")
                    && after.All == ("Recommended models installed", false) && after.Progress is null && Settings.Differences(main.SharedSettings, Settings.Load()).Count == 0,
                    $"with speech paths entered by hand, Install recommended asks in the window, naming what changes, before anything starts; then it runs the transcription group (Apply with Automatic) and the notes model, one at a time with the step named on one bar and Cancel in its place, and ends installed ({string.Join(" | ", switchQuestion)}; {string.Join(" → ", order)}; {during.Progress})");
                // Installed, the meeting notes model is offered for notes, which are still rule-based, and on a PC with an NVIDIA GPU for Local
                // polish, with what that costs. Each offer chooses the model below as an unsaved change; Save preferences stores it.
                const string ForNotes = "notes-model-for-notes", ForPolish = "notes-model-for-polish";
                var offers = (Notes: workspace.ModelsNotices.Notices.Find(ForNotes), Polish: workspace.ModelsNotices.Notices.Find(ForPolish), Status: Element<TextBlock>("Status").Text,
                    Front: workspace.ModelsNotices.Shown.FirstOrDefault()?.Key, Pointer: main.StatusPointerShown);
                modelsPage.ScrollToTop(); await Task.Delay(300);
                Capture(main, Path.Combine(output, "models-notes-model-offers.png"));
                if (workspace.ModelsNotices.Toggle is { } spreadOffers) { spreadOffers.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); await Task.Delay(300); }
                Capture(main, Path.Combine(output, "models-notes-model-offers-spread.png"));
                Check(offers.Notes is { Kind: NoticeKind.Note, Title: "Write meeting notes with the new model?", Action.Label: "Use it for meeting notes" } && offers.Notes.Text.StartsWith("Notes are still built by rules, so the Notes tab has no Write notes button.")
                    && offers.Front == ForNotes && offers.Pointer == pointerBeforeInstall
                    && (nvidia ? offers.Polish is { Kind: NoticeKind.Note, Action.Label: "Use it for Local polish" } && offers.Polish.Text.Contains("4.8 to 5.0 s") && offers.Polish.Text.Contains("about 3.1 GB of GPU memory")
                        && offers.Status == "The recommended models are installed. Models offers to use the meeting notes model for meeting notes and Local polish."
                        : offers.Polish is null && offers.Status == "The recommended models are installed. Models offers to use the meeting notes model for meeting notes."),
                    $"once installed, Models offers the meeting notes model for the notes, still rule-based, and {(nvidia ? "for Local polish with its first and warm times and its 3.1 GB of GPU memory" : "not for Local polish without an NVIDIA GPU")}; the status line says so, and the offers, notes, leave its pointer as it was ({offers.Status}; front {offers.Front}; pointer {offers.Pointer ?? "none"}, before {pointerBeforeInstall ?? "none"})");
                void PressOffer(string label) => Descendants(main).OfType<System.Windows.Documents.Hyperlink>().Single(link => System.Windows.Automation.AutomationProperties.GetName(link) == label)
                    .RaiseEvent(new RoutedEventArgs(System.Windows.Documents.Hyperlink.ClickEvent));
                PressOffer("Use it for meeting notes"); await Task.Delay(150);
                var notesChosen = (Unsaved: main.UnsavedPreferenceSections.ToList(), Shown: Descendants(main).OfType<System.Windows.Controls.RadioButton>().Single(option => System.Windows.Automation.AutomationProperties.GetName(option) == "Meeting notes: Local model").IsChecked == true,
                    Stored: Settings.Load().MeetingNotesStyle, Ended: workspace.ModelsNotices.Notices.Find(ForNotes) is null, Status: Element<TextBlock>("Status").Text);
                var polishOfferBox = Descendants(main).OfType<System.Windows.Controls.ComboBox>().Single(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Local polish model");
                if (nvidia) { PressOffer("Use it for Local polish"); await Task.Delay(150); }
                var polishChosen = (Shown: (string)((ComboBoxItem)polishOfferBox.SelectedItem).Tag, Stored: Settings.Load().LocalPolishModel, Ended: workspace.ModelsNotices.Notices.Find(ForPolish) is null);
                polishOfferBox.BringIntoView(new Rect(0, -120, polishOfferBox.ActualWidth, polishOfferBox.ActualHeight + 520)); await Task.Delay(300);
                Capture(main, Path.Combine(output, "models-notes-model-chosen.png"));
                Check(notesChosen.Unsaved.SequenceEqual([PreferenceSections.Models]) && notesChosen.Shown && notesChosen.Stored == MeetingNotesStyle.Extractive && notesChosen.Ended
                    && notesChosen.Status == "Meeting notes: the meeting notes model is chosen below. Save preferences stores it."
                    && (nvidia ? polishChosen == (nameof(LocalPolishModel.MeetingNotesModel), LocalPolishModel.PolishModel, true) : polishChosen.Shown == nameof(LocalPolishModel.PolishModel)),
                    "each offer chooses the meeting notes model below without storing it: Models shows unsaved changes, the stored choices stay until Save preferences, and the offer ends");
                SavePreferencesInWindow(); await Task.Delay(150);
                var offersSaved = (Notes: Settings.Load().MeetingNotesStyle, Polish: Settings.Load().LocalPolishModel, main.UnsavedPreferenceSections.Count, Cards: workspace.ModelsNotices.Notices.Visible.Count(notice => notice.Key is ForNotes or ForPolish));
                Check(offersSaved == (MeetingNotesStyle.LocalModel, nvidia ? LocalPolishModel.MeetingNotesModel : LocalPolishModel.PolishModel, 0, 0),
                    "Save preferences stores the offered choices like any other, and the offers stay away");
                var restored = main.SharedSettings.Snapshot(); restored.MeetingNotesStyle = notesStyleBefore; restored.LocalPolishModel = localPolishBefore;
                Store(restored); PressLabelled(preferenceActions, "Discard"); await Task.Delay(100);
                File.Delete(directEngineMarker);
                // A PC without an NVIDIA GPU, with a stand-in for the detection: the script's own answer for the processor build.
                workspace.DetectPc = async () => (await PcDetection.DetectAsync()) with { Graphics = "Stand-in graphics without NVIDIA", Nvidia = false, GpuTotal = null, GpuFree = null };
                workspace.RecommendSpeech = () => WorkspacePages.ScriptRecommendationAsync(["-Backend", "cpu"]);
                File.Delete(original.MeetingNotesEnginePath); File.Delete(original.MeetingNotesModelPath);
                await workspace.RefreshRecommendationAsync(); modelsPage.ScrollToTop(); await Task.Delay(300);
                Capture(main, Path.Combine(output, "models-recommended-no-gpu.png"));
                var noGpu = workspace.RecommendedShown;
                workspace.DetectPc = PcDetection.DetectAsync; workspace.RecommendSpeech = () => WorkspacePages.ScriptRecommendationAsync([]);
                await workspace.RefreshRecommendationAsync();
                Check(noGpu.Recommendation?.Speech is { Backend: "cpu", Model: "base", MeetingModel: "" } && noGpu.FactsText.Contains("no NVIDIA GPU, so the processor builds are used")
                    && noGpu.LocalText.Contains("Without an NVIDIA GPU it runs on the processor"),
                    $"without an NVIDIA GPU the card recommends the processor build with base and no final-pass model, as the script decides, and says the meeting notes model runs on the processor ({noGpu.LocalText})");
                foreach (var model in ModelList.All.Where(model => model.Use is ModelUse.Speech or ModelUse.VoiceDetection)) File.Delete(ModelList.OwnFile(model));
                // Everything installed: stand-in files for every model and both llama.cpp builds, and the speech settings pointing at them.
                foreach (var model in ModelList.All.Where(model => model.Use is ModelUse.Speech or ModelUse.VoiceDetection)) Touch(ModelList.OwnFile(model));
                Touch(original.LocalRewriteEnginePath); Touch(original.LocalRewriteModelPath);
                Touch(original.MeetingNotesEnginePath); Touch(original.MeetingNotesModelPath); Touch(Path.Combine(Path.GetDirectoryName(original.MeetingNotesEnginePath)!, "ggml-cuda.dll"));
                // The verified engine build's marker, so the recommendation counts the engine as in place too.
                MarkEngineInPlace();
                await workspace.RefreshRecommendationAsync();
                var everything = original.Snapshot();
                everything.ModelPath = ModelList.OwnFile(Listed(ModelCatalogue.SpeechTurbo)); everything.MeetingModelPath = ModelList.OwnFile(Listed(ModelCatalogue.SpeechFinalPass));
                everything.VadModelPath = ModelList.OwnFile(Listed(ModelCatalogue.VoiceDetection));
                Store(everything); modelsPage.ScrollToTop(); await Task.Delay(300);
                Capture(main, Path.Combine(output, "models-everything-installed.png"));
                var everythingRows = workspace.ModelRowsShown;
                Check(workspace.RecommendedShown.All == ("Recommended models installed", false) && everythingRows.All(row => row.State.StartsWith("Installed.") && !row.InstallShown && row.RemoveShown && row.RunsOn == ModelList.RunsOn(main.SharedSettings, Listed(row.Key), nvidia))
                    && RowOf(ModelCatalogue.SpeechTurbo).State == "Installed. Dictation uses it." && RowOf(ModelCatalogue.SpeechFinalPass).State == "Installed. The final pass of meetings and files uses it."
                    && RowOf(ModelCatalogue.SpeechMedium).State == "Installed. Nothing uses it now." && RowOf(ModelCatalogue.NotesModel).RunsOn.StartsWith("Runs on: GPU, as many layers as fit")
                    && RowOf(ModelCatalogue.SpeechTurbo).RunsOn.StartsWith(SpeechSetup.Processor(everything.EnginePath) == "GPU" ? "Runs on: GPU (the CUDA build" : "Runs on: processor"),
                    "with everything installed, each model says it is installed, what uses it and where it runs, from the engine build and the layers configured, and offers Remove");
                // Install: the shared bar while it runs, Cancel installing in its place, then installed.
                File.Delete(ModelList.OwnFile(Listed(ModelCatalogue.SpeechMedium)));
                var releaseInstall = new TaskCompletionSource();
                var setupArguments = new List<string>();
                workspace.RunSetup = async (script, arguments, token, progress) =>
                {
                    setupArguments.Add(script + " " + string.Join(" ", arguments.TakeWhile(argument => argument != "-ResultFile")));
                    progress?.Report("Downloading ggml-medium.bin...");
                    await releaseInstall.Task.WaitAsync(token);
                    Touch(ModelList.OwnFile(Listed(ModelCatalogue.SpeechMedium))); progress?.Report("Whisper medium is downloaded and verified.");
                    return null;
                };
                Store(everything); await Task.Delay(150);
                var typedEngineField = Descendants(main).OfType<System.Windows.Controls.TextBox>().Single(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Speech engine path");
                var typedEngine = Path.Combine(Settings.Root, "typed", "whisper-cli.exe"); typedEngineField.Text = typedEngine;
                PressModel("Install Whisper medium");
                await WaitAsync(() => workspace.ModelProgress(ModelCatalogue.SpeechMedium).Shown, 5); await Task.Delay(300);
                var mediumProgress = workspace.ModelProgress(ModelCatalogue.SpeechMedium);
                mediumProgress.BringIntoView(new Rect(0, -160, mediumProgress.ActualWidth, mediumProgress.ActualHeight + 320)); await Task.Delay(300);
                Capture(main, Path.Combine(output, "models-install-running.png"));
                var running = (Row: RowOf(ModelCatalogue.SpeechMedium), Text: mediumProgress.Text,
                    Cancel: Descendants(main).OfType<System.Windows.Controls.Button>().Any(button => button.Content as string == "Cancel installing" && System.Windows.Automation.AutomationProperties.GetName(button) == "Cancel installing Whisper medium" && button.IsEnabled),
                    OthersLocked: !Descendants(main).OfType<System.Windows.Controls.Button>().Single(button => System.Windows.Automation.AutomationProperties.GetName(button) == "Remove Whisper base").IsEnabled);
                // One operation at a time: while the stand-in install is held, every other install, removal and Apply is pressed; none starts and
                // none cancels the one that runs.
                void Click(System.Windows.Controls.Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                var others = Descendants(main).OfType<System.Windows.Controls.Button>().Where(button => System.Windows.Automation.AutomationProperties.GetName(button) is { } name
                    && (name.StartsWith("Install ") && name != "Install Whisper medium" || name.StartsWith("Remove ") || name.StartsWith("Install recommended") || name.StartsWith("Install transcription")
                        || name.StartsWith("Install local processing")) || button.Content as string is "Apply" or "Set up Local polish" or "Run check").ToList();
                var othersDisabled = others.All(button => !button.IsEnabled);
                foreach (var button in others) Click(button);
                await Task.Delay(300);
                var gate = (Calls: setupArguments.Count, NotesInstalls: setupArguments.Count(call => call.StartsWith("setup-rewrite.ps1 -Part notes")), StillRunning: workspace.ModelProgress(ModelCatalogue.SpeechMedium).Shown,
                    Pressed: others.Count, NotesRefused: workspace.ModelsNotices.Notices.Find("notes-install-refused")?.Text, Question: ModelQuestion() is not null);
                releaseInstall.SetResult();
                await WaitAsync(() => !workspace.ModelProgress(ModelCatalogue.SpeechMedium).Shown, 5); await Task.Delay(150);
                workspace.ModelsNotices.Notices.Clear("notes-install-refused"); workspace.ModelsNotices.Notices.Clear("model-remove-refused");
                Check(gate is { Calls: 1, NotesInstalls: 0, StillRunning: true, Question: false } && gate.Pressed >= 12 && othersDisabled && gate.NotesRefused?.StartsWith("A setup or a check runs first") == true
                    && setupArguments.SequenceEqual(["setup-engine.ps1 -Download medium"]),
                    $"while one install runs, every other Install, Remove, Install recommended, Apply, Set up Local polish and Run check waits disabled; pressed anyway, none starts and none cancels the one that runs ({gate.Pressed} pressed)");
                var typedKept = typedEngineField.Text == typedEngine && main.UnsavedPreferenceSections.Contains(PreferenceSections.SpeechRecognition);
                PressLabelled(preferenceActions, "Discard"); await Task.Delay(100);
                Check(setupArguments.SequenceEqual(["setup-engine.ps1 -Download medium"]) && running.Row.State == "Installing" && running.Text.StartsWith("Installing Whisper medium · Downloading ggml-medium.bin")
                    && running.Cancel && running.OthersLocked && RowOf(ModelCatalogue.SpeechMedium) is { State: "Installed. Nothing uses it now.", InstallShown: false, RemoveShown: true }
                    && Settings.Differences(main.SharedSettings, Settings.Load()).Count == 0 && typedKept && typedEngineField.Text == main.SharedSettings.EnginePath,
                    $"Install runs the setup script for that one model only, shows its step on the shared bar with Cancel installing in place of Install and the other actions locked, and ends with the model installed and no setting changed; an engine path typed and not saved stays in its field and unsaved until Discard ({running.Text})");
                // Cancel: the setup ends, its partial download goes, the model stays not installed.
                var basePartial = ModelList.OwnFile(Listed(ModelCatalogue.SpeechBase)) + ".partial";
                File.Delete(ModelList.OwnFile(Listed(ModelCatalogue.SpeechBase)));
                workspace.RunSetup = async (_, _, token, progress) => { progress?.Report("Downloading ggml-base.bin..."); Touch(basePartial); await Task.Delay(Timeout.Infinite, token); return null; };
                Store(everything); await Task.Delay(150);
                PressModel("Install Whisper base");
                await WaitAsync(() => workspace.ModelProgress(ModelCatalogue.SpeechBase).Shown && File.Exists(basePartial), 5);
                PressModel("Cancel installing Whisper base");
                await WaitAsync(() => !workspace.ModelProgress(ModelCatalogue.SpeechBase).Shown, 5); await Task.Delay(150);
                Check(!File.Exists(basePartial) && RowOf(ModelCatalogue.SpeechBase) is { State: "Not installed", InstallShown: true, RemoveShown: false }
                    && Element<TextBlock>("Status").Text == "Installing was cancelled. The partial download was removed; files already verified stay.",
                    "Cancel installing stops the setup, removes its partial download and leaves the model not installed");
                // Cancelling Apply removes the partial downloads of the engine build and of a speech model it was fetching.
                var applyPartials = new[] { ModelList.OwnFile(Listed(ModelCatalogue.SpeechFinalPass)) + ".partial", Path.Combine(Settings.Root, "downloads", ModelCatalogue.Runtime("whisper-cuda12").File + ".partial") };
                workspace.RunSetup = async (_, _, token, progress) => { progress?.Report("Downloading ggml-large-v3.bin..."); foreach (var partial in applyPartials) Touch(partial); await Task.Delay(Timeout.Infinite, token); return null; };
                main.ShowSettings(MainWindow.SpeechRecognitionTitle); await Task.Delay(150);
                PressInWindow("Apply");
                await WaitAsync(() => workspace.OperationActive && applyPartials.All(File.Exists), 5);
                await workspace.StopOperationsAsync(); await Task.Delay(150);
                var applyCancelled = Element<TextBlock>("Status").Text;
                main.ShowSettings(MainWindow.ModelsTitle); await Task.Delay(150);
                Check(applyPartials.All(partial => !File.Exists(partial)) && applyCancelled == "Setup cancelled. The partial download was removed; files already verified stay.",
                    $"cancelling Apply removes the partial downloads of the engine build and of the speech model it was fetching ({applyCancelled})");
                // Remove asks first: Cancel keeps the file, Remove deletes it.
                var mediumFile = ModelList.OwnFile(Listed(ModelCatalogue.SpeechMedium));
                PressModel("Remove Whisper medium"); await Task.Delay(200);
                var removeQuestion = ModelQuestion() is { } asked ? Descendants(asked).OfType<TextBlock>().Select(text => text.Text).ToList() : [];
                AnswerQuestion("Cancel"); await Task.Delay(150);
                var keptByCancel = File.Exists(mediumFile);
                PressModel("Remove Whisper medium"); await Task.Delay(200);
                AnswerQuestion("Remove"); await Task.Delay(300);
                Check(removeQuestion.SequenceEqual(["Remove Whisper medium?", "Deletes the model file (0 MB) from this PC. Install downloads it again."]) && keptByCancel && !File.Exists(mediumFile)
                    && RowOf(ModelCatalogue.SpeechMedium) is { State: "Not installed", InstallShown: true, RemoveShown: false } && Element<TextBlock>("Status").Text == "Whisper medium removed; 0 MB freed.",
                    $"Remove asks in the window; Cancel keeps the model and Remove deletes its file ({string.Join(" | ", removeQuestion)})");
                // Refusals: the speech model dictation uses, and any model while a setup runs, each with the reason; nothing is asked or deleted.
                var turboFile = ModelList.OwnFile(Listed(ModelCatalogue.SpeechTurbo));
                PressModel("Remove Whisper large-v3-turbo (8-bit)"); await Task.Delay(150);
                var activeRefused = workspace.ModelsNotices.Notices.Find("model-remove-refused");
                var askedForActive = ModelQuestion() is not null;
                Touch(ModelList.OwnFile(Listed(ModelCatalogue.SpeechBase)));
                var releaseBusy = new TaskCompletionSource();
                workspace.RunSetup = async (_, _, token, _) => { await releaseBusy.Task.WaitAsync(token); return null; };
                PressModel("Install Whisper medium");
                await WaitAsync(() => workspace.ModelProgress(ModelCatalogue.SpeechMedium).Shown, 5);
                PressModel("Remove Whisper base"); await Task.Delay(150);
                var busyRefused = workspace.ModelsNotices.Notices.Find("model-remove-refused");
                releaseBusy.SetResult();
                await WaitAsync(() => !workspace.ModelProgress(ModelCatalogue.SpeechMedium).Shown, 5);
                Check(activeRefused is { Kind: NoticeKind.Warning, Title: "Whisper large-v3-turbo (8-bit) was not removed", Text: "Dictation uses it." } && activeRefused.Detail!.EndsWith("press Apply first.")
                    && !askedForActive && File.Exists(turboFile)
                    && busyRefused is { Text: "A setup or a check is running." } && File.Exists(ModelList.OwnFile(Listed(ModelCatalogue.SpeechBase))),
                    $"Remove refuses the speech model dictation uses and any model while a setup runs, with the reason on a card and without asking ({activeRefused?.Text}; {busyRefused?.Detail ?? busyRefused?.Text})");
                workspace.RunSetup = SpeechSetup.RunAsync;
                // Remove of a language model takes its llama.cpp runtime along when nothing else runs from it: the question names both sizes
                // and both go; the Local polish model's runtime stays. A stand-in runtime of 3 MB in the isolated data folder.
                var notesName = ModelCatalogue.Model(ModelCatalogue.NotesModel).Name;
                var notesRuntime = ModelList.RuntimeFolder(Listed(ModelCatalogue.NotesModel))!;
                Touch(original.MeetingNotesModelPath);
                using (var standIn = File.Create(Path.Combine(notesRuntime, "ggml-cuda.dll"))) standIn.SetLength(3_000_000);
                var removable = everything.Snapshot(); removable.MeetingNotesStyle = MeetingNotesStyle.Extractive; removable.OutputStyle = OutputStyle.Clean; removable.Profiles = [];
                Store(removable); await Task.Delay(150);
                PressModel("Remove " + notesName); await Task.Delay(200);
                var notesQuestion = ModelQuestion() is { } askedNotes ? Descendants(askedNotes).OfType<TextBlock>().Select(text => text.Text).ToList() : [];
                Capture(main, Path.Combine(output, "models-remove-with-runtime.png"));
                AnswerQuestion("Remove"); await WaitAsync(() => !Directory.Exists(notesRuntime), 5); await Task.Delay(200);
                Check(notesQuestion.SequenceEqual([$"Remove {notesName}?", "Deletes the model file (0 MB) and its llama.cpp runtime (3 MB) from this PC. Install downloads both again."])
                    && !File.Exists(original.MeetingNotesModelPath) && !Directory.Exists(notesRuntime) && File.Exists(original.LocalRewriteEnginePath)
                    && RowOf(ModelCatalogue.NotesModel) is { State: "Not installed", InstallShown: true, RemoveShown: false } && Element<TextBlock>("Status").Text == $"{notesName} removed; 3 MB freed."
                    && workspace.ModelsNotices.Notices.Find("model-remove-failed") is null,
                    $"Remove of the meeting notes model asks with the sizes of the model and of its llama.cpp runtime, deletes both and leaves the Local polish model's runtime ({string.Join(" | ", notesQuestion)})");
                // The stand-in runtime returns for the steps below.
                Touch(original.MeetingNotesEnginePath); Touch(Path.Combine(notesRuntime, "ggml-cuda.dll"));
                // The model for Local polish: a preference of this section, used by the next dictation once saved; the meeting notes model
                // without its files offers its install next to the choice.
                File.Delete(original.MeetingNotesModelPath);
                Store(everything); await Task.Delay(150);
                ChooseIn("Local polish model", nameof(LocalPolishModel.MeetingNotesModel)); await Task.Delay(150);
                var choiceUnsaved = main.UnsavedPreferenceSections.ToList();
                var beforeSave = main.DictationSettings().LocalPolishModel;
                var notesInstallNextToChoice = Descendants(main).OfType<System.Windows.Controls.Button>().Any(button => button.IsVisible && button.Content as string == $"Install ({ModelList.Size(MeetingNotesModel.DownloadBytes)})"
                    && Descendants(main.Workspace.Models.Content).Contains(button) && button != workspace.ModelInstall(ModelCatalogue.NotesModel));
                var polishChoiceBox = Descendants(main).OfType<System.Windows.Controls.ComboBox>().Single(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Local polish model");
                polishChoiceBox.BringIntoView(new Rect(0, -260, polishChoiceBox.ActualWidth, polishChoiceBox.ActualHeight + 400)); await Task.Delay(300);
                Capture(main, Path.Combine(output, "models-polish-choice-missing.png"));
                SavePreferencesInWindow(); await Task.Delay(150);
                var afterSave = (Stored: Settings.Load().LocalPolishModel, Next: main.DictationSettings().LocalPolishModel, main.UnsavedPreferenceSections.Count);
                Check(choiceUnsaved.SequenceEqual([PreferenceSections.Models]) && beforeSave == LocalPolishModel.PolishModel && notesInstallNextToChoice
                    && afterSave == (LocalPolishModel.MeetingNotesModel, LocalPolishModel.MeetingNotesModel, 0),
                    "choosing the meeting notes model for Local polish is an unsaved change of Models that offers the missing model's install next to it; once saved, the next dictation's snapshot uses it");
                ChooseIn("Local polish model", nameof(LocalPolishModel.PolishModel)); SavePreferencesInWindow(); await Task.Delay(100);
                // The Local model notes style without its model offers the install there too.
                var localOption = Descendants(main).OfType<System.Windows.Controls.RadioButton>().Single(option => System.Windows.Automation.AutomationProperties.GetName(option) == "Meeting notes: Local model");
                localOption.IsChecked = true; await Task.Delay(150);
                var notesChoiceInstall = windowPanel.NotesChoiceInstall.Button is { IsVisible: true } offeredButton && offeredButton.Content as string == $"Install the meeting notes model ({SpeechRuntime.Gigabytes(MeetingNotesModel.DownloadBytes)} GB)";
                PressLabelled(preferenceActions, "Discard"); await Task.Delay(100);
                Check(notesChoiceInstall && !windowPanel.NotesChoiceInstall.Button.IsVisible, "the Local model notes style chosen without the meeting notes model says so and offers its install next to it");
                // Local polish as the text style with the meeting notes model chosen and saved for it and missing: 0.5.0's card names that model's
                // size and leads here, where it installs that model. A stand-in replaces the install, so nothing is downloaded.
                main.ShowSettings(MainWindow.ModelsTitle); await Task.Delay(100);
                ChooseIn("Local polish model", nameof(LocalPolishModel.MeetingNotesModel)); SavePreferencesInWindow(); await Task.Delay(100);
                main.ShowSettings(PreferenceSections.TextStyle); await Task.Delay(100);
                Element<System.Windows.Controls.RadioButton>("OutputLocal").IsChecked = true; await Task.Delay(150);
                var notesPolishCard = Element<NoticeStack>("OutputNotices").Notices.Find("local-polish-not-set-up");
                Capture(main, Path.Combine(output, "models-text-style-card.png"));
                var installsFromCard = 0;
                workspace.RunSetup = (script, arguments, _, _) =>
                {
                    if (script == "setup-rewrite.ps1" && arguments.Contains("notes")) installsFromCard++;
                    return Task.FromResult<string?>("Stand-in install stopped; nothing was installed.");
                };
                notesPolishCard?.Action?.Invoke(); await Task.Delay(300);
                var ledHere = main.SettingsSection == MainWindow.ModelsTitle;
                workspace.RunSetup = SpeechSetup.RunAsync;
                // The installed Local polish model chosen and not saved does not reach the next dictation, so the card stays.
                ChooseIn("Local polish model", nameof(LocalPolishModel.PolishModel)); await Task.Delay(150);
                var cardWithUnsavedChoice = Element<NoticeStack>("OutputNotices").Notices.Find("local-polish-not-set-up") is not null
                    && main.DictationSettings().LocalPolishModel == LocalPolishModel.MeetingNotesModel;
                PressLabelled(preferenceActions, "Discard"); await Task.Delay(100);
                var endedByDiscard = Element<NoticeStack>("OutputNotices").Notices.Find("local-polish-not-set-up") is null;
                ChooseIn("Local polish model", nameof(LocalPolishModel.PolishModel)); SavePreferencesInWindow(); await Task.Delay(100);
                Check(notesPolishCard is { Kind: NoticeKind.Warning, Title: "Local polish is not set up", Standing: true } && notesPolishCard.Action?.Label == LocalRewriter.SetupLabel(ModelCatalogue.Model(ModelCatalogue.NotesModel).Bytes)
                    && notesPolishCard.Action.Label == "Set up Local polish (2,740 MB)" && ledHere && installsFromCard == 1 && cardWithUnsavedChoice && endedByDiscard,
                    $"with the meeting notes model saved for Local polish and missing, the Local polish card names that model's size, opens Models and installs it there; choosing the installed Local polish model without saving keeps the card, as the next dictation still uses the stored choice; Discard of the text style ends it ({notesPolishCard?.Action?.Label})");
                // Back to the data folder's own state: the stand-ins go, the original settings return.
                foreach (var model in ModelList.All.Where(model => model.Use is ModelUse.Speech or ModelUse.VoiceDetection)) File.Delete(ModelList.OwnFile(model));
                foreach (var path in new[] { original.LocalRewriteEnginePath, original.LocalRewriteModelPath, original.MeetingNotesEnginePath, original.MeetingNotesModelPath, Path.Combine(Path.GetDirectoryName(original.MeetingNotesEnginePath)!, "ggml-cuda.dll"), directEngineMarker, directEngineFile })
                    File.Delete(path);
                main.SharedSettings.SaveAs(original); main.Workspace.RefreshSpeechEngine(); main.CloseSettings(); await Task.Delay(150);
            }
            // Local polish chosen without its model (the owner, 2026-11-17: "using local polish needs to be set up seperately from the local notes model,
            // so it falls back to clean instead"): a card on Dictate, pointed to, and a standing one under Text style offer the setup with its
            // size; pressed, it runs under Speech recognition with its bar. A stand-in replaces the script, so nothing is downloaded.
            var polishModelBefore = Settings.Load().LocalRewriteModelPath;
            if (LocalRewriter.PolishInstalled(Settings.Load()))
            {
                main.ShowSettings(MainWindow.SpeechRecognitionTitle); await Task.Delay(150);
                Descendants(main).OfType<System.Windows.Controls.TextBox>().Single(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Local polish model").Text = Path.Combine(output, "missing-polish.gguf");
                SavePreferencesInWindow(); await Task.Delay(100);
            }
            main.CloseSettings(); main.ShowPage("Dictate"); await Task.Delay(100);
            var styleBefore = Settings.Load().OutputStyle;
            Element<System.Windows.Controls.RadioButton>("OutputLocal").IsChecked = true; await Task.Delay(150);
            var polishCard = Element<NoticeStack>("DictateNotices").Notices.Find("local-polish-not-set-up");
            Capture(main, Path.Combine(output, "cards-local-polish.png"));
            main.ShowSettings("Text style"); await Task.Delay(150);
            var textStyleCard = Element<NoticeStack>("OutputNotices").Notices.Find("local-polish-not-set-up");
            Capture(main, Path.Combine(output, "settings-text-style-local-polish.png"));
            var releasePolishSetup = new TaskCompletionSource();
            main.Workspace.RunSetup = async (_, _, token, progress) =>
            {
                progress?.Report("Downloading Qwen3-4B-Q4_K_M.gguf..."); progress?.Report("Local model download: 12%");
                await releasePolishSetup.Task.WaitAsync(token); return "Stand-in setup stopped; nothing was installed.";
            };
            polishCard?.Action?.Invoke();
            await WaitAsync(() => Descendants(main).OfType<SetupProgressView>().Any(view => view.Shown && view.Share == .12), 5);
            var setupFromCard = main.SettingsSection == MainWindow.ModelsTitle && Descendants(main).OfType<SetupProgressView>().Any(view => view.Shown && view.Share == .12);
            releasePolishSetup.SetResult();
            await WaitAsync(() => !Descendants(main).OfType<SetupProgressView>().Any(view => view.Shown), 5);
            main.Workspace.RunSetup = SpeechSetup.RunAsync;
            // The stored style again, so closing Settings has nothing unsaved to ask about.
            Element<System.Windows.Controls.RadioButton>(styleBefore switch { OutputStyle.Exact => "OutputExact", OutputStyle.Concise => "OutputConcise", OutputStyle.LocalPolish => "OutputLocal", _ => "OutputClean" }).IsChecked = true;
            await Task.Delay(100); main.CloseSettings(); main.ShowPage("Dictate"); await Task.Delay(100);
            var polishCardsEnded = styleBefore == OutputStyle.LocalPolish || Element<NoticeStack>("DictateNotices").Notices.Find("local-polish-not-set-up") is null && Element<NoticeStack>("OutputNotices").Notices.Find("local-polish-not-set-up") is null;
            Check(polishCard is { Kind: NoticeKind.Warning, Standing: false, Title: "Local polish is not set up", Action.Label: "Set up Local polish (2,497 MB)" }
                && textStyleCard is { Standing: true, Action.Label: "Set up Local polish (2,497 MB)" } && setupFromCard && polishCardsEnded && main.Workspace.ProfilesNotices.Notices.Find("local-polish-not-set-up") is { Standing: true },
                $"Local polish chosen without its model shows a card on Dictate and a standing one under Text style and Profiles per app with “Set up Local polish (2,497 MB)”, which opens Models and runs the setup there with its bar; another style ends the cards (setup from the card {setupFromCard})");
            if (Settings.Load().LocalRewriteModelPath != polishModelBefore)
            {
                main.ShowSettings(MainWindow.SpeechRecognitionTitle); await Task.Delay(150);
                Descendants(main).OfType<System.Windows.Controls.TextBox>().Single(box => System.Windows.Automation.AutomationProperties.GetName(box) == "Local polish model").Text = polishModelBefore;
                SavePreferencesInWindow(); await Task.Delay(100); main.CloseSettings(); await Task.Delay(100);
            }
            main.ShowPage("Dictate"); await Task.Delay(100);
            // The Dictate page with an error card. A real microphone failure needs a microphone, so the card the controller raises then is
            // raised here the same way; a second report of the same condition stays one card.
            main.ShowPage("Dictate"); await Task.Delay(100);
            var dictateNotices = Element<NoticeStack>("DictateNotices");
            for (var report = 0; report < 2; report++)
                dictationView.Notices.Report(new(DictationController.FailedKey, NoticeKind.Error, "The microphone could not start", "Another app is using it exclusively. Close that app or choose another microphone."));
            await Task.Delay(150);
            Capture(main, Path.Combine(output, "cards-dictate-error.png"));
            var dictateCard = dictateNotices.Notices.Find(DictationController.FailedKey); var failedCards = dictateNotices.Shown.Count(notice => notice.Key == DictationController.FailedKey);
            var dictateFree = FreeWarningText(main);
            var liveSetting = dictateNotices.Cards.Count == 1 ? System.Windows.Automation.AutomationProperties.GetLiveSetting(dictateNotices.Cards[0]) : default;
            dictateNotices.DismissButtons[0].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Check(dictateCard is { Kind: NoticeKind.Error } && failedCards == 1 && !dictateNotices.Shown.Any(notice => notice.Key == DictationController.FailedKey) && dictateFree.Length == 0
                && liveSetting == System.Windows.Automation.AutomationLiveSetting.Assertive && System.Windows.Automation.AutomationProperties.GetName(dictateNotices) == "Dictate notices",
                $"on the Dictate page an error is one card, announced assertively, the same notice raised twice stays one card and its x hides it ({string.Join(" | ", dictateFree)})");
            foreach (var document in screenshotArchive.List().Where(document => document.MicrophoneDevice == "Synthetic microphone")) screenshotArchive.Delete(document.Id);
            main.Hide();
            foreach (var document in screenshotArchive.List().Where(document => historyTitles.Contains(document.Title))) screenshotArchive.Delete(document.Id);
            Check(App.DiagnosticMode, "diagnostic UI disables microphone, loopback, shortcuts and insertion");
            await File.WriteAllTextAsync(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new { Passed = true, Checks = checks, RescuedTimings = rescuedTimings, NotChecked = notChecked, Metadata = HealthChecks.Metadata(settings) }, new JsonSerializerOptions { WriteIndented = true }));
            System.Windows.Application.Current.Shutdown(0);
        }
        catch (Exception ex)
        {
            // The message names the failed check; the exception with its stack says where any other failure came from.
            await File.WriteAllTextAsync(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new { Passed = false, Checks = checks, RescuedTimings = rescuedTimings, NotChecked = notChecked, Error = ex.Message, Exception = ex.ToString() }));
            System.Windows.Application.Current.Shutdown(1);
        }
    }
    private static async Task GenerateAsync(string wav)
    {
        var script = Path.Combine(Path.GetDirectoryName(wav)!, "generate.ps1");
        try
        {
            await File.WriteAllTextAsync(script, "param([string]$Output)\nAdd-Type -AssemblyName System.Speech\n$taskSynth = New-Object System.Speech.Synthesis.SpeechSynthesizer\n$taskSynth.SetOutputToWaveFile($Output)\n$taskSynth.Speak('This is a private voice test. Please do not delete the file. The number is forty two.')\n$taskSynth.Dispose()");
            var start = new System.Diagnostics.ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true }.WithoutInheritedModulePath();
            foreach (var arg in new[] { "-NoProfile", "-File", script, "-Output", wav }) start.ArgumentList.Add(arg);
            using var process = System.Diagnostics.Process.Start(start)!; await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new InvalidOperationException("Synthetic generator failed.");
        }
        finally { File.Delete(script); }
    }
    // The device-refresh storm of 0.5.19, on a PC with Nahimic and Teams: bursts of about 100 property notifications each queued a
    // refresh of about 0.33 s on the interface thread, above drawing, so it was held for 30 to 40 s and a press drew no pill meanwhile.
    // The window's own listener gets synthetic notifications from another thread, as Windows sends them, and a stand-in takes 0.33 s
    // to read the devices: those listed at the start, with a synthetic microphone while it is connected.
    private static async Task VerifyDeviceRefreshAsync(MainWindow main, Action<bool, string> check)
    {
        var listener = main.Devices;
        var microphones = (System.Windows.Controls.ComboBox)main.FindName("Microphones");
        var notices = ((NoticeStack)main.FindName("DictateNotices")).Notices;
        var atStart = listener.Read();
        var chosenAtStart = (microphones.SelectedItem as MicrophoneDevice)?.Id;
        var synthetic = new MicrophoneDevice("synthetic-refresh-microphone", "Synthetic microphone");
        List<MicrophoneDevice> withSyntheticMicrophone = atStart.Microphones.Count > 0 ? [.. atStart.Microphones, synthetic] : [new("", "Follow Windows default microphone"), synthetic];
        var withSynthetic = atStart with { Microphones = withSyntheticMicrophone };
        var standIn = new StandInDevices(atStart);
        var reader = listener.ReadEndpoints;
        // The real read of a refresh, with an enumerator of a pool thread's own: names only, no device is opened.
        var readClock = System.Diagnostics.Stopwatch.StartNew();
        var offThread = await Task.Run(reader);
        var readMilliseconds = readClock.Elapsed.TotalMilliseconds;
        check(offThread.SameAs(atStart), $"a refresh reads the same microphones and outputs off the interface thread as the window does on it ({atStart.Microphones.Count} and {atStart.Outputs.Count} entries, {readMilliseconds:0} ms)");
        listener.ReadEndpoints = standIn.Read;
        var key = new NAudio.CoreAudioApi.PropertyKey(Guid.Empty, 0);
        bool Listed() => microphones.Items.OfType<MicrophoneDevice>().Any(device => device.Id == synthetic.Id);
        static async Task<double> UntilAsync(Func<bool> condition)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!condition() && clock.Elapsed.TotalSeconds < 5) await Task.Delay(10);
            return clock.Elapsed.TotalMilliseconds;
        }
        async Task<double> ConnectAsync(AudioEndpoints? listed, bool added, Func<bool> shown)
        {
            standIn.Listed = listed;
            await Task.Run(() => { if (added) listener.OnDeviceAdded(synthetic.Id); else listener.OnDeviceRemoved(synthetic.Id); });
            return await UntilAsync(shown);
        }
        try
        {
            using (var watchdog = new DispatcherWatchdog())
            {
                await Task.Run(() => { for (var notification = 0; notification < 1000; notification++) listener.OnPropertyValueChanged(synthetic.Id, key); });
                await Task.Delay(2000);
                // Real notifications of this PC may add a refresh.
                var longestBusy = watchdog.LongestGapUntilNow;
                check(standIn.Reads is >= 1 and <= 3 && longestBusy < ResponsiveBound,
                    $"1,000 device property notifications at once take {standIn.Reads} refreshes of 0.33 s off the interface thread, which stays free (longest busy {longestBusy * 1000:0} ms, bound {ResponsiveBound * 1000:0} ms)");
            }
            var addedMilliseconds = await ConnectAsync(withSynthetic, true, Listed);
            var removedMilliseconds = await ConnectAsync(atStart, false, () => !Listed());
            check(addedMilliseconds < 1000 && removedMilliseconds < 1000,
                $"a microphone added shows in the picker within 1 s ({addedMilliseconds:0} ms) and goes within 1 s once removed ({removedMilliseconds:0} ms)");

            // A press during a storm: property notifications without pause and a device notification about every 150 ms, so refreshes run
            // back to back; each one reads the synthetic microphone connected when the one before read it gone, or the other way round, and
            // rebuilds the pickers. Measured alone: the press bound is flaky under load.
            standIn.Alternate(withSynthetic);
            var storming = new CancellationTokenSource();
            var storm = Task.Run(async () =>
            {
                for (var step = 0; !storming.IsCancellationRequested; step++)
                {
                    listener.OnPropertyValueChanged(synthetic.Id, key);
                    if (step % 10 == 0) listener.OnDeviceStateChanged(synthetic.Id, NAudio.CoreAudioApi.DeviceState.Active);
                    await Task.Delay(5);
                }
            });
            var readsBeforeStorm = standIn.Reads; var picksBefore = microphones.ItemsSource;
            var rebuilds = 0;
            void Rebuilt(object? sender, EventArgs e) { if (!ReferenceEquals(microphones.ItemsSource, picksBefore)) { rebuilds++; picksBefore = microphones.ItemsSource; } }
            var sampler = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            sampler.Tick += Rebuilt; sampler.Start();
            double stormGap;
            using (var watchdog = new DispatcherWatchdog()) { await Task.Delay(2000); stormGap = watchdog.LongestGapUntilNow; }
            var pressClock = System.Diagnostics.Stopwatch.StartNew(); double pillAt = 0;
            await main.Dictation.StartAsync(false, null, _ => new HeldBackSource(), stage => { if (stage == "pill") pillAt = pressClock.Elapsed.TotalMilliseconds; });
            await Task.Delay(300);
            await main.Dictation.CancelAsync();
            storming.Cancel(); await storm; sampler.Stop();
            var stormReads = standIn.Reads - readsBeforeStorm;
            standIn.Alternate(null);
            await ConnectAsync(atStart, false, () => !Listed());
            await Task.Delay(150);
            check(stormReads >= 3 && rebuilds >= 3 && stormGap < ResponsiveBound && pillAt > 0 && pillAt < PressToPillBound * 1000,
                $"during a storm of device notifications ({stormReads} refreshes, {rebuilds} picker rebuilds seen) the interface thread stays free (longest busy {stormGap * 1000:0} ms, bound {ResponsiveBound * 1000:0} ms) and a dictation press shows the pill within {PressToPillBound * 1000:0} ms ({pillAt:0} ms)");

            // As before the change: a chosen microphone that is gone stays listed and selected; no microphone and no audio devices are named.
            await ConnectAsync(withSynthetic, true, Listed);
            microphones.SelectedItem = microphones.Items.OfType<MicrophoneDevice>().Single(device => device.Id == synthetic.Id);
            const string disconnected = "Selected microphone disconnected — reconnect or choose another";
            await ConnectAsync(atStart, false, () => microphones.SelectedItem is MicrophoneDevice { Name: disconnected });
            var keptChoice = microphones.SelectedItem is MicrophoneDevice { Id: "synthetic-refresh-microphone", Name: disconnected };
            microphones.SelectedItem = microphones.Items.OfType<MicrophoneDevice>().FirstOrDefault(device => device.Id == chosenAtStart);
            // Another choice: the disconnected entry goes at the next refresh, though the devices are the same.
            var replaced = await ConnectAsync(atStart, false, () => !Listed()) < 1000;
            await ConnectAsync(atStart with { Microphones = [] }, false, () => notices.Find(MainWindow.NoMicrophoneKey) is not null);
            var noMicrophone = notices.Find(MainWindow.NoMicrophoneKey) is { Kind: NoticeKind.Warning, Title: "No microphone" } && microphones.Items.Count == 0;
            await ConnectAsync(null, false, () => notices.Find(MainWindow.AudioDevicesKey) is not null);
            var unavailable = notices.Find(MainWindow.AudioDevicesKey) is { Kind: NoticeKind.Error, Title: "Windows audio devices are unavailable" };
            var noMicrophoneAtStart = atStart.Microphones.Count == 0;
            await ConnectAsync(atStart, true, () => notices.Find(MainWindow.AudioDevicesKey) is null && notices.Find(MainWindow.NoMicrophoneKey) is not null == noMicrophoneAtStart);
            var restored = (microphones.SelectedItem as MicrophoneDevice)?.Id == chosenAtStart && !Listed() && notices.Find(MainWindow.AudioDevicesKey) is null
                && main.UnsavedPreferenceSections.Count == 0;
            check(keptChoice && replaced && noMicrophone && unavailable && restored,
                $"refreshed off the interface thread, a chosen microphone that is gone stays listed and selected as disconnected until another is chosen, then goes at the next refresh with the same devices; no microphone raises its card and audio devices Windows does not offer raise theirs; once back, the cards go and the choice and saved preferences are as before (kept {keptChoice}, replaced {replaced}, no microphone {noMicrophone}, unavailable {unavailable}, restored {restored})");
        }
        finally { listener.ReadEndpoints = reader; }
    }
    // Takes as long to read the devices as a real refresh took on the PC of the storm, and lists what the check sets; null throws as
    // Windows does while it offers no audio devices.
    private sealed class StandInDevices(AudioEndpoints atStart)
    {
        private readonly Lock gate = new();
        private int reads;
        private AudioEndpoints? listed = atStart, alternate;
        public int Reads => Volatile.Read(ref reads);
        public AudioEndpoints? Listed { get { lock (gate) return listed; } set { lock (gate) listed = value; } }
        // While set, each read lists the other of the two.
        public void Alternate(AudioEndpoints? other) { lock (gate) alternate = other; }
        public AudioEndpoints Read()
        {
            Interlocked.Increment(ref reads);
            Thread.Sleep(330);
            AudioEndpoints? read;
            lock (gate) { read = listed; if (alternate is { } other) (listed, alternate) = (other, read); }
            return read ?? throw new System.Runtime.InteropServices.COMException("Synthetic: Windows offers no audio devices.");
        }
    }
    // The Vocabulary page with its saved text "Private Flow,Qwen ; Lumen", typed with uneven separators into the former single field.
    // Keys are routed events raised on the element, never real input.
    private static async Task VerifyVocabularyListAsync(MainWindow main, string output, Action<bool, string> check)
    {
        const string stored = "Private Flow,Qwen ; Lumen";
        T Element<T>(string name) where T : class => (T)main.FindName(name);
        var list = Element<System.Windows.Controls.ListBox>("VocabularyList");
        var entry = Element<System.Windows.Controls.TextBox>("VocabularyEntry");
        var add = Element<System.Windows.Controls.Button>("AddTermsButton");
        var delete = Element<System.Windows.Controls.Button>("DeleteTermsButton");
        var save = Element<System.Windows.Controls.Button>("SavePreferencesButton");
        var hint = Element<TextBlock>("VocabularyHint");
        var count = Element<TextBlock>("VocabularyCount");
        var unsaved = Element<FrameworkElement>("PreferenceActions");
        string[] Terms() => list.Items.Cast<VocabularyRow>().Select(row => row.Text).ToArray();
        VocabularyRow Row(string term) => list.Items.Cast<VocabularyRow>().First(row => row.Text == term);
        void Press(UIElement target, System.Windows.Input.Key key) => target.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(target), 0, key) { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
        void Click(System.Windows.Controls.Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        void Discard() => Descendants(unsaved).OfType<System.Windows.Controls.Button>().Single(button => button.Content as string == "Discard").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        string Name(DependencyObject element) => System.Windows.Automation.AutomationProperties.GetName(element);
        System.Windows.Controls.CheckBox Box(VocabularyRow row) => VisualDescendants((Visual)list.ItemContainerGenerator.ContainerFromItem(row)).OfType<System.Windows.Controls.CheckBox>().Single();
        // A real click on a row's box ticks it and then raises its Click.
        void TickBox(VocabularyRow row) { var box = Box(row); box.IsChecked = true; box.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); }

        check(Terms().SequenceEqual(["Private Flow", "Qwen", "Lumen"]) && count.Text == "3 terms" && !delete.IsEnabled && !unsaved.IsVisible
            && Name(entry) == "New vocabulary term" && Name(add) == "Add to vocabulary" && Name(list) == "Vocabulary" && Name(delete) == "Delete selected"
            && list.SelectionMode == System.Windows.Controls.SelectionMode.Extended,
            "the Vocabulary page lists the saved terms in order with their number, a named entry field, Add, list and a disabled Delete selected");

        var autoInsert = Element<System.Windows.Controls.CheckBox>("AutoInsert");
        autoInsert.IsChecked = !autoInsert.IsChecked; Click(save);
        var untouchedKept = Settings.Load().Vocabulary == stored && main.DictationSettings().Vocabulary == stored;
        autoInsert.IsChecked = !autoInsert.IsChecked; Click(save);
        check(untouchedKept && Settings.Load().Vocabulary == stored && !unsaved.IsVisible, $"Save with another preference changed keeps an untouched vocabulary byte for byte (\"{Settings.Load().Vocabulary}\")");

        entry.Text = "  Zephyr "; Click(add);
        // Keyboard focus can only be checked while the verification window is the active one.
        var focusKept = main.IsActive ? entry.IsKeyboardFocused : (bool?)null;
        var byButton = Terms().Last() == "Zephyr" && entry.Text == "" && focusKept != false;
        entry.Text = "Okafor"; Press(entry, System.Windows.Input.Key.Enter);
        check(byButton && Terms().SequenceEqual(["Private Flow", "Qwen", "Lumen", "Zephyr", "Okafor"]) && entry.Text == "" && count.Text == "5 terms" && unsaved.IsVisible,
            $"Add and Enter append the trimmed entry, clear the field and keep it focused (focus {focusKept?.ToString() ?? "not checked, window inactive"}), and offer Save preferences and Discard");

        entry.Text = "Lindqvist, Priya;okafor\r\nJoaquín, C#/.NET"; Click(add);
        check(Terms().Skip(5).SequenceEqual(["Lindqvist", "Priya", "Joaquín", "C#/.NET"]) && hint.IsVisible && hint.Text == "Added 4. “Okafor” is already in the list.",
            $"a pasted list separated by commas, semicolons and line breaks adds each new term and names the one already listed ({hint.Text})");
        entry.Text = "qwen"; Press(entry, System.Windows.Input.Key.Enter);
        var duplicateNamed = hint.IsVisible && hint.Text == "“Qwen” is already in the list." && Terms().Length == 9;
        entry.Text = "   "; Click(add);
        check(duplicateNamed && Terms().Length == 9 && entry.Text == "   ", "a duplicate in another case is not added and is named; an empty entry does nothing");
        entry.Clear();

        entry.Text = "Claude Code, Codex, Grafana"; Click(add); await Task.Delay(150);
        list.ScrollIntoView(list.Items[0]); list.UpdateLayout();
        list.SelectedItems.Clear();
        // Selected through the list's own selection and through a row's box; no mouse input is sent.
        list.SelectedItems.Add(Row("Qwen"));
        Box(Row("Okafor")).IsChecked = true;
        list.SelectedItems.Add(Row("Codex"));
        await Task.Delay(150);
        Capture(main, Path.Combine(output, "vocabulary-selected.png"));
        check(Terms().Length == 12 && list.SelectedItems.Count == 3 && Box(Row("Qwen")).IsChecked == true && delete.IsEnabled && delete.Content as string == "Delete selected (3)" && Name(delete) == "Delete selected (3)",
            "selecting three of twelve terms marks their boxes and enables Delete selected (3)");
        Press(list, System.Windows.Input.Key.Delete);
        var byKey = Terms().SequenceEqual(["Private Flow", "Lumen", "Zephyr", "Lindqvist", "Priya", "Joaquín", "C#/.NET", "Claude Code", "Grafana"]) && list.SelectedItems.Count == 0 && !delete.IsEnabled;
        list.SelectedItems.Add(Row("Lumen")); list.SelectedItems.Add(Row("Grafana")); Click(delete);
        check(byKey && Terms().SequenceEqual(["Private Flow", "Zephyr", "Lindqvist", "Priya", "Joaquín", "C#/.NET", "Claude Code"]) && count.Text == "7 terms",
            "the Delete key and Delete selected remove exactly the selected terms and keep the order of the rest");
        // Ctrl+A in a list runs the list's own select-all command, which WPF keeps internal; ApplicationCommands.SelectAll is not bound there.
        var selectAll = (System.Windows.Input.RoutedCommand)typeof(System.Windows.Controls.ListBox).GetField("SelectAllCommand", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        selectAll.Execute(null, list);
        var selectedByCommand = list.SelectedItems.Count;
        Click(delete); await Task.Delay(150);
        Capture(main, Path.Combine(output, "vocabulary-empty.png"));
        check(selectedByCommand == 7 && Terms().Length == 0 && count.Text == "No names or terms yet" && !list.IsVisible && unsaved.IsVisible,
            $"Ctrl+A selects every term and deleting them all leaves an empty list ({selectedByCommand} selected, {Terms().Length} left, \"{count.Text}\")");
        Discard();
        check(Terms().SequenceEqual(["Private Flow", "Qwen", "Lumen"]) && !unsaved.IsVisible && !hint.IsVisible && Settings.Load().Vocabulary == stored && main.DictationSettings().Vocabulary == stored,
            "Discard restores the saved list and its stored text exactly");

        entry.Text = "Hollis";
        var pendingMarked = unsaved.IsVisible && main.DictationSettings().Vocabulary == "Private Flow, Qwen, Lumen, Hollis" && Terms().Length == 3;
        Discard();
        check(pendingMarked && entry.Text == "" && !unsaved.IsVisible && main.DictationSettings().Vocabulary == stored,
            "text typed but not added marks the preferences unsaved and reaches a dictation as the single field did; Discard clears it");

        // A chosen profile with an empty vocabulary, as a new profile has: its dictations use that, while the list, the unsaved state and
        // the stored text stay, and Save stores the list.
        main.SelectProfile(main.SharedSettings.Profiles.Single(profile => profile.Name == "Code"));
        var profileApplied = Terms().SequenceEqual(["Private Flow", "Qwen", "Lumen"]) && !unsaved.IsVisible && main.DictationSettings().Vocabulary == "";
        Click(save);
        main.EndProfile();
        check(profileApplied && Settings.Load().Vocabulary == stored && main.DictationSettings().Vocabulary == stored,
            "a chosen profile with an empty vocabulary leaves the list and the unsaved state alone, and Save keeps the stored text exactly");

        // A stored list with duplicate terms, shown as at a start.
        var withDuplicates = main.SharedSettings.Snapshot(); withDuplicates.Vocabulary = "Alpha, Middle, Alpha, Tail, Alpha";
        main.SharedSettings.SaveAs(withDuplicates); Discard(); await Task.Delay(150);
        var loadedWithDuplicates = Terms().SequenceEqual(["Alpha", "Middle", "Alpha", "Tail", "Alpha"]);
        list.SelectedItems.Clear(); list.SelectedItems.Add(list.Items[2]); Click(delete);
        check(loadedWithDuplicates && Terms().SequenceEqual(["Alpha", "Middle", "Tail", "Alpha"]) && list.SelectedItems.Count == 0,
            $"a stored list keeps its duplicate terms, and deleting the second of them removes that row only ({string.Join(", ", Terms())})");
        entry.Text = "alpha"; Click(add);
        var duplicateRefused = Terms().Length == 4 && hint.Text == "“Alpha” is already in the list.";
        await Task.Delay(100);
        list.SelectedItems.Add(list.Items[0]); TickBox((VocabularyRow)list.Items[3]);
        var focusAfterBox = System.Windows.Input.Keyboard.FocusedElement as UIElement;
        var focusOnRow = main.IsActive ? focusAfterBox is System.Windows.Controls.ListBoxItem { Content: VocabularyRow { Text: "Alpha" } } : (bool?)null;
        Press(focusAfterBox ?? (UIElement)list.ItemContainerGenerator.ContainerFromIndex(3), System.Windows.Input.Key.Delete);
        check(duplicateRefused && focusOnRow != false && Terms().SequenceEqual(["Middle", "Tail"]) && list.SelectedItems.Count == 0,
            $"a new duplicate is still refused, a click on a row's box moves the focus to its row (focus {focusOnRow?.ToString() ?? "not checked, window inactive"}), and Delete there removes the two selected Alpha rows only");
        list.SelectedItems.Add(list.Items[0]);
        entry.Text = "typing"; entry.Focus();
        var editingActive = main.IsActive;
        Press(entry, System.Windows.Input.Key.Delete);
        var keptWhileTyping = Terms().Length == 2;
        entry.Clear(); entry.Focus();
        Press(entry, System.Windows.Input.Key.Delete);
        check(!editingActive || keptWhileTyping && Terms().SequenceEqual(["Tail"]),
            $"Delete in the entry field edits its text while it has some and deletes the selected rows once it is empty (checked: {editingActive})");
        Discard();
        var withDuplicatesBack = Terms().SequenceEqual(["Alpha", "Middle", "Alpha", "Tail", "Alpha"]);
        var restored = main.SharedSettings.Snapshot(); restored.Vocabulary = stored; main.SharedSettings.SaveAs(restored); Discard();
        check(withDuplicatesBack && Terms().SequenceEqual(["Private Flow", "Qwen", "Lumen"]) && main.DictationSettings().Vocabulary == stored, "Discard returns to the stored list, duplicates included");

        ((IDictationView)main).ShowRecording();
        var lockedWhileRecording = !entry.IsEnabled && !add.IsEnabled && !list.IsEnabled;
        ((IDictationView)main).ShowIdle();
        check(lockedWhileRecording && entry.IsEnabled && list.IsEnabled, "the vocabulary list is locked while a dictation runs, like the other preferences");

        entry.Text = "Zephyr"; Click(add); entry.Text = "Okafor";
        Click(save);
        check(Settings.Load().Vocabulary == "Private Flow, Qwen, Lumen, Zephyr, Okafor" && Terms().Last() == "Okafor" && entry.Text == "" && !unsaved.IsVisible
            && main.DictationSettings().Vocabulary == "Private Flow, Qwen, Lumen, Zephyr, Okafor",
            "Save adds the text still in the entry field, stores a changed list with \", \" between terms, and a dictation takes it");
        entry.Text = "Lindqvist"; Click(add); Click(save);
        // The single field would have stored the same text after typing ", Lindqvist" at its end.
        check(Settings.Load().Vocabulary == "Private Flow, Qwen, Lumen, Zephyr, Okafor, Lindqvist" && main.DictationSettings().Vocabulary == "Private Flow, Qwen, Lumen, Zephyr, Okafor, Lindqvist",
            "a term added to a saved list is stored as the text the single field held");

        entry.Text = string.Join("\n", Enumerable.Range(1, 194).Select(index => $"Project {index:000}")); Click(add); await Task.Delay(200);
        Capture(main, Path.Combine(output, "vocabulary-many.png"));
        var containers = VisualDescendants(list).OfType<System.Windows.Controls.ListBoxItem>().Count();
        check(Terms().Length == 200 && count.Text == "200 terms" && list.ActualHeight <= 420 && list.ItemContainerGenerator.ContainerFromItem(Row("Project 194")) is System.Windows.Controls.ListBoxItem { IsVisible: true },
            $"two hundred terms scroll within the bounded list and the last added term is shown ({containers} rows created)");
        Discard();
        check(Terms().Length == 6, "Discard drops the unsaved terms");
    }
    // Term packs on the Vocabulary page with the stored list "Private Flow, Qwen, Lumen, Zephyr, Okafor, Lindqvist". Menu entries are picked by
    // raising their Click, never by real input.
    private static async Task VerifyTermPacksAsync(MainWindow main, string output, Action<bool, string> check)
    {
        T Element<T>(string name) where T : class => (T)main.FindName(name);
        var list = Element<System.Windows.Controls.ListBox>("VocabularyList");
        var hint = Element<TextBlock>("VocabularyHint");
        var status = Element<TextBlock>("Status");
        var unsaved = Element<FrameworkElement>("PreferenceActions");
        var packButton = Element<System.Windows.Controls.Button>("AddTermPackButton");
        var page = Element<ScrollViewer>("VocabularyPage");
        string[] Terms() => list.Items.Cast<VocabularyRow>().Select(row => row.Text).ToArray();
        void Discard() => Descendants(unsaved).OfType<System.Windows.Controls.Button>().Single(button => button.Content as string == "Discard").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        var correctionsGrid = Descendants(main).OfType<System.Windows.Controls.DataGrid>().First(grid => grid.Columns.Any(column => column.Header as string == "Spoken phrase"));
        var corrections = (System.Collections.ObjectModel.ObservableCollection<PhraseRule>)correctionsGrid.ItemsSource;
        var stored = Settings.Load();
        var own = Terms(); var correctionsBefore = corrections.Count;
        // Picks a pack from the button's menu, which opens in its own popup, and returns the menu's entries.
        string[] Choose(string pack)
        {
            packButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            var menu = PresentationSource.CurrentSources.OfType<System.Windows.Interop.HwndSource>().Select(source => source.RootVisual).OfType<Visual>().SelectMany(VisualDescendants)
                .OfType<System.Windows.Controls.ContextMenu>().First(open => open.IsOpen);
            var items = menu.Items.OfType<System.Windows.Controls.MenuItem>().ToArray();
            items.First(item => ((TextBlock)item.Header).Text.StartsWith(pack + " · ", StringComparison.Ordinal)).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
            menu.IsOpen = false;
            return [.. items.Select(item => ((TextBlock)item.Header).Text)];
        }
        TermPack Pack(string name) => TermPacks.All.Single(pack => pack.Name == name);

        var entries = Choose("Embedded systems"); await Task.Delay(150);
        var embedded = Pack("Embedded systems").Terms.Where(term => term != "Zephyr").ToArray();
        page.ScrollToTop(); await Task.Delay(150);
        Capture(main, Path.Combine(output, "vocabulary-term-pack.png"));
        check(entries.SequenceEqual(["Embedded systems · 20 terms", "Medical devices (English) · 16 terms", "Medical devices (German) · 16 terms", "Medical devices (Spanish) · 16 terms", "Software development · 11 terms"])
            && System.Windows.Automation.AutomationProperties.GetName(packButton) == "Add a term pack",
            $"Add a term pack lists every pack with its number of terms and corrections ({string.Join("; ", entries)})");
        check(Terms().SequenceEqual(embedded.Concat(own)) && hint.IsVisible && hint.Text == "Added 19 terms from Embedded systems. “Zephyr” is already in the list." && corrections.Count == correctionsBefore
            && unsaved.IsVisible && status.Text == "Term pack added for review. Save preferences keeps its terms." && Settings.Load().Vocabulary == stored.Vocabulary
            && main.DictationSettings().Vocabulary == VocabularyTerms.Join(Terms()),
            $"a pack's terms the list lacks go to the top of the list, unsaved, ahead of the user's own; the listed one is named, nothing is stored, and the next dictation takes the shown list ({hint.Text})");
        Choose("Embedded systems"); await Task.Delay(100);
        check(Terms().SequenceEqual(embedded.Concat(own)) && hint.Text == "Everything in Embedded systems is already here.", "adding the same pack again changes nothing and says so");

        Choose("Software development"); await Task.Delay(150);
        var software = Pack("Software development").Terms;
        check(Terms().SequenceEqual(software.Concat(embedded).Concat(own)) && corrections.Count == correctionsBefore && hint.Text == "Added 11 terms from Software development."
            && status.Text == "Term pack added for review. Save preferences keeps its terms.",
            $"the software pack adds its terms at the top and no correction, so \"poll request\" in ordinary English stays as spoken ({hint.Text})");

        // No pack shipped corrects, so a test pack adds two corrections the way a pack's are added.
        var corrective = new TermPack("Test pack", ["GitHub"], [new() { Original = "git hub", Replacement = "GitHub", Language = "en" }, new() { Original = "git lab", Replacement = "GitLab", Language = "en" }]);
        main.AddTermPack(corrective); await Task.Delay(150);
        var (addedHint, addedStatus) = (hint.Text, status.Text);
        var addedCorrections = corrections.Skip(correctionsBefore).Select(rule => (rule.Original, rule.Replacement, rule.Language)).ToArray();
        correctionsGrid.ScrollIntoView(corrections[^1]); correctionsGrid.BringIntoView(); await Task.Delay(150);
        Capture(main, Path.Combine(output, "vocabulary-term-pack-corrections.png"));
        main.AddTermPack(corrective); await Task.Delay(100);
        check(Terms().SequenceEqual(software.Concat(embedded).Concat(own)) && addedCorrections.SequenceEqual([("git hub", "GitHub", "en"), ("git lab", "GitLab", "en")]) && addedHint == "Added 2 corrections from Test pack."
            && addedStatus == "Term pack added for review. Save corrections and snippets keeps its corrections."
            && corrections.Count == correctionsBefore + 2 && hint.Text == "Everything in Test pack is already here." && Settings.Load().Corrections.Count == stored.Corrections.Count,
            $"a pack with corrections appends them to the corrections below for review, and adding it again adds neither terms nor corrections ({string.Join(", ", addedCorrections)})");

        // The user's own correction of the same phrase to other text collides: the pack is refused, named on a card, and nothing is added.
        while (corrections.Count > correctionsBefore) corrections.RemoveAt(corrections.Count - 1);
        corrections.Add(new() { Original = "git hub", Replacement = "get hub", Language = "en" });
        Discard(); await Task.Delay(100);
        main.AddTermPack(corrective); await Task.Delay(150);
        var refused = main.Workspace.LibrariesNotices.Notices.Find("libraries-problem");
        check(refused is { Kind: NoticeKind.Warning, Title: "Term pack not added", Text: "A spoken phrase collides across corrections/snippets: git hub" } && Terms().SequenceEqual(own)
            && corrections.Count == correctionsBefore + 1 && !unsaved.IsVisible,
            $"a pack whose correction collides with the user's is refused with the phrase named on a card, and neither its terms nor its corrections are added ({refused?.Title}: {refused?.Text})");
        corrections.RemoveAt(corrections.Count - 1);
        main.Workspace.LibrariesNotices.Clear("libraries-problem");

        ((IDictationView)main).ShowRecording();
        var lockedWhileRecording = !packButton.IsEnabled;
        ((IDictationView)main).ShowIdle();
        check(lockedWhileRecording && packButton.IsEnabled && Terms().SequenceEqual(own) && Settings.Load().Vocabulary == stored.Vocabulary,
            "Add a term pack is locked while a dictation runs, like the rest of the list");
    }
    // The longest the interface thread may be busy at once while a meeting records, stops and finishes.
    private const double ResponsiveBound = 0.25;
    // The longest from a press to the pill drawn, in seconds, with synthetic sources; the press showed it after about a second before.
    private const double PressToPillBound = 0.25;
    private static async Task WaitAsync(Func<bool> condition, double seconds)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition() && DateTime.UtcNow < until) await Task.Delay(100);
    }
    // Typed into the row's cell, as the user edits it: a row changed in memory only is never shown as edited.
    private static async Task EditTranscriptRowAsync(System.Windows.Controls.DataGrid transcriptRows, MeetingSegment segment, string text)
    {
        var transcriptColumn = transcriptRows.Columns.Single(column => column.Header as string == "Transcript");
        transcriptRows.ScrollIntoView(segment, transcriptColumn); transcriptRows.UpdateLayout();
        transcriptRows.CurrentCell = new System.Windows.Controls.DataGridCellInfo(segment, transcriptColumn);
        if (!transcriptRows.BeginEdit()) throw new InvalidOperationException("The transcript row could not be edited.");
        ((System.Windows.Controls.TextBox)transcriptColumn.GetCellContent(segment)).Text = text;
        transcriptRows.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Row, true); await Task.Delay(50);
    }
    private static bool PillShown() => System.Windows.Application.Current.Windows.OfType<MeetingHud>().Any(window => window.IsVisible);
    private static bool ProgressWindowShown() => System.Windows.Application.Current.Windows.OfType<MeetingProgressWindow>().Any(window => window.IsVisible);
    private static float[] ReadSamples(string path)
    {
        using var reader = new AudioFileReader(path);
        var source = WhisperEngine.Mono16Khz(reader); var samples = new List<float>(); var buffer = new float[16000]; int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0) samples.AddRange(buffer.AsSpan(0, read));
        return samples.ToArray();
    }
    // Measures the longest time the interface thread could not handle input: a timer at input priority every 50 ms.
    private sealed class DispatcherWatchdog : IDisposable
    {
        private readonly System.Windows.Threading.DispatcherTimer timer = new(System.Windows.Threading.DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(50) };
        private readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        private double last;
        public double LongestGap { get; private set; }
        // With the gap still open when it is read: a thread held for the whole measurement never ticks.
        public double LongestGapUntilNow => Math.Max(LongestGap, clock.Elapsed.TotalSeconds - last);
        public DispatcherWatchdog()
        {
            timer.Tick += (_, _) => { var now = clock.Elapsed.TotalSeconds; LongestGap = Math.Max(LongestGap, now - last); last = now; };
            timer.Start();
        }
        public void Dispose() => timer.Stop();
    }
    // Holds a meeting's final pass at its first report of a step until Release, so the check acts at that step however briefly the
    // pass would stay there: on an idle GPU speech detection can end between two polls 100 ms apart. The pass reports on its own
    // thread after the page has queued the step for display.
    private sealed class HeldStep
    {
        private readonly string step;
        private readonly ManualResetEventSlim reached = new(), released = new();
        public HeldStep(MeetingCapture capture, string step) { this.step = step; capture.Progressed += Hold; }
        public bool Reached => reached.IsSet;
        public void Release() => released.Set();
        private void Hold(MeetingProgress progress)
        {
            if (reached.IsSet || !progress.Step.StartsWith(step, StringComparison.Ordinal)) return;
            reached.Set();
            // Bounded, so a check that fails before it releases the pass does not hold it for good.
            released.Wait(TimeSpan.FromSeconds(30));
        }
    }
    // The caveat a final pass puts before the notes when too little GPU memory was free for eight beams, as when another program uses
    // the GPU; empty after a pass with all eight.
    private static string FewerBeamsCaveat(MeetingDocument document) =>
        SpeechRuntime.FinalModelNote("", document.TranscriptModel ?? "", document.TranscriptBeams) is { Length: > 0 } caveat ? caveat + "\n\n" : "";
    // The tallest bar each half of the meeting pill and of the page wave reached while sampled.
    private sealed class WavePeaks : IDisposable
    {
        private readonly System.Windows.Threading.DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(20) };
        public (double Microphone, double System) Pill { get; private set; }
        public (double Microphone, double System) Page { get; private set; }
        public bool PillSeen { get; private set; }
        private readonly MirroredWaveform page;
        // Sampled also at the start and at the end: a wait that is over at once would otherwise see no tick at all.
        public WavePeaks(MirroredWaveform page)
        {
            this.page = page;
            timer.Tick += (_, _) => Sample();
            Sample(); timer.Start();
        }
        private void Sample()
        {
            Page = (Math.Max(Page.Microphone, page.MicrophoneHeight), Math.Max(Page.System, page.SystemAudioHeight));
            if (System.Windows.Application.Current.Windows.OfType<MeetingHud>().FirstOrDefault(window => window.IsVisible) is not { } pill) return;
            PillSeen = true;
            Pill = (Math.Max(Pill.Microphone, pill.Wave.MicrophoneHeight), Math.Max(Pill.System, pill.Wave.SystemAudioHeight));
        }
        public void Dispose() { Sample(); timer.Stop(); }
    }
    // A device that records nothing: it says whether it was started and whether it was closed.
    private sealed class HeldBackSource : IAudioSource
    {
        private readonly System.Threading.Channels.Channel<AudioChunk> chunks = System.Threading.Channels.Channel.CreateUnbounded<AudioChunk>();
        public System.Threading.Channels.ChannelReader<AudioChunk> Chunks => chunks.Reader;
        public event Action? Failed { add { } remove { } }
        public double Seconds => 0;
        public bool Started { get; private set; }
        public bool Disposed { get; private set; }
        public bool TryReadLevel(out float level) { level = 0; return false; }
        public void Start() => Started = true;
        public Task StopAsync() { chunks.Writer.TryComplete(); return Task.CompletedTask; }
        public void Dispose() { Disposed = true; chunks.Writer.TryComplete(); }
    }
    // Plays samples as a capture would, ten times faster than real time: chunks of at most 20 s and a level for every 25 ms of audio.
    private sealed class SyntheticSource(float[] samples, int stopDelayMilliseconds = 0) : IAudioSource
    {
        private const int Step = 8000, LevelSamples = 400;
        private readonly System.Threading.Channels.Channel<AudioChunk> chunks = System.Threading.Channels.Channel.CreateUnbounded<AudioChunk>();
        private readonly System.Collections.Concurrent.ConcurrentQueue<float> levels = new();
        private readonly TaskCompletionSource stopRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task feeding = Task.CompletedTask;
        private int position;
        public System.Threading.Channels.ChannelReader<AudioChunk> Chunks => chunks.Reader;
        public event Action? Failed { add { } remove { } }
        public double Seconds => Volatile.Read(ref position) / 16000.0;
        public bool Played { get; private set; }
        public bool TryReadLevel(out float level) => levels.TryDequeue(out level);
        public void Start() => feeding = Task.Run(FeedAsync);
        public async Task StopAsync() { stopRequested.TrySetResult(); await feeding; await Task.Delay(stopDelayMilliseconds); }
        public void Dispose() => stopRequested.TrySetResult();
        private async Task FeedAsync()
        {
            var chunkStart = 0;
            while (position < samples.Length && !stopRequested.Task.IsCompleted)
            {
                var end = Math.Min(samples.Length, position + Step);
                for (var block = position; block + LevelSamples <= end; block += LevelSamples)
                {
                    var squares = 0.0;
                    for (var sample = block; sample < block + LevelSamples; sample++) squares += samples[sample] * samples[sample];
                    levels.Enqueue((float)Math.Sqrt(squares / LevelSamples));
                }
                position = end;
                if (position - chunkStart >= AudioRecorder.ChunkSamples) { chunks.Writer.TryWrite(new(samples[chunkStart..position], chunkStart / 16000.0)); chunkStart = position; }
                await Task.Delay(50);
            }
            Played = true;
            await stopRequested.Task;
            if (position > chunkStart) chunks.Writer.TryWrite(new(samples[chunkStart..position], chunkStart / 16000.0));
            chunks.Writer.TryComplete();
        }
    }
    private static string[] KeysOf(IReadOnlyList<Notice> notices) => [.. notices.Select(notice => notice.Key)];
    // Visible text in a warning or error colour that stands outside a notice card; the "unfinished" badge of a meeting in the History list
    // is a label in its own frame, not a message.
    private static string[] FreeWarningText(DependencyObject root)
    {
        var colours = new[] { "WarningText", "ErrorText", "DangerText" }.Select(key => ((System.Windows.Media.SolidColorBrush)WorkspacePages.Theme<System.Windows.Media.Brush>(key)).Color).ToArray();
        return [.. Descendants(root).OfType<TextBlock>()
            .Where(block => block.IsVisible && block.Text != "unfinished" && block.Foreground is System.Windows.Media.SolidColorBrush brush && colours.Contains(brush.Color)
                && !Ancestors(block).OfType<NoticeStack>().Any())
            .Select(block => block.Text)];
    }
    private static IEnumerable<DependencyObject> Ancestors(DependencyObject element)
    {
        for (var parent = LogicalTreeHelper.GetParent(element); parent is not null; parent = LogicalTreeHelper.GetParent(parent)) yield return parent;
    }
    private static IEnumerable<DependencyObject> VisualDescendants(Visual parent) =>
        Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(parent)).Select(index => VisualTreeHelper.GetChild(parent, index)).OfType<Visual>().SelectMany(child => VisualDescendants(child).Prepend(child));
    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent) =>
        LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>().SelectMany(child => Descendants(child).Prepend(child));
    // Export on the History page opens a menu of the file types; this picks one of them as a click on it does.
    private static void ChooseExport(DependencyObject scope, string label) =>
        Descendants(scope).OfType<System.Windows.Controls.Button>().Single(button => button.Content as string == "Export" && button.ContextMenu is not null).ContextMenu.Items
            .OfType<System.Windows.Controls.MenuItem>().Single(item => System.Windows.Automation.AutomationProperties.GetName(item) == "Export " + label)
            .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
    // An element in a popup of its own, such as an open menu, which a capture of the window leaves out.
    private static void CaptureElement(FrameworkElement element, string path)
    {
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight), 96, 96, PixelFormats.Pbgra32); bitmap.Render(element);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var stream = File.Create(path); encoder.Save(stream);
    }
    private static void Capture(Window window, string path)
    {
        // The window's content without the frame, which renders as a white strip, at its layout size: a brush over the whole drawing would
        // shrink the picture when anything draws outside the window.
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        var area = new Rect(0, 0, content.ActualWidth, content.ActualHeight);
        var frame = new DrawingVisual();
        using (var drawing = frame.RenderOpen()) { drawing.DrawRectangle(window.Background, null, area); drawing.DrawRectangle(new VisualBrush(content) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = area, Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, area); }
        var bitmap = new RenderTargetBitmap((int)area.Width, (int)area.Height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(frame);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var stream = File.Create(path); encoder.Save(stream);
    }
    // Whether Windows has this session locked (WTSSessionInfoEx, WTS_SESSIONSTATE_LOCK), asked apart from the input desktop the app tests,
    // so an elevation prompt on an unlocked PC is not taken for a lock. WTSINFOEXW holds its level, then, 8-byte aligned, the session's id,
    // state and flags.
    private static bool SessionLocked()
    {
        if (!WTSQuerySessionInformation(0, -1, 25, out var buffer, out _)) return false;
        try { return System.Runtime.InteropServices.Marshal.ReadInt32(buffer, 8) == System.Diagnostics.Process.GetCurrentProcess().SessionId && System.Runtime.InteropServices.Marshal.ReadInt32(buffer, 16) == 0; }
        finally { WTSFreeMemory(buffer); }
    }
    [System.Runtime.InteropServices.DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern bool WTSQuerySessionInformation(nint server, int sessionId, int infoClass, out nint buffer, out int bytes);
    [System.Runtime.InteropServices.DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(nint memory);
    // A window of this host in one colour, with a window of its own over the middle, for the screenshot of a mark: read by its handle as
    // the window in front is, it needs no foreground, and the window over it must stay out of the picture.
    private sealed class MarkFixture : IDisposable
    {
        public static readonly System.Windows.Media.Color Colour = System.Windows.Media.Color.FromRgb(0x1F, 0x8A, 0x70);
        public Window Window { get; }
        private readonly Window cover;
        public MarkFixture()
        {
            var area = SystemParameters.WorkArea;
            static Window Plain(double left, double top, double width, double height, System.Windows.Media.Color colour) => new()
            {
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowActivated = false, ShowInTaskbar = false, Title = "Mark fixture",
                Left = left, Top = top, Width = width, Height = height, Background = new SolidColorBrush(colour)
            };
            Window = Plain(area.Left + 40, area.Top + 40, 320, 200, Colour);
            cover = Plain(area.Left + 140, area.Top + 100, 120, 80, System.Windows.Media.Colors.OrangeRed);
            // Drawn by the processor: a window the GPU draws is not presented while the display is off, as in an unattended run, and
            // PrintWindow then gives a black picture. The check is about which window and which area are read, not about the GPU.
            Window.SourceInitialized += (_, _) => SoftwareOnly(Window); cover.SourceInitialized += (_, _) => SoftwareOnly(cover);
            Window.Show(); cover.Owner = Window; cover.Show();
        }
        private static void SoftwareOnly(Window window) =>
            System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(window).Handle).CompositionTarget.RenderMode =
                System.Windows.Interop.RenderMode.SoftwareOnly;
        public nint Handle => new System.Windows.Interop.WindowInteropHelper(Window).Handle;
        // The window's size in pixels, as its picture has it.
        public (int Width, int Height) Pixels
        {
            get { var scale = VisualTreeHelper.GetDpi(Window); return ((int)Math.Round(Window.Width * scale.DpiScaleX), (int)Math.Round(Window.Height * scale.DpiScaleY)); }
        }
        // Without activating it, which WindowState would, so the foreground stays where it is.
        public void Minimize(bool minimized) => ShowWindow(Handle, minimized ? ShowMinimizedNoActivate : ShowNoActivate);
        // Cloaked by Windows, as a window on another virtual desktop is.
        public void Cloak(bool cloaked) { var value = cloaked ? 1 : 0; DwmSetWindowAttribute(Handle, 13, ref value, sizeof(int)); }
        // Kept out of screenshots, as a password manager keeps its window (WDA_EXCLUDEFROMCAPTURE).
        public void ExcludeFromCapture(bool excluded) => SetWindowDisplayAffinity(Handle, excluded ? 0x11u : 0);
        public void Dispose() { cover.Close(); Window.Close(); }
        private const int ShowNoActivate = 4, ShowMinimizedNoActivate = 7;
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
        [System.Runtime.InteropServices.DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
    }
    // The size of a PNG and whether every pixel has this colour.
    private static (int Width, int Height, bool Plain) PictureOf(string file, System.Windows.Media.Color colour)
    {
        var frame = BitmapDecoder.Create(new MemoryStream(File.ReadAllBytes(file)), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        var pixels = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var data = new int[pixels.PixelWidth * pixels.PixelHeight]; pixels.CopyPixels(data, pixels.PixelWidth * 4, 0);
        var expected = colour.R << 16 | colour.G << 8 | colour.B;
        return (pixels.PixelWidth, pixels.PixelHeight, data.All(pixel => (pixel & 0xFFFFFF) == expected));
    }
}
