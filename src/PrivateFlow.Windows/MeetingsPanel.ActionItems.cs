using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using PrivateFlow.Core;
using CheckBox = System.Windows.Controls.CheckBox;
using RadioButton = System.Windows.Controls.RadioButton;
using Brush = System.Windows.Media.Brush;

namespace PrivateFlow.Windows;

// The action items of every kept meeting, shown on the History page in place of a meeting: those of the notes each meeting shows, with
// owner, due date, the meeting and a link to the cited row, and a done mark the user sets, stored in that meeting's own file.
internal sealed partial class MeetingsPanel
{
    private readonly RadioButton actionItemsEntry = new() { Style = WorkspacePages.Theme("Tab"), GroupName = "HistoryView", Padding = new(2, 3, 2, 3), HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch };
    private readonly RadioButton openItemsTab = ActionItemsFilter("Open"), allItemsTab = ActionItemsFilter("All");
    private readonly TextBlock actionItemsSummary = new() { Style = WorkspacePages.Theme("RowDescription") };
    private readonly TextBlock actionItemsEmpty = new() { Style = WorkspacePages.Theme("HintNote"), Margin = new(0, 40, 0, 28) };
    private readonly StackPanel actionItemRows = new();
    private Border actionItemsCard = null!;
    private FrameworkElement actionItemsPane = null!;
    // The rule-based notes of an hour-long meeting take about a tenth of a second to build, so each meeting's items are read again only
    // when what its notes read changes.
    private readonly ActionItemsCache actionItemsCache = new();
    private int meetingsBeingRead;
    private const string DoneNotSavedKey = "action-item-not-saved", NotReadKey = "action-items-not-read";
    private bool ShowingActionItems => actionItemsEntry.IsChecked == true;

    private static RadioButton ActionItemsFilter(string name) => new() { Style = WorkspacePages.Theme("Tab"), Content = name, GroupName = "ActionItemsFilter" };

