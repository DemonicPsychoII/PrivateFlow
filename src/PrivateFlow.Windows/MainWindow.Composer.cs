using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using PrivateFlow.Core;
using Brush = System.Windows.Media.Brush;

namespace PrivateFlow.Windows;

internal sealed class LevelMeter : AnimatedWave
{
    private const int Count = 9;
    private LevelRipple levels = new(Count);
    private readonly double[] heights = new double[Count];
    public LevelMeter()
    {
        Width = 43;
        Height = 20;
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) Start();
            else { Stop(); levels = new(Count); Array.Clear(heights); InvalidateVisual(); }
        };
    }
    public void Push(float level) { if (Running) levels.Push(level); }
    public override void Advance(double seconds)
    {
        levels.Advance(seconds);
        var moved = false;
        for (var index = 0; index < Count; index++)
            moved |= WaveBars.Approach(heights, index, levels[SystemParameters.ClientAreaAnimation ? index : 0], seconds);
        if (moved) InvalidateVisual();
    }
    protected override void OnRender(DrawingContext drawing)
    {
        for (var index = 0; index < Count; index++)
        {
            var height = Math.Max(3, heights[index] * ActualHeight);
            drawing.DrawRoundedRectangle(WorkspacePages.Theme<Brush>("Ink"), null, new Rect(index * 5, (ActualHeight - height) / 2, 3, height), 1.5, 1.5);
        }
    }
}

public partial class MainWindow
{
    private void ResultMenuClick(object sender, RoutedEventArgs e)
    {
        ResultMenu.ContextMenu.PlacementTarget = ResultMenu;
        ResultMenu.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        ResultMenu.ContextMenu.IsOpen = true;
    }

    private void TranscriptChanged(object sender, TextChangedEventArgs e)
    {
        if (CopyButton is null) return;
        var empty = Transcript.Text.Length == 0;
        ResultMenu.IsEnabled = Transcript.IsEnabled && (!empty || dictation?.LastResult is not null);
        CopyButton.IsEnabled = ExportButton.IsEnabled = !empty && Transcript.IsEnabled;
        DictationHint.Visibility = empty || !Transcript.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        if (empty) ResultPrivacy.Visibility = Visibility.Collapsed;
    }

    void IDictationView.ShowDestination(Settings snapshot, bool memo, string? application, ActivationShortcut? shortcut)
    {
        var waveFile = snapshot.SaveDictationAudio && !memo;
        Status.Text = memo ? "Recording a memo" : waveFile ? "Recording WAV" : "Recording";
        if (dictation.IsStarting) RecordingTime.Text = "0:00";
        ShowRecordingOutput(waveFile, dictation.CanSwitchOutput);
        RecordingOutputChip.Visibility = PasteChip.Visibility = memo ? Visibility.Collapsed : Visibility.Visible;
        LanguageChip.Visibility = OutputChip.Visibility = waveFile || memo ? Visibility.Collapsed : Visibility.Visible;
        PasteChipText.Text = waveFile ? snapshot.AutoInsert ? "Paste path" : "Copy path" : snapshot.AutoInsert ? "Paste into the field" : "Review first";
        AutomationProperties.SetName(PasteChip, PasteChipText.Text);
        Placeholder.Text = waveFile ? "Recording audio on this PC…" : "Listening…";
        ShortcutNote.Text = memo ? "Saved here as a voice memo. Never pasted."
            : waveFile ? application is null ? "The WAV path will be copied when you stop." : $"Paste WAV path into {application}"
            : !snapshot.AutoInsert ? "Review the text here when you finish."
            : application is null ? "No safe paste target. The text will be available here."
            : $"Paste target · {application}";
        RecordingPrivacy.Text = $"Text and your vocabulary go to {ApiHost(snapshot)}, never audio.";
        RecordingPrivacy.Visibility = !waveFile && snapshot.OutputStyle == OutputStyle.Concise && !snapshot.LiteralMode ? Visibility.Visible : Visibility.Collapsed;
        Announcements.Say(this, $"{Status.Text}. {ShortcutNote.Text} " + (RecordingPrivacy.Visibility == Visibility.Visible ? RecordingPrivacy.Text : ""), "Recording");
        var finish = shortcut ?? (memo ? activeMemoShortcut : activeShortcut);
        WorkspacePages.KeyHint(ShortcutHint, shortcut.HasValue && snapshot.ShortcutBehavior == ShortcutBehavior.HoldToTalk ? "Release" : "",
            finish.HasValue ? ShortcutName(finish.Value).Split(" + ") : [], finish.HasValue ? "to finish" : "Stop to finish");
        WorkspacePages.KeyHintAppend(ShortcutHint, "Esc", "cancels");
    }

