using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PrivateFlow.Core;
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;
using DataGrid = System.Windows.Controls.DataGrid;
using ListBox = System.Windows.Controls.ListBox;
using ListBoxItem = System.Windows.Controls.ListBoxItem;
using CheckBox = System.Windows.Controls.CheckBox;
using RadioButton = System.Windows.Controls.RadioButton;
using MenuItem = System.Windows.Controls.MenuItem;
using Binding = System.Windows.Data.Binding;
using Brush = System.Windows.Media.Brush;

namespace PrivateFlow.Windows;

// The History page: past meetings on the left, the selected one on the right with its transcript and notes, one search over all.
internal sealed partial class MeetingsPanel
{
    // The meetings as last read from disk; the selected one is the object the page edits, so unsaved edits survive a refresh.
    private List<MeetingDocument> documents = [];
    // Let WPF create and recycle only the visible rows. Each recycled container takes all its state from its current meeting.
    private sealed class HistoryList : ListBox
    {
        public Action<ListBoxItem, MeetingDocument>? Prepare { get; set; }
        protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
        {
            base.PrepareContainerForItemOverride(element, item);
            Prepare?.Invoke((ListBoxItem)element, (MeetingDocument)item);
        }
    }
    private readonly HistoryList list = new() { Margin = new(8, 4, 8, 8) };
    private readonly TextBlock emptyArchive = new() { Style = WorkspacePages.Theme("RowDescription"), Margin = new(18, 12, 18, 0) };
    private readonly DispatcherTimer searchDelay = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private CancellationTokenSource? searchWork;
    internal bool SearchPending => searchDelay.IsEnabled || searchWork is not null;
    private readonly TextBox search = new() { Style = WorkspacePages.Theme("PageSearchBox"), Margin = new(8, 10, 8, 8), Tag = "Search all meetings" };
    private readonly CheckBox searchSelectedOnly = new() { Content = "Only this meeting", Foreground = WorkspacePages.Theme<Brush>("Secondary"), Margin = new(0, 0, 14, 0), Visibility = Visibility.Collapsed };
    private readonly RadioButton transcriptTab = Tab("Transcript"), notesTab = Tab("Notes");
    private readonly TextBlock selectedTitle = new() { FontSize = 16, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    // Rename edits the title in place of the heading; Enter or Rename saves it at once, Escape or Cancel leaves it as it was.
    // No taller than the title with its edit button, so the lines below stay where they are.
    private readonly TextBox titleEditor = new() { FontSize = 16, FontWeight = FontWeights.SemiBold, Padding = new(8, 2, 8, 2) };
    private FrameworkElement titleLine = null!, titleEditLine = null!;
    // The meeting whose title is being edited; another meeting shown ends the edit without renaming.
    private string? renamingId;
    private readonly TextBlock selectedDetails = new() { Style = WorkspacePages.Theme("RowDescription") };
    // The History page's own notices, such as a failed Delete expired meetings, above the meeting shown or the hint to choose one. Notices
    // about one meeting belong to it: the selected meeting's under its heading on both tabs, those about its notes on the Notes tab. They
    // stay with their meeting while another is selected and show again when it is.
    private readonly NoticeStack historyNotices = new("History notices"), selectedNotices = new("Meeting notices") { Margin = new(0, 12, 0, 0) },
        notesNotices = new("Notes notices");
    private readonly Dictionary<string, (NoticeList Meeting, NoticeList Notes)> meetingLists = [];
    private static readonly NoticeList NoMeeting = new();
    private const string UnfinishedKey = "history-unfinished", UnsavedEditsKey = "history-unsaved-edits", EditsKeptKey = "history-edits-kept",
        NotesBeingWrittenKey = "notes-being-written", RowGoneKey = "notes-row-gone", NotRenamedKey = "history-not-renamed", CopyFailedKey = "history-copy-failed",
        ScreenshotNotOpenedKey = "notes-screenshot-not-opened", VocabularyNotAddedKey = "history-vocabulary-not-added", DamagedKey = "history-damaged";
    private const string CopyTranscriptLabel = "Copy transcript", CopyNotesLabel = "Copy notes";
    // Puts text the user asked to copy on the clipboard as plain text, as Copy text on Dictate does. The verification host sets a
    // stand-in, so its checks never write the clipboard of the desktop they run on.
    internal Action<string> WriteClipboard { get; set; } = System.Windows.Clipboard.SetText;
    // Names and terms found in the saved edits of each meeting and not added yet; its card offers them until they are added or it is dismissed.
    private readonly Dictionary<string, List<string>> vocabularyOffers = [];
    private readonly TranscriptOffers transcriptOffers = new();
    // Stores offered names and terms in the vocabulary and returns the status line; the workspace sets it. Without it nothing is offered.
    internal Func<IReadOnlyList<string>, string>? AddToVocabulary { get; set; }
    private readonly TextBlock noSelection = new() { Style = WorkspacePages.Theme("HintNote"), Text = "Choose a meeting on the left to read and edit its transcript and notes." };
    private readonly DataGrid segments;
    private readonly HashSet<MeetingSegment> hitRows = [];
    private readonly Button saveEdits, export, copy, more, deleteExpired, writeNotes, cancelNotes, rename, saveTitle, cancelTitle;
    private readonly MenuItem retranscribe, deleteMeeting;
    private FrameworkElement selectedPane = null!, transcriptView = null!, notesView = null!;
    private readonly System.Windows.Shapes.Path writerIcon = new() { Style = WorkspacePages.Theme("Icon"), Margin = new(0, 0, 6, 0) };
    private readonly TextBlock notesWrittenBy = new() { Style = WorkspacePages.Theme("RowDescription"), Margin = new(0) };
    private readonly TextBlock notesDestination = new() { Style = WorkspacePages.Theme("RowDescription") }, notesProgress = new() { Style = WorkspacePages.Theme("RowDescription"), Margin = new(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
    private FrameworkElement writeNotesRow = null!, notesProgressRow = null!, writtenByRow = null!;
    // Read-only, with its citations as links to the transcript rows; the text stays selectable for copying.
    private readonly System.Windows.Controls.RichTextBox notesText = new()
    {
        IsReadOnly = true, IsDocumentEnabled = true, Background = System.Windows.Media.Brushes.Transparent, BorderThickness = new(0), Padding = new(12, 14, 12, 14),
        Foreground = WorkspacePages.Theme<Brush>("Ink"), VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
    };
    // The notes text as the Notes tab shows it, for the verification.
    private string notesShown = "";
    private readonly DispatcherTimer notesTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    // The install of the meeting notes model, offered here while the Local model style lacks it and next to that style under Settings →
    // Models; Settings → Models runs it. Nothing is downloaded before one of them is pressed; the setup script pins and verifies every download.
    private readonly NotesModelInstall notesInstall;
    private readonly Border notesModelMissing;
    internal static string NotesInstallLabel => $"Install the meeting notes model ({SpeechRuntime.Gigabytes(MeetingNotesModel.DownloadBytes)} GB)";
    private static string NotesInstallOffer =>
        $"Install downloads Qwen3.5-4B and llama.cpp once, about {SpeechRuntime.Gigabytes(MeetingNotesModel.DownloadBytes)} GB, pinned and verified; nothing is downloaded before you press it.";
    // Null asks the chosen notes model. The verification host sets a stand-in, so it never reaches a real model.
    internal Func<string, string, CancellationToken, Task<string>>? CompleteNotes { get; set; }
    private readonly Action openNotesSettings;
    private CancellationTokenSource? notesCancellation;
    private Task notesWriting = Task.CompletedTask;
    private MeetingDocument? notesMeeting;
    private DateTime notesStarted;
    // How the last press of Write notes for each meeting ended when it stored no notes; it lasts until the next press for that meeting or
    // until its card is dismissed.
    private readonly Dictionary<string, NotesRun> notesRuns = [];
    private bool listing;
    private readonly Border retention = new() { BorderBrush = WorkspacePages.Theme<Brush>("Line"), BorderThickness = new(0, 1, 0, 0), Padding = new(6, 8, 6, 0), Margin = new(8, 0, 8, 10) };
    private readonly TextBlock expiredCount = WorkspacePages.Description("");
    private readonly TextBlock editCount = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Border editBar = new() { Style = WorkspacePages.Theme("Card"), Padding = new(12, 7, 8, 7), Margin = new(0, 8, 0, 0), BorderBrush = WorkspacePages.Theme<Brush>("ControlEdge") };
    private readonly RadioButton meetingsEntry = new() { Style = WorkspacePages.Theme("Tab"), GroupName = "HistoryView", Padding = new(6, 3, 6, 3), IsChecked = true };
    internal int SearchHitCount(string meetingId) => hits.TryGetValue(meetingId, out var rows) ? rows.Count : 0;
    private IReadOnlyDictionary<string, IReadOnlyList<MeetingSegment>> hits = new Dictionary<string, IReadOnlyList<MeetingSegment>>();
    private bool Searching => search.Text.Trim().Length > 0;

    private static RadioButton Tab(string name) => new() { Style = WorkspacePages.Theme("Tab"), Content = name, GroupName = "HistoryTab" };
    private static void Show(UIElement element, bool visible) => element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    private FrameworkElement BuildHistory()
    {
        AutomationProperties.SetName(search, "Search meetings");
        AutomationProperties.SetName(searchSelectedOnly, "Search only the selected meeting");
        AutomationProperties.SetName(list, "Past meetings");
        AutomationProperties.SetName(notesText, "Meeting notes");
        searchDelay.Tick += (_, _) => Search();
        search.TextChanged += (_, _) =>
        {
            searchWork?.Cancel();
            // Hidden, the toggle would limit the next search without showing it.
            searchDelay.Stop();
            Show(searchSelectedOnly, Searching);
            if (Searching) searchDelay.Start();
            else if (searchSelectedOnly.IsChecked == true) searchSelectedOnly.IsChecked = false;
            else Search();
        };
        searchSelectedOnly.Checked += (_, _) => Search(); searchSelectedOnly.Unchecked += (_, _) => Search();
        searchSelectedOnly.Margin = new(8, 0, 8, 8);
        // Implicit styles match the exact control type, so HistoryList needs the ListBox style explicitly.
        list.SetResourceReference(FrameworkElement.StyleProperty, typeof(ListBox));
        list.Prepare = PrepareEntry;
        list.SelectionChanged += (_, _) => { if (!listing && list.SelectedItem is MeetingDocument document) _ = OpenAsync(document); };

        var left = new DockPanel();
        deleteExpired.Margin = new(6, 0, 0, 0);
        DockPanel.SetDock(deleteExpired, Dock.Right);
        retention.Child = new DockPanel { Children = { deleteExpired, expiredCount } };
        DockPanel.SetDock(search, Dock.Top); left.Children.Add(search);
        DockPanel.SetDock(searchSelectedOnly, Dock.Top); left.Children.Add(searchSelectedOnly);
        VirtualizingPanel.SetIsVirtualizing(list, true);
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(list, ScrollUnit.Pixel);
        ScrollViewer.SetCanContentScroll(list, true);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        DockPanel.SetDock(retention, Dock.Bottom); left.Children.Add(retention);
        var actionItems = BuildActionItems();
        meetingsEntry.Click += (_, _) =>
        {
            if (selected is not null) Show(selected);
            else { CloseActionItems(); Show(noSelection, true); }
        };
        var views = new Border { Style = WorkspacePages.Theme("Segments"), Margin = new(8, 0, 8, 6),
            Child = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Children = { meetingsEntry, actionItemsEntry } } };
        DockPanel.SetDock(views, Dock.Top); left.Children.Add(views);
        DockPanel.SetDock(emptyArchive, Dock.Top); left.Children.Add(emptyArchive);
        left.Children.Add(list);
        var leftPane = new Border { BorderBrush = WorkspacePages.Theme<Brush>("Line"), BorderThickness = new(0, 0, 1, 0), Background = WorkspacePages.Theme<Brush>("Sidebar"), Child = left };

        var tabs = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        tabs.Children.Add(transcriptTab); tabs.Children.Add(notesTab);
        transcriptTab.IsChecked = true;
        transcriptTab.Checked += (_, _) => ShowTab(); notesTab.Checked += (_, _) => ShowTab();
        var actions = WorkspacePages.Actions(copy, export, more);
        var toolbar = new DockPanel { Margin = new(0, 10, 0, 10) };
        DockPanel.SetDock(actions, Dock.Right); toolbar.Children.Add(actions); toolbar.Children.Add(new Border { Style = WorkspacePages.Theme("Segments"), HorizontalAlignment = System.Windows.HorizontalAlignment.Left, Child = tabs });
        // The edit button follows the title; a title too long for the line is cut with an ellipsis before it.
        var shownTitle = new Grid { HorizontalAlignment = System.Windows.HorizontalAlignment.Left };
        shownTitle.ColumnDefinitions.Add(new ColumnDefinition()); shownTitle.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rename.Margin = new(6, 0, 0, 0); Grid.SetColumn(rename, 1);
        shownTitle.Children.Add(selectedTitle); shownTitle.Children.Add(rename);
        AutomationProperties.SetName(titleEditor, "Title of the selected meeting");
        titleEditor.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Enter) { e.Handled = true; Rename(); }
            else if (e.Key == System.Windows.Input.Key.Escape) { e.Handled = true; CloseTitleEditor(); }
        };
        var editButtons = WorkspacePages.Actions(cancelTitle, saveTitle);
        var editLine = new DockPanel { Visibility = Visibility.Collapsed };
        DockPanel.SetDock(editButtons, Dock.Right); editLine.Children.Add(editButtons); editLine.Children.Add(titleEditor);
        titleLine = shownTitle; titleEditLine = editLine;
        var heading = WorkspacePages.Stack(shownTitle, editLine, selectedDetails, selectedNotices);

        var discard = WorkspacePages.Button("Discard", () => { if (selected is { } document) DiscardEdits(document); }, "Ghost");
        var editActions = WorkspacePages.Actions(discard, saveEdits);
        DockPanel.SetDock(editActions, Dock.Right);
        editBar.Child = new DockPanel { Children = { editActions, new System.Windows.Shapes.Ellipse { Fill = WorkspacePages.Theme<Brush>("Accent"), Width = 8, Height = 8, Margin = new(0, 0, 8, 0) }, editCount } };
        AutomationProperties.SetLiveSetting(editCount, System.Windows.Automation.AutomationLiveSetting.Polite);
        var transcriptDock = new DockPanel();
        DockPanel.SetDock(editBar, Dock.Bottom); transcriptDock.Children.Add(editBar);
        transcriptDock.Children.Add(new Border { Style = WorkspacePages.Theme("Card"), Child = segments });
        transcriptView = transcriptDock;

        var progress = new DockPanel();
        DockPanel.SetDock(cancelNotes, Dock.Right); progress.Children.Add(cancelNotes); progress.Children.Add(notesProgress);
        notesProgressRow = new Border { Style = WorkspacePages.Theme("Card"), Padding = new(16, 10, 10, 10), Margin = new(0, 0, 0, 12), Child = progress, Visibility = Visibility.Collapsed };
        notesDestination.Margin = new(0, 6, 0, 0);
        // While the model installs, its progress stands next to Cancel installing in place of the description.
        var installLine = new DockPanel();
        var (installButton, installProgress) = notesInstall.OnNotesTab;
        DockPanel.SetDock(installButton, Dock.Left); installButton.VerticalAlignment = VerticalAlignment.Center;
        installProgress.Margin = new(16, 0, 0, 0); installProgress.VerticalAlignment = VerticalAlignment.Center;
        installLine.Children.Add(installButton); installLine.Children.Add(installProgress);
        writeNotesRow = new StackPanel { Margin = new(0, 0, 0, 8), Children = { installLine, notesDestination } };
        var writtenBy = new DockPanel { Margin = new(0, 0, 0, 2) };
        DockPanel.SetDock(writeNotes, Dock.Right);
        writtenBy.Children.Add(writeNotes);
        writtenBy.Children.Add(writerIcon);
        writtenBy.Children.Add(notesWrittenBy);
        notesWrittenBy.FontWeight = FontWeights.SemiBold;
        notesWrittenBy.VerticalAlignment = VerticalAlignment.Center;
        writtenByRow = writtenBy;
        notesView = new ScrollViewer
        {
            Style = WorkspacePages.Theme("PageScroll"), Visibility = Visibility.Collapsed,
            Content = WorkspacePages.Stack(notesNotices, ShownTemplateRow(), writtenByRow, writeNotesRow, notesProgressRow, new Border { Style = WorkspacePages.Theme("Card"), Child = notesText })
        };

        var body = new Grid();
        body.Children.Add(transcriptView); body.Children.Add(notesView);
        var right = new DockPanel();
        DockPanel.SetDock(heading, Dock.Top); DockPanel.SetDock(toolbar, Dock.Top);
        right.Children.Add(heading); right.Children.Add(toolbar); right.Children.Add(body);
        selectedPane = right; selectedPane.Visibility = Visibility.Collapsed;
        var meetingArea = new Grid();
        meetingArea.Children.Add(noSelection); meetingArea.Children.Add(selectedPane); meetingArea.Children.Add(actionItems);
        var rightPane = new DockPanel { Margin = new(20, 16, 20, 12) };
        DockPanel.SetDock(historyNotices, Dock.Top); rightPane.Children.Add(historyNotices); rightPane.Children.Add(meetingArea);
        noSelection.VerticalAlignment = VerticalAlignment.Center;

        var page = new Grid();
        page.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(214) });
        page.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(rightPane, 1);
        page.Children.Add(leftPane); page.Children.Add(rightPane);
        notesTimer.Tick += (_, _) => UpdateNotesProgress();
        settings.Saved += () => { ShowRetention(); if (selected is not null) UpdateNotes(); };
        return page;
    }
    private DataGrid TranscriptGrid(bool live = false)
    {
        var grid = WorkspacePages.Grid(new ObservableCollection<MeetingSegment>(), double.NaN);
        grid.CanUserAddRows = false; grid.CanUserDeleteRows = false;
        grid.Columns.Add(new DataGridTextColumn { Header = "Time", Binding = new Binding("Start") { Converter = new ClockTime() }, IsReadOnly = true, Width = 56, ElementStyle = new Style(typeof(TextBlock)) { Setters = { new Setter(TextBlock.ForegroundProperty, WorkspacePages.Theme<Brush>("Muted")) } } });
        grid.Columns.Add(new DataGridTextColumn { Header = "Speaker", Binding = new Binding("Speaker"), Width = 128, ElementStyle = SpeakerStyle() });
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "Transcript", Binding = new Binding("Text"), Width = new(1, DataGridLengthUnitType.Star),
            ElementStyle = new Style(typeof(TextBlock)) { Setters = { new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap) } }
        });
        if (live) { AutomationProperties.SetName(grid, "Live meeting transcript"); return grid; }
        AutomationProperties.SetName(grid, "Meeting transcript rows");
        AutomationProperties.SetHelpText(grid, "Double-click a speaker or transcript cell or press F2 to edit.");
        grid.PreparingCellForEdit += (_, e) =>
        {
            if (e.EditingElement is not TextBox editor || e.Row.Item is not MeetingSegment row) return;
            var speaker = e.Column == grid.Columns[1];
            editor.TextChanged += (_, _) => CountEdits(row, speaker, editor.Text);
        };
        grid.CellEditEnding += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(UpdateSaveEdits));
        // Rows are recycled while scrolling, so each realized row takes its highlight from the current hits.
        grid.LoadingRow += (_, e) => Highlight(e.Row);
        return grid;
    }
    private static readonly DependencyProperty StripeColorProperty =
        DependencyProperty.Register("StripeColor", typeof(System.Windows.Media.Color), typeof(MeetingsPanel));
    private Style SpeakerStyle()
    {
        // A style freezes its drawing brushes unless the colour is bound.
        var systemStripe = new System.Windows.Media.SolidColorBrush();
        BindingOperations.SetBinding(systemStripe, System.Windows.Media.SolidColorBrush.ColorProperty,
            new Binding { Source = this, Path = new PropertyPath(StripeColorProperty) });
        return new Style(typeof(TextBlock))
        {
            Setters =
            {
                new Setter(TextBlock.FontWeightProperty, FontWeights.SemiBold),
                new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap),
                new Setter(TextBlock.ForegroundProperty, WorkspacePages.Theme<Brush>("Ink")),
                new Setter(TextBlock.PaddingProperty, new Thickness(7, 0, 0, 0)),
                new Setter(TextBlock.BackgroundProperty, Stripe(WorkspacePages.Theme<Brush>("Ink")))
            },
            Triggers = { new DataTrigger { Binding = new Binding("Channel"), Value = "system", Setters = { new Setter(TextBlock.BackgroundProperty, Stripe(systemStripe)) } } }
        };
    }
    private static Brush Stripe(Brush colour) => new System.Windows.Media.DrawingBrush(
        new System.Windows.Media.GeometryDrawing(colour, null, new System.Windows.Media.RectangleGeometry(new Rect(0, 0, 3, 14), 1.5, 1.5)))
    {
        ViewportUnits = System.Windows.Media.BrushMappingMode.Absolute, Viewport = new Rect(0, 2, 3, 14)
    };
    private void ShowRetention()
    {
        var days = settings.MeetingRetentionDays;
        var cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days, 1, 3650));
        var count = documents.Count(document => document.Status == "Complete" && MeetingArchive.RetentionStart(document) < cutoff);
        expiredCount.Text = $"{count} {(count == 1 ? "meeting is" : "meetings are")} older than {days} {(days == 1 ? "day" : "days")}";
        Show(retention, count > 0);
    }
    private void Highlight(DataGridRow row)
    {
        if (row.Item is MeetingSegment segment && hitRows.Contains(segment)) row.Background = WorkspacePages.Theme<Brush>("HitRow");
        else row.ClearValue(BackgroundProperty);
    }
    // Seconds into the meeting as 04:10, or 1:02:05 past the hour; empty for a row without a time.
    private sealed class ClockTime : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is double seconds && MeetingMarks.IsValidTime(seconds) ? MeetingMarks.Clock(seconds) : "";
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }

    internal Task ArchiveReady { get; }
    private int refreshVersion;
    private void ReportCleanupPending() =>
        meetingNotices.Report(new("meeting-leftover-audio", NoticeKind.Error, "Some audio is still on this PC",
            "Close other programs using the recordings, then retry. Backups exclude this audio. Private Flow also retries at the next start.",
            Action: new("Retry cleanup", () => _ = RefreshAsync(cleanup: true))));

    internal async Task RefreshAsync(bool startup = false, bool cleanup = false)
    {
        var version = ++refreshVersion;
        try
        {
            var recording = capture?.Document.Id;
            var result = await Task.Run(() =>
            {
                var stored = archive.List(out var unreadable);
                var discarded = startup ? archive.DeleteDiscardedImports(stored) : null;
                if (startup)
                {
                    try { archive.CleanInterruptedRestores(); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                    { discarded ??= ex.Message; }
                }
                if (startup || cleanup) archive.DeleteLeftoverAudio(stored);
                return (stored, unreadable, discarded, unfinished: archive.Unfinished(stored, recording));
            });
            if (quitting) return;
            if (startup) ReportDiscardedImports(result.discarded);
            if (startup || cleanup)
            {
                if (result.stored.Any(document => document.CleanupPending)) ReportCleanupPending();
                else meetingNotices.Clear("meeting-leftover-audio");
            }
            if (version != refreshVersion) return;
            historyNotices.Clear("history-read-failed");
            if (result.unreadable == 0) historyNotices.Clear("history-unreadable");
            else historyNotices.Report(new("history-unreadable", NoticeKind.Warning, $"{result.unreadable} meeting records could not be opened",
                "The original folders have been left in place. Close programs using them and retry, or restore a backup from Import recording.",
                Action: new("Try again", () => _ = RefreshAsync())));
            Refresh(result.stored, result.unfinished);
            if (startup && result.unfinished.Count > 0) notify(UnfinishedSummary(result.unfinished) + " Open Meetings to finish or delete it.", true);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException)
        { historyNotices.Report(new("history-read-failed", NoticeKind.Error, "History could not be read", ex.Message, Action: new("Retry", () => _ = RefreshAsync()))); }
    }
    // stored: every meeting as List() has just read it; the history and the unfinished meetings both come from it.
    private void Refresh(List<MeetingDocument> stored, IReadOnlyList<(MeetingDocument Document, long AudioBytes)> unfinished)
    {
        documents = stored.Select(document => document.Id == selected?.Id ? selected : document).ToList();
        if (selected is not null && !documents.Contains(selected)) ClearSelection();
        DropListsOfDeletedMeetings();
        ShowRetention();
        unfinishedRows.Children.Clear();
        Show(unfinishedSection, unfinished.Count > 0 && !IsRecording);
        unfinishedText.Text = unfinished.Count == 1 ? "1 waits for its final transcript" : $"{unfinished.Count} wait for their final transcripts";
        foreach (var (document, bytes) in unfinished)
        {
            var finish = WorkspacePages.Button("Finish transcript", () => _ = FinishUnfinishedAsync(document.Id), "Small");
            AutomationProperties.SetName(finish, $"Finish transcript of {document.Title}");
            var options = WorkspacePages.Button("•••", () => { }, "Ghost");
            AutomationProperties.SetName(options, $"More actions for {document.Title}");
            options.ContextMenu = new System.Windows.Controls.ContextMenu { PlacementTarget = options };
            void Add(string title, Action run)
            {
                var item = new MenuItem { Header = title };
                item.Click += (_, _) => run();
                options.ContextMenu.Items.Add(item);
            }
            Add("Delete this meeting’s audio", () => _ = DeleteUnfinishedAudioAsync(document.Id));
            if (unfinished.Count > 1)
            {
                Add("Finish all transcripts", () => _ = FinishUnfinishedAsync());
                Add("Delete all unfinished audio", () => _ = DeleteUnfinishedAudioAsync());
            }
            options.Click += (_, _) => options.ContextMenu.IsOpen = true;
            var details = WorkspacePages.Description($"{MeetingHistory.Describe(document, DateTimeOffset.Now)} · {ModelList.Size(bytes)} of audio kept");
            var row = WorkspacePages.Row(WorkspacePages.Stack(details, new TextBlock { Text = document.Title, TextWrapping = TextWrapping.Wrap }), WorkspacePages.Actions(finish, options));
            row.ToolTip = MeetingArchive.DescribeUnfinished(document);
            if (unfinishedRows.Children.Count == 0) row.BorderThickness = new(0);
            unfinishedRows.Children.Add(row);
        }
        Search(false);
        FollowActionItems();
    }
    // Runs the search over the meetings in memory and lists those it finds; without a search every meeting is listed. A new search
    // opens the transcript at the first hit.
    private async void Search(bool scroll = true)
    {
        searchDelay.Stop();
        searchWork?.Cancel();
        searchWork = null;
        if (Searching)
        {
            using var work = new CancellationTokenSource();
            searchWork = work;
            var query = search.Text;
            var only = searchSelectedOnly.IsChecked == true ? selected?.Id ?? "" : null;
            var snapshot = documents.ToArray();
            try
            {
                var matches = await Task.Run(() => MeetingHistory.HitsByMeeting(snapshot.TakeWhile(_ => !work.IsCancellationRequested), query, only));
                if (work.IsCancellationRequested || quitting) return;
                hits = matches;
            }
            finally { if (ReferenceEquals(searchWork, work)) searchWork = null; }
        }
        else hits = new Dictionary<string, IReadOnlyList<MeetingSegment>>();
        var shown = Searching ? documents.Where(document => hits.ContainsKey(document.Id)).ToList() : documents;
        listing = true;
        try
        {
            list.ItemsSource = new ObservableCollection<MeetingDocument>(shown);
            list.SelectedItem = ShowingActionItems || selected is null || !shown.Contains(selected) ? null : selected;
        }
        finally { listing = false; }
        meetingsEntry.Content = $"Meetings {shown.Count}";
        Show(emptyArchive, documents.Count == 0 || Searching);
        emptyArchive.Text = documents.Count == 0 ? "No meetings yet. Recorded and imported meetings appear here."
            : Searching ? shown.Count == 0 ? "No meeting says that. Try another name, term or time." : shown.Count == 1 ? "1 meeting with hits" : $"{shown.Count} meetings with hits"
            : documents.Count == 1 ? "1 meeting" : $"{documents.Count} meetings";
        // A new search that leaves the shown meeting out opens the first meeting it finds, unless the shown one has unsaved edits. Listing
        // again after a save or a refresh keeps the shown meeting.
        if (scroll && Searching && list.SelectedItem is null && shown.FirstOrDefault(document => document.Id != capture?.Document.Id) is { } first
            && !KeepsUnsavedEdits(first)) { Show(first); return; }
        ShowHits(scroll);
    }
    private void PrepareEntry(ListBoxItem item, MeetingDocument document)
    {
        var recordingNow = document.Id == capture?.Document.Id;
        // The meeting recording now is "Recording" on disk like one a crash ended; only a meeting found unfinished has a reason.
        var reason = document.Status == "Complete" || recordingNow ? "" : MeetingArchive.UnfinishedReasonText(document);
        var hitCount = SearchHitCount(document.Id);
        var details = recordingNow ? "Recording now" : MeetingHistory.Describe(document, DateTimeOffset.Now) + MeetingHistory.TemplateNote(document) + (hitCount == 0 ? "" : hitCount == 1 ? " · 1 hit" : $" · {hitCount} hits");
        var titleLine = new WrapPanel();
        titleLine.Children.Add(new TextBlock { Text = document.Title, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 160 });
        if (document.Status != "Complete" && !recordingNow)
            titleLine.Children.Add(new Border
            {
                BorderBrush = WorkspacePages.Theme<Brush>("WarningText"), BorderThickness = new(1), CornerRadius = new(5),
                Padding = new(5, 0, 5, 1), Margin = new(6, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "unfinished", FontSize = 11, Foreground = WorkspacePages.Theme<Brush>("WarningText") }
            });
        var content = WorkspacePages.Stack(titleLine, new TextBlock { Text = details, TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = WorkspacePages.Theme<Brush>("Muted"), Margin = new(0, 2, 0, 0) });
        item.ToolTip = reason.Length > 0 ? reason : document.Title;
        item.IsEnabled = !recordingNow;
        item.Opacity = recordingNow ? .5 : 1;
        item.Margin = new(0, 1, 0, 1);
        item.Content = content;
        AutomationProperties.SetName(item, string.Join(", ", new[] { document.Title, details, document.Status == "Complete" || recordingNow ? "" : "unfinished", reason }.Where(part => part.Length > 0)));
    }
    private void Show(MeetingDocument document)
    {
        var lists = ListsOf(document);
        CloseActionItems();
        // A meeting opened again shows the cards dismissed while it was shown before, as long as their condition holds.
        if (selected?.Id != document.Id) { lists.Meeting.Reopen(); lists.Notes.Reopen(); }
        selectedNotices.Show(lists.Meeting); notesNotices.Show(lists.Notes);
        selected = document;
        Board.Refresh();
        var index = documents.FindIndex(found => found.Id == document.Id);
        if (index >= 0) documents[index] = document;
        // The list must hold the same object as the page: an older copy selected later would be saved over the newer meeting.
        if (list.ItemsSource is ObservableCollection<MeetingDocument> shown &&
            shown.FirstOrDefault(listed => listed.Id == document.Id && !ReferenceEquals(listed, document)) is { } stale)
        {
            listing = true;
            try { shown[shown.IndexOf(stale)] = document; }
            finally { listing = false; }
        }
        segments.ItemsSource = new ObservableCollection<MeetingSegment>(document.Segments.OrderBy(segment => segment.Start));
        if (renamingId is not null && renamingId != document.Id) CloseTitleEditor();
        selectedTitle.Text = document.Title;
        UpdateCopy();
        selectedDetails.Text = Details(document);
        if (document.Segments.Where(row => row.HasTime).GroupBy(row => row.Start).Any(group => group.Count() >= 5))
            selectedDetails.Text += " · Several rows share one timestamp. Check positions against the recording.";
        if (document.Status == "Complete") lists.Meeting.Clear(UnfinishedKey);
        else lists.Meeting.Raise(new(UnfinishedKey, NoticeKind.Warning, "Unfinished meeting",
            ((document.ImportedFrom.Length > 0 ? "It has no transcript yet. " : "The transcript is the live preview, which can miss parts. ") + MeetingArchive.UnfinishedReasonText(document)).Trim(),
            Standing: true));
        if (document.Damage.Length == 0) lists.Meeting.Clear(DamagedKey);
        else lists.Meeting.Raise(new(DamagedKey, NoticeKind.Warning, "Part of this meeting's file is damaged", document.Damage));
        Show(selectedPane, true); Show(noSelection, false);
        SelectListed(document);
        UpdateSaveEdits();
        if (searchSelectedOnly.IsChecked == true && Searching) { Search(); return; }
        ShowHits(true);
        UpdateNotes();
    }
    private void SelectListed(MeetingDocument document)
    {
        listing = true;
        try { list.SelectedItem = list.Items.Contains(document) ? document : null; }
        finally { listing = false; }
    }
    // A meeting chosen in the list. Leaving one with unsaved edits asks first; Cancel keeps it open with its edits, and discarding takes
    // its saved copy back into the list.
    private async Task OpenAsync(MeetingDocument document)
    {
        if (selected is not { } shown || document.Id == shown.Id || !HasUnsavedEdits()) { Show(document); return; }
        SelectListed(shown); UpdateSaveEdits();
        if (!await ConfirmationDialog.AskAsync(this, "Unsaved edits", $"“{shown.Title}” has edits you have not saved. Discard them and open “{document.Title}”?", "Discard edits")
            || !ReferenceEquals(selected, shown)) return;
        try { if (documents.IndexOf(shown) is var index and >= 0) documents[index] = archive.Load(shown.Id); historyNotices.Clear("history-not-read"); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException)
        { historyNotices.Report(new("history-not-read", NoticeKind.Error, "The saved meeting could not be read", ex.Message)); return; }
        Show(documents.FirstOrDefault(found => found.Id == document.Id) ?? document);
        Search(false);
    }
    // True when the shown meeting has unsaved edits and so stays open instead of the meeting a search or a finished operation would show.
    // The card stands without a pointer from the status line, which keeps the outcome of the operation; after Stop and finish the
    // outcome says that the meeting stays open.
    private bool KeepsUnsavedEdits(MeetingDocument next)
    {
        if (selected is null || selected.Id == next.Id || !HasUnsavedEdits()) return false;
        ListsOf(selected).Meeting.Report(new(UnsavedEditsKey, NoticeKind.Warning, "Unsaved edits", $"“{selected.Title}” stays open. Save edits, then open “{next.Title}”.", Standing: true));
        UpdateSaveEdits();
        return true;
    }
    // A pass that did not replace the transcript: the fresh record from disk with the rows edited on the page, still unsaved.
    private void KeepEdits(MeetingDocument fresh, MeetingDocument edited)
    {
        fresh.Segments = edited.Segments;
        Show(fresh);
        ListsOf(fresh).Meeting.Report(new(EditsKeptKey, NoticeKind.Note, "The transcript was not replaced", "Your unsaved edits are still shown; Save edits keeps them."));
    }
    private void ClearSelection()
    {
        CloseTitleEditor();
        savedRows = null; selected = null; segments.ItemsSource = new ObservableCollection<MeetingSegment>(); hitRows.Clear();
        selectedNotices.Show(NoMeeting); notesNotices.Show(NoMeeting); Board.Refresh();
        Show(selectedPane, false); Show(noSelection, !ShowingActionItems);
    }
    // Marks the search hits of the shown meeting and scrolls to the first with its neighbouring rows in view.
    private void ShowHits(bool scroll)
    {
        hitRows.Clear();
        if (selected is not null && hits.TryGetValue(selected.Id, out var rows)) hitRows.UnionWith(rows);
        foreach (var item in segments.Items)
            if (segments.ItemContainerGenerator.ContainerFromItem(item) is DataGridRow row) Highlight(row);
        if (!scroll || hitRows.Count == 0) return;
        var ordered = segments.Items.OfType<MeetingSegment>().ToList();
        var first = ordered.FindIndex(hitRows.Contains);
        transcriptTab.IsChecked = true;
        segments.UpdateLayout();
        segments.ScrollIntoView(ordered[Math.Min(first + 1, ordered.Count - 1)]);
        segments.ScrollIntoView(ordered[Math.Max(first - 1, 0)]);
    }
    internal IReadOnlyCollection<MeetingSegment> HighlightedRows => hitRows;
    internal MeetingDocument? SelectedMeeting => selected;
    // What the Notes tab shows, for the verification: null where a part is hidden. Notices are its cards, front first.
    internal (IReadOnlyList<Notice> Notices, string? WrittenBy, string? WriteButton, bool Running, string Text) NotesState =>
        (notesNotices.Shown, notesWrittenBy.Text, Shown(writeNotes) ? (string)writeNotes.Content : null, Shown(notesProgressRow), notesShown);
    internal NoticeStack NotesNotices => notesNotices;
    internal NoticeStack HistoryNotices => historyNotices;
    internal NoticeStack SelectedNotices => selectedNotices;
    // The notice lists of one meeting, made when it is first shown or has a notice, and dropped with the meeting. They are on screen while
    // the History page shows the meeting; elsewhere a warning or an error of theirs is pointed to with the meeting's title.
    internal (NoticeList Meeting, NoticeList Notes) ListsOf(MeetingDocument document)
    {
        if (meetingLists.TryGetValue(document.Id, out var lists)) return lists;
        lists = (new NoticeList(), new NoticeList());
        var id = document.Id;
        foreach (var list in new[] { lists.Meeting, lists.Notes })
            Board.Add(list, HistoryPage, () => $"“{documents.FirstOrDefault(found => found.Id == id)?.Title ?? document.Title}”", () => selected?.Id == id && !ShowingActionItems, () => { if (documents.FirstOrDefault(found => found.Id == id) is { } shown) _ = OpenAsync(shown); });
        // Dismissing how a run ended ends it, so the card does not come back when the meeting is opened again.
        lists.Notes.Dismissed += notice => { if (notice.Key is NotesStatus.FailedKey or NotesStatus.NothingFoundKey or NotesStatus.CancelledKey) notesRuns.Remove(id); };
        lists.Meeting.Dismissed += notice => { if (notice.Key == TranscriptTerms.OfferKey) { vocabularyOffers.Remove(id); transcriptOffers.Forget(id); } };
        meetingLists[id] = lists;
        return lists;
    }
    // Lists of meetings that are gone go with them.
    private void DropListsOfDeletedMeetings()
    {
        foreach (var id in meetingLists.Keys.Where(id => documents.All(document => document.Id != id)).ToArray())
        {
            Board.Remove(meetingLists[id].Meeting); Board.Remove(meetingLists[id].Notes);
            meetingLists.Remove(id); notesRuns.Remove(id); vocabularyOffers.Remove(id); transcriptOffers.Forget(id);
        }
    }
    // The install action of the meeting notes model on the Notes tab, for the verification: the button is null while it is hidden, and
    // Progress the step and share next to it while it installs.
    internal (string? Button, string? Description, string? Progress, double Share) NotesInstallState =>
        (Shown(writeNotesRow) && Shown(notesInstall.OnNotesTab.Button) ? (string)notesInstall.OnNotesTab.Button.Content : null, Shown(notesDestination) ? notesDestination.Text : null,
         notesInstall.OnNotesTab.Progress.Shown ? notesInstall.OnNotesTab.Progress.Text : null, notesInstall.OnNotesTab.Progress.Share);
    // The install offered next to the Local model notes style, for the verification.
    internal InstallOffer NotesChoiceInstall => notesInstall.NextToStyle;
    internal string NotesProgressText => notesProgress.Text;
    private static bool Shown(UIElement element) => element.Visibility == Visibility.Visible;
    private void ShowTab()
    {
        Show(transcriptView, transcriptTab.IsChecked == true); Show(notesView, notesTab.IsChecked == true);
        UpdateCopy();
        if (notesTab.IsChecked == true && selected is not null) UpdateNotes();
    }
    // Copy takes what the tab shows: the transcript as the TXT export writes it, or the notes as the Markdown export writes them. A
    // meeting without transcript rows has no transcript to copy.
    private void UpdateCopy()
    {
        AutomationProperties.SetName(copy, notesTab.IsChecked == true ? CopyNotesLabel : CopyTranscriptLabel);
        copy.IsEnabled = notesTab.IsChecked == true || selected is { Segments.Count: > 0 };
    }
    // The text Copy puts on the clipboard. Rows edited on the page and not saved count as shown; Copy, unlike Export, saves nothing.
    internal string CopiedText()
    {
        if (selected is null) return "";
        segments.CommitEdit(); segments.CommitEdit(DataGridEditingUnit.Row, true);
        return notesTab.IsChecked == true ? MeetingHistory.ExportedNotes(selected) : MeetingArchive.ExportText(selected);
    }
    // Reading only, so Copy stays available while a meeting records or a transcript is finished.
    private void Copy()
    {
        if (selected is not { } document) return;
        var notes = notesTab.IsChecked == true;
        try
        {
            WriteClipboard(CopiedText());
            ListsOf(document).Meeting.Clear(CopyFailedKey);
            report(notes ? "Notes copied. Paste them into the app you choose." : "Transcript copied. Paste it into the app you choose.");
        }
        catch (System.Runtime.InteropServices.COMException)
        { ListsOf(document).Meeting.Report(new(CopyFailedKey, NoticeKind.Error, "Not copied", "The clipboard is busy. Try Copy again in a moment.")); }
    }

    private void OpenTitleEditor()
    {
        if (IsRecording || selected is null) return;
        renamingId = selected.Id; titleEditor.Text = selected.Title;
        Show(titleLine, false); Show(titleEditLine, true);
        titleEditor.Focus(); titleEditor.SelectAll();
    }
    private void CloseTitleEditor()
    {
        renamingId = null;
        Show(titleEditLine, false); Show(titleLine, true);
    }
    // Saved at once to the meeting on disk, like its notes, not with Save edits: rows edited on the page and not saved stay unsaved.
    // The list, search, exports and notes take the new title, and so does the prompt of the next Re-transcribe.
    private void Rename()
    {
        if (IsRecording || selected is not { } document || document.Id != renamingId || NotesBeingWritten([document], historyNotices)) return;
        var title = MeetingHistory.Title(titleEditor.Text);
        try
        {
            if (title != document.Title)
            {
                var previous = document.Title;
                var stored = archive.Load(document.Id); MeetingHistory.Rename(stored, title); archive.Save(stored);
                MeetingHistory.Rename(document, title);
                RenameInNotesFolder(stored, previous);
                report($"Meeting renamed to “{title}”.");
            }
            ListsOf(document).Meeting.Clear(NotRenamedKey);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException)
        { ListsOf(document).Meeting.Report(new(NotRenamedKey, NoticeKind.Error, "The meeting was not renamed", ex.Message)); return; }
        CloseTitleEditor();
        selectedTitle.Text = document.Title;
        Search(false);
    }

    // The notes of the shown meeting: written by a model when the user had them written, otherwise built by rules. A run that stored
    // nothing leaves them as they were.
    private void UpdateNotes()
    {
        if (selected is not { } document) return;
        ListsOf(document).Notes.Clear("notes-preview");
        var written = document.WrittenNotes;
        ShowShownTemplate(document);
        ShowNotesText(document, written is not null ? MeetingHistory.WithMissingAudio(document, MeetingHistory.WrittenNotesOnPage(written)) : MeetingHistory.RuleNotesOnPage(document));
        var api = written?.Model.EndsWith(" through the API", StringComparison.Ordinal) == true;
        writerIcon.Data = WorkspacePages.Theme<System.Windows.Media.Geometry>(api ? "IconApi" : "IconShield");
        writerIcon.Stroke = notesWrittenBy.Foreground = WorkspacePages.Theme<Brush>(api ? "DangerText" : "OnThisPc");
        notesWrittenBy.Text = written is null ? "Written by rules on this PC" : $"Written by {written.Model}";
        notesDestination.Text = written is null ? NotesTemplates.Of(document).RuleNotice
            : $"{MeetingHistory.When(written.Written, DateTimeOffset.Now)} · " + (api
                ? "Title, languages, vocabulary and transcript text sent through the API, never audio."
                : "Check each point against its cited row.");
        UpdateWriteRow(document);
        UpdateNotesStatus(document);
        var running = notesCancellation is not null;
        Show(notesProgressRow, running);
        UpdateNotesProgress();
    }
    // Redrawn whenever the notes change; a card dismissed for this meeting stays away until the meeting is opened again or its
    // condition ends.
    private void UpdateNotesStatus(MeetingDocument document)
    {
        var written = document.WrittenNotes;
        var lastRun = notesRuns.GetValueOrDefault(document.Id);
        var missingModel = settings.MeetingNotesStyle == MeetingNotesStyle.LocalModel && !MeetingNotesModel.IsInstalled(settings) && !notesInstall.Running();
        ListsOf(document).Notes.Sync(NotesStatus.Keys, document.Segments.Count == 0 && written is null ? []
            : NotesStatus.For(written is not null, written is not null && !MeetingHistory.WrittenNotesMatchTranscript(document), lastRun, missingModel ? notesInstall.Failure() : null, openNotesSettings,
                NotesTemplates.Of(document), written is null ? null : NotesTemplates.Of(written)).Where(notice => notice.Key != NotesStatus.RuleBasedKey).ToArray());
    }
    private void UpdateWriteRow(MeetingDocument document)
    {
        Show(notesInstall.OnNotesTab.Button, settings.MeetingNotesStyle == MeetingNotesStyle.LocalModel && !MeetingNotesModel.IsInstalled(settings));
        Show(writeNotes, document.Segments.Count > 0 || document.WrittenNotes is not null);
        writeNotes.IsEnabled = notesCancellation is null && !IsRecording;
    }
    private void OpenWriters()
    {
        if (selected is not { } document) return;
        var menu = WriterChoices(document);
        menu.PlacementTarget = writeNotes;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }
    internal System.Windows.Controls.ContextMenu WriterChoices(MeetingDocument document)
    {
        var menu = new System.Windows.Controls.ContextMenu();
        var written = document.WrittenNotes;
        var api = written?.Model.EndsWith(" through the API", StringComparison.Ordinal) == true;
        var rules = WorkspacePages.PrivacyChoice("Rules on this PC", "Extracts decisions, tasks and times.", false, written is null,
            () => { if (ReferenceEquals(document, selected)) _ = UseRuleNotesAsync(); });
        menu.Items.Add(rules);
        if (written is not null)
        {
            var preview = new MenuItem { Header = "Preview rules without replacing notes" };
            preview.Click += (_, _) =>
            {
                if (!ReferenceEquals(document, selected)) return;
                ShowNotesText(document, MeetingHistory.RuleNotesOnPage(document));
                notesWrittenBy.Text = "Rule-based preview";
                notesDestination.Text = "Saved notes are unchanged. Copy and Export still use the saved notes.";
                ListsOf(document).Notes.Report(new("notes-preview", NoticeKind.Note, "Viewing rule-based notes", "The saved notes are still available.",
                    Action: new("Return to saved notes", UpdateNotes)));
            };
            menu.Items.Add(preview);
        }
        var installed = MeetingNotesModel.IsInstalled(settings);
        var localCount = ModelNotes.Parts(document, ModelNotes.MaximumLocalTranscriptCharacters(settings.MeetingNotesContextTokens)).Count;
        var local = WorkspacePages.PrivacyChoice("Meeting notes model on this PC", installed ? localCount == 0 ? "No usable rows fit the model context." : $"Runs locally in {localCount} part(s). Nothing leaves this PC." : "Not installed. " + NotesInstallOffer,
            false, written is not null && !api, () => { if (ReferenceEquals(document, selected)) BeginWriting(MeetingNotesStyle.LocalModel, null); });
        local.IsEnabled = installed && localCount > 0;
        menu.Items.Add(local);
        var connection = settings.Snapshot();
        connection.MeetingNotesStyle = MeetingNotesStyle.Api;
        var configured = connection.RewriteEndpoint.Length > 0 && connection.RewriteModel.Length > 0;
        var destination = MeetingNotesWriter.Destination(connection);
        var count = MeetingNotesWriter.Parts(document, connection).Count;
        var details = NotesTemplates.IsBuiltIn(NotesTemplates.Of(document).Id) ? "" : ", template instructions and point headings";
        var remote = WorkspacePages.PrivacyChoice(configured ? destination + " through the API" : "API connection",
            configured ? count == 0 ? "No usable transcript rows fit a request." : (count > 1 ? $"{count} requests, with confirmation. " : "") + $"Sends this meeting’s title, languages, vocabulary{details} and transcript text, never audio." : "Set up the API under Text style.",
            true, api, () => { if (ReferenceEquals(document, selected)) BeginWriting(MeetingNotesStyle.Api, connection); });
        remote.IsEnabled = configured && count > 0;
        menu.Items.Add(remote);
        var defaults = new MenuItem { Header = "Models and defaults…" };
        defaults.Click += (_, _) => openNotesSettings();
        menu.Items.Add(defaults);
        return menu;
    }
    // The install of the meeting notes model started or ended, or what is installed changed: the Notes tab and the notes style follow.
    internal void FollowNotesInstall()
    {
        if (selected is not null) { UpdateWriteRow(selected); UpdateNotesStatus(selected); }
        FollowChoice();
    }
    private void FollowChoice() =>
        Show(notesModelMissing, notesStyles[MeetingNotesStyle.LocalModel].IsChecked == true && (!MeetingNotesModel.IsInstalled(settings) || notesInstall.Running()));
    // Each citation reads as its time and speaker and leads to the row on the Transcript tab. The marked moments come last, drawn from the
    // meeting's marks with a thumbnail of each screenshot that opens the picture.
    private void ShowNotesText(MeetingDocument document, string notes)
    {
        var shown = new System.Text.StringBuilder();
        var template = document.WrittenNotes is { } written ? NotesTemplates.Of(written) : NotesTemplates.Of(document);
        var headings = template.Sections.Select(section => document.WrittenNotes is null ? section.RuleHeading : section.Heading).ToHashSet();
        var tasks = new Queue<ActionItem>(ActionItems.Of(document));
        var inTasks = false;
        void Add(Paragraph paragraph, string part)
        {
            void AddText(string text)
            {
                var lines = text.Split('\n');
                for (var line = 0; line < lines.Length; line++)
                {
                    if (line > 0) paragraph.Inlines.Add(new LineBreak());
                    var value = lines[line];
                    if (value.Length == 0) continue;
                    if (headings.Contains(value))
                    {
                        inTasks = NotesTemplates.IsActionHeading(value);
                        paragraph.Inlines.Add(new Run(value.Split(" — ")[0].ToUpperInvariant())
                        {
                            FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = WorkspacePages.Theme<Brush>("Muted"), ToolTip = value
                        });
                        continue;
                    }
                    if (value.StartsWith("- ", StringComparison.Ordinal))
                    {
                        value = value[2..];
                        if (inTasks && tasks.TryPeek(out var task) && value.StartsWith(task.Text.Split('\n')[0], StringComparison.Ordinal))
                        {
                            tasks.Dequeue();
                            var done = new CheckBox { Style = WorkspacePages.Theme("SelectionBox"), IsChecked = ActionItems.IsDone(document, task), IsEnabled = !IsRecording, Focusable = true };
                            AutomationProperties.SetName(done, "Done: " + task.Text);
                            done.Checked += (_, _) => SetActionItemDone(task, true);
                            done.Unchecked += (_, _) => SetActionItemDone(task, false);
                            paragraph.Inlines.Add(new InlineUIContainer(done) { BaselineAlignment = BaselineAlignment.Center });
                            paragraph.Inlines.Add(new Run("  "));
                        }
                        else paragraph.Inlines.Add(new Run("•  ") { Foreground = WorkspacePages.Theme<Brush>("Muted") });
                    }
                    var owner = value.LastIndexOf(" · Owner: ", StringComparison.Ordinal);
                    if (owner < 0) paragraph.Inlines.Add(new Run(value));
                    else
                    {
                        paragraph.Inlines.Add(new Run(value[..owner] + "  "));
                        paragraph.Inlines.Add(new Run(" " + value[(owner + 10)..].Trim() + " ") { FontSize = 12, Background = WorkspacePages.Theme<Brush>("Selected") });
                    }
                }
            }
            foreach (var piece in MeetingHistory.ReadableNotes(part, document.Title))
            {
                shown.Append(piece.Text);
                if (piece.SegmentId is null) { AddText(piece.Text); continue; }
                var link = new Hyperlink(new Run(" " + piece.Text.Trim('[', ']').Replace(' ', '\u00a0') + " ")) { FontSize = 11.5, Background = WorkspacePages.Theme<Brush>("HitRow"), Foreground = WorkspacePages.Theme<Brush>("NoteText"), TextDecorations = null, Cursor = System.Windows.Input.Cursors.Hand, ToolTip = "Show this row in the transcript" };
                link.Click += (_, _) => ShowRow(piece);
                AutomationProperties.SetName(link, "Show the row " + piece.Text.Trim('[', ']'));
                paragraph.Inlines.Add(link);
            }
        }
        var body = new Paragraph { Margin = new(0), LineHeight = 20 };
        Add(body, MeetingMarks.WithoutSection(document, notes).TrimStart());
        var flow = new FlowDocument(body) { PagePadding = new(0), FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI"), FontSize = 13 };
        if (document.Marks.Count > 0)
        {
            var marks = new Paragraph { Margin = new(0, 20, 0, 0), LineHeight = 20 };
            shown.Append("\n\n"); Add(marks, MeetingMarks.SectionHeading);
            foreach (var mark in document.Marks.OrderBy(mark => mark.Time))
            {
                marks.Inlines.Add(new LineBreak()); shown.Append('\n');
                Add(marks, MeetingMarks.Line(document, mark));
                if (Thumbnail(document, mark) is { } thumbnail) { marks.Inlines.Add(new LineBreak()); marks.Inlines.Add(new InlineUIContainer(thumbnail)); }
            }
            flow.Blocks.Add(marks);
        }
        notesText.Document = flow;
        notesShown = shown.ToString();
    }
    // A mark's screenshot, small, as a button that opens it over the window; null without a picture or when it cannot be read.
    private Button? Thumbnail(MeetingDocument document, MeetingMark mark)
    {
        if (mark.Screenshot.Length == 0) return null;
        try
        {
            var file = archive.ScreenshotPath(document.Id, mark.Screenshot);
            if (!File.Exists(file)) return null;
            var button = new Button
            {
                Style = WorkspacePages.Theme("Ghost"), Padding = new(2), Margin = new(0, 6, 0, 6), Cursor = System.Windows.Input.Cursors.Hand, ToolTip = "Open the screenshot",
                Content = new System.Windows.Controls.Image { Source = Picture(file, 360), MaxHeight = 120, MaxWidth = 240, Stretch = System.Windows.Media.Stretch.Uniform }
            };
            AutomationProperties.SetName(button, $"Open the screenshot marked at {MeetingMarks.Clock(mark.Time)}");
            button.Click += (_, _) => OpenScreenshot(document, mark);
            return button;
        }
        catch (Exception ex) when (Unreadable(ex)) { return null; }
    }
    // A picture that cannot be opened; a damaged one can also make the decoder throw an ArgumentException, an OverflowException or a COMException.
    private static bool Unreadable(Exception ex) => ex is IOException or InvalidOperationException or UnauthorizedAccessException or NotSupportedException or FormatException
        or ArgumentException or ArithmeticException or System.Runtime.InteropServices.ExternalException;
    // Read whole and closed again, so the meeting can be deleted while its picture is shown.
    private static BitmapImage Picture(string file, int? width)
    {
        using var stream = File.OpenRead(file);
        var image = new BitmapImage();
        image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.StreamSource = stream;
        if (width is { } decoded) image.DecodePixelWidth = decoded;
        image.EndInit(); image.Freeze();
        return image;
    }
    internal const string ScreenshotViewerName = "Screenshot";
    // A screenshot over the window, as large as fits; Close or Escape returns to the notes.
    internal void OpenScreenshot(MeetingDocument document, MeetingMark mark)
    {
        BitmapImage picture;
        try { picture = Picture(archive.ScreenshotPath(document.Id, mark.Screenshot), null); ListsOf(document).Notes.Clear(ScreenshotNotOpenedKey); }
        catch (Exception ex) when (Unreadable(ex))
        { ListsOf(document).Notes.Report(new(ScreenshotNotOpenedKey, NoticeKind.Error, "The screenshot could not be opened", ex.Message)); return; }
        var window = Window.GetWindow(this);
        if (window is null) return;
        var close = WorkspacePages.Button("Close", () => { }, "Primary");
        var heading = new TextBlock { Text = $"{document.Title} · marked at {MeetingMarks.Clock(mark.Time)}", Style = WorkspacePages.Theme("SectionHeading"), Margin = new(0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var top = new DockPanel { Margin = new(20, 14, 14, 14) };
        DockPanel.SetDock(close, Dock.Right); top.Children.Add(close); top.Children.Add(heading);
        var image = new System.Windows.Controls.Image { Source = picture, Stretch = System.Windows.Media.Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Margin = new(20, 0, 20, 20) };
        AutomationProperties.SetName(image, $"Screenshot marked at {MeetingMarks.Clock(mark.Time)}");
        var content = new DockPanel();
        DockPanel.SetDock(top, Dock.Top); content.Children.Add(top); content.Children.Add(image);
        var card = new Border
        {
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = Math.Max(320, window.ActualWidth - 80), MaxHeight = Math.Max(240, window.ActualHeight - 80),
            Background = WorkspacePages.Theme<Brush>("Surface"), BorderBrush = WorkspacePages.Theme<Brush>("Edge"), BorderThickness = new(1), CornerRadius = new(14), Child = content
        };
        var overlay = new WindowOverlay(window, card, ScreenshotViewerName);
        close.Click += (_, _) => overlay.Close();
        card.KeyDown += (_, e) => { if (e.Key != System.Windows.Input.Key.Escape) return; e.Handled = true; overlay.Close(); };
        close.Focus();
    }
    // A citation pressed on the Notes tab: the Transcript tab at that row, selected.
    private void ShowRow(NotesPiece citation) => ShowRow(MeetingHistory.CitedRow(segments.Items.OfType<MeetingSegment>(), citation));
    // The first row an action item cites, found by its identifier.
    private void ShowRow(string segmentId) => ShowRow(segments.Items.OfType<MeetingSegment>().FirstOrDefault(segment => segment.Id == segmentId));
    private void ShowRow(MeetingSegment? row)
    {
        if (row is null)
        { notesNotices.Report(new(RowGoneKey, NoticeKind.Note, "That row is no longer in the transcript", "The notes cite a row that was edited or removed since.")); return; }
        transcriptTab.IsChecked = true;
        if (selected is not null) ListsOf(selected).Notes.Clear(RowGoneKey);
        segments.SelectedItem = row; segments.UpdateLayout(); segments.ScrollIntoView(row);
    }
    internal IReadOnlyList<Hyperlink> NotesCitations => notesText.Document.Blocks.OfType<Paragraph>().SelectMany(paragraph => paragraph.Inlines.OfType<Hyperlink>()).ToList();
    internal IReadOnlyList<Button> NotesScreenshots =>
        notesText.Document.Blocks.OfType<Paragraph>().SelectMany(paragraph => paragraph.Inlines.OfType<InlineUIContainer>()).Select(container => container.Child).OfType<Button>().ToList();
    internal MeetingSegment? SelectedRow => segments.SelectedItem as MeetingSegment;
    private void UpdateNotesProgress()
    {
        if (notesMeeting is null) return;
        var elapsed = (DateTime.UtcNow - notesStarted).TotalSeconds;
        // A dictation disables this page until it is done, so during its wait Cancel here cannot be reached; Cancel on Dictate can.
        notesProgress.Text = $"Writing notes for “{notesMeeting.Title}” with {notesDestinationOfRun}{partProgress}" + (elapsed >= 2 ? $" · {elapsed:0} s" : "") + ". You can keep using Private Flow."
            + (notesDestinationOfRun == MeetingNotesWriter.LocalDestination ? " " + LocalNotesBlockDictation : "");
    }
    private string partProgress = "";
    public string? ActiveNotesHost { get; private set; }
    public bool WritingThroughApi { get; private set; }
    public event Action? WriterChanged;
    private string notesDestinationOfRun = "";
    internal const string LocalNotesBlockDictation = "A Local polish dictation waits until the notes are done and locks this page meanwhile; Cancel on the Dictate page keeps its Clean text unpasted and unlocks the page.";
    // Only this meeting's Write notes press may send its transcript text to the API, never audio; failures keep the extractive notes.
    internal void BeginWriting(MeetingNotesStyle writer, Settings? connection)
    {
        if (notesWriting.IsCompleted && !quitting) notesWriting = WriteNotesAsync(writer, connection);
    }
    private async Task WriteNotesAsync(MeetingNotesStyle writer, Settings? connection)
    {
        if (IsRecording || selected is not { } document || notesCancellation is not null || writer == MeetingNotesStyle.Extractive) return;
        // The notes are written from the saved transcript, so edits are saved first, but only when the user agrees.
        if (HasUnsavedEdits())
        {
            if (!await ConfirmAsync("Write notes", $"“{document.Title}” has edits you have not saved. Save them and write the notes from the saved transcript?", "Save and write notes")
                || !ReferenceEquals(selected, document) || notesCancellation is not null || !SaveEdits(quiet: true)) return;
        }
        if (quitting) return;
        var copy = JsonSerializer.Deserialize<MeetingDocument>(JsonSerializer.Serialize(document))!;
        var snapshot = settings.Snapshot();
        snapshot.MeetingNotesStyle = writer;
        // A menu that predates a connection change cannot authorize a different destination.
        if (writer == MeetingNotesStyle.Api && (connection is null || snapshot.RewriteEndpoint != connection.RewriteEndpoint ||
            snapshot.RewriteModel != connection.RewriteModel || snapshot.RewriteKeyVariable != connection.RewriteKeyVariable))
        {
            UpdateNotes();
            ListsOf(document).Notes.Report(new("notes-destination-changed", NoticeKind.Warning, "The API connection changed", "Check where the button sends the transcript and press it again."));
            return;
        }
        using var cancellation = new CancellationTokenSource();
        var requests = MeetingNotesWriter.Parts(copy, snapshot).Count;
        if (writer == MeetingNotesStyle.Api && requests > 1 &&
            (!await ConfirmAsync($"Send {requests} requests?", $"Send “{copy.Title}” in {requests} parts to {MeetingNotesWriter.Destination(snapshot)}? Each request includes the meeting title, languages, vocabulary, applicable template instructions and point headings, and part of the transcript. No audio or screenshots. Your provider may charge for each request.", $"Send {requests} requests")
                || !ReferenceEquals(document, selected) || notesCancellation is not null || settings.RewriteEndpoint != snapshot.RewriteEndpoint ||
                settings.RewriteModel != snapshot.RewriteModel || settings.RewriteKeyVariable != snapshot.RewriteKeyVariable)) return;
        if (quitting) return;
        partProgress = "";
        ActiveNotesHost = writer == MeetingNotesStyle.Api && Uri.TryCreate(snapshot.RewriteEndpoint, UriKind.Absolute, out var apiAddress) ? apiAddress.Authority : null;
        notesCancellation = cancellation; notesMeeting = document; notesStarted = DateTime.UtcNow; notesRuns.Remove(document.Id);
        var notesOfRun = ListsOf(document).Notes;
        notesOfRun.Clear("notes-destination-changed"); notesOfRun.Clear("notes-not-saved");
        notesDestinationOfRun = MeetingNotesWriter.Destination(snapshot);
        WritingThroughApi = writer == MeetingNotesStyle.Api; WriterChanged?.Invoke();
        notesTimer.Start(); UpdateNotes();
        MeetingNotesResult result;
        // The template the request is written for, which a template edited or deleted meanwhile does not change.
        var writtenWith = NotesTemplates.Of(copy).Id;
        try { result = await MeetingNotesWriter.WriteAsync(copy, snapshot, cancellation.Token, CompleteNotes, requests, new Progress<(int Current, int Count)>(step =>
        {
            if (ReferenceEquals(notesCancellation, cancellation) && step.Count > 1) { partProgress = $" · part {step.Current} of {step.Count}"; UpdateNotesProgress(); }
        })); }
        finally
        {
            notesCancellation = null; notesMeeting = null; notesTimer.Stop();
            WritingThroughApi = false; ActiveNotesHost = null; WriterChanged?.Invoke();
            // The refusals that waited for these notes no longer hold.
            historyNotices.Clear(NotesBeingWrittenKey); meetingNotices.Clear(NotesBeingWrittenKey);
        }
        if (result.Written)
        {
            var notes = new MeetingWrittenNotes { Text = result.Text, Model = result.Model ?? notesDestinationOfRun, Written = DateTimeOffset.UtcNow, Transcript = MeetingHistory.TranscriptFingerprint(copy),
                Template = writtenWith, Actions = result.Actions };
            try
            {
                // The file on disk, not the page's copy, so edits not saved meanwhile stay unsaved.
                var stored = archive.Load(document.Id); stored.WrittenNotes = notes; archive.Save(stored);
                document.WrittenNotes = notes;
                foreach (var listed in documents.Where(listed => listed.Id == document.Id)) listed.WrittenNotes = notes;
                report($"Notes written by {notes.Model} for “{document.Title}” and saved with the meeting.");
                WriteToNotesFolder(stored);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException)
            { notesOfRun.Report(new("notes-not-saved", NoticeKind.Error, "The notes were written but not saved", ex.Message)); }
        }
        else
        {
            // The notes shown stay: those a model wrote before, or the rule-based ones. The Notes tab says how the run ended.
            var run = result.Run ?? new(NotesRunOutcome.Failed, result.FallbackReason ?? "Unknown reason.");
            notesRuns[document.Id] = run;
            report(run.Outcome switch
            {
                NotesRunOutcome.NothingFound => $"{run.Detail} found nothing to note in “{document.Title}”; its notes are unchanged.",
                NotesRunOutcome.Cancelled => $"Writing the notes for “{document.Title}” was cancelled; its notes are unchanged.",
                _ => $"Writing the notes for “{document.Title}” ended; its Notes tab says how."
            });
        }
        // The meeting may no longer be the one shown: its cards are brought up to date anyway, so a failure is pointed to from where the user is.
        UpdateNotesStatus(document);
        if (selected is not null) UpdateNotes();
        FollowActionItems();
    }
    private async Task UseRuleNotesAsync()
    {
        if (IsRecording || selected is not { WrittenNotes: { } written } document) return;
        if (!await ConfirmAsync("Go back to the rule-based notes", $"Discard the notes {written.Model} wrote for this meeting? The notes built by rules on this PC show instead; choosing the API to write them again sends the transcript again.", "Discard written notes")) return;
        try
        {
            var stored = archive.Load(document.Id); stored.WrittenNotes = null; archive.Save(stored);
            document.WrittenNotes = null; ListsOf(document).Notes.Clear("notes-not-discarded"); report("The meeting shows the rule-based notes again.");
            WriteToNotesFolder(stored);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException)
        { ListsOf(document).Notes.Report(new("notes-not-discarded", NoticeKind.Error, "The written notes were not discarded", ex.Message)); }
        UpdateNotes();
    }
    // Notes being written for one of these meetings would be lost: a final pass saves its own older copy of the meeting over them, and
    // a deletion leaves them nowhere to be saved.
    // The refusal goes to the page the action was pressed on.
    private bool NotesBeingWritten(IEnumerable<MeetingDocument> meetings, NoticeStack page)
    {
        if (notesMeeting is not { } writing || !meetings.Any(document => document.Id == writing.Id)) return false;
        page.Report(new(NotesBeingWrittenKey, NoticeKind.Warning, "Notes are being written", $"Wait for the notes of “{writing.Title}” or cancel them on its Notes tab first."));
        return true;
    }

    // Rows of the shown meeting edited on the page and not saved yet. Only the shown meeting can have them: leaving it asks first.
    internal bool HasUnsavedEdits()
    {
        if (selected is null) return false;
        segments.CommitEdit(); segments.CommitEdit(DataGridEditingUnit.Row, true);
        return DiffersFromDisk(selected);
    }
    // Compared with the saved meeting, not with what was shown last; a meeting that cannot be read counts as different.
    private bool DiffersFromDisk(MeetingDocument document)
    {
        try { return MeetingHistory.RowsDiffer(document, archive.Load(document.Id)); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException) { return true; }
    }
    private Dictionary<string, MeetingSegment>? savedRows;
    private void UpdateSaveEdits()
    {
        if (selected is null) return;
        try { savedRows = archive.Load(selected.Id).Segments.ToDictionary(row => row.Id); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException or ArgumentException)
        { savedRows = null; }
        CountEdits(null, false, "");
    }

    private void CountEdits(MeetingSegment? editing, bool speaker, string value)
    {
        if (selected is null) return;
        var changes = savedRows is null ? 1 : 0;
        if (savedRows is not null)
        {
            foreach (var row in selected.Segments)
            {
                if (!savedRows.TryGetValue(row.Id, out var original)) { changes++; continue; }
                if ((row == editing && speaker ? value : row.Speaker) != original.Speaker) changes++;
                if ((row == editing && !speaker ? value : row.Text) != original.Text) changes++;
            }
        }
        editCount.Text = changes == 1 ? "1 unsaved edit" : $"{changes} unsaved edits";
        Show(editBar, changes > 0);
        if (changes == 0) { ListsOf(selected).Meeting.Clear(UnsavedEditsKey); ListsOf(selected).Meeting.Clear(EditsKeptKey); }
    }

    private static string UnsavedEditsQuestion(MeetingDocument document) => $"Your edits to the transcript of “{document.Title}” are not saved yet.";
    // Quit and the restart of an update would drop the unsaved edits of the shown meeting, so they ask first. False keeps them and stops
    // what was about to happen; when Save could not save them, showRefusal brings the card that says why into view.
    internal async Task<bool> SettleUnsavedEditsAsync(Action showRefusal)
    {
        if (selected is not { } document || !HasUnsavedEdits()) return true;
        switch (await ConfirmationDialog.AskToSaveAsync(this, UnsavedEditsQuestion(document)))
        {
            case UnsavedChoice.Save:
                if (!ReferenceEquals(selected, document)) return false;
                // Save edits waits while a meeting records or a transcript is finished, as its button does.
                if (IsRecording)
                    ListsOf(document).Meeting.Report(new("history-not-saved", NoticeKind.Error, "Edits not saved",
                        "A meeting is being recorded or finished, so the edits cannot be saved yet. Private Flow keeps running; save them when it is done."));
                else if (SaveEdits(quiet: true)) return true;
                showRefusal();
                return false;
            case UnsavedChoice.DontSave: if (ReferenceEquals(selected, document)) DiscardEdits(document); return true;
            default: return false;
        }
    }
    // The shown meeting as saved, without the edits made on the page.
    private void DiscardEdits(MeetingDocument document)
    {
        try { Show(archive.Load(document.Id)); historyNotices.Clear("history-not-read"); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException)
        { historyNotices.Report(new("history-not-read", NoticeKind.Error, "The saved meeting could not be read", ex.Message)); }
    }

    // True when the edits are saved or there is nothing to save.
    private bool SaveEdits(bool quiet = false)
    {
        if (IsRecording || selected is null) return false;
        segments.CommitEdit(); segments.CommitEdit(DataGridEditingUnit.Row, true);
        try
        {
            var edited = segments.ItemsSource.Cast<MeetingSegment>().ToList();
            if (edited.Any(s => string.IsNullOrWhiteSpace(s.Speaker) || s.Text is null)) throw new InvalidOperationException("Every segment needs a speaker label and text.");
            var savedTexts = SavedTexts(selected);
            selected.Segments = edited;
            // Export and Write notes save first too; the notes folder gets a new file only when the transcript changed.
            var changed = DiffersFromDisk(selected);
            archive.Save(selected);
            UpdateSaveEdits();
            ListsOf(selected).Meeting.Clear("history-not-saved");
            if (changed) WriteToNotesFolder(selected);
            if (!quiet) report("Transcript edits saved locally.");
            if (Searching) Search(false);
            OfferVocabulary(selected, savedTexts);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        { ListsOf(selected).Meeting.Report(new("history-not-saved", NoticeKind.Error, "Edits not saved", ex.Message)); return false; }
    }
    // The rows' texts as last saved, to tell what an edit replaced; empty when the saved meeting cannot be read, which offers nothing.
    private Dictionary<string, string> SavedTexts(MeetingDocument document)
    {
        try { return archive.Load(document.Id).Segments.DistinctBy(segment => segment.Id).ToDictionary(segment => segment.Id, segment => segment.Text); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException) { return []; }
    }
    // A save whose edits wrote names or technical terms offers them for the vocabulary, from all of the meeting's edits since its first
    // save, and a save that leaves none closes the card. Only the press adds them, as Learn correction does on the Dictate page.
    private void OfferVocabulary(MeetingDocument document, IReadOnlyDictionary<string, string> savedTexts)
    {
        if (AddToVocabulary is null) return;
        var id = document.Id;
        var offers = transcriptOffers.Saved(id, savedTexts, document.Segments, settings.Vocabulary);
        if (offers.Count > 0) { vocabularyOffers[id] = offers; ListsOf(document).Meeting.Report(TranscriptTerms.Offer(offers, () => AddOfferedTerms(id))); }
        else { vocabularyOffers.Remove(id); ListsOf(document).Meeting.Clear(TranscriptTerms.OfferKey); }
    }
    // A final pass replaced the meeting's transcript, so its offer closes and the next save compares with the new rows.
    private void ForgetOffer(string meetingId)
    {
        vocabularyOffers.Remove(meetingId); transcriptOffers.Forget(meetingId);
        if (meetingLists.TryGetValue(meetingId, out var lists)) lists.Meeting.Clear(TranscriptTerms.OfferKey);
    }
    private void AddOfferedTerms(string meetingId)
    {
        if (AddToVocabulary is null || !vocabularyOffers.TryGetValue(meetingId, out var offers) || !meetingLists.TryGetValue(meetingId, out var lists)) return;
        try
        {
            report(AddToVocabulary(offers));
            vocabularyOffers.Remove(meetingId);
            lists.Meeting.Clear(TranscriptTerms.OfferKey); lists.Meeting.Clear(VocabularyNotAddedKey);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { lists.Meeting.Report(new(VocabularyNotAddedKey, NoticeKind.Error, "Not added to the vocabulary", ex.Message)); }
    }
    private async Task RetryAsync()
    {
        if (IsRecording || selected is null || NotesBeingWritten([selected], historyNotices)) return;
        ListsOf(selected).Meeting.Clear("history-no-audio");
        if (archive.AudioBytes(selected.Id) == 0)
        { ListsOf(selected).Meeting.Report(new("history-no-audio", NoticeKind.Note, "No saved audio for this meeting", "Turn on Retain processed audio to re-transcribe later.")); return; }
        // The pass rewrites the meeting on a worker thread, so it gets its own copy; the one the page shows stays untouched until it is done.
        var document = archive.Load(selected.Id);
        var shown = selected; var edited = HasUnsavedEdits();
        if ((document.Status == "Complete" || edited) && !await ConfirmAsync("Re-transcribe", "Re-transcribe this meeting with the languages chosen on the Meetings page and the shared vocabulary? This replaces the transcript, including "
            + (edited ? "the edits you have not saved." : "edits."), "Re-transcribe")) return;
        var snapshot = settings.Snapshot();
        // A meeting recorded before the shared vocabulary keeps its own terms; the prompt adds the shared ones.
        var languages = SelectedLanguages;
        var finished = await RunFinishingAsync(async (reporter, token) => { await MeetingCapture.RetryAsync(archive, document, snapshot, token, reporter, languages); return "Meeting transcribed again locally."; }, document);
        // A cancelled or failed pass leaves the transcript as it was, so the rows edited on the page stay, still unsaved.
        if (finished) { WriteToNotesFolder(document); ForgetOffer(document.Id); }
        if (finished || !edited) Show(document); else KeepEdits(document, shown);
    }
    internal enum ExportKind { Transcript, Subtitles, Notes, Calendar, Backup }
    internal static readonly (ExportKind Kind, string Label)[] ExportChoices =
    [
        (ExportKind.Transcript, "Transcript (.txt)"), (ExportKind.Subtitles, "Timestamped subtitles (.srt)"), (ExportKind.Notes, "Notes with cited rows (.md)"),
        (ExportKind.Calendar, "Action items as calendar tasks (.ics)"), (ExportKind.Backup, "Meeting backup with notes, kept audio and screenshots (.zip)")
    ];
    private const string NoActionItemsKey = "history-no-action-items", NotesFolderFailedKey = "notes-folder-failed";
    // The file to export the chosen kind to, or null when none was chosen. Null asks with the Save dialog of Windows; the verification
    // host sets a stand-in that names a file in its own folder.
    internal Func<ExportKind, string?>? ChooseExportFile { get; set; }
    private static string? PickExportFile(ExportKind kind)
    {
        var label = ExportChoices.Single(choice => choice.Kind == kind).Label;
        var opening = label.LastIndexOf(" (", StringComparison.Ordinal);
        var picker = new Microsoft.Win32.SaveFileDialog { Filter = $"{label[..opening]}|*{label[(opening + 2)..^1]}", FileName = "meeting" };
        return picker.ShowDialog() == true ? picker.FileName : null;
    }
    // Export writes the meeting as saved. Edits not saved yet are saved first only when the user agrees; otherwise they stay on the page,
    // unsaved.
    private async Task ExportAsync(ExportKind kind)
    {
        if (IsRecording || selected is not { } document) return;
        if (HasUnsavedEdits())
        {
            var choice = await ConfirmationDialog.AskToSaveAsync(this, UnsavedEditsQuestion(document) + " Don't save exports the saved transcript and keeps your edits on this page.");
            if (choice == UnsavedChoice.KeepEditing || !ReferenceEquals(selected, document) || IsRecording) return;
            if (choice == UnsavedChoice.Save && !SaveEdits(quiet: true)) return;
        }
        try
        {
            var saved = archive.Load(document.Id);
            var calendar = kind == ExportKind.Calendar ? MeetingCalendar.Write(saved, DateTimeOffset.UtcNow) : null;
            // RFC 5545 has no empty calendar, so notes without action items give no file.
            if (kind == ExportKind.Calendar && calendar is null)
            {
                ListsOf(document).Meeting.Report(new(NoActionItemsKey, NoticeKind.Note, "No action items to export", "The notes of this meeting list no action items, so there are no calendar tasks to write."));
                return;
            }
            if ((ChooseExportFile ?? PickExportFile)(kind) is not { } file) return;
            if (kind == ExportKind.Backup) await Task.Run(() => archive.Export(saved.Id, file, MeetingHistory.ExportedNotes(saved, withScreenshotNames: true)));
            else MeetingArchive.WriteExport(file, kind switch
            {
                ExportKind.Calendar => calendar!,
                ExportKind.Subtitles => MeetingArchive.ExportSrt(saved.Segments.Select(s => new TranscriptSegment(s.Start, s.End, s.Speaker + ": " + s.Text))),
                ExportKind.Notes => MeetingHistory.ExportedNotes(saved),
                _ => MeetingArchive.ExportText(saved)
            });
            ListsOf(document).Meeting.Clear("history-export-failed");
            if (kind == ExportKind.Calendar) ListsOf(document).Meeting.Clear(NoActionItemsKey);
            report(kind == ExportKind.Calendar ? "Action items exported as calendar tasks to a local file; nothing was sent. Import the file into your calendar or task app."
                : "Meeting exported. Exported text, audio and screenshots are private; keep the file in a location you control.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or JsonException)
        { ListsOf(document).Meeting.Report(new("history-export-failed", NoticeKind.Error, "Export failed", ex.Message)); }
    }
    // With Write notes to a folder on under Meeting defaults, the notes the meeting shows go to its own file there whenever they change.
    private Task notesWrites = Task.CompletedTask;
    private void WriteToNotesFolder(MeetingDocument document) => QueueNotesWrite(document, null);
    private void RenameInNotesFolder(MeetingDocument document, string previousTitle) => QueueNotesWrite(document, previousTitle);
    private void QueueNotesWrite(MeetingDocument document, string? previousTitle)
    {
        if (!settings.WriteNotesToFolder) return;
        var folder = settings.NotesFolder;
        var snapshot = JsonSerializer.Deserialize<MeetingDocument>(JsonSerializer.Serialize(document))!;
        notesWrites = PlaceInNotesFolderAsync(notesWrites, snapshot, folder, previousTitle);
    }
    private async Task PlaceInNotesFolderAsync(Task previous, MeetingDocument document, string folder, string? previousTitle)
    {
        try
        {
            await previous;
            if (!settings.WriteNotesToFolder || settings.NotesFolder != folder) return;
            var result = await Task.Run(() => previousTitle is null ? NotesFolder.Write(document, folder, Settings.Root)
                : NotesFolder.Rename(document, previousTitle, folder, Settings.Root));
            if (result is not { } placed) return;
            var (file, written) = placed;
            if (written) ListsOf(document).Meeting.Clear(NotesFolderFailedKey);
            else ListsOf(document).Meeting.Report(new(NotesFolderFailedKey, NoticeKind.Warning, "The notes file was left as it is",
                $"“{Path.GetFileName(file)}” in your notes folder changed after Private Flow wrote it, so it was not replaced. Delete or rename it to have the notes written there again."));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // A refused folder needs another folder; a file that could not be written or moved, as while another program holds it open, stays as it was.
            var advice = ex is InvalidOperationException ? " Change the folder under Settings → Meeting defaults." : " The file there stays as it was; close the program that has it open and save or rename again, or change the folder under Settings → Meeting defaults.";
            ListsOf(document).Meeting.Report(new(NotesFolderFailedKey, NoticeKind.Error, "The notes were not written to your notes folder", ex.Message + advice,
                Action: new("Retry", () => RetryNotesWrite(document.Id, previousTitle))));
        }
    }
    private void RetryNotesWrite(string id, string? previousTitle)
    {
        try { QueueNotesWrite(archive.Load(id), previousTitle); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException)
        { historyNotices.Report(new("history-read-failed", NoticeKind.Error, "The meeting could not be read", ex.Message)); }
    }
    internal async Task RestoreAsync(string path)
    {
        await ArchiveReady;
        if (ImportRefused() || !await ConfirmAsync("Restore backup", "Create a separate local meeting with the saved transcript, notes, marks, screenshots and any retained audio? Existing meetings are unchanged.", "Restore") || ImportRefused()) return;
        using var cancellation = new CancellationTokenSource();
        BeginFinishing(_ => cancellation.Cancel(), "Restoring meeting backup", FinishingTexts.Import);
        MeetingDocument? restored = null;
        var message = "Restore cancelled.";
        try
        {
            restored = await Task.Run(() => archive.Restore(path, cancellation.Token));
            meetingNotices.Clear("meeting-restore-failed");
            message = "Meeting restored. Open History to review it.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or JsonException or ArgumentException)
        {
            message = "Meeting backup could not be restored.";
            meetingNotices.Report(new("meeting-restore-failed", NoticeKind.Error, message, ex.Message));
        }
        finally { EndFinishing(message, message, restored is null && !cancellation.IsCancellationRequested); }
        if (restored is null || KeepsUnsavedEdits(restored)) return;
        Show(restored);
        if (HostShowing) openHistory();
    }
    private async Task DeleteAsync()
    {
        if (IsRecording || selected is not { } document || NotesBeingWritten([document], historyNotices)) return;
        if (!await ConfirmAsync("Delete meeting", "Permanently delete this meeting with its local audio and screenshots?", "Delete meeting")) return;
        try
        {
            archive.Delete(document.Id); ClearSelection(); ShowPreview([]);
            await RefreshAsync(); report("Meeting deleted from this PC.");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        { ListsOf(document).Meeting.Report(new("history-delete-failed", NoticeKind.Error, "The meeting was not deleted", ex.Message)); }
    }
    private async Task DeleteExpiredAsync()
    {
        if (IsRecording) return;
        try
        {
            var days = settings.MeetingRetentionDays;
            var now = DateTimeOffset.UtcNow;
            var candidates = await Task.Run(() => archive.Expired(days, now));
            if (IsRecording || NotesBeingWritten(candidates, historyNotices)) return;
            if (candidates.Count == 0) { ShowRetention(); return; }
            var titles = string.Join("\n", candidates.Select(item => $"{item.Started.LocalDateTime:d}  {item.Title}"));
            if (!await ConfirmAsync("Delete expired meetings", $"Permanently delete these {candidates.Count} meetings, including local audio and screenshots? Exported notes and backups remain.\n\n{titles}", "Delete these meetings")
                || NotesBeingWritten(candidates, historyNotices)) return;
            report($"Deleted {archive.DeleteConfirmed(candidates, days, now)} expired meetings.");
            historyNotices.Clear("history-expired-not-deleted");
            await RefreshAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        { historyNotices.Report(new("history-expired-not-deleted", NoticeKind.Error, "Some meetings could not be deleted", ex.Message)); await RefreshAsync(); }
    }
    // Actions that change the archive or start work wait while a meeting records or a transcript is finished; reading and searching do not.
    private void SetHistoryActions(bool enabled)
    {
        saveEdits.IsEnabled = export.IsEnabled = more.IsEnabled = deleteExpired.IsEnabled = rename.IsEnabled = saveTitle.IsEnabled = shownTemplateChip.IsEnabled = enabled;
        segments.IsReadOnly = !enabled;
        if (selected is not null) UpdateNotes();
        RenderActionItems();
    }
}
