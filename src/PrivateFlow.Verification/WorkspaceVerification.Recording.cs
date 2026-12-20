using System.IO;
using PrivateFlow.Core;
using PrivateFlow.Windows;

namespace PrivateFlow.Verification;

internal static partial class WorkspaceVerification
{
    internal static async Task VerifyQueuedDictationAsync(System.Windows.Application host)
    {
        try
        {
            if (!App.DiagnosticMode || !Settings.IsolatedRoot) throw new InvalidOperationException("The queue fixture requires an isolated diagnostic folder.");
            var settings = Settings.Load();
            settings.OutputStyle = OutputStyle.LocalPolish;
            settings.LocalPolishModel = LocalPolishModel.PolishModel;
            settings.LocalRewriteEnginePath = Environment.ProcessPath!;
            settings.LocalRewriteModelPath = Path.Combine(Settings.Root, "stand-in.gguf");
            settings.SwitchOutputShortcutKey = 0x78;
            settings.AutoInsert = true;
            settings.SaveAs(settings);
            Directory.CreateDirectory(Path.Combine(Settings.Root, "servers"));
            File.WriteAllText(settings.LocalRewriteModelPath, "load-forever");
            var speech = Path.Combine(Settings.Root, "synthetic.wav");
            await GenerateAsync(speech);
            var main = new MainWindow();
            var microphones = (System.Windows.Controls.ComboBox)main.FindName("Microphones");
            microphones.ItemsSource = new[] { new MicrophoneDevice("", "Synthetic input") };
            microphones.SelectedIndex = 0;
            var dictation = main.Dictation;
            var source = new SyntheticSource(ReadSamples(speech));
            using var notes = await LocalRewriter.EnterAsync(LocalRewriter.NotesTask, null, Timeout.InfiniteTimeSpan, CancellationToken.None);
            await dictation.StartAsync(false, null, _ => source);
            if (!dictation.EscapeRegistered) throw new InvalidOperationException("Escape missing during capture.");
            dictation.SwitchOutput();
            await WaitAsync(() => source.Played, 10);
            dictation.SwitchOutput();
            dictation.Toggle();
            await WaitAsync(() => dictation.IsQueued || !dictation.IsBusy, 60);
            if (!dictation.IsQueued || dictation.EscapeRegistered) throw new InvalidOperationException("Queued polish must release Escape.");
            notes.Dispose();
            await WaitAsync(() => dictation.EscapeRegistered || !dictation.IsBusy, 10);
            if (!dictation.IsQueued || !dictation.EscapeRegistered) throw new InvalidOperationException("Resumed polish must register Escape.");
            dictation.Escape();
            await WaitAsync(() => !dictation.IsBusy, 30);
            if (dictation.EscapeRegistered || dictation.LastResult is not { Final.Length: > 0 } result || Directory.Exists(DictationController.RecordingsFolder)
                || !((System.Windows.Controls.TextBlock)main.FindName("Status")).Text.Contains("Nothing was pasted or copied"))
                throw new InvalidOperationException("Cancelled polish did not keep only the Clean result.");
            var clean = settings.Snapshot();
            clean.OutputStyle = OutputStyle.Clean;
            if ((await DictationPipeline.ProcessAsync(result.Original, clean, CancellationToken.None)).Final != result.Final)
                throw new InvalidOperationException("Clean output differs after cancellation.");
            Console.WriteLine("PASS Deferred Text, Escape release and registration around notes, Clean review after cancellation, no WAV.");
            host.Shutdown(0);
        }
        catch (Exception error) { Console.Error.WriteLine(error); host.Shutdown(1); }
    }

    internal static async Task VerifyRecordingAsync(System.Windows.Application host)
    {
        try
        {
            if (!App.DiagnosticMode || !Settings.IsolatedRoot || Directory.Exists(Settings.Root) && Directory.EnumerateFileSystemEntries(Settings.Root).Any())
                throw new InvalidOperationException("The recording fixture needs a new, empty diagnostic folder.");
            Directory.CreateDirectory(Settings.Root);
            var unused = Path.Combine(Settings.Root, "not-a-model");
            File.WriteAllText(unused, "");
            var settings = new Settings
            {
                SwitchOutputShortcutKey = 0x78, OutputStyle = OutputStyle.Concise, KeepDictationClips = true,
                EnginePath = unused, ModelPath = unused, SpeechPathsCustom = true
            };
            settings.SaveAs(settings);
            var main = new MainWindow();
            var dictation = main.Dictation;
            var chip = (System.Windows.Controls.Button)main.FindName("RecordingOutputChip");
            var microphones = (System.Windows.Controls.ComboBox)main.FindName("Microphones");
            microphones.ItemsSource = new[] { new MicrophoneDevice("", "Synthetic input") };
            microphones.SelectedIndex = 0;
            void Require(bool condition, string description)
            {
                if (!condition) throw new InvalidOperationException(description);
                Console.WriteLine("PASS " + description);
            }
            Require(main.PreferenceControlProblem is null && chip.IsEnabled && !main.DictationSettings().SaveDictationAudio,
                "Text is the default and the output controls are bound.");
            var samples = new float[1607];
            samples[0] = -.25f;
            samples[^1] = .25f;
            var source = new SyntheticSource(samples);
            await dictation.StartAsync(false, null, _ => source);
            await WaitAsync(() => source.Played, 3);
            main.SwitchOutputPressed();
            Require(dictation.CanSwitchOutput && dictation.SavingAudio && chip.Content.ToString()!.Contains("WAV") && !Settings.Load().SaveDictationAudio,
                "A session switch updates the indicator and leaves the saved default alone.");
            dictation.Toggle();
            await WaitAsync(() => !dictation.IsBusy && !dictation.IsRecording, 5);
            var file = Directory.GetFiles(DictationController.RecordingsFolder).Single();
            var saved = File.ReadAllBytes(file);
            Require(saved.Length == 44 + 2 * samples.Length && BitConverter.ToInt16(saved, 44) == -8192 && BitConverter.ToInt16(saved, saved.Length - 2) == 8192
                && dictation.LastResult is null && dictation.LastClip is null && dictation.Memos.List().Count == 0 && !dictation.EscapeRegistered,
                "WAV keeps the entire synthetic recording with unusable speech files and creates no transcript, memo or test clip.");
            main.SwitchOutputPressed();
            Require(Settings.Load().SaveDictationAudio, "An idle switch persists the new default.");
            File.Delete(unused);
            await dictation.StartAsync(false, null, _ => new SyntheticSource(samples));
            Require(dictation.SavingAudio && dictation.EscapeRegistered, "Audio-only recording starts without installed speech recognition.");
            await dictation.CancelAsync();
            Require(Directory.GetFiles(DictationController.RecordingsFolder).Length == 1 && !dictation.IsRecording && !dictation.IsBusy
                && !dictation.EscapeRegistered, "Cancellation releases the session without saving another file.");
            main.SwitchOutputPressed();
            Require(!Settings.Load().SaveDictationAudio, "Switching back to Text persists.");
            host.Shutdown(0);
        }
        catch (Exception error) { Console.Error.WriteLine(error); host.Shutdown(1); }
    }
}