    void IDictationView.ShowLevel(double seconds, float level)
    {
        RecordingTime.Text = WorkspacePages.Elapsed(seconds);
        if (level > 0) DictationLevel.Push(level);
    }

    private void ShowComposerActivity(bool? recording)
    {
        var idle = recording is null;
        navigationItems.First(item => item.Title == "Dictate").RecordingTime = recording == true ? "REC" : null;
        DictationDot.Fill = (Brush)FindResource(recording switch { true => "Recording", false => "WarningText", null => "Ready" });
        RecordingMeter.Visibility = recording == true ? Visibility.Visible : Visibility.Collapsed;
        MemoButton.Visibility = idle ? Visibility.Visible : Visibility.Collapsed;
        ImportButton.Visibility = idle ? Visibility.Visible : Visibility.Collapsed;
        Transcript.IsEnabled = idle;
        ResultMenu.IsEnabled = idle && (Transcript.Text.Length > 0 || dictation.LastResult is not null);
        Transcript.Visibility = idle ? Visibility.Visible : Visibility.Collapsed;
        CopyButton.IsEnabled = ExportButton.IsEnabled = idle && Transcript.Text.Length > 0;
        DictationHint.Visibility = !idle || Transcript.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Changes.Visibility = idle && Comparison.Inlines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ResultPrivacy.Visibility = idle && Transcript.Text.Length > 0 && dictation.LastResult is not null ? Visibility.Visible : Visibility.Collapsed;
        if (recording != true) ShortcutHint.Children.Clear();
        if (recording == false)
        {
            RecordingOutputChip.IsEnabled = false;
            Placeholder.Text = dictation.SavingAudio ? "Saving WAV…" : "Transcribing…";
            ShortcutNote.Text = "";
        }
        if (!idle) return;
        RecordingPrivacy.Visibility = Visibility.Collapsed;
        RecordingOutputChip.Visibility = PasteChip.Visibility = Visibility.Visible;
        Placeholder.Text = "Your dictation appears here.";
        UpdateShortcutHint();
    }

    private void ShowComparison(string original, string final)
    {
        var host = dictation.LastResult?.ApiHost;
        ResultIcon.Data = (Geometry)FindResource(host is null ? "IconShield" : "IconApi");
        ResultIcon.Stroke = (Brush)FindResource(host is null ? "OnThisPc" : "DangerText");
        ResultDestination.Text = host is null ? "" : dictation.LastResult?.Notice is null ? $"Sent to {host}" : $"API attempted · {host}";
        ResultPrivacy.ToolTip = host is null ? "This text stayed on this PC" : ResultDestination.Text;
        AutomationProperties.SetName(ResultPrivacy, ResultPrivacy.ToolTip.ToString());
        ResultPrivacy.Visibility = final.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Comparison.Inlines.Clear();
        UpdateShortcutHint();
        Changes.Visibility = original == final ? Visibility.Collapsed : Visibility.Visible;
        Diff.IsExpanded = false;
        if (original == final) return;

        // Limit the word alignment table for long imported recordings.
        var before = original.Split(' ');
        var after = final.Split(' ');
        if ((long)(before.Length + 1) * (after.Length + 1) > 250000)
        {
            Diff.Header = "Changes from original";
            Comparison.Text = TextDifference.Describe(original, final);
            return;
        }
        var lengths = new int[before.Length + 1, after.Length + 1];
        for (var left = before.Length - 1; left >= 0; left--)
            for (var right = after.Length - 1; right >= 0; right--)
                lengths[left, right] = before[left] == after[right] ? 1 + lengths[left + 1, right + 1]
                    : Math.Max(lengths[left + 1, right], lengths[left, right + 1]);

        int start = 0, end = 0, changes = 0;
        while (start < before.Length || end < after.Length)
        {
            if (start < before.Length && end < after.Length && before[start] == after[end])
            {
                Comparison.Inlines.Add(new Run(before[start++] + " ") { Foreground = (Brush)FindResource("Secondary") });
                end++;
                continue;
            }
            changes++;
            while (start < before.Length && (end == after.Length || before[start] != after[end] && lengths[start + 1, end] >= lengths[start, end + 1]))
                Comparison.Inlines.Add(new Run(before[start++] + " ") { Foreground = (Brush)FindResource("DangerText"), TextDecorations = TextDecorations.Strikethrough });
            while (end < after.Length && (start == before.Length || before[start] != after[end] && lengths[start + 1, end] < lengths[start, end + 1]))
                Comparison.Inlines.Add(new Run(after[end++] + " ") { Foreground = (Brush)FindResource("OnThisPc"), TextDecorations = TextDecorations.Underline });
        }
        Diff.Header = changes == 1 ? "1 change from what you said" : $"{changes} changes from what you said";
    }
}