    private FrameworkElement BuildActionItems()
    {
        actionItemsEntry.Content = "Action items";
        AutomationProperties.SetName(actionItemsEntry, "Action items of all meetings");
        actionItemsEntry.Checked += (_, _) => OpenActionItems();
        openItemsTab.IsChecked = true;
        openItemsTab.Checked += (_, _) => RenderActionItems(); allItemsTab.Checked += (_, _) => RenderActionItems();
        AutomationProperties.SetName(openItemsTab, "Open action items only"); AutomationProperties.SetName(allItemsTab, "All action items");
        var heading = WorkspacePages.Stack(new TextBlock { Text = "Action items", FontSize = 17, FontWeight = FontWeights.SemiBold }, actionItemsSummary);
        var tabs = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new(0, 16, 0, 12), Children = { openItemsTab, allItemsTab } };
        actionItemsCard = new Border { Style = WorkspacePages.Theme("Card"), Child = actionItemRows };
        AutomationProperties.SetName(actionItemRows, "Action items");
        var source = new TextBlock { Style = WorkspacePages.Theme("RowDescription"), Margin = new(2, 12, 0, 0),
            Text = "From the notes each meeting shows: those a model wrote when you had them written, otherwise those built by rules on this PC. Done marks are saved with their meeting and deleted with it; an item the notes word differently or that cites other rows shows as open again." };
        var pane = new DockPanel { Visibility = Visibility.Collapsed };
        DockPanel.SetDock(heading, Dock.Top); DockPanel.SetDock(tabs, Dock.Top);
        pane.Children.Add(heading); pane.Children.Add(tabs);
        pane.Children.Add(new ScrollViewer { Style = WorkspacePages.Theme("PageScroll"), Content = WorkspacePages.Stack(actionItemsCard, actionItemsEmpty, source) });
        actionItemsPane = pane;
        return pane;
    }
    // The left pane's entry was chosen: the action items show instead of the meeting, whose unsaved edits stay until it is shown again.
    private void OpenActionItems()
    {
        Show(actionItemsPane, true); Show(selectedPane, false); Show(noSelection, false);
        listing = true;
        try { list.SelectedItem = null; }
        finally { listing = false; }
        Board.Refresh();
        _ = ReadActionItemsAsync();
    }
    private void CloseActionItems() { meetingsEntry.IsChecked = true; actionItemsEntry.IsChecked = false; Show(actionItemsPane, false); }
    private void FollowActionItems() { if (ShowingActionItems || History.IsVisible) _ = ReadActionItemsAsync(); }
    // Every kept meeting but the one recording now, which cannot be opened.
    private MeetingDocument[] ActionItemMeetings() => [.. documents.Where(document => document.Id != capture?.Document.Id)];

    private int actionReadVersion;
    private async Task ReadActionItemsAsync()
    {
        var version = ++actionReadVersion;
        var (reading, changed) = actionItemsCache.Begin(ActionItemMeetings());
        ActionItemsCache.Found[] read = [];
        if (changed.Length > 0)
        {
            meetingsBeingRead = changed.Length; RenderActionItems();
            // The page edits the shown meeting in place, so the worker reads copies.
            var copies = new List<(MeetingDocument Document, string Key)>(changed.Length);
            var copying = System.Diagnostics.Stopwatch.StartNew();
            foreach (var found in changed)
            {
                copies.Add((JsonSerializer.Deserialize<MeetingDocument>(JsonSerializer.SerializeToUtf8Bytes(found.Document))!, found.Key));
                if (copying.ElapsedMilliseconds < 20) continue;
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                if (version != actionReadVersion || quitting) return;
                copying.Restart();
            }
            read = await Task.Run(() => ActionItemsCache.Read(copies));
            // A newer read started meanwhile reads these meetings again and shows what it finds.
            if (!actionItemsCache.Keep(reading, read)) return;
        }
        // Also when an older read still runs: this one has everything it lists. A meeting that could not be read is read again next time.
        var failures = read.Where(found => found.Failure is not null).ToArray();
        if (failures.Length > 0)
            historyNotices.Report(new(NotReadKey, NoticeKind.Error, "Some action items could not be read",
                $"The notes of “{changed.First(found => found.Document.Id == failures[0].MeetingId).Document.Title}”{(failures.Length > 1 ? $" and {failures.Length - 1} more" : "")} could not be read, so their items are missing from the list."));
        else historyNotices.Clear(NotReadKey);
        meetingsBeingRead = 0;
        RenderActionItems();
    }

    // The items as last read, with the marks the meetings hold now.
    private (IReadOnlyList<ActionItem> All, IReadOnlyList<ActionItem> Shown) ListedActionItems()
    {
        var all = ActionItems.Across(ActionItemMeetings(), false, actionItemsCache.Of);
        return (all, openItemsTab.IsChecked == true ? [.. all.Where(item => !item.Done)] : all);
    }
    private void RenderActionItems()
    {
        var (all, shown) = ListedActionItems();
        var open = all.Count(item => !item.Done); var meetings = all.Select(item => item.MeetingId).Distinct().Count();
        actionItemsEntry.Content = $"Action items {open}";
        AutomationProperties.SetName(actionItemsEntry, $"Action items of all meetings, {open} open");
        if (!ShowingActionItems) return;
        static string Count(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{count} {many}";
        actionItemsSummary.Text = meetingsBeingRead > 0 ? $"Reading the notes of {Count(meetingsBeingRead, "meeting", "meetings")}…"
            : all.Count == 0 ? "No action items yet." : $"{Count(open, "open item", "open items")} of {all.Count}, from {Count(meetings, "meeting", "meetings")}";
        actionItemRows.Children.Clear();
        var now = DateTimeOffset.Now;
        foreach (var item in shown) actionItemRows.Children.Add(ActionItemRow(item, now));
        if (actionItemRows.Children.Count > 0) ((Border)actionItemRows.Children[0]).BorderThickness = new(0);
        Show(actionItemsCard, shown.Count > 0);
        actionItemsEmpty.Text = meetingsBeingRead > 0 && all.Count == 0 ? "" : documents.Count == 0 ? "No meetings yet. The action items of recorded meetings appear here."
            : all.Count == 0 ? "The notes of your meetings name no action items." : "Every action item is done. All lists them with their done marks.";
        Show(actionItemsEmpty, shown.Count == 0 && actionItemsEmpty.Text.Length > 0);
    }
    private Border ActionItemRow(ActionItem item, DateTimeOffset now)
    {
        var done = new CheckBox { Style = WorkspacePages.Theme("SelectionBox"), Focusable = true, IsChecked = item.Done, IsEnabled = !IsRecording, VerticalAlignment = VerticalAlignment.Top, Margin = new(0, 2, 14, 0),
            ToolTip = IsRecording ? "Done marks wait while a meeting records or a transcript is finished." : item.Done ? "Mark as open" : "Mark as done" };
        AutomationProperties.SetName(done, "Done: " + item.Text); ToolTipService.SetShowOnDisabled(done, true);
        // Checked and Unchecked, not Click, so the toggle of a screen reader marks the item too.
        done.Checked += (_, _) => SetActionItemDone(item, true); done.Unchecked += (_, _) => SetActionItemDone(item, false);
        var text = new TextBlock { Text = item.Text, FontSize = 13.5, TextWrapping = TextWrapping.Wrap, Foreground = WorkspacePages.Theme<Brush>(item.Done ? "Muted" : "Ink") };
        if (item.Done) text.TextDecorations = TextDecorations.Strikethrough;
        var details = new TextBlock { Style = WorkspacePages.Theme("RowDescription") };
        var parts = new List<string>();
        if (item.Owner is { } owner) parts.Add("Owner: " + owner);
        if (item.Due is { } due) parts.Add("Due: " + due + (item.DueDay is { } day ? $" ({day.ToString("ddd d MMM", CultureInfo.InvariantCulture)})" : ""));
        if (parts.Count > 0) details.Inlines.Add(new Run(string.Join(" · ", parts) + " · "));
        var link = new Hyperlink(new Run($"{item.MeetingTitle} · {MeetingHistory.When(item.MeetingStarted, now)}" + (item.Citation is { } cited ? " " + cited : "")))
        { Foreground = WorkspacePages.Theme<Brush>("AccentHover"), TextDecorations = null, Cursor = System.Windows.Input.Cursors.Hand, ToolTip = "Open the meeting at this row" };
        link.Click += (_, _) => _ = OpenActionItemAsync(item);
        AutomationProperties.SetName(link, $"Open “{item.MeetingTitle}” at the row of this action item");
        details.Inlines.Add(link);
        var content = new DockPanel();
        DockPanel.SetDock(done, Dock.Left); content.Children.Add(done); content.Children.Add(WorkspacePages.Stack(text, details));
        return new Border { Style = WorkspacePages.Theme("Row"), Child = content };
    }
    // The meeting on the Transcript tab at the item's first cited row; when the row is gone, its Notes tab with the card that says so.
    private async Task OpenActionItemAsync(ActionItem item)
    {
        if (documents.FirstOrDefault(document => document.Id == item.MeetingId) is not { } document) return;
        await OpenAsync(document);
        if (selected?.Id != item.MeetingId || ShowingActionItems)
        {
            // The meeting shown had unsaved edits and stays; the action items stay in view.
            if (ShowingActionItems) { listing = true; try { list.SelectedItem = null; } finally { listing = false; } }
            return;
        }
        notesTab.IsChecked = true;
        if (item.Rows.FirstOrDefault() is { } row) ShowRow(row);
    }
    // Saved into the meeting's file on disk, not into the page's copy, so edits not saved meanwhile stay unsaved; the copies in memory
    // take the new marks, so a later Save edits keeps them.
    private void SetActionItemDone(ActionItem item, bool done)
    {
        if (!IsRecording)
            try
            {
                var stored = archive.Load(item.MeetingId); ActionItems.SetDone(stored, item, done); archive.Save(stored);
                foreach (var listed in documents.Where(listed => listed.Id == item.MeetingId)) listed.DoneActionItems = stored.DoneActionItems;
                if (selected?.Id == item.MeetingId) selected.DoneActionItems = stored.DoneActionItems;
                historyNotices.Clear(DoneNotSavedKey);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException)
            { historyNotices.Report(new(DoneNotSavedKey, NoticeKind.Error, "The done mark was not saved", ex.Message)); }
        if (!ShowingActionItems && selected?.Id == item.MeetingId) UpdateNotes();
        RenderActionItems();
    }
    // What the action items view shows, for the verification.
    internal (bool Shown, string Summary, IReadOnlyList<ActionItem> Items, string? Empty) ActionItemsState =>
        (Shown(actionItemsPane), actionItemsSummary.Text, ListedActionItems().Shown, Shown(actionItemsEmpty) ? actionItemsEmpty.Text : null);
    internal bool ActionItemsRead => meetingsBeingRead == 0 && actionItemsCache.Started;
    internal void ShowActionItems() => actionItemsEntry.IsChecked = true;
    internal void FilterActionItems(bool openOnly) => (openOnly ? openItemsTab : allItemsTab).IsChecked = true;
    internal IReadOnlyList<CheckBox> ActionItemMarks => [.. actionItemRows.Children.OfType<Border>().Select(row => ((DockPanel)row.Child).Children.OfType<CheckBox>().Single())];
    internal IReadOnlyList<Hyperlink> ActionItemLinks => [.. actionItemRows.Children.OfType<Border>().SelectMany(row => ((DockPanel)row.Child).Children.OfType<StackPanel>().Single().Children.OfType<TextBlock>()
        .SelectMany(block => block.Inlines.OfType<Hyperlink>()))];
}
