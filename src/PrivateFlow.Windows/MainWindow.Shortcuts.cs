using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using PrivateFlow.Core;
using Brush = System.Windows.Media.Brush;
using TextBox = System.Windows.Controls.TextBox;

namespace PrivateFlow.Windows;

public partial class MainWindow
{
    private void ModeChanged(object sender, RoutedEventArgs e)
    {
        ShortcutFeedback.Text = SelectedShortcutBehavior() == ShortcutBehavior.HoldToTalk
            ? "Hold to record, release to finish"
            : "Press once to record, again to finish";
        PreferenceEdited();
    }

    private (TextBox Field, TextBlock Line) ShortcutRow(string key) => key switch
    {
        DictationHintKey or DictationRejectedKey => (ShortcutBox, ShortcutHintLine),
        MeetingHintKey or MeetingRejectedKey => (MeetingShortcutBox, MeetingShortcutHintLine),
        MarkHintKey or MarkRejectedKey => (MarkShortcutBox, MarkShortcutHintLine),
        SwitchOutputHintKey or SwitchOutputRejectedKey => (SwitchOutputShortcutBox, SwitchOutputShortcutHintLine),
        MemoHintKey or MemoRejectedKey => (MemoShortcutBox, MemoShortcutHintLine),
        _ => throw new ArgumentOutOfRangeException(nameof(key))
    };

    private string ShortcutKeyOf(object field) => field == ShortcutBox ? DictationHintKey
        : field == MeetingShortcutBox ? MeetingHintKey : field == MarkShortcutBox ? MarkHintKey : field == SwitchOutputShortcutBox ? SwitchOutputHintKey : MemoHintKey;

    private void BeginShortcut(object sender, KeyboardFocusChangedEventArgs e)
    {
        var field = (TextBox)sender;
        ShowShortcutHint(ShortcutKeyOf(field), "Press the new combination. Esc cancels" +
            (field == ShortcutBox || field.Text == "Not set" ? "." : ", Backspace removes it."));
    }

    private readonly HashSet<TextBox> rejectedShortcuts = [];

    private void EndShortcut(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!rejectedShortcuts.Contains((TextBox)sender)) ShowShortcutHint(ShortcutKeyOf(sender), null);
    }

    private void DisplayModifiers(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (!rejectedShortcuts.Contains((TextBox)sender) && HoldsOnlyModifiers(e) && ((TextBox)sender).IsKeyboardFocusWithin && ShortcutRow(ShortcutKeyOf(sender)).Line.Visibility == Visibility.Visible)
            RenderShortcut((TextBox)sender, true);
    }

    private void RenderShortcut(TextBox field, bool listening)
    {
        var hint = new WrapPanel();
        if (listening)
        {
            var held = ModifierNames((uint)Keyboard.Modifiers);
            WorkspacePages.KeyHint(hint, "", held, held.Count == 0 ? "Press the keys…" : "+ …");
        }
        else if (field.Text == "Not set") hint.Children.Add(new TextBlock { Text = "Set shortcut", Margin = new(6, 0, 6, 0) });
        else WorkspacePages.KeyHint(hint, "", field.Text.Split(" + "), "");
        field.Tag = hint;
    }

    private void ShowShortcutHint(string key, string? hint)
    {
        var (field, line) = ShortcutRow(key);
        var rejected = key is DictationRejectedKey or MeetingRejectedKey or MarkRejectedKey or MemoRejectedKey or SwitchOutputRejectedKey;
        if (rejected) rejectedShortcuts.Add(field); else rejectedShortcuts.Remove(field);
        RenderShortcut(field, !rejected && hint is not null);
        line.Text = hint ?? "";
        line.Foreground = (Brush)FindResource("Muted");
        line.Visibility = hint is null ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetHelpText(field, hint ?? "Press a combination to change this shortcut.");
    }

    private void RejectShortcut(string key, string title, string text)
    {
        ShowShortcutHint(key, $"{title}. {text}");
        ShortcutRow(key).Line.Foreground = (Brush)FindResource("DangerText");
        Announcements.Say(this, $"{title}. {text}", key);
    }
}
