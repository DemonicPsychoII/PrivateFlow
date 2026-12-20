using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Threading;
using PrivateFlow.Core;
using Forms = System.Windows.Forms;
using Brush = System.Windows.Media.Brush;

namespace PrivateFlow.Windows;

public partial class MainWindow : Window, IDictationView
{
    // The invariant of the window and of every part sharing this object: it holds exactly what settings.json stores, never a value only
    // shown. Dictation, meetings, Delete expired meetings, Write notes and setup all read it, so a value not stored yet lives only in its control:
    // ShownPreferences builds them on a copy, a dictation takes such a copy, and Settings.SaveAs takes them over only once the file
    // is written. Every change of this object goes through Settings.SaveAs, also what a setup installed (SpeechSetup.InstallAsync).
    private readonly Settings settings = LoadAsRunningInstance();
    // Claimed before the first load and held for the process's lifetime, once for every window of the process: from then on a setup
    // script run outside the app finds Private Flow running on this data folder and leaves settings.json alone.
    private static System.IO.FileStream? instanceLock;
    private static Settings LoadAsRunningInstance() { instanceLock ??= Settings.ClaimRunningInstance(); return Settings.Load(); }
    private readonly DispatcherTimer timer = new() { Interval = DictationTable.TimerInterval(DictationState.Idle) };
    private readonly TrayIcon tray;
    private readonly GlobalShortcuts shortcuts = new();
    private readonly MicrophoneDevices devices;
    private readonly DictationController dictation;
    private readonly UpdateController updates;
    private readonly WorkspacePages pages;
    // A page of the main window, or a section of the settings popup. ShowsPreferences places Saved and Undo in its header after a change;
    // the chips of Dictate and Meetings apply at once without them. Notices are the page's cards; a value that could not be stored shows there.
    private sealed record NavigationItem(string Title, string Group, Geometry Icon, FrameworkElement Page, UIElement? Actions, bool ShowsPreferences, string Keywords, bool InSettings = false,
        NoticeStack? Notices = null) : INotifyPropertyChanged
    {
        // The sidebar lists settings sections only as search results, under Settings.
        private string? recordingTime;
        public string? RecordingTime
        {
            get => recordingTime;
            set { if (value == recordingTime) return; recordingTime = value; PropertyChanged?.Invoke(this, new(nameof(RecordingTime))); PropertyChanged?.Invoke(this, new(nameof(MarkerStatus))); }
        }
        public string SidebarGroup => InSettings ? "Settings" : "";
        public override string ToString() => Title;
        // The dot next to the entry while the page holds a warning or an error the user has not seen: red for an error, yellow for a warning.
        public Brush? Marker
        {
            get => marker;
            set { if (Equals(marker, value)) return; marker = value; PropertyChanged?.Invoke(this, new(nameof(Marker))); PropertyChanged?.Invoke(this, new(nameof(MarkerStatus))); }
        }
        private Brush? marker;
        public string MarkerStatus => (RecordingTime is null ? "" : "Recording " + RecordingTime) + (marker is null ? "" : " Has a notice you have not seen");
        public event PropertyChangedEventHandler? PropertyChanged;
        // An entry is itself: lists find their entries by hash, which must not change when the marker does.
        public bool Equals(NavigationItem? other) => ReferenceEquals(this, other);
        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
    }
    // Warnings and errors of pages the user does not see: named in the status line, marked in the sidebar.
    private readonly NoticeBoard board = new();
    private readonly List<NavigationItem> navigationItems = [];
    private NavigationItem? currentPage, currentSection;
    private WindowOverlay? settingsOverlay;
    // Filtering a list moves its selection by itself; only a choice of the user opens another page or section.
    private bool filtering;
    internal const string SettingsAutomationName = "Settings";
    // Settings sections that other places open by name.
    internal const string ShortcutsTitle = PreferenceSections.Shortcuts, ProfilesTitle = PreferenceSections.Profiles, SpeechRecognitionTitle = PreferenceSections.SpeechRecognition, MeetingDefaultsTitle = PreferenceSections.MeetingDefaults,
        ModelsTitle = PreferenceSections.Models;
    private bool contextReady, quitting;
    // While a dictation or a file transcription runs, nothing is saved, so the shortcut that ends it stays registered.
    private bool preferencesLocked;
    private ActivationShortcut activeShortcut, pendingShortcut;
    private int? dictationShortcut;
    // Null while no meeting shortcut is set.
    private ActivationShortcut? activeMeetingShortcut, pendingMeetingShortcut;
    private int? meetingShortcut;
    // Null while no mark shortcut is set.
    private ActivationShortcut? activeMarkShortcut, pendingMarkShortcut;
    private int? markShortcut;
    private ActivationShortcut? activeMemoShortcut, pendingMemoShortcut;
    private int? memoShortcut;
    private ActivationShortcut? activeSwitchOutputShortcut, pendingSwitchOutputShortcut;
    private int? switchOutputShortcut;
    private readonly List<int> profileShortcuts = [];
    // The names and terms as the Vocabulary page shows them, saved with the other preferences.
    private ObservableCollection<VocabularyRow> vocabularyRows = [];
    // The text the list was loaded from; while the terms are the same, it is kept exactly, separators as typed.
    private string loadedVocabulary = "";
    // The profile chosen in the tray or by its shortcut. It applies to each following dictation on that dictation's own copy until it is
    // ended on the Dictate page or the app quits; it is never a preference, so choosing one leaves nothing unsaved and Save never stores it.
    private string activeProfileId = "";
    // While an update downloads, nothing can be changed that its restart would drop.
    private bool updating;
    // The language the last dictation started with, null before the first; a correction learnt from the Dictate page belongs to it.
    private string? lastDictationLanguage;
    public MainWindow()
    {
        InitializeComponent();
        Icon = BrandArt.WindowIcon;
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        outcomeTimer.Tick += (_, _) => { outcomeTimer.Stop(); Outcome.Visibility = Visibility.Collapsed; };
        Settings.RemoveLeftoverWrites();
        foreach (var (stack, page) in new[] { (DictateNotices, "Dictate"), (AudioNotices, "Microphone and speakers"), (ShortcutsNotices, ShortcutsTitle), (DictationNotices, "Language and pasting"),
            (OutputNotices, "Text style"), (AboutNotices, "About and updates") }) board.Add(stack.Notices, page);
        board.Changed += ShowUnseen;
        devices = new(Dispatcher);
        devices.Changed += ShowEndpoints;
        settings.Saved += ForgetReplacedChange;
        settings.Saved += UpdateUnsaved;
        AddHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(SettingsFieldLeft), true);
        settings.Saved += ShowActiveProfile;
        ownPreferenceControls = OwnPreferenceControls();
        foreach (var control in ownPreferenceControls) control.Show(settings);
        activeSwitchOutputShortcut = pendingSwitchOutputShortcut;
        (activeShortcut, activeMeetingShortcut, activeMarkShortcut, activeMemoShortcut) = (pendingShortcut, pendingMeetingShortcut, pendingMarkShortcut, pendingMemoShortcut);
        ShowAltGrWarnings();
        tray = new TrayIcon(OpenWindow, OpenUpdate, Quit);
        tray.AddMenuItem("Recover the last result", RecoverLast);
        tray.AddMenuItem("Meetings", () => OpenPage("Meetings"));
        tray.AddMenuItem("Settings", () => { ShowSettings(); OpenWindow(); });
        dictation = new DictationController(settings, devices, shortcuts, tray, this, Dispatcher);
        dictation.Memos.RemoveLeftoverWrites();
        ShowMemos();
        updates = new UpdateController(this, tray, offer =>
        {
            UpdateButton.Content = "Update available";
            UpdateButton.ToolTip = $"Update {UpdateController.Describe(offer)}. Download it from {(offer.FromRelease ? "GitHub releases" : "your update server")} and restart.";
        }, ShowOutcome, notice => AboutNotices.Report(notice));
        RefreshDevices();
        WhisperEngine.ClearStaleTemporaryFiles();
        VersionText.Text = $"Version {typeof(App).Assembly.GetName().Version?.ToString(3)} (beta). Update uses your configured update server or the latest public release and restarts.";
        // Builds of one version differ by the commit after the "+" of the build identity; the tooltip has all of it.
        BuildText.Text = "Build " + (SpeechSetup.BuildIdentity.Split('+') is [var buildVersion, var commit] ? $"{buildVersion}+{commit[..Math.Min(7, commit.Length)]}" : SpeechSetup.BuildIdentity);
        BuildText.ToolTip = SpeechSetup.BuildIdentity; AutomationProperties.SetName(BuildText, "Build " + SpeechSetup.BuildIdentity);
        tray.OpenMeetings = () => OpenPage("Meetings");
        pages = new WorkspacePages(this, settings, devices, Microphones, PlaybackDevices, UpdateUnsaved, () => new(Original.Text, Transcript.Text, null), ShowOutcome, board,
            (text, problem) => tray.ShowBalloon(6000, TrayIcon.MeetingsTitle, text, problem ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info), () => OpenPage("Meetings"),
            () => ShowSettings(ShortcutsTitle), title => ShowSettings(title), () => ShowPage(MeetingsPanel.HistoryPage));
        pages.CorrectionLanguage = () => lastDictationLanguage ?? settings.Language;
        pages.AddToVocabulary = AddOfferedTerms;
        pages.NextDictation = DictationPreferences;
        UpdateShortcutHint();
        SystemAudioColorHost.Content = pages.SystemAudioColorChoice;
        SystemParameters.StaticPropertyChanged += SystemPreferenceChanged;
        Closed += (_, _) => SystemParameters.StaticPropertyChanged -= SystemPreferenceChanged;
        // A refused dictation or file transcription goes when the meeting, setup or check it waited for ends.
        pages.OperationEnded += () => { if (!pages.OperationActive) DictateNotices.Clear(DictationController.RefusedKey); };
        pages.Updating = () => updating;
        pages.DictationActive = () => dictation.IsRecording || dictation.IsBusy;
        pages.SpeechSetUp += () => DictateNotices.Clear(RecommendationFailedKey);
        VocabularyColumn.Children.Add(pages.Libraries.Content);
        pages.PreferenceChanged += PreferenceEdited;
        pages.BeforeMeetingStart = () => { if (storeQueued) StoreChanges(); };
        pages.ModelsChanged += UpdateUnsaved;
        pages.WriterChanged += UpdateUnsaved;
        pages.MeetingCaptureChanged += capturing => SetState(capturing ? BrandState.Meeting : BrandState.Idle, capturing ? "Private Flow — recording a meeting" : "Private Flow — ready");
        BuildNavigation();
        pages.RecordingClock += time => navigationItems.First(item => item.Title == MeetingsPanel.MeetingsPage).RecordingTime = time;
        settings.Saved += ShowEngineState;
        pages.SpeechSetUp += ShowEngineState;
        ShowEngineState();
        ShowUnseen();
        contextReady = true;
        UpdateContext(); UpdateUnsaved();
        if (settings.DroppedShortcuts.Count > 0) ReportDroppedShortcuts();
        if (settings.Unread is { } unread) ReportUnreadableSettings(unread);
        if (settings.MissingRewriteEndpoint)
            DictateNotices.Raise(new(MissingEndpointKey, NoticeKind.Warning, "Configure your API endpoint",
                "This settings file has no API base URL. The built-in endpoint was removed. Set your endpoint under Settings > Text style to use Concise or API meeting notes; until then they use their local fallback."));
        if (UpdateCheck.LegacyTokenWithoutServer)
            AboutNotices.Report(new(UpdateSourceChangedKey, NoticeKind.Warning, "Updates now come from public releases", UpdateServer.LegacyNotice));
        SourceInitialized += (_, _) =>
        {
            var window = new WindowInteropHelper(this).Handle;
            shortcuts.Attach(window);
            UseDarkTitleBar(window);
            if (App.DiagnosticMode) { Status.Text = "Diagnostic instance: capture, shortcuts and insertion disabled."; return; }
            if (UpdateCheck.LegacyTokenWithoutServer)
                tray.ShowBalloon(10000, "Private Flow updates", UpdateServer.LegacyNotice, Forms.ToolTipIcon.Warning);
            dictationShortcut = shortcuts.Register(activeShortcut, DictationShortcutPressed);
            if (dictationShortcut is null)
            {
                DictateNotices.Report(new(DictationShortcutTakenKey, NoticeKind.Warning, $"{ShortcutName(activeShortcut)} is used by another app",
                    "The dictation shortcut does not work until you choose another one; Record here still does.", Action: new("Choose another shortcut", () => ShowSettings(ShortcutsTitle))));
                // The window starts hidden, so the status line alone would go unnoticed.
                tray.ShowBalloon(5000, "Private Flow", $"{ShortcutName(activeShortcut)} is used by another app. Open Private Flow to choose another shortcut.", Forms.ToolTipIcon.Warning);
            }
            if (activeMeetingShortcut is { } meeting && (meetingShortcut = shortcuts.Register(meeting, MeetingShortcutPressed)) is null)
            {
                pages.MeetingNotices.Report(new(MeetingShortcutTakenKey, NoticeKind.Warning, $"{ShortcutName(meeting)} is used by another app",
                    "The meeting shortcut does not work until you choose another one; Start meeting here still does.", Action: new("Choose another shortcut", () => ShowSettings(ShortcutsTitle))));
                tray.ShowBalloon(5000, "Private Flow", $"The meeting shortcut {ShortcutName(meeting)} is used by another app. Open Private Flow to choose another one.", Forms.ToolTipIcon.Warning);
            }
            if (activeMarkShortcut is { } mark && (markShortcut = shortcuts.Register(mark, MarkShortcutPressed)) is null)
            {
                pages.MeetingNotices.Report(new(MarkShortcutTakenKey, NoticeKind.Warning, $"{ShortcutName(mark)} is used by another app",
                    "The mark shortcut does not work until you choose another one; Mark moment here still does.", Action: new("Choose another shortcut", () => ShowSettings(ShortcutsTitle))));
                tray.ShowBalloon(5000, "Private Flow", $"The mark shortcut {ShortcutName(mark)} is used by another app. Open Private Flow to choose another one.", Forms.ToolTipIcon.Warning);
            }
            if (activeSwitchOutputShortcut is { } change && (switchOutputShortcut = shortcuts.Register(change, SwitchOutputPressed)) is null)
            {
                DictateNotices.Report(new(SwitchOutputTakenKey, NoticeKind.Warning, $"{ShortcutName(change)} is used by another app",
                    "Choose another output switch shortcut. You can still change output on Dictate.", Action: new("Choose another shortcut", () => ShowSettings(ShortcutsTitle))));
                tray.ShowBalloon(5000, "Private Flow", "The output switch shortcut is unavailable. Open Shortcuts to change it.", Forms.ToolTipIcon.Warning);
            }
            if (activeMemoShortcut is { } memo && (memoShortcut = shortcuts.Register(memo, MemoShortcutPressed)) is null)
            {
                DictateNotices.Report(new(MemoShortcutTakenKey, NoticeKind.Warning, $"{ShortcutName(memo)} is used by another app",
                    "The memo shortcut does not work until you choose another one; New memo here still does.", Action: new("Choose another shortcut", () => ShowSettings(ShortcutsTitle))));
                tray.ShowBalloon(5000, "Private Flow", $"The memo shortcut {ShortcutName(memo)} is used by another app. Open Private Flow to choose another one.", Forms.ToolTipIcon.Warning);
            }
            RefreshProfiles();
        };
        Closing += OnClosing;
        // A running meeting capture stays on screen (minimized at most) so it never goes unnoticed; a transcript being finished
        // shows its own progress window instead.
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized && !pages.MeetingCapturing) Hide(); ShowWhereTheUserIs(); };
        IsVisibleChanged += (_, _) => ShowWhereTheUserIs();
        ShowWhereTheUserIs();
        timer.Tick += TimerTick;
        timer.Start();
        updates.Start();
        if (!App.DiagnosticMode && UpdateController.InstalledFolder() is not null) _ = FollowSpeechRecommendationAsync();
    }
    private const string NothingRecoveredKey = "dictate-nothing-recovered", RecommendationFailedKey = "speech-recommendation-failed", CopyFailedKey = "dictate-copy-failed", ExportFailedKey = "dictate-export-failed", KeepClipFailedKey = "dictate-keep-clip-failed";
    private async Task FollowSpeechRecommendationAsync()
    {
        if (!SpeechSetup.FollowsRecommendation(settings)) return;
        // Downloads alone run in the background. A new speech runtime is extracted over the one a running speech worker holds, so it is set
        // up as Apply does, as is a setup whose recommendation could not be read; with a dictation running, the next start tries again.
        var recommended = await WorkspacePages.ScriptRecommendationAsync(["-Backend", settings.SpeechBackend, "-Model", settings.SpeechModel]);
        // An update or Quit begun meanwhile leaves it to the next start.
        if (updating || quitting) return;
        (string? Notice, string? Error, IReadOnlyList<string> Changed) result = (null, null, []);
        async Task Follow(CancellationToken token) => result = await SpeechSetup.FollowRecommendationAsync(settings, token);
        if (recommended?.EngineInstalled == true) await Follow(CancellationToken.None);
        else if (dictation.IsRecording || dictation.IsBusy || !await pages.RunAsSetupAsync(Follow)) return;
        var (notice, error, changed) = result;
        UpdateUnsaved(); pages.RefreshSpeechEngine(changed);
        // A failure retries at every start, so it stays as a card instead of a balloon each time.
        if (error is not null)
            DictateNotices.Report(new(RecommendationFailedKey, NoticeKind.Error, "The recommended speech model was not set up", NoticeText.Short(error), NoticeText.Detail(error),
                new("Open Speech recognition", () => ShowSettings(SpeechRecognitionTitle))));
        else
        {
            DictateNotices.Clear(RecommendationFailedKey);
            if (notice is not null) tray.ShowBalloon(5000, "Private Flow", notice, Forms.ToolTipIcon.Info);
        }
    }
    // The offered waits, plus a value entered in settings.json by hand so it is shown as it is.
    private static readonly int[] PolishWaitChoices = [10, 30, 60, 120, 300, 600, 1800];
    private void LoadPolishWait(int seconds)
    {
        PolishWait.Items.Clear();
        foreach (var choice in PolishWaitChoices.Append(seconds).Distinct().Order())
            PolishWait.Items.Add(new ComboBoxItem { Content = choice % 60 == 0 ? $"{choice / 60} min" : $"{choice} s", Tag = choice });
        PolishWait.SelectedItem = PolishWait.Items.Cast<ComboBoxItem>().First(item => (int)item.Tag == seconds);
    }
    private int SelectedPolishWait() => (PolishWait.SelectedItem as ComboBoxItem)?.Tag as int? ?? settings.PolishWaitSeconds;
    private OutputStyle SelectedOutput() => OutputExact.IsChecked == true ? OutputStyle.Exact : OutputConcise.IsChecked == true ? OutputStyle.Concise : OutputLocal.IsChecked == true ? OutputStyle.LocalPolish : OutputStyle.Clean;
    private ShortcutBehavior SelectedShortcutBehavior() => HoldToTalkOption.IsChecked == true ? ShortcutBehavior.HoldToTalk : ShortcutBehavior.Toggle;
    // The controls of the window's own preferences, in the order they are shown. Language and the devices are locked only while a
    // dictation records (ShowRecording).
    private readonly PreferenceControl[] ownPreferenceControls;
    private PreferenceControl[] OwnPreferenceControls() =>
    [
        new([nameof(Settings.AutoInsert)], source => AutoInsert.IsChecked = source.AutoInsert, target => target.AutoInsert = AutoInsert.IsChecked == true, AutoInsert),
        new([nameof(Settings.ShortcutBehavior)], source => (source.ShortcutBehavior == ShortcutBehavior.HoldToTalk ? HoldToTalkOption : ToggleOption).IsChecked = true,
            target => target.ShortcutBehavior = SelectedShortcutBehavior(), ShortcutBehaviorChoice),
        new([nameof(Settings.Vocabulary)], source => ShowVocabulary(source.Vocabulary), target => target.Vocabulary = CurrentVocabulary(), VocabularyEditor),
        new([nameof(Settings.OutputStyle)], source => (source.OutputStyle switch { OutputStyle.Exact => OutputExact, OutputStyle.Concise => OutputConcise, OutputStyle.LocalPolish => OutputLocal, _ => OutputClean }).IsChecked = true,
            target => target.OutputStyle = SelectedOutput(), OutputExact, OutputClean, OutputConcise, OutputLocal),
        new([nameof(Settings.SpokenFormatting)], source => Formatting.IsChecked = source.SpokenFormatting, target => target.SpokenFormatting = Formatting.IsChecked == true, Formatting),
        new([nameof(Settings.TechnicalMode)], source => Technical.IsChecked = source.TechnicalMode, target => target.TechnicalMode = Technical.IsChecked == true, Technical),
        new([nameof(Settings.LiteralMode)], source => Literal.IsChecked = source.LiteralMode, target => target.LiteralMode = Literal.IsChecked == true, Literal),
        new([nameof(Settings.RewriteEndpoint)], source => RewriteEndpoint.Text = source.RewriteEndpoint, target => target.RewriteEndpoint = RewriteEndpoint.Text.Trim(), RewriteEndpoint),
        new([nameof(Settings.RewriteModel)], source => RewriteModel.Text = source.RewriteModel, target => target.RewriteModel = RewriteModel.Text.Trim(), RewriteModel),
        new([nameof(Settings.RewriteKeyVariable)], source => RewriteKeyVariable.Text = source.RewriteKeyVariable, target => target.RewriteKeyVariable = RewriteKeyVariable.Text.Trim(), RewriteKeyVariable),
        new([nameof(Settings.PolishWaitSeconds)], source => LoadPolishWait(source.PolishWaitSeconds), target => target.PolishWaitSeconds = SelectedPolishWait(), PolishWait),
        new([nameof(Settings.Language)], source => { foreach (ComboBoxItem item in Languages.Items) if ((string)item.Tag == source.Language) Languages.SelectedItem = item; },
            target => target.Language = (string)((ComboBoxItem)Languages.SelectedItem).Tag),
        new([nameof(Settings.MicrophoneId)], source => { if (Microphones.Items.OfType<MicrophoneDevice>().FirstOrDefault(device => device.Id == source.MicrophoneId) is { } microphone) Microphones.SelectedItem = microphone; },
            target => target.MicrophoneId = (Microphones.SelectedItem as MicrophoneDevice)?.Id ?? target.MicrophoneId),
        new([nameof(Settings.PlaybackDeviceId)], source => { if (PlaybackDevices.Items.OfType<MicrophoneDevice>().FirstOrDefault(device => device.Id == source.PlaybackDeviceId) is { } output) PlaybackDevices.SelectedItem = output; },
            target => target.PlaybackDeviceId = (PlaybackDevices.SelectedItem as MicrophoneDevice)?.Id ?? target.PlaybackDeviceId),
        // The combinations the shortcut fields show; a captured one is registered before it is stored.
        new([nameof(Settings.ShortcutModifiers), nameof(Settings.ShortcutKey)],
            source => { pendingShortcut = new(source.ShortcutModifiers, source.ShortcutKey); ShortcutBox.Text = ShortcutName(pendingShortcut); ShowShortcutHint(DictationHintKey, null); },
            target => { target.ShortcutModifiers = pendingShortcut.Modifiers; target.ShortcutKey = pendingShortcut.Key; }, ShortcutBox),
        new([nameof(Settings.MeetingShortcutModifiers), nameof(Settings.MeetingShortcutKey)],
            source => { pendingMeetingShortcut = SavedMeetingShortcut(source); MeetingShortcutBox.Text = MeetingShortcutName(pendingMeetingShortcut); ShowShortcutHint(MeetingHintKey, null); },
            target => { target.MeetingShortcutModifiers = pendingMeetingShortcut?.Modifiers ?? 0; target.MeetingShortcutKey = pendingMeetingShortcut?.Key ?? 0; }, MeetingShortcutBox),
        new([nameof(Settings.MarkShortcutModifiers), nameof(Settings.MarkShortcutKey)],
            source => { pendingMarkShortcut = SavedOptionalShortcut(source.MarkShortcutModifiers, source.MarkShortcutKey); MarkShortcutBox.Text = MeetingShortcutName(pendingMarkShortcut); ShowShortcutHint(MarkHintKey, null); },
            target => { target.MarkShortcutModifiers = pendingMarkShortcut?.Modifiers ?? 0; target.MarkShortcutKey = pendingMarkShortcut?.Key ?? 0; }, MarkShortcutBox),
        new([nameof(Settings.SaveDictationAudio)], source => SaveDictationAudio.IsChecked = source.SaveDictationAudio,
            target => target.SaveDictationAudio = SaveDictationAudio.IsChecked == true, SaveDictationAudio),
        new([nameof(Settings.SwitchOutputShortcutModifiers), nameof(Settings.SwitchOutputShortcutKey)],
            source => { pendingSwitchOutputShortcut = SavedOptionalShortcut(source.SwitchOutputShortcutModifiers, source.SwitchOutputShortcutKey); SwitchOutputShortcutBox.Text = MeetingShortcutName(pendingSwitchOutputShortcut); ShowShortcutHint(SwitchOutputHintKey, null); },
            target => { target.SwitchOutputShortcutModifiers = pendingSwitchOutputShortcut?.Modifiers ?? 0; target.SwitchOutputShortcutKey = pendingSwitchOutputShortcut?.Key ?? 0; }, SwitchOutputShortcutBox),
        new([nameof(Settings.MemoShortcutModifiers), nameof(Settings.MemoShortcutKey)],
            source => { pendingMemoShortcut = SavedOptionalShortcut(source.MemoShortcutModifiers, source.MemoShortcutKey); MemoShortcutBox.Text = MeetingShortcutName(pendingMemoShortcut); ShowShortcutHint(MemoHintKey, null); },
            target => { target.MemoShortcutModifiers = pendingMemoShortcut?.Modifiers ?? 0; target.MemoShortcutKey = pendingMemoShortcut?.Key ?? 0; }, MemoShortcutBox),
    ];
    private IEnumerable<PreferenceControl> PreferenceControls => ownPreferenceControls.Concat(pages.PreferenceControls);
    // Why the preference controls do not cover the settings of PreferenceSections.Table; null when they do. For the verification.
    internal string? PreferenceControlProblem => PreferenceSections.ControlProblem(PreferenceControls.SelectMany(control => control.Names));
    // The stored preferences with the active profile on a copy: what a dictation starting now uses. A value shown and not stored, as
    // one that was refused or whose write failed, is not among them.
    private Settings DictationPreferences()
    {
        var next = settings.Snapshot();
        if (ActiveProfile() is { } profile) next.ApplyProfile(profile, true);
        return next;
    }
    private DictationProfile? ActiveProfile() => activeProfileId.Length == 0 ? null : settings.Profiles.FirstOrDefault(profile => profile.Id == activeProfileId);
    // Every preference as the window and the settings popup show it, saved or not; an active profile is not one of them.
    private Settings ShownPreferences()
    {
        var shown = settings.Snapshot();
        foreach (var control in PreferenceControls) control.Read(shown);
        return shown;
    }
    // The sections that show a value not stored yet: one still being typed, one refused, or one waiting for a dictation to end.
    internal IReadOnlyList<string> UnsavedPreferenceSections => PreferenceSections.Changed(ShownPreferences(), settings);
    private void UpdateUnsaved()
    {
        if (!contextReady) return;
        ShowLocalPolishSetup();
        var shown = ShownPreferences();
        var pending = PreferenceSections.Changed(shown, settings).Count > 0;
        SettingsUnsavedDot.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        // Saved does not stand beside a value that is not stored.
        PreferenceActions.Visibility = changeShown && !pending ? Visibility.Visible : Visibility.Collapsed;
        ShowPrivacy(shown);
    }
    // A preference changed in a control. It is stored once the change is complete: a choice that sets several controls has set them all by then.
    private void PreferenceEdited()
    {
        UpdateUnsaved();
        if (storeQueued || !contextReady) return;
        storeQueued = true;
        Dispatcher.BeginInvoke(() => { storeQueued = false; StoreChanges(); }, System.Windows.Threading.DispatcherPriority.Background);
    }
    private bool storeQueued, storing;
    // Whether the stored preferences or the shown ones, a profile among them, send text to the API: a choice not saved yet already counts,
    // and so does a stored one that is being changed, so the top of the window never says "On this PC" while one of them can send.
    private ContentPrivacy ShownPrivacy(Settings shown)
    {
        static ContentPrivacy Of(Settings source) => ContentPrivacy.Of(source.OutputStyle, source.LiteralMode, source.Profiles, source.MeetingNotesStyle).WithFolder(source.WriteNotesToFolder, source.NotesFolder);
        var privacy = Of(settings).Or(Of(shown));
        return pages.WritingThroughApi ? privacy with { ApiMeetingNotes = true } : privacy;
    }
    // The settings section that holds what the badge names first: Text style, else Profiles per app for a profile, else Models for the meeting notes.
    private string privacySection = PreferenceSections.TextStyle;
    private void ShowPrivacy(Settings shown)
    {
        var privacy = ShownPrivacy(shown);
        var explanation = privacy.Explanation(settings.RewriteEndpoint);
        if (privacy.UsesApi && shown.RewriteEndpoint != settings.RewriteEndpoint && Uri.TryCreate(shown.RewriteEndpoint, UriKind.Absolute, out var proposed)
            && proposed.Scheme is "https" or "http")
            explanation += $" Pending destination: {proposed.Authority}.";
        if (pages.ActiveNotesHost is { } host) explanation += $" A notes request is in progress at {host}.";
        foreach (var (badge, icon, text) in new[] { (PrivacyBadge, PrivacyBadgeIcon, PrivacyBadgeText), (SettingsPrivacyBadge, SettingsPrivacyBadgeIcon, SettingsPrivacyBadgeText) })
        {
            badge.Tag = privacy.StaysOnThisPc ? null : "Api";
            icon.Data = (Geometry)FindResource(privacy.StaysOnThisPc ? "IconShield" : "IconApi");
            text.Text = privacy.Label; badge.ToolTip = explanation;
            AutomationProperties.SetName(badge, privacy.Label); AutomationProperties.SetHelpText(badge, explanation);
        }
        privacySection = !privacy.UsesApi && privacy.WritesNotes ? MeetingDefaultsTitle : privacy.ConciseTextStyle || privacy.StaysOnThisPc ? PreferenceSections.TextStyle : privacy.ConciseProfiles.Count > 0 ? ProfilesTitle : ModelsTitle;
    }
    private void PrivacyBadgeClick(object sender, RoutedEventArgs e) => ShowSettings(privacySection);
    private void PreferenceChanged(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.TextBox field && rejectedShortcuts.Contains(field)) RenderShortcut(field, false);
        PreferenceEdited();
    }
    private const string LocalPolishNotSetUpKey = "local-polish-not-set-up";
    // Local polish chosen, shown or saved, without its model: every such dictation pastes Clean. Said where it is chosen, with the setup
    // one click away; nothing downloads before that click. The Dictate card is the one pointed to; the cards in Settings stand quietly.
    private void ShowLocalPolishSetup()
    {
        // What the next dictation uses: the shown text style, an active profile's, and the stored model choice under Models, as a model
        // chosen there and not saved does not reach a dictation.
        var next = DictationPreferences();
        var model = ModelList.PolishModel(next);
        var installed = ModelList.IsInstalled(next, model);
        var chosen = !next.SaveDictationAudio && next.OutputStyle == OutputStyle.LocalPolish;
        var card = new Notice(LocalPolishNotSetUpKey, NoticeKind.Warning, "Local polish is not set up",
            "Dictations in Local polish use Clean until its model is on this PC. It downloads only when you press the button.", Action: new(LocalRewriter.SetupLabel(model.Pinned.Bytes), SetUpLocalPolish));
        foreach (var (stack, chosenThere, standing) in new[] { (DictateNotices, chosen, false), (OutputNotices, chosen, true), (pages.ProfilesNotices, pages.ProfilesChooseLocalPolish, true) })
            if (chosenThere && !installed) stack.Raise(card with { Standing = standing }); else stack.Clear(LocalPolishNotSetUpKey);
    }
    // Opens Models, where the model chosen for Local polish is installed with the bar.
    private void SetUpLocalPolish() { ShowSettings(ModelsTitle); pages.InstallForLocalPolish(ModelList.PolishModel(DictationPreferences())); }
    void IDictationView.SetUpLocalPolish() => SetUpLocalPolish();
    // Setting the interval of a running DispatcherTimer schedules its next tick anew, so only a change sets it.
    void IDictationView.SetTimerInterval(TimeSpan interval) { if (timer.Interval != interval) timer.Interval = interval; }
    private void ShowVocabulary(string vocabulary)
    {
        loadedVocabulary = vocabulary;
        VocabularyList.ItemsSource = vocabularyRows = new(VocabularyTerms.Split(vocabulary).Select(term => new VocabularyRow(term)));
        VocabularyHint.Visibility = Visibility.Collapsed;
        VocabularyChanged();
    }
    private void VocabularyChanged()
    {
        VocabularyCount.Text = vocabularyRows.Count switch { 0 => "No names or terms yet", 1 => "1 term", > VocabularyTerms.EstimatedPromptTerms => $"{vocabularyRows.Count:N0} terms · approximately the last {VocabularyTerms.EstimatedPromptTerms} fit, from {vocabularyRows[^VocabularyTerms.EstimatedPromptTerms].Text}", var count => $"{count:N0} terms" };
        VocabularyList.Visibility = vocabularyRows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        PreferenceEdited();
    }
    private void AddTermsClick(object sender, RoutedEventArgs e) => AddTerms();
    // The field accepts line breaks so that a pasted list keeps them as separators; Enter adds instead.
    private void VocabularyEntryKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        AddTerms();
    }
    private void VocabularyEntryChanged(object sender, TextChangedEventArgs e) => VocabularyHint.Visibility = Visibility.Collapsed;
    private IEnumerable<string> ListedTerms() => vocabularyRows.Select(row => row.Text);
    // What the page stands for: the loaded text while the terms are those it was loaded from, otherwise the terms joined. Text in
    // the entry field is a term only once it is added.
    private string CurrentVocabulary()
    {
        var terms = ListedTerms().ToList();
        return terms.SequenceEqual(VocabularyTerms.Split(loadedVocabulary)) ? loadedVocabulary.Trim() : VocabularyTerms.Join(terms);
    }
    private void AddTerms()
    {
        var (added, present) = VocabularyTerms.Additions(ListedTerms(), VocabularyEntry.Text);
        if (added.Count == 0 && present.Count == 0) return;
        var rows = added.Select(term => new VocabularyRow(term)).ToList();
        foreach (var row in rows) vocabularyRows.Add(row);
        VocabularyEntry.Clear(); VocabularyEntry.Focus();
        if (present.Count > 0)
        {
            VocabularyList.ScrollIntoView(ListedRow(present[0]));
            VocabularyHint.Text = (added.Count > 0 ? $"Added {added.Count}. " : "") + AlreadyListed(present);
            VocabularyHint.Visibility = Visibility.Visible;
        }
        else VocabularyList.ScrollIntoView(rows[^1]);
        VocabularyChanged();
    }
    private VocabularyRow ListedRow(string term) => vocabularyRows.First(row => string.Equals(row.Text, term, StringComparison.OrdinalIgnoreCase));
    // Names the first of the terms the list already has, as the list spells it.
    private string AlreadyListed(List<string> present) =>
        present.Count == 1 ? $"“{ListedRow(present[0]).Text}” is already in the list." : $"“{ListedRow(present[0]).Text}” and {present.Count - 1} more are already in the list.";
    private static string Counted(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count:N0} {noun}s";
    private static string TermPackLabel(TermPack pack) =>
        $"{pack.Name} · {Counted(pack.Terms.Count, "term")}" + (pack.Corrections.Count > 0 ? $", {Counted(pack.Corrections.Count, "correction")}" : "");
    private void AddTermPackClick(object sender, RoutedEventArgs e) =>
        WorkspacePages.Choices(AddTermPackButton, TermPacks.All.Select(pack => (TermPackLabel(pack), false, new Action(() => AddTermPack(pack)))));
    // The pack's terms go to the top of the list: Whisper keeps only the end of a long prompt, and the user's own names are the more
    // specific ones. Its corrections join the corrections below. Both wait to be saved, as typed terms and imported corrections do.
    internal void AddTermPack(TermPack pack)
    {
        if (pages.AddTermPack(pack, ListedTerms()) is not { } addition) return;
        for (var index = 0; index < addition.Terms.Count; index++) vocabularyRows.Insert(index, new VocabularyRow(addition.Terms[index]));
        var (terms, corrections) = (addition.Terms.Count, addition.Corrections.Count);
        var added = (terms, corrections) switch
        {
            (0, 0) => $"Everything in {pack.Name} is already here.",
            (_, 0) => $"Added {Counted(terms, "term")} from {pack.Name}.",
            (0, _) => $"Added {Counted(corrections, "correction")} from {pack.Name}.",
            _ => $"Added {Counted(terms, "term")} and {Counted(corrections, "correction")} from {pack.Name}.",
        };
        VocabularyHint.Text = terms > 0 && addition.PresentTerms.Count > 0 ? added + " " + AlreadyListed(addition.PresentTerms) : added;
        VocabularyHint.Visibility = Visibility.Visible;
        if (terms > 0) VocabularyList.ScrollIntoView(vocabularyRows[0]);
        VocabularyChanged();
        if (terms + corrections > 0)
            ShowOutcome("Term pack added." + (terms > 0 ? " Its terms are stored; Undo takes them out again." : "") + (corrections > 0 ? " Save corrections and snippets keeps its corrections." : ""));
    }
    // Names and terms offered after transcript edits on the History page, stored at once as Learn correction stores its correction. Only
    // they are stored: the Vocabulary page shows them beside its unsaved changes, which stay unsaved.
    private string AddOfferedTerms(IReadOnlyList<string> terms)
    {
        var (vocabulary, added) = TranscriptTerms.Learn(terms, settings.Vocabulary);
        var next = settings.Snapshot();
        next.Vocabulary = vocabulary;
        settings.SaveAs(next);
        loadedVocabulary = settings.Vocabulary;
        foreach (var term in VocabularyTerms.Additions(ListedTerms(), VocabularyTerms.Join(added)).Added) vocabularyRows.Add(new VocabularyRow(term));
        VocabularyChanged();
        return TranscriptTerms.Added(added);
    }
    private void VocabularySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = VocabularyList.SelectedItems.Count;
        PrioritizeTermsButton.IsEnabled = DeleteTermsButton.IsEnabled = selected > 0;
        var label = selected > 0 ? $"Delete selected ({selected:N0})" : "Delete selected";
        DeleteTermsButton.Content = label; AutomationProperties.SetName(DeleteTermsButton, label);
    }
    // Delete removes the selected rows wherever the focus is in the editor, except while it edits text typed in the entry field.
    private void VocabularyEditorKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Delete || VocabularyList.SelectedItems.Count == 0 || VocabularyEntry.IsKeyboardFocusWithin && VocabularyEntry.Text.Length > 0) return;
        e.Handled = true;
        DeleteSelectedTerms();
    }
    // A row's box takes no focus of its own, so a click on it moves the focus to its row, where the list's keys apply.
    private void VocabularyBoxClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is DependencyObject box && ItemsControl.ContainerFromElement(VocabularyList, box) is ListBoxItem row) row.Focus();
    }
    private void PrioritizeTermsClick(object sender, RoutedEventArgs e)
    {
        var selected = VocabularyList.SelectedItems.Cast<VocabularyRow>().ToHashSet();
        foreach (var row in vocabularyRows.Where(selected.Contains).ToArray())
            vocabularyRows.Move(vocabularyRows.IndexOf(row), vocabularyRows.Count - 1);
        VocabularyChanged();
        if (vocabularyRows.Count > 0) VocabularyList.ScrollIntoView(vocabularyRows[^1]);
    }
    private void DeleteTermsClick(object sender, RoutedEventArgs e) => DeleteSelectedTerms();
    // Discard of the unsaved preferences brings deleted terms back, so deleting asks nothing.
    private void DeleteSelectedTerms()
    {
        foreach (var row in VocabularyList.SelectedItems.Cast<VocabularyRow>().ToList()) vocabularyRows.Remove(row);
        VocabularyHint.Visibility = Visibility.Collapsed;
        VocabularyChanged();
        if (vocabularyRows.Count > 0) VocabularyList.Focus(); else VocabularyEntry.Focus();
    }
    private void ContextChanged(object sender, RoutedEventArgs e)
    {
        // A dictation refused for want of a microphone no longer is once one is selected.
        if (Microphones.SelectedIndex >= 0) DictateNotices.Clear(DictationController.NoMicrophoneSelectedKey);
        UpdateContext(); PreferenceEdited();
    }
    // The stored values again in the controls that hold these settings: what the card of a refused value offers.
    private void ShowStored(IReadOnlyCollection<string> names)
    {
        undoing = null;
        foreach (var control in PreferenceControls.Where(control => control.Names.Any(names.Contains))) control.Show(settings);
        ShowAltGrWarnings();
        ShowRefusals(PreferenceSections.Storable(ShownPreferences(), settings, StoredTogether()).Refused, false);
        UpdateUnsaved();
    }
    // Leaving stores what is still shown and not stored, a field being typed in included. False while a value cannot be stored: its
    // card says why in its section, and what was about to happen waits until the value is corrected or the stored one is taken back.
    private bool SettlePreferences(bool exiting = false)
    {
        pages.CommitEdits();
        return StoreChanges(true, exiting: exiting);
    }
    // Quit and the restart of an update would drop a preference that could not be stored and unsaved transcript edits on History: the
    // window shows the first and asks about the second. False when one is kept, so Private Flow keeps running. When the edits could
    // not be saved, History comes into view with the card that says why, even from Settings or another page.
    internal async Task<bool> SettleBeforeExitAsync()
    {
        if (!SettlePreferences(exiting: true)) { OpenWindow(); return false; }
        if (!pages.HasUnsavedTranscriptEdits) return true;
        OpenWindow();
        return await pages.SettleUnsavedTranscriptEditsAsync(() => ShowPage(MeetingsPanel.HistoryPage));
    }
    // Pickers under the composer change the same, still unsaved, preferences as the settings pages.
    private void ChipClick(object sender, RoutedEventArgs e)
    {
        var chip = (System.Windows.Controls.Button)sender;
        if (chip == OutputChip)
        {
            var menu = new System.Windows.Controls.ContextMenu { PlacementTarget = chip, Placement = System.Windows.Controls.Primitives.PlacementMode.Top, VerticalOffset = -4 };
            foreach (var (option, title, description) in new[]
            {
                (OutputExact, "Exact", "Word for word, as transcribed"),
                (OutputClean, "Clean", "Removes filler words and stutters, keeps your wording"),
                (OutputConcise, "Concise", ConciseDescription.Text),
                (OutputLocal, "Local polish", "Polished by the optional model on this PC")
            })
                menu.Items.Add(WorkspacePages.PrivacyChoice(title, description, option == OutputConcise, option.IsChecked == true, () => option.IsChecked = true));
            menu.IsOpen = true;
            return;
        }
        IEnumerable<(string, bool, Action)> choices =
            chip == MicrophoneChip ? Microphones.Items.OfType<MicrophoneDevice>().Select(device => (device.Name, ReferenceEquals(Microphones.SelectedItem, device), (Action)(() => Microphones.SelectedItem = device)))
            : chip == LanguageChip ? Languages.Items.OfType<ComboBoxItem>().Select(language => ((string)language.Content, ReferenceEquals(Languages.SelectedItem, language), (Action)(() => Languages.SelectedItem = language)))
            : [("Paste into the selected field", AutoInsert.IsChecked == true, () => AutoInsert.IsChecked = true), (settings.SaveDictationAudio ? "Copy WAV path" : "Review first", AutoInsert.IsChecked != true, () => AutoInsert.IsChecked = false)];
        WorkspacePages.Choices(chip, choices);
    }
    // The chips under the composer show what the next dictation uses: the current, possibly unsaved, choices, or while a profile is active
    // its language, style and pasting, read-only and named as the profile's, so a chip never says Clean while text goes to the API.
    private void UpdateContext()
    {
        if (!contextReady) return;
        var next = DictationPreferences(); var profile = ActiveProfile();
        MicrophoneChipText.Text = Microphones.SelectedItem is MicrophoneDevice device ? (device.Id.Length == 0 ? "Default" : device.Name) : "No microphone";
        LanguageChipText.Text = Languages.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == next.Language)?.Content as string ?? "Automatic";
        OutputChipText.Text = next.OutputStyle switch { OutputStyle.Exact => "Exact", OutputStyle.Concise => "Concise", OutputStyle.LocalPolish => "Local polish", _ => "Clean" };
        if (dictation?.IsRecording != true) ShowRecordingOutput(next.SaveDictationAudio, !preferencesLocked);
        PasteChipText.Text = next.SaveDictationAudio ? next.AutoInsert ? "Paste path" : "Copy path" : next.AutoInsert ? "Paste into the field" : "Review first";
        var sendsText = !next.SaveDictationAudio && next.OutputStyle == OutputStyle.Concise && !next.LiteralMode;
        OutputChipIcon.Data = (Geometry)FindResource(sendsText ? "IconApi" : "IconShield"); OutputChipIcon.Stroke = (Brush)FindResource(sendsText ? "DangerText" : "OnThisPc");
        foreach (var chip in new[] { LanguageChip, OutputChip, PasteChip }) chip.IsEnabled = !preferencesLocked && profile is null;
        LanguageChip.Visibility = OutputChip.Visibility = next.SaveDictationAudio ? Visibility.Collapsed : Visibility.Visible;
        // A screen reader announces the current choice with the chip, as the Meetings chips do.
        foreach (var (chip, text) in new[] { (MicrophoneChip, MicrophoneChipText), (LanguageChip, LanguageChipText), (OutputChip, OutputChipText), (PasteChip, PasteChipText) })
            AutomationProperties.SetName(chip, profile is not null && chip != MicrophoneChip ? $"{chip.ToolTip} of the profile {profile.Name}: {text.Text}" : $"{chip.ToolTip}: {text.Text}");
    }
    private void ShowRecordingOutput(bool waveFile, bool enabled)
    {
        RecordingOutputChip.Content = waveFile ? "Output · WAV" : "Output · Text";
        RecordingOutputChip.IsEnabled = enabled;
        RecordingsFolderButton.Visibility = waveFile || System.IO.Directory.Exists(DictationController.RecordingsFolder) ? Visibility.Visible : Visibility.Collapsed;
    }
    private void BuildNavigation()
    {
        Geometry Icon(string key) => (Geometry)FindResource(key);
        ((System.Windows.Controls.Panel)SettingsDialog.Parent).Children.Remove(SettingsDialog);
        navigationItems.AddRange([
            new("Dictate", "", Icon("IconMicrophone"), DictatePage, null, false, "record transcript copy export recover clear transcribe file original changes", Notices: DictateNotices),
            new("Meetings", "", Icon("IconMeetings"), pages.Meetings.Content, pages.Meetings.Actions, false, "record start stop title system audio languages retain unfinished wave"),
            new("History", "", Icon("IconRecover"), pages.History.Content, pages.History.Actions, false, "archive past meetings transcript notes model written evidence search hits speaker re-transcribe export calendar tasks ics delete expired retention"),
            new("Vocabulary", "", Icon("IconBook"), VocabularyPage, pages.Libraries.Actions, true, "names terms spellings corrections aliases snippets teach import export phrases", Notices: pages.LibrariesNotices),
            new(PreferenceSections.Audio, "", Icon("IconMicrophone"), AudioSection, null, true, "audio microphone input output playback device system audio loopback colour color swatch wave", true, AudioNotices),
            new(ShortcutsTitle, "", Icon("IconKeyboard"), ShortcutsSection, null, true, "shortcut hotkey toggle hold to talk meeting profile keys output switch WAV recording file", true, ShortcutsNotices),
            new(PreferenceSections.LanguageAndPasting, "Dictation", Icon("IconSliders"), DictationSection, null, true, "dictation language auto-paste paste insertion formatting spoken technical literal", true, DictationNotices),
            new(PreferenceSections.TextStyle, "Dictation", Icon("IconSparkle"), OutputPage, null, true, "output style exact clean concise local polish api endpoint base url model key variable environment rewrite wait queue meeting notes", true, OutputNotices),
            new(ProfilesTitle, "Dictation", Icon("IconUser"), pages.Profiles.Content, pages.Profiles.Actions, true, "profile shortcut application tray", true, pages.ProfilesNotices),
            new(MeetingDefaultsTitle, "Meetings", Icon("IconMeetings"), pages.MeetingSettings.Content, pages.MeetingSettings.Actions, true, "meetings languages default retain audio retention days keep notes folder obsidian markdown", true, pages.MeetingSettingsNotices),
            new(ModelsTitle, "System", Icon("IconDownload"), pages.Models.Content, pages.Models.Actions, true, "models install remove download size disk gpu processor cpu runs on used for whisper silero qwen llama local polish meeting notes style api rules extractive", true, pages.ModelsNotices),
            new(SpeechRecognitionTitle, "System", Icon("IconPulse"), pages.SpeechEngine.Content, pages.SpeechEngine.Actions, true, "speech recognition engine setup status diagnostics export synthetic check whisper model apply processor gpu cpu silero detection polish paths warm", true, pages.SpeechNotices),
            new("About and updates", "System", Icon("IconInfo"), AboutPage, null, true, "about update version privacy tray quit", true, AboutNotices)]);
        foreach (var item in navigationItems.Where(item => item.Page.Parent is null))
        { item.Page.Visibility = Visibility.Collapsed; (item.InSettings ? SettingsPages : Pages).Children.Add(item.Page); }
        var view = new ListCollectionView(navigationItems);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(NavigationItem.SidebarGroup)));
        view.Filter = entry => entry is NavigationItem item && (!item.InSettings || SearchBox.Text.Trim().Length > 0) && Matches(item, SearchBox.Text);
        Navigation.ItemsSource = view;
        var sections = new ListCollectionView(navigationItems.Where(item => item.InSettings).ToList());
        sections.GroupDescriptions.Add(new PropertyGroupDescription(nameof(NavigationItem.Group)));
        sections.Filter = entry => Matches((NavigationItem)entry, SettingsSearchBox.Text);
        SettingsNavigation.ItemsSource = sections;
        Navigation.SelectedItem = navigationItems[0];
        SettingsNavigation.SelectedItem = sections.GetItemAt(0);
    }
    private static bool Matches(NavigationItem item, string search)
    {
        var words = search.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return words.All(word => item.Title.Contains(word, StringComparison.OrdinalIgnoreCase) || item.Keywords.Contains(word, StringComparison.OrdinalIgnoreCase));
    }
    private void NavigationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (filtering || Navigation.SelectedItem is not NavigationItem item || ReferenceEquals(item, currentPage)) return;
        if (item.InSettings) { ShowSettings(item); return; }
        if (currentPage is not null) currentPage.Page.Visibility = Visibility.Collapsed;
        currentPage = item;
        item.Page.Visibility = Visibility.Visible;
        PageTitle.Text = item.Title;
        ForgetLastChange();
        PlaceActions();
        ShowWhereTheUserIs();
    }
    // The unsaved-preferences actions are one element: in the settings popup while it is open, otherwise on the page.
    private void PlaceActions()
    {
        PreferenceSlot.Content = SettingsPreferenceSlot.Content = null;
        var (item, slot) = settingsOverlay is null ? (currentPage, PreferenceSlot) : (currentSection, SettingsPreferenceSlot);
        if (item?.ShowsPreferences == true) slot.Content = PreferenceActions;
        PageActions.Content = currentPage?.Actions;
        SettingsActions.Content = currentSection?.Actions;
    }
    // Opens a page, or the settings popup at the section of that name.
    internal async void ShowPage(string title)
    {
        var item = navigationItems.First(item => item.Title == title);
        if (item.InSettings) { ShowSettings(item); return; }
        if (!await CloseSettingsAsync()) return;
        if (SearchBox.Text.Length > 0) SearchBox.Clear();
        Navigation.SelectedItem = item;
    }
    private void OpenPage(string title) { ShowPage(title); OpenWindow(); }
    internal void ShowSettings(string? section = null) =>
        ShowSettings(section is null ? currentSection ?? navigationItems.First(item => item.InSettings) : navigationItems.First(item => item.InSettings && item.Title == section));
    private void ShowSettings(NavigationItem section)
    {
        // The notice of an update or of Quit covers the window until Private Flow restarts or ends.
        if (updating || WindowOverlay.IsShown(this, ConfirmationDialog.NoticeAutomationName)) return;
        if (SearchBox.Text.Length > 0) SearchBox.Clear();
        if (SettingsSearchBox.Text.Length > 0) SettingsSearchBox.Clear();
        if (settingsOverlay is null)
        {
            settingsOverlay = new WindowOverlay(this, SettingsDialog, SettingsAutomationName);
            settingsOverlay.Closed += SettingsClosed;
            ForgetLastChange();
        }
        SettingsNavigation.SelectedItem = section;
        PlaceActions();
        ShowWhereTheUserIs();
        SettingsSearchBox.Focus();
    }
    internal bool SettingsOpen => settingsOverlay is not null;
    // For the verification, which replaces the setup scripts with stand-ins.
    internal WorkspacePages Workspace => pages;
    // For the verification, which starts a dictation with a synthetic source for the microphone.
    internal DictationController Dictation => dictation;
    internal MicrophoneDevices Devices => devices;
    internal string SettingsSection => currentSection?.Title ?? "";
    internal void CloseSettings() => _ = CloseSettingsAsync();
    // Leaving the popup stores what is shown there; it stays open while a value cannot be stored, so none stays pending unnoticed.
    internal Task<bool> CloseSettingsAsync()
    {
        if (settingsOverlay is null) return Task.FromResult(true);
        if (!SettlePreferences()) return Task.FromResult(false);
        settingsOverlay?.Close();
        return Task.FromResult(true);
    }
    // The preferences a dictation starting now would take, read as DictationController reads them.
    internal Settings DictationSettings() => DictationPreferences();
    // For the verification of the invariant on the settings field.
    internal Settings SharedSettings => settings;
    private void SettingsClosed()
    {
        settingsOverlay = null;
        ForgetLastChange();
        PlaceActions();
        ShowWhereTheUserIs();
    }
    private void SettingsClick(object sender, RoutedEventArgs e) => ShowSettings();
    private void CloseSettingsClick(object sender, RoutedEventArgs e) => CloseSettings();
    private void OpenProfilesClick(object sender, RoutedEventArgs e) => ShowSettings(ProfilesTitle);
    // Bubbling, so an open drop-down or a shortcut field that takes Escape itself keeps the popup open.
    private void SettingsKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        CloseSettings(); e.Handled = true;
    }
    private void SettingsNavigationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (filtering || SettingsNavigation.SelectedItem is not NavigationItem section || ReferenceEquals(section, currentSection)) return;
        if (currentSection is not null) currentSection.Page.Visibility = Visibility.Collapsed;
        currentSection = section;
        section.Page.Visibility = Visibility.Visible;
        SettingsTitle.Text = section.Title;
        PlaceActions();
        ShowWhereTheUserIs();
    }
    private void SearchChanged(object sender, TextChangedEventArgs e) => Filter(Navigation, currentPage);
    private void SettingsSearchChanged(object sender, TextChangedEventArgs e) => Filter(SettingsNavigation, currentSection);
    // The open page or section stays open and selected while it matches; otherwise nothing is selected.
    private void Filter(System.Windows.Controls.ListBox list, NavigationItem? open)
    {
        if (list.ItemsSource is not ListCollectionView view) return;
        filtering = true;
        try { view.Refresh(); list.SelectedItem = open is not null && view.Contains(open) ? open : null; }
        finally { filtering = false; }
    }
    private void SearchKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { SearchBox.Clear(); Navigation.Focus(); e.Handled = true; }
        else if (e.Key == Key.Down && Navigation.Items.Count > 0) { (Navigation.ItemContainerGenerator.ContainerFromIndex(0) as UIElement)?.Focus(); e.Handled = true; }
        else if (e.Key == Key.Enter && Navigation.Items.Count > 0 && Navigation.Items[0] is NavigationItem first)
        {
            e.Handled = true;
            if (first.InSettings) { ShowSettings(first); return; }
            SearchBox.Clear(); Navigation.SelectedItem = first;
            (Navigation.ItemContainerGenerator.ContainerFromItem(first) as UIElement)?.Focus();
        }
    }
    private void SettingsSearchKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape && SettingsSearchBox.Text.Length > 0) { SettingsSearchBox.Clear(); e.Handled = true; }
        else if (e.Key == Key.Down && SettingsNavigation.Items.Count > 0) { (SettingsNavigation.ItemContainerGenerator.ContainerFromIndex(0) as UIElement)?.Focus(); e.Handled = true; }
        else if (e.Key == Key.Enter && SettingsNavigation.Items.Count > 0 && SettingsNavigation.Items[0] is NavigationItem first)
        {
            SettingsSearchBox.Clear(); SettingsNavigation.SelectedItem = first;
            (SettingsNavigation.ItemContainerGenerator.ContainerFromItem(first) as UIElement)?.Focus(); e.Handled = true;
        }
    }
    private void FocusSearchOnSlash(object sender, TextCompositionEventArgs e)
    {
        if (e.Text != "/" || Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase) return;
        (settingsOverlay is null ? SearchBox : SettingsSearchBox).Focus(); e.Handled = true;
    }
    // The page or settings section on screen, or none while the window is hidden or minimised.
    private void ShowWhereTheUserIs()
    {
        if (!contextReady) return;
        board.Show(!IsVisible || WindowState == WindowState.Minimized ? null : settingsOverlay is not null ? currentSection?.Title : currentPage?.Title);
    }
    // A pointer in the sidebar stays visible independently of transient outcomes.
    private void ShowUnseen()
    {
        var pointer = board.Pointer;
        if (pointer is not null && StatusPointerText.Text != pointer) Announcements.Say(this, pointer, "Notices");
        StatusPointerText.Text = pointer ?? "";
        StatusPointer.Visibility = pointer is null ? Visibility.Collapsed : Visibility.Visible;
        System.Windows.Automation.AutomationProperties.SetName(StatusPointer, pointer ?? "");
        foreach (var item in navigationItems)
            item.Marker = board.Marker(item.Title) switch { NoticeKind.Error => (Brush)FindResource("ErrorText"), NoticeKind.Warning => (Brush)FindResource("WarningText"), _ => null };
        var settingsMarker = navigationItems.Where(item => item.InSettings).Select(item => item.Marker).FirstOrDefault(marker => marker is not null);
        SettingsUnseenDot.Fill = settingsMarker; SettingsUnseenDot.Visibility = settingsMarker is null ? Visibility.Collapsed : Visibility.Visible;
    }
    private void StatusPointerClick(object sender, RoutedEventArgs e) => board.OpenNewest(ShowPage);
    internal string? StatusPointerShown => StatusPointer.Visibility == Visibility.Visible ? StatusPointerText.Text : null;
    internal Brush? MarkerOf(string title) => navigationItems.First(item => item.Title == title).Marker;
    private void SetState(BrandState state, string text)
    {
        tray.SetState(state, text);
        Announcements.Say(this, text, "Recording");
    }
    private void ShowEngineState()
    {
        var ready = System.IO.File.Exists(settings.EnginePath) && System.IO.File.Exists(settings.ModelPath);
        EngineState.Text = ready ? "Speech engine ready" : "Speech setup needed";
        StatusDot.Fill = (Brush)FindResource(ready ? "Ready" : "WarningText");
        var host = ApiHost(settings);
        ConciseDescription.Text = $"Rewritten by the API. Text and vocabulary go to {host}, never audio. Falls back to Clean.";
    }
    private static string ApiHost(Settings source) => Uri.TryCreate(source.RewriteEndpoint, UriKind.Absolute, out var address) && address.Scheme is "http" or "https" ? address.Authority : "your API";
    // Match the black window: dark title bar, black caption on Windows 11 (ignored on 10).
    private void SystemPreferenceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast) && new WindowInteropHelper(this).Handle is var handle && handle != 0)
            UseDarkTitleBar(handle);
    }
    internal static void UseDarkTitleBar(nint handle)
    {
        var contrast = SystemParameters.HighContrast;
        int on = contrast ? 0 : 1, black = contrast ? -1 : 0x000000, white = contrast ? -1 : 0xFFFFFF, edge = contrast ? -1 : 0x262626;
        DwmSetWindowAttribute(handle, 20, ref on, sizeof(int));
        DwmSetWindowAttribute(handle, 35, ref black, sizeof(int));
        DwmSetWindowAttribute(handle, 36, ref white, sizeof(int));
        DwmSetWindowAttribute(handle, 34, ref edge, sizeof(int));
    }
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
    internal void Welcome()
    {
        ShowSettings(SpeechRecognitionTitle);
        var shortcut = dictationShortcut is null
            ? $"{ShortcutName(activeShortcut)} is unavailable. Choose a free combination in Shortcuts."
            : $"Your dictation shortcut is {ShortcutName(activeShortcut)}.";
        _ = ConfirmationDialog.InformAsync(this, "Welcome to Private Flow", $"{EngineState.Text}. {shortcut}\n\n{ShownPrivacy(settings).Explanation(settings.RewriteEndpoint)}\n\nChoose Run check under Speech recognition to try generated speech without the microphone or a paste.");
    }
    internal void OpenWindow() { Show(); WindowState = WindowState.Normal; Activate(); }
    internal void DictationShortcutPressed()
    {
        if (EditingShortcut) ShowRegisteredInField(activeShortcut, DictationOwner);
        else dictation.Toggle(activeShortcut);
    }
    // Capturing a shortcut preference must not activate a registered shortcut itself.
    private bool EditingShortcut => ShortcutBox.IsKeyboardFocusWithin || MeetingShortcutBox.IsKeyboardFocusWithin || MarkShortcutBox.IsKeyboardFocusWithin || MemoShortcutBox.IsKeyboardFocusWithin || SwitchOutputShortcutBox.IsKeyboardFocusWithin || pages.EditingProfileShortcut;
    private const string DictationOwner = PreferenceSections.DictationOwner, MeetingOwner = PreferenceSections.MeetingOwner, MarkOwner = PreferenceSections.MarkOwner,
        MemoOwner = PreferenceSections.MemoOwner, SwitchOutputOwner = PreferenceSections.SwitchOutputOwner;
    private const string SwitchOutputHintKey = "shortcut-switch-output-hint", SwitchOutputRejectedKey = "shortcut-switch-output-rejected",
        SwitchOutputTakenKey = "shortcut-taken-switch-output", SwitchOutputAltGrKey = "shortcut-switch-output-altgr";
    private string? ShortcutTakenBy(string field, ActivationShortcut candidate) =>
        PreferenceSections.ShortcutTakenBy(field, candidate, pendingShortcut, pendingMeetingShortcut, pendingMarkShortcut, pendingMemoShortcut, pendingSwitchOutputShortcut);
    private const string DictationHintKey = "shortcut-dictation-hint", MeetingHintKey = "shortcut-meeting-hint", MarkHintKey = "shortcut-mark-hint", MemoHintKey = "shortcut-memo-hint";
    private const string DictationRejectedKey = "shortcut-dictation-rejected", MeetingRejectedKey = "shortcut-meeting-rejected", MarkRejectedKey = "shortcut-mark-rejected", MemoRejectedKey = "shortcut-memo-rejected",
        ShortcutsLockedKey = "shortcuts-locked", DictationShortcutTakenKey = "shortcut-taken-dictation", MeetingShortcutTakenKey = "shortcut-taken-meeting", MarkShortcutTakenKey = "shortcut-taken-mark",
        MemoShortcutTakenKey = "shortcut-taken-memo";
    // A registered shortcut pressed in a shortcut field reaches Private Flow as a hotkey, never as keys of the field, so the field says what
    // the combination already is instead of showing nothing.
    private void ShowRegisteredInField(ActivationShortcut pressed, string owner)
    {
        var name = ShortcutName(pressed);
        if (ShortcutBox.IsKeyboardFocusWithin)
        {
            if (owner == DictationOwner) { ShowShortcutHint(DictationHintKey, $"{name} is the current dictation shortcut."); }
            else RejectShortcut(DictationRejectedKey, $"{name} is already in use", $"It is {owner}. Choose a different combination for dictation.");
        }
        else if (MeetingShortcutBox.IsKeyboardFocusWithin)
        {
            if (owner == MeetingOwner) { ShowShortcutHint(MeetingHintKey, $"{name} is the current meeting shortcut."); }
            else RejectShortcut(MeetingRejectedKey, $"{name} is already in use", $"It is {owner}. Choose a different combination for meetings.");
        }
        else if (MarkShortcutBox.IsKeyboardFocusWithin)
        {
            if (owner == MarkOwner) { ShowShortcutHint(MarkHintKey, $"{name} is the current mark shortcut."); }
            else RejectShortcut(MarkRejectedKey, $"{name} is already in use", $"It is {owner}. Choose a different combination for marks.");
        }
        else if (SwitchOutputShortcutBox.IsKeyboardFocusWithin)
        {
            if (owner == SwitchOutputOwner) ShowShortcutHint(SwitchOutputHintKey, $"{name} is the current output switch shortcut.");
            else RejectShortcut(SwitchOutputRejectedKey, $"{name} is already in use", $"It is {owner}. Choose another combination.");
        }
        else if (MemoShortcutBox.IsKeyboardFocusWithin)
        {
            if (owner == MemoOwner) { ShowShortcutHint(MemoHintKey, $"{name} is the current memo shortcut."); }
            else RejectShortcut(MemoRejectedKey, $"{name} is already in use", $"It is {owner}. Choose a different combination for memos.");
        }
        else pages.ProfilesNotices.Report(new(WorkspacePages.ProfileShortcutKey, NoticeKind.Warning, $"{name} is already in use", $"It is {owner}. Choose a different combination for this profile."));
    }
    internal void MeetingShortcutPressed()
    {
        if (quitting) return;
        if (EditingShortcut) { if (activeMeetingShortcut is { } meeting) ShowRegisteredInField(meeting, MeetingOwner); return; }
        if (dictation.IsQueued) { dictation.ShowWaiting(); return; }
        var decision = pages.PressMeetingShortcut(dictation.IsRecording || dictation.IsBusy);
        if (decision.Action == MeetingShortcutAction.Refuse) tray.ShowBalloon(5000, TrayIcon.MeetingsTitle, decision.Reason, Forms.ToolTipIcon.Warning);
    }
    // Marks the meeting that records; the window stays where it is, and a refusal is said in the tray.
    internal void MarkShortcutPressed()
    {
        if (quitting) return;
        if (EditingShortcut) { if (activeMarkShortcut is { } mark) ShowRegisteredInField(mark, MarkOwner); return; }
        var decision = pages.PressMarkShortcut();
        if (decision.Action == MarkAction.Refuse) tray.ShowBalloon(5000, TrayIcon.MeetingsTitle, decision.Reason, Forms.ToolTipIcon.Warning);
    }
    internal void MemoShortcutPressed()
    {
        if (quitting || activeMemoShortcut is not { } memo) return;
        if (EditingShortcut) { ShowRegisteredInField(memo, MemoOwner); return; }
        dictation.ToggleMemo(memo);
    }
    internal void ProfileShortcutPressed(DictationProfile profile)
    {
        ActivationShortcut shortcut = new(profile.ShortcutModifiers, profile.ShortcutKey);
        if (!dictation.IsBusy && !dictation.IsRecording)
        {
            if (EditingShortcut) { ShowRegisteredInField(shortcut, $"the shortcut of the profile “{profile.Name}”"); return; }
            SelectProfile(profile); dictation.Start(true, shortcut);
        }
        // With its shortcut, so a repeated message of a held profile shortcut is told from a press in hold to talk.
        else if (dictation.IsRecording) dictation.Toggle(shortcut);
        else if (!EditingShortcut) dictation.ShowWaiting();
    }
    private void TimerTick(object? sender, EventArgs e)
    {
        WhisperEngine.UnloadIfIdle(); LocalRewriter.UnloadIfIdle(settings.KeepPolishWarm);
        if (dictation.IsRecording) { dictation.ShowRecordingProgress(); dictation.FollowHeldShortcut(); dictation.StartPolishEarly(); }
        else if (dictation.IsBusy) { tray.AnimateProcessing(); dictation.FollowHeldShortcut(); }
        // Announce a found update only between dictations, so the balloon never covers a recording.
        else updates.AnnounceIfNew();
    }
    bool IDictationView.OtherOperationActive => pages.OperationActive;
    bool IDictationView.Updating => updating;
    bool IDictationView.WindowShowing => IsVisible && WindowState != WindowState.Minimized;
    bool IDictationView.MicrophoneSelected => App.LibraryAudio is not null || Microphones.SelectedIndex >= 0;
    Settings IDictationView.DictationPreferences()
    {
        // A choice made an instant ago, whose store is still queued, belongs to this dictation.
        if (storeQueued) StoreChanges();
        var stored = DictationPreferences();
        lastDictationLanguage = stored.Language;
        return stored;
    }
    NoticeList IDictationView.Notices => DictateNotices.Notices;
    void IDictationView.SpeechNotSetUp() { pages.ReportSpeechNotSetUp(); OpenPage(SpeechRecognitionTitle); }
    private readonly DispatcherTimer outcomeTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    private void ShowOutcome(string message)
    {
        Outcome.Text = message;
        Outcome.Visibility = Visibility.Visible;
        outcomeTimer.Stop();
        outcomeTimer.Start();
        Announcements.Say(this, message, "Outcome");
    }
    void IDictationView.ShowStatus(string message)
    {
        Status.Text = message;
        if (settingsOverlay is not null || DictatePage.Visibility != Visibility.Visible) ShowOutcome(message);
        else Announcements.Say(this, message, "Dictation");
    }
    void IDictationView.ShowRecording()
    {
        ShowKeepClip();
        ShowComposerActivity(true);
        CancelButton.IsEnabled = true;
        RecordButton.Content = "Stop";
        Microphones.IsEnabled = Languages.IsEnabled = false;
        SetPreferencesEnabled(false);
        SetState(BrandState.Recording, "Private Flow — recording");
    }
    void IDictationView.ShowTranscribing()
    {
        RecordButton.IsEnabled = MemoButton.IsEnabled = false;
        ShowComposerActivity(false);
        SetState(BrandState.Processing, dictation.SavingAudio ? "Private Flow — saving WAV" : "Private Flow — transcribing");
    }
    void IDictationView.ShowFileTranscription() { ShowComposerActivity(false); SetPreferencesEnabled(false); RecordButton.IsEnabled = MemoButton.IsEnabled = false; CancelButton.IsEnabled = true; }
    void IDictationView.ShowIdle()
    {
        ShowComposerActivity(null);
        RecordButton.Content = "Record";
        RecordButton.IsEnabled = MemoButton.IsEnabled = Microphones.Items.Count > 0;
        CancelButton.IsEnabled = false;
        Microphones.IsEnabled = Languages.IsEnabled = true;
        SetPreferencesEnabled(true);
        SetState(BrandState.Idle, "Private Flow — ready");
    }
    void IDictationView.ShowResult(string original, string final) { Original.Text = original; Transcript.Text = final; ShowComparison(original, final); ShowKeepClip(); }
    // Turning the setting off releases a kept dictation at once.
    private void ShowKeepClip()
    {
        if (!settings.KeepDictationClips) dictation.ForgetClip();
        KeepClipButton.Visibility = dictation.LastClip is not null ? Visibility.Visible : Visibility.Collapsed;
    }
    private void KeepClipClick(object sender, RoutedEventArgs e)
    {
        if (dictation.LastClip is not { } clip || string.IsNullOrWhiteSpace(Transcript.Text)) return;
        try { var id = DictationClips.Keep(clip.Samples, clip.Language, Transcript.Text); dictation.ForgetClip(); ShowKeepClip(); Status.Text = $"Kept as test clip {id}, on this PC only."; }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { DictateNotices.Report(new(KeepClipFailedKey, NoticeKind.Error, "Not kept as a test clip", ex.Message)); }
    }
    void IDictationView.OpenPage(string title) => OpenPage(title);
    private void RecordClick(object sender, RoutedEventArgs e) => dictation.Toggle();
    private void NewMemoClick(object sender, RoutedEventArgs e) => dictation.ToggleMemo();
    // Copy puts a memo's text on the clipboard; the verification replaces it, so its checks never touch the real clipboard.
    internal Action<string> CopyMemoText = System.Windows.Clipboard.SetText;
    private const string MemoFailedKey = "dictate-memo-failed";
    void IDictationView.ShowMemos() => ShowMemos();
    private void ShowMemos()
    {
        var memos = dictation.Memos.List();
        MemoList.ItemsSource = memos.Select(memo => new MemoRow(memo)).ToList();
        MemoCount.Text = memos.Count == 0 ? "none yet" : $"{memos.Count} of {VoiceMemos.Capacity} kept";
        EmptyMemos.Visibility = memos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DeleteAllMemosButton.Visibility = memos.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }
    private void CopyMemoClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not MemoRow row) return;
        try { CopyMemoText(row.Memo.Text); DictateNotices.Clear(MemoFailedKey); Status.Text = "Memo copied. Paste it into the app you choose."; }
        catch (COMException) { DictateNotices.Report(new(MemoFailedKey, NoticeKind.Error, "Not copied", "The clipboard is busy. Try Copy again in a moment.")); }
    }
    private void DeleteMemoClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is MemoRow row) ChangeMemos(() => dictation.Memos.Delete(row.Memo.Id), "Memo deleted.");
    }
    private async void DeleteAllMemosClick(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmationDialog.AskAsync(this, "Delete all memos?", "Their text is deleted from this PC and cannot be recovered.", "Delete all")) return;
        ChangeMemos(dictation.Memos.DeleteAll, "All memos deleted.");
    }
    private void ChangeMemos(Action change, string done)
    {
        try { change(); DictateNotices.Clear(MemoFailedKey); Status.Text = done; }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { DictateNotices.Report(new(MemoFailedKey, NoticeKind.Error, "Memos not changed", ex.Message)); }
        ShowMemos();
    }
    private void CancelClick(object sender, RoutedEventArgs e) => _ = dictation.CancelAsync();
    private void CopyClick(object sender, RoutedEventArgs e)
    {
        try { if (!string.IsNullOrEmpty(Transcript.Text)) { System.Windows.Clipboard.SetText(Transcript.Text); DictateNotices.Clear(CopyFailedKey); Status.Text = "Copied. Paste into the app you choose."; } }
        catch (COMException) { DictateNotices.Report(new(CopyFailedKey, NoticeKind.Error, "Not copied", "The clipboard is busy. Select the text and copy it yourself.")); }
    }
    private void ClearClick(object sender, RoutedEventArgs e) { dictation.ForgetResult(); Transcript.Clear(); Original.Clear(); ShowComparison("", ""); ShowKeepClip(); Status.Text = "Ready"; }
    // Stores what the controls show and the settings do not hold yet, each control's settings on their own (PreferenceSections.Storable):
    // a value that cannot be stored waits on a card in its section while the others are stored. A field of the settings popup that is
    // being typed in is stored when it is left, not at each key. False when a value is left shown and not stored.
    private bool StoreChanges(bool leaving = false, bool fieldLeft = false, bool exiting = false)
    {
        if (!contextReady || storing) return true;
        // Stored once the dictation or the file transcription has finished (SetPreferencesEnabled); Quit and Update cannot wait for
        // that. Leaving Settings meanwhile still stops at a value that will not be stored then either.
        if (preferencesLocked && !exiting)
        {
            if (!leaving) return true;
            var waiting = PreferenceSections.Storable(ShownPreferences(), settings, StoredTogether()).Refused;
            ShowRefusals(waiting, true);
            return waiting.Count == 0;
        }
        if (!leaving && !fieldLeft && SettingsFieldBeingTyped()) return false;
        var before = settings.Snapshot();
        var switchBefore = activeSwitchOutputShortcut;
        var (dictationBefore, meetingBefore, markBefore, memoBefore) = (activeShortcut, activeMeetingShortcut, activeMarkShortcut, activeMemoShortcut);
        // Windows has the last word on a shortcut, so the changed ones are registered first: one it refuses keeps the previous
        // combination, which its field shows again beside the card that says so. What is stored is then decided with the combinations
        // Windows accepted, so nothing that depended on a refused one is stored with it.
        var asked = PreferenceSections.Storable(ShownPreferences(), settings, StoredTogether()).Stored;
        if (asked.Contains(nameof(Settings.ShortcutKey)) && TryApplyShortcut() is not null) { pendingShortcut = activeShortcut; ShortcutBox.Text = ShortcutName(activeShortcut); }
        if (asked.Contains(nameof(Settings.MeetingShortcutKey)) && TryApplyMeetingShortcut() is not null) { pendingMeetingShortcut = activeMeetingShortcut; MeetingShortcutBox.Text = MeetingShortcutName(activeMeetingShortcut); }
        if (asked.Contains(nameof(Settings.MarkShortcutKey)) && TryApplyMarkShortcut() is not null) { pendingMarkShortcut = activeMarkShortcut; MarkShortcutBox.Text = MeetingShortcutName(activeMarkShortcut); }
        if (asked.Contains(nameof(Settings.SwitchOutputShortcutKey)) && !ApplySwitchOutputShortcut())
        {
            pendingSwitchOutputShortcut = activeSwitchOutputShortcut;
            SwitchOutputShortcutBox.Text = MeetingShortcutName(activeSwitchOutputShortcut);
        }
        if (asked.Contains(nameof(Settings.MemoShortcutKey)) && TryApplyMemoShortcut() is not null) { pendingMemoShortcut = activeMemoShortcut; MemoShortcutBox.Text = MeetingShortcutName(activeMemoShortcut); }
        var shown = ShownPreferences();
        var outcome = PreferenceSections.Storable(shown, settings, StoredTogether());
        var next = outcome.Next;
        // A combination registered above whose change is refused after all is given back, so what is registered is what is stored.
        RestoreShortcuts(new(next.ShortcutModifiers, next.ShortcutKey), SavedMeetingShortcut(next),
            SavedOptionalShortcut(next.MarkShortcutModifiers, next.MarkShortcutKey), SavedOptionalShortcut(next.MemoShortcutModifiers, next.MemoShortcutKey), SavedOptionalShortcut(next.SwitchOutputShortcutModifiers, next.SwitchOutputShortcutKey));
        ShowRefusals(outcome.Refused, leaving);
        // An engine or model path typed by hand also empties the final-pass model and marks the setup as the user's own
        // (Settings.UsePathsEnteredByHand), which the fields' values carry in the shown settings; Undo brings both back as they were.
        if (outcome.Stored.Contains(nameof(Settings.EnginePath)) || outcome.Stored.Contains(nameof(Settings.ModelPath)))
            next.Take(undoing is { } undone ? undone.Before : shown, [nameof(Settings.MeetingModelPath), nameof(Settings.SpeechPathsCustom)]);
        // What the write changes; nothing, when Windows refused the only change, which then is neither saved nor undone.
        var written = Settings.Differences(next, settings);
        if (written.Count == 0)
        {
            if (PreferenceSections.Changed(shown, settings).Count == 0) undoing = null;
            UpdateUnsaved();
            return outcome.Refused.Count == 0;
        }
        var changed = PreferenceSections.Changed(next, settings);
        storing = true;
        try
        {
            settings.SaveAs(next);
            loadedVocabulary = settings.Vocabulary;
            pages.PreferencesStored(changed);
            if (changed.Contains(PreferenceSections.Profiles)) RefreshProfiles();
            ShowKeepClip();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            RestoreShortcuts(dictationBefore, meetingBefore, markBefore, memoBefore, switchBefore);
            UpdateShortcutHint();
            var message = "Nothing was stored, so nothing changed: " + ex.Message;
            PreferenceNotices.Report(new(PreferencesNotSavedKey, NoticeKind.Error, "Not saved", NoticeText.Short(message), NoticeText.Detail(message),
                new("Use the stored values", () => ShowStored(written))));
            UpdateUnsaved();
            return false;
        }
        finally { storing = false; }
        UpdateShortcutHint();
        DictateNotices.Clear(SettingsUnreadableKey);
        if (!string.IsNullOrWhiteSpace(settings.RewriteEndpoint)) DictateNotices.Clear(MissingEndpointKey);
        ShowAltGrWarnings();
        ShowSaved(before, written);
        UpdateUnsaved();
        return outcome.Refused.Count == 0;
    }
    // The settings stored or refused together: those of each control, and the notes folder with its switch, as a folder that cannot
    // be used is refused with the switch it was chosen for and not stored on its own.
    private IEnumerable<IReadOnlyList<string>> StoredTogether()
    {
        string[] notesFolder = [nameof(Settings.WriteNotesToFolder), nameof(Settings.NotesFolder)];
        return PreferenceControls.Select(control => control.Names).Where(names => !names.Any(notesFolder.Contains)).Append(notesFolder);
    }
    // For the verification, which sets controls without the keyboard and reads the stored values right after.
    internal bool StorePreferencesNow() => StoreChanges(true);
    // For the verification: every control shows these settings' preferences, which are then stored, as after setting each control back.
    internal bool RestorePreferences(Settings to)
    {
        foreach (var control in PreferenceControls) control.Show(to);
        ShowAltGrWarnings();
        return StoreChanges(true);
    }
    // An editable text field of the settings popup has the keyboard: a path, an address or a number is complete when the field is left.
    // The shortcut fields are read-only and take a whole combination at once; the search field holds no preference.
    private bool SettingsFieldBeingTyped() =>
        settingsOverlay is not null && Keyboard.FocusedElement is System.Windows.Controls.TextBox { IsReadOnly: false } field && !ReferenceEquals(field, SettingsSearchBox) && field.IsDescendantOf(SettingsDialog);
    // The field just left is complete, and the one the keyboard went to has not been typed in yet, so everything shown can be stored.
    private void SettingsFieldLeft(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (settingsOverlay is null || e.OldFocus is not System.Windows.Controls.TextBox { IsReadOnly: false } left || ReferenceEquals(left, SettingsSearchBox) || !left.IsDescendantOf(SettingsDialog)) return;
        StoreChanges(fieldLeft: true);
    }
    // Each section's card names the value that could not be stored there and offers the stored one, which stays in use; a section
    // without such a value loses the card. Leaving, the popup shows the first of them.
    private void ApiFieldKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape && sender is System.Windows.Controls.TextBox field)
        {
            var value = field == RewriteEndpoint ? settings.RewriteEndpoint : field == RewriteModel ? settings.RewriteModel : settings.RewriteKeyVariable;
            if (field.Text != value) { e.Handled = true; field.Text = value; StoreChanges(fieldLeft: true); }
            return;
        }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        ((UIElement)sender).MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
    }
    private void ShowApiErrors(IReadOnlyList<StoreRefusal> refused)
    {
        foreach (var (name, line, current) in new[]
        {
            (nameof(Settings.RewriteEndpoint), RewriteEndpointError, settings.RewriteEndpoint.Length == 0 ? "no endpoint" : ApiHost(settings)),
            (nameof(Settings.RewriteModel), RewriteModelError, settings.RewriteModel),
            (nameof(Settings.RewriteKeyVariable), RewriteKeyVariableError, settings.RewriteKeyVariable)
        })
        {
            var refusal = refused.FirstOrDefault(problem => problem.Names.Contains(name));
            line.Visibility = refusal is null ? Visibility.Collapsed : Visibility.Visible;
            var message = refusal is null ? "" : $"Not saved. {refusal.Message} Still using {current}. Press Esc in the field to restore it.";
            if (line.Text != message) Announcements.Say(this, message, name);
            line.Text = message;
        }
    }
    private void ShowRefusals(IReadOnlyList<StoreRefusal> refused, bool leaving)
    {
        ShowApiErrors(refused);
        foreach (var item in navigationItems.Where(item => item.Notices is not null))
        {
            if (refused.FirstOrDefault(refusal => refusal.Section == item.Title) is not { } refusal) { item.Notices!.Clear(PreferencesNotSavedKey); continue; }
            if (item.Title == PreferenceSections.TextStyle) continue;
            item.Notices!.Report(new(PreferencesNotSavedKey, NoticeKind.Error, "Not saved", NoticeText.Short(refusal.Message) + " The stored value stays in use.", NoticeText.Detail(refusal.Message),
                new("Use the stored value", () => ShowStored(refusal.Names))));
        }
        if (leaving && refused.Count > 0) ShowSettings(refused[0].Section);
    }
    // The last change, for Undo: the settings before it and the names it stored.
    private (Settings Before, IReadOnlyList<string> Names)? lastChange;
    // The change Undo is taking back, from its press until its values are stored: also across a write that failed and is tried
    // again, so that store too is the Undo and not a new change.
    private (Settings Before, IReadOnlyList<string> Names)? undoing;
    private bool changeShown;
    // The stored settings right after that change.
    private Settings? afterLastChange;
    // Another writer, such as a setup's result or a meeting's start, has since stored a value Undo would put back: the values from
    // before the last change are no longer what the user would return to.
    private void ForgetReplacedChange()
    {
        if (storing || lastChange is not { } last || afterLastChange is null) return;
        if (Settings.Differences(settings, afterLastChange, last.Names.ToHashSet()).Count > 0) ForgetLastChange();
    }
    private void ShowSaved(Settings before, IReadOnlyList<string> names)
    {
        var undone = undoing is not null;
        undoing = null;
        lastChange = undone ? null : (before, names);
        afterLastChange = settings.Snapshot();
        // On the Vocabulary page the corrections and snippets beside the list have their own Save button, so the text names the terms.
        var terms = settingsOverlay is null && names.SequenceEqual([nameof(Settings.Vocabulary)]);
        SavedText.Text = undone ? "Change undone" : terms ? "Terms saved" : "Saved";
        UndoButton.Visibility = undone ? Visibility.Collapsed : Visibility.Visible;
        changeShown = true;
        Announcements.Say(this, SavedText.Text, "Preferences");
    }
    // On another page, with Settings opened or closed, the change is no longer the one in view.
    private void ForgetLastChange() { lastChange = null; undoing = null; changeShown = false; PreferenceActions.Visibility = Visibility.Collapsed; }
    private void UndoClick(object sender, RoutedEventArgs e) => UndoLastChange();
    internal void UndoLastChange()
    {
        if (lastChange is not { } last) return;
        undoing = last;
        foreach (var control in PreferenceControls.Where(control => control.Names.Any(last.Names.Contains))) control.Show(last.Before);
        StoreChanges(true);
    }
    private const string PreferencesNotSavedKey = "preferences-not-saved";
    // The cards of the page or settings section in view.
    private NoticeStack PreferenceNotices => (settingsOverlay is null ? currentPage : currentSection)?.Notices ?? DictateNotices;
    private void SetPreferencesEnabled(bool enabled)
    {
        preferencesLocked = !enabled;
        pages.Enabled = enabled;
        foreach (var element in PreferenceControls.SelectMany(control => control.Locked)) element.IsEnabled = enabled;
        PreferenceActions.IsEnabled = MicrophoneChip.IsEnabled = LanguageChip.IsEnabled = OutputChip.IsEnabled = PasteChip.IsEnabled = ImportButton.IsEnabled = enabled;
        UpdateContext();
        if (enabled) { ShortcutsNotices.Clear(ShortcutsLockedKey); PreferenceEdited(); }
        else ShortcutsNotices.Raise(new(ShortcutsLockedKey, NoticeKind.Note, "Shortcuts are locked", "A dictation or a file transcription runs. The shortcuts can be changed once it has finished."));
    }
    private static List<string> ModifierNames(uint modifiers)
    {
        var names = new List<string>();
        if ((modifiers & 2) != 0) names.Add("Ctrl");
        if ((modifiers & 1) != 0) names.Add("Alt");
        if ((modifiers & 4) != 0) names.Add("Shift");
        if ((modifiers & 8) != 0) names.Add("Win");
        return names;
    }
    internal static string ShortcutName(ActivationShortcut shortcut)
    {
        var names = ModifierNames(shortcut.Modifiers);
        var key = KeyInterop.KeyFromVirtualKey((int)shortcut.Key).ToString();
        if (key.Length == 2 && key[0] == 'D' && char.IsDigit(key[1])) key = key[1..];
        names.Add(key);
        return string.Join(" + ", names);
    }
    // The Dictate and Meetings headings spell their shortcuts as key caps.
    private void UpdateShortcutHint()
    {
        var holding = settings.ShortcutBehavior == ShortcutBehavior.HoldToTalk;
        WorkspacePages.KeyHint(ShortcutHint, holding ? "Hold" : "", ShortcutName(activeShortcut).Split(" + "), settings.SaveDictationAudio ? "to record a WAV" : Transcript.Text.Length == 0 ? "to dictate in any app" : "to dictate");
        ShortcutNote.Text = (holding ? "Release the shortcut" : "Press the shortcut again") + " to finish. Esc cancels.";
        if (settings.SaveDictationAudio) Placeholder.Text = "WAV recordings stay on this PC. Open Recordings to find them.";
        else Placeholder.Text = "Your dictation appears here.";
        pages.ShowMeetingShortcut(activeMeetingShortcut is { } meeting ? ShortcutName(meeting).Split(" + ") : null);
        pages.ShowMarkShortcut(activeMarkShortcut is { } mark ? ShortcutName(mark).Split(" + ") : null);
    }
    private static ActivationShortcut PressedShortcut(System.Windows.Input.KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        uint flags = 0;
        if ((modifiers & ModifierKeys.Alt) != 0) flags |= 1;
        if ((modifiers & ModifierKeys.Control) != 0) flags |= 2;
        if ((modifiers & ModifierKeys.Shift) != 0) flags |= 4;
        if ((modifiers & ModifierKeys.Windows) != 0) flags |= 8;
        return new ActivationShortcut(flags, (uint)KeyInterop.VirtualKeyFromKey(key));
    }
    // What a key pressed in a shortcut field says instead of taking it: the modifiers held so far, so every press shows that the field
    // listens, or why the combination cannot be a shortcut. Null when candidate can be taken.
    internal static string? CaptureProblem(System.Windows.Input.KeyEventArgs e, out ActivationShortcut candidate)
    {
        candidate = PressedShortcut(e);
        if (HoldsOnlyModifiers(e))
            return string.Concat(ModifierNames(candidate.Modifiers).Select(name => name + " + ")) + "… Keep holding and press the last key of the combination.";
        return candidate.Problem is { } problem ? $"{ShortcutName(candidate)}: {problem}" : null;
    }
    // The warning for a Ctrl + Alt shortcut whose key types a character with AltGr on this keyboard; null for any other shortcut.
    internal static string? AltGrWarning(ActivationShortcut shortcut) =>
        shortcut.AltGrCharacter(WindowsKeyboardLayout.Current) is { } character
            ? ActivationShortcut.AltGrWarning(ShortcutName(shortcut), ShortcutName(shortcut with { Modifiers = shortcut.Modifiers & 4 }), character) : null;
    // The card of a shortcut field while its combination takes over an AltGr character, or none. A saved combination was chosen
    // knowing this, so its card stays in the section as a standing notice, without a pointer in the status line or a dot.
    internal static Notice? AltGrNotice(string key, ActivationShortcut? shortcut, bool saved = false) =>
        shortcut is { } chosen && AltGrWarning(chosen) is { } warning ? new(key, NoticeKind.Warning, "Takes over an AltGr character", warning, Standing: saved) : null;
    private const string DictationAltGrKey = "shortcut-dictation-altgr", MeetingAltGrKey = "shortcut-meeting-altgr", MarkAltGrKey = "shortcut-mark-altgr", MemoAltGrKey = "shortcut-memo-altgr";
    // The AltGr cards follow the combinations the shortcut fields show, saved or not.
    private void ShowAltGrWarnings()
    {
        foreach (var (key, shortcut, saved) in new[] { (DictationAltGrKey, (ActivationShortcut?)pendingShortcut, pendingShortcut == activeShortcut),
            (MeetingAltGrKey, pendingMeetingShortcut, pendingMeetingShortcut == activeMeetingShortcut), (MarkAltGrKey, pendingMarkShortcut, pendingMarkShortcut == activeMarkShortcut),
            (SwitchOutputAltGrKey, pendingSwitchOutputShortcut, pendingSwitchOutputShortcut == activeSwitchOutputShortcut),
            (MemoAltGrKey, pendingMemoShortcut, pendingMemoShortcut == activeMemoShortcut) })
            if (AltGrNotice(key, shortcut, saved) is { } notice) ShortcutsNotices.Raise(notice); else ShortcutsNotices.Clear(key);
    }
    // Only modifiers held so far: the field shows them as it listens, which is not a rejection.
    internal static bool HoldsOnlyModifiers(System.Windows.Input.KeyEventArgs e) =>
        (e.Key == Key.System ? e.SystemKey : e.Key) is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin;
    private void CaptureShortcut(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Tab) return; // Keep keyboard navigation out of the capture binding.
        e.Handled = true;
        if (e.Key == Key.Escape) { SettingsNavigation.Focus(); return; }
        if (CaptureProblem(e, out var candidate) is { } problem)
        {
            if (HoldsOnlyModifiers(e)) ShowShortcutHint(DictationHintKey, problem);
            else { ShowShortcutHint(DictationHintKey, null); RejectShortcut(DictationRejectedKey, "That combination cannot be the shortcut", problem); }
            return;
        }
        ChooseShortcut(candidate);
    }
    // A combination taken by the dictation shortcut field; the verification passes one, as it cannot hold real modifiers.
    internal void ChooseShortcut(ActivationShortcut candidate)
    {
        if (ShortcutTakenBy(DictationOwner, candidate) is { } owner)
        {
            ShowShortcutHint(DictationHintKey, null);
            RejectShortcut(DictationRejectedKey, $"{ShortcutName(candidate)} is already in use", $"It is {owner}. Choose a different combination for dictation."); return;
        }

        pendingShortcut = candidate;
        ShortcutBox.Text = ShortcutName(candidate);
        ShowShortcutHint(DictationHintKey, null);
        ShowAltGrWarnings();
    }
    private void CaptureMeetingShortcut(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Tab) return;
        e.Handled = true;
        if (e.Key == Key.Escape) { SettingsNavigation.Focus(); return; }
        if (e.Key is Key.Back or Key.Delete)
        {
            pendingMeetingShortcut = null; MeetingShortcutBox.Text = MeetingShortcutName(null);
            ShowShortcutHint(MeetingHintKey, null);
            return;
        }
        if (CaptureProblem(e, out var candidate) is { } problem)
        {
            if (HoldsOnlyModifiers(e)) ShowShortcutHint(MeetingHintKey, problem);
            else { ShowShortcutHint(MeetingHintKey, null); RejectShortcut(MeetingRejectedKey, "That combination cannot be the shortcut", problem); }
            return;
        }
        if (ShortcutTakenBy(MeetingOwner, candidate) is { } owner)
        {
            ShowShortcutHint(MeetingHintKey, null);
            RejectShortcut(MeetingRejectedKey, $"{ShortcutName(candidate)} is already in use", $"It is {owner}. Choose a different combination for meetings."); return;
        }

        pendingMeetingShortcut = candidate;
        MeetingShortcutBox.Text = ShortcutName(candidate);
        ShowShortcutHint(MeetingHintKey, null);
        ShowAltGrWarnings();
    }
    private void CaptureMarkShortcut(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Tab) return;
        e.Handled = true;
        if (e.Key == Key.Escape) { SettingsNavigation.Focus(); return; }
        if (e.Key is Key.Back or Key.Delete)
        {
            pendingMarkShortcut = null; MarkShortcutBox.Text = MeetingShortcutName(null);
            ShowShortcutHint(MarkHintKey, null);
            return;
        }
        if (CaptureProblem(e, out var candidate) is { } problem)
        {
            if (HoldsOnlyModifiers(e)) ShowShortcutHint(MarkHintKey, problem);
            else { ShowShortcutHint(MarkHintKey, null); RejectShortcut(MarkRejectedKey, "That combination cannot be the shortcut", problem); }
            return;
        }
        ChooseMarkShortcut(candidate);
    }
    // A combination taken by the mark shortcut field; the verification passes one, as it cannot hold real modifiers.
    internal void ChooseMarkShortcut(ActivationShortcut candidate)
    {
        if (ShortcutTakenBy(MarkOwner, candidate) is { } owner)
        {
            ShowShortcutHint(MarkHintKey, null);
            RejectShortcut(MarkRejectedKey, $"{ShortcutName(candidate)} is already in use", $"It is {owner}. Choose a different combination for marks."); return;
        }

        pendingMarkShortcut = candidate;
        MarkShortcutBox.Text = ShortcutName(candidate);
        ShowShortcutHint(MarkHintKey, null);
        ShowAltGrWarnings();
    }
    private void CaptureSwitchOutputShortcut(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Tab) return;
        e.Handled = true;
        if (e.Key == Key.Escape) { SettingsNavigation.Focus(); return; }
        if (e.Key is Key.Back or Key.Delete)
        {
            pendingSwitchOutputShortcut = null; SwitchOutputShortcutBox.Text = MeetingShortcutName(null);
            ShowShortcutHint(SwitchOutputHintKey, null);
            return;
        }
        if (CaptureProblem(e, out var candidate) is { } problem)
        {
            if (HoldsOnlyModifiers(e)) ShowShortcutHint(SwitchOutputHintKey, problem);
            else { ShowShortcutHint(SwitchOutputHintKey, null); RejectShortcut(SwitchOutputRejectedKey, "That combination cannot be the shortcut", problem); }
            return;
        }
        ChooseSwitchOutputShortcut(candidate);
    }
    // A combination taken by the output switch shortcut field; the verification passes one, as it cannot hold real modifiers.
    internal void ChooseSwitchOutputShortcut(ActivationShortcut candidate)
    {
        if (ShortcutTakenBy(SwitchOutputOwner, candidate) is { } owner)
        {
            ShowShortcutHint(SwitchOutputHintKey, null);
            RejectShortcut(SwitchOutputRejectedKey, $"{ShortcutName(candidate)} is already in use", $"It is {owner}. Choose a different combination for switching output."); return;
        }

        pendingSwitchOutputShortcut = candidate;
        SwitchOutputShortcutBox.Text = ShortcutName(candidate);
        ShowShortcutHint(SwitchOutputHintKey, null);
        ShowAltGrWarnings();
    }
    private bool ApplySwitchOutputShortcut()
    {
        if (pendingSwitchOutputShortcut is { } chosen)
        {
            if (!chosen.IsValid || ShortcutTakenBy(SwitchOutputOwner, chosen) is not null)
            {
                RejectShortcut(SwitchOutputRejectedKey, "Output shortcut unchanged", "Choose a valid combination that differs from every other shortcut.");
                return false;
            }
            if (!App.DiagnosticMode && (activeSwitchOutputShortcut != chosen || switchOutputShortcut is null))
            {
                if (shortcuts.Replace(switchOutputShortcut, chosen, SwitchOutputPressed) is not { } replacement)
                {
                    RejectShortcut(SwitchOutputRejectedKey, "Output shortcut unchanged", $"{ShortcutName(chosen)} is in use. The previous shortcut stays.");
                    return false;
                }
                switchOutputShortcut = replacement;
            }
        }
        else if (switchOutputShortcut is { } registered) { shortcuts.Unregister(registered); switchOutputShortcut = null; }
        activeSwitchOutputShortcut = pendingSwitchOutputShortcut;
        ShowShortcutHint(SwitchOutputHintKey, null);
        DictateNotices.Clear(SwitchOutputTakenKey);
        return true;
    }
    private void SwitchOutputClick(object sender, RoutedEventArgs e) => ChangeRecordingOutput();
    internal void SwitchOutputPressed()
    {
        if (activeSwitchOutputShortcut is not { } shortcut || quitting) return;
        if (EditingShortcut) { ShowRegisteredInField(shortcut, SwitchOutputOwner); return; }
        ChangeRecordingOutput();
    }
    private void ChangeRecordingOutput()
    {
        if (quitting) return;
        if (dictation.CanSwitchOutput) { dictation.SwitchOutput(); return; }
        if (updating || preferencesLocked || SettingsFieldBeingTyped() || dictation.IsBusy || pages.MeetingActive || pages.MeetingCapturing)
        {
            const string busy = "Output unchanged. Switch between Text and WAV when Private Flow is idle.";
            if (IsVisible) ShowOutcome(busy);
            else tray.ShowBalloon(3500, "Private Flow", busy, Forms.ToolTipIcon.Info);
            return;
        }
        SaveDictationAudio.IsChecked = !settings.SaveDictationAudio;
        StoreChanges();
        var message = settings.SaveDictationAudio ? "Dictation saves a local WAV and uses its path." : "Dictation produces text.";
        if (!IsVisible) tray.ShowBalloon(3500, "Private Flow", message, Forms.ToolTipIcon.Info);
        else ShowOutcome(message);
    }
    private void OpenRecordingsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = DictationRecording.OpenFolder(DictationController.RecordingsFolder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(directory.FullName) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { ShowOutcome("Recordings could not be opened. " + ex.Message); }
    }
    private void CaptureMemoShortcut(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Tab) return;
        e.Handled = true;
        if (e.Key == Key.Escape) { SettingsNavigation.Focus(); return; }
        if (e.Key is Key.Back or Key.Delete)
        {
            pendingMemoShortcut = null; MemoShortcutBox.Text = MeetingShortcutName(null);
            ShowShortcutHint(MemoHintKey, null);
            return;
        }
        if (CaptureProblem(e, out var candidate) is { } problem)
        {
            if (HoldsOnlyModifiers(e)) ShowShortcutHint(MemoHintKey, problem);
            else { ShowShortcutHint(MemoHintKey, null); RejectShortcut(MemoRejectedKey, "That combination cannot be the shortcut", problem); }
            return;
        }
        ChooseMemoShortcut(candidate);
    }
    // A combination taken by the memo shortcut field; the verification passes one, as it cannot hold real modifiers.
    internal void ChooseMemoShortcut(ActivationShortcut candidate)
    {
        if (ShortcutTakenBy(MemoOwner, candidate) is { } owner)
        {
            ShowShortcutHint(MemoHintKey, null);
            RejectShortcut(MemoRejectedKey, $"{ShortcutName(candidate)} is already in use", $"It is {owner}. Choose a different combination for memos."); return;
        }

        pendingMemoShortcut = candidate;
        MemoShortcutBox.Text = ShortcutName(candidate);
        ShowShortcutHint(MemoHintKey, null);
        ShowAltGrWarnings();
    }
    // Null when the memo shortcut is registered as shown; otherwise why not, also said under its field.
    private string? TryApplyMemoShortcut()
    {
        if (pendingMemoShortcut == activeMemoShortcut && (activeMemoShortcut is null || memoShortcut is not null || App.DiagnosticMode)) return null;
        if (pendingMemoShortcut is { } chosen)
        {
            if (!chosen.IsValid || chosen == activeShortcut || chosen == activeMeetingShortcut || chosen == activeMarkShortcut || chosen == pendingSwitchOutputShortcut)
            {
                const string invalid = "It must be valid and differ from the dictation, meeting, mark and output switch shortcuts. The previous one stays.";
                RejectShortcut(MemoRejectedKey, "Memo shortcut unchanged", invalid); return invalid;
            }
            if (!App.DiagnosticMode)
            {
                if (shortcuts.Replace(memoShortcut, chosen, MemoShortcutPressed) is not { } replacement)
                {
                    var taken = $"{ShortcutName(chosen)} is used by another app or reserved. The previous one stays.";
                    RejectShortcut(MemoRejectedKey, "Memo shortcut unchanged", taken); return taken;
                }
                memoShortcut = replacement;
            }
        }
        else if (memoShortcut is { } identifier) { shortcuts.Unregister(identifier); memoShortcut = null; }
        activeMemoShortcut = pendingMemoShortcut;
        ShowShortcutHint(MemoHintKey, null); DictateNotices.Clear(MemoShortcutTakenKey);
        return null;
    }
    private static ActivationShortcut? SavedMeetingShortcut(Settings source) => SavedOptionalShortcut(source.MeetingShortcutModifiers, source.MeetingShortcutKey);
    private static ActivationShortcut? SavedOptionalShortcut(uint modifiers, uint key) => key == 0 ? null : new ActivationShortcut(modifiers, key);
    private static string MeetingShortcutName(ActivationShortcut? shortcut) => shortcut is { } chosen ? ShortcutName(chosen) : "Not set";
    // Null when the meeting shortcut is registered as shown; otherwise why not, also said under its field.
    private string? TryApplyMeetingShortcut()
    {
        if (pendingMeetingShortcut == activeMeetingShortcut && (activeMeetingShortcut is null || meetingShortcut is not null || App.DiagnosticMode)) return null;
        if (pendingMeetingShortcut is { } chosen)
        {
            if (!chosen.IsValid || chosen == activeShortcut || chosen == pendingMarkShortcut || chosen == pendingMemoShortcut || chosen == pendingSwitchOutputShortcut)
            {
                const string invalid = "It must be valid and differ from the dictation, mark, memo and output switch shortcuts. The previous one stays.";
                RejectShortcut(MeetingRejectedKey, "Meeting shortcut unchanged", invalid); return invalid;
            }
            if (!App.DiagnosticMode)
            {
                if (shortcuts.Replace(meetingShortcut, chosen, MeetingShortcutPressed) is not { } replacement)
                {
                    var taken = $"{ShortcutName(chosen)} is used by another app or reserved. The previous one stays.";
                    RejectShortcut(MeetingRejectedKey, "Meeting shortcut unchanged", taken); return taken;
                }
                meetingShortcut = replacement;
            }
        }
        else if (meetingShortcut is { } identifier) { shortcuts.Unregister(identifier); meetingShortcut = null; }
        activeMeetingShortcut = pendingMeetingShortcut;
        ShowShortcutHint(MeetingHintKey, null); pages.MeetingNotices.Clear(MeetingShortcutTakenKey);
        return null;
    }
    // Null when the mark shortcut is registered as shown; otherwise why not, also said under its field.
    private string? TryApplyMarkShortcut()
    {
        if (pendingMarkShortcut == activeMarkShortcut && (activeMarkShortcut is null || markShortcut is not null || App.DiagnosticMode)) return null;
        if (pendingMarkShortcut is { } chosen)
        {
            if (!chosen.IsValid || chosen == activeShortcut || chosen == activeMeetingShortcut || chosen == pendingMemoShortcut || chosen == pendingSwitchOutputShortcut)
            {
                const string invalid = "It must be valid and differ from the dictation, meeting, memo and output switch shortcuts. The previous one stays.";
                RejectShortcut(MarkRejectedKey, "Mark shortcut unchanged", invalid); return invalid;
            }
            if (!App.DiagnosticMode)
            {
                if (shortcuts.Replace(markShortcut, chosen, MarkShortcutPressed) is not { } replacement)
                {
                    var taken = $"{ShortcutName(chosen)} is used by another app or reserved. The previous one stays.";
                    RejectShortcut(MarkRejectedKey, "Mark shortcut unchanged", taken); return taken;
                }
                markShortcut = replacement;
            }
        }
        else if (markShortcut is { } identifier) { shortcuts.Unregister(identifier); markShortcut = null; }
        activeMarkShortcut = pendingMarkShortcut;
        ShowShortcutHint(MarkHintKey, null); pages.MeetingNotices.Clear(MarkShortcutTakenKey);
        return null;
    }
    // Null when the dictation shortcut is registered as shown; otherwise why not, also said under its field.
    private string? TryApplyShortcut()
    {
        // The diagnostic instance registers nothing; it takes the shortcut as if it had registered it.
        if (App.DiagnosticMode) { activeShortcut = pendingShortcut; return null; }
        if (pendingShortcut.Problem is { } problem)
        {
            var refused = $"{ShortcutName(pendingShortcut)}: {problem}";
            RejectShortcut(DictationRejectedKey, "Dictation shortcut unchanged", refused); return refused;
        }
        if (pendingShortcut == activeShortcut && dictationShortcut is not null) return null;
        if (shortcuts.Replace(dictationShortcut, pendingShortcut, DictationShortcutPressed) is not { } replacement)
        {
            var taken = $"{ShortcutName(pendingShortcut)} is used by another app or reserved. Your previous shortcut stays.";
            RejectShortcut(DictationRejectedKey, "Dictation shortcut unchanged", taken); return taken;
        }
        dictationShortcut = replacement; DictateNotices.Clear(DictationShortcutTakenKey);
        activeShortcut = pendingShortcut;
        ShowShortcutHint(DictationHintKey, null);
        return null;
    }
    // After a failed write the registered shortcuts return to the stored ones, as every other value stays stored.
    private void RestoreShortcuts(ActivationShortcut dictationBefore, ActivationShortcut? meetingBefore, ActivationShortcut? markBefore, ActivationShortcut? memoBefore, ActivationShortcut? switchBefore)
    {
        if (!App.DiagnosticMode)
        {
            if (activeSwitchOutputShortcut != switchBefore)
            {
                if (switchBefore is { } change) switchOutputShortcut = shortcuts.Replace(switchOutputShortcut, change, SwitchOutputPressed);
                else if (switchOutputShortcut is { } identifier) { shortcuts.Unregister(identifier); switchOutputShortcut = null; }
            }
            if (activeMemoShortcut != memoBefore)
            {
                if (memoBefore is { } memo) memoShortcut = shortcuts.Replace(memoShortcut, memo, MemoShortcutPressed);
                else if (memoShortcut is { } identifier) { shortcuts.Unregister(identifier); memoShortcut = null; }
            }
            if (activeShortcut != dictationBefore) dictationShortcut = shortcuts.Replace(dictationShortcut, dictationBefore, DictationShortcutPressed);
            if (activeMeetingShortcut != meetingBefore)
            {
                if (meetingBefore is { } meeting) meetingShortcut = shortcuts.Replace(meetingShortcut, meeting, MeetingShortcutPressed);
                else if (meetingShortcut is { } identifier) { shortcuts.Unregister(identifier); meetingShortcut = null; }
            }
            if (activeMarkShortcut != markBefore)
            {
                if (markBefore is { } mark) markShortcut = shortcuts.Replace(markShortcut, mark, MarkShortcutPressed);
                else if (markShortcut is { } identifier) { shortcuts.Unregister(identifier); markShortcut = null; }
            }
        }
        activeSwitchOutputShortcut = switchBefore;
        activeShortcut = dictationBefore; activeMeetingShortcut = meetingBefore; activeMarkShortcut = markBefore; activeMemoShortcut = memoBefore;
    }
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (quitting) return;
        e.Cancel = true;
        if (pages.MeetingCapturing)
        {
            pages.RefuseMeetingClose();
            // Show() throws while the window is closing, so the page opens once the refused close is over.
            Dispatcher.BeginInvoke(() => OpenPage("Meetings")); return;
        }
        Hide();
        tray.ShowBalloon(2500, "Private Flow", pages.MeetingActive ? "Finishing the meeting transcript in the background; a small window shows its progress."
            : "Still running in the tray. Double-click to open; use Quit to exit.", Forms.ToolTipIcon.Info);
    }
    private const string UpdateEndedKey = "update-ended-without-restart";
    private void UpdateClick(object sender, RoutedEventArgs e) { AboutNotices.Clear("update-not-started"); AboutNotices.Clear(UpdateEndedKey); StartUpdate(); }
    private void OpenUpdate() { OpenWindow(); StartUpdate(); }
    // The update restarts Private Flow, which would drop unsaved preferences and transcript edits as Quit does: once the update is
    // confirmed, they are saved or discarded, and until the restart a notice covers the window so nothing new can be changed. An update
    // that fails leaves Private Flow running, so the notice closes when the installer ends.
    // The installer stops Private Flow once the download is done, so an update does not start while a dictation, a meeting or a setup runs,
    // asked before the confirmation and again after it; from then on, until the restart, dictation and meetings refuse to start.
    private async void StartUpdate()
    {
        string? Busy() => UpdateGate.UpdateRefusal(dictation.IsRecording || dictation.IsBusy, pages.MeetingActive || pages.MeetingCapturing, pages.OperationActive);
        void Refuse(string reason) => AboutNotices.Report(new("update-not-started", NoticeKind.Warning, "The update did not start", reason));
        if (updating) return;
        if (Busy() is { } busy) { Refuse(busy); return; }
        var installer = await updates.StartUpdateAsync(async () =>
        {
            if (!await SettleBeforeExitAsync()) return false;
            if (Busy() is { } started) { Refuse(started); return false; }
            updating = true;
            return true;
        });
        if (installer is null) { updating = false; return; }
        if (settingsOverlay is not null) settingsOverlay.Close();
        var notice = ConfirmationDialog.ShowNotice(this, "Updating Private Flow", "The update downloads in its PowerShell window and Private Flow restarts when it is done. Until then nothing can be changed here.");
        // Subscribed before events are enabled: enabling them for an installer that has already ended raises Exited at once, and a handler
        // added after that would never run, leaving Quit and the window locked.
        installer.Exited += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            installer.Dispose();
            updating = false; notice.Close();
            if (!pages.OperationActive) DictateNotices.Clear(DictationController.RefusedKey);
            AboutNotices.Report(new(UpdateEndedKey, NoticeKind.Warning, "The update ended without a restart", "Private Flow keeps running as before; the PowerShell window of the update says why."));
        });
        installer.EnableRaisingEvents = true;
    }
    private void QuitClick(object sender, RoutedEventArgs e) => Quit();
    private async void Quit()
    {
        if (quitting) return;
        // The installer stops Private Flow once its download is done and starts it again. Quit now would let a copy started by hand in
        // the meantime record until the installer stops that one too.
        if (updating) { tray.ShowBalloon(5000, "Private Flow", UpdateGate.Installing, Forms.ToolTipIcon.Info); return; }
        if (!await SettleBeforeExitAsync()) return;
        if (quitting) return;
        quitting = true;
        CoverWhileQuitting();
        updates.Stop();
        await dictation.QuitAsync();
        await pages.StopOperationsAsync();
        while (dictation.IsBusy) await Task.Delay(50);
        timer.Stop();
        shortcuts.Dispose();
        tray.Dispose();
        devices.Dispose(); pages.Dispose();
        System.Windows.Application.Current.Shutdown();
    }
    // Quit waits for dictation, a meeting and a setup to stop. A notice covers the window meanwhile, so nothing changed after the question
    // about unsaved changes is lost without one. Settings closes first: closing it later, as opening a page from the tray does, would
    // close the notice above it too.
    internal WindowOverlay CoverWhileQuitting()
    {
        settingsOverlay?.Close();
        return ConfirmationDialog.ShowNotice(this, "Quitting Private Flow", "Private Flow ends once the work in progress has stopped. Until then nothing can be changed here.");
    }
    private void RefreshDevices()
    {
        AudioEndpoints? endpoints;
        try { endpoints = devices.Read(); }
        catch (COMException) { endpoints = null; }
        ShowEndpoints(endpoints);
    }
    // Null while Windows offers no audio devices.
    private void ShowEndpoints(AudioEndpoints? endpoints)
    {
        if (endpoints is null) { DictateNotices.Raise(new(AudioDevicesKey, NoticeKind.Error, "Windows audio devices are unavailable", "This is usually temporary; the list refreshes when Windows offers them again.")); return; }
        var microphones = ShowDevices(Microphones, endpoints.Microphones, settings.MicrophoneId, "Selected microphone disconnected — reconnect or choose another");
        if (!dictation.IsRecording && !dictation.IsBusy) RecordButton.IsEnabled = MemoButton.IsEnabled = microphones > 0;
        if (microphones == 0) DictateNotices.Raise(new(NoMicrophoneKey, NoticeKind.Warning, "No microphone", "Connect one; the list refreshes automatically."));
        else DictateNotices.Clear(NoMicrophoneKey);
        ShowDevices(PlaybackDevices, endpoints.Outputs, settings.PlaybackDeviceId, "Chosen output not connected — meetings record the Windows default");
        DictateNotices.Clear(AudioDevicesKey);
    }
    internal const string NoMicrophoneKey = "dictate-no-microphone", AudioDevicesKey = "dictate-audio-devices";
    // A chosen device that is gone stays listed and selected, so the choice survives until it returns or another is chosen. The list is
    // rebuilt only when its entries change: a device came, went or was renamed, or a choice that is gone was replaced.
    private static int ShowDevices(System.Windows.Controls.ComboBox box, IReadOnlyList<MicrophoneDevice> connected, string saved, string missing)
    {
        var selected = (box.SelectedItem as MicrophoneDevice)?.Id ?? saved;
        var list = connected.ToList();
        if (selected.Length > 0 && !list.Any(d => d.Id == selected)) list.Add(new(selected, missing));
        if (box.ItemsSource is List<MicrophoneDevice> shown && shown.SequenceEqual(list)) list = shown;
        else box.ItemsSource = list;
        box.SelectedItem = list.FirstOrDefault(d => d.Id == selected);
        if (box.SelectedItem is null && list.Count > 0) box.SelectedIndex = 0;
        return list.Count;
    }
    // A profile chosen explicitly applies to the following dictations; the shown and the stored preferences stay as they are.
    internal void SelectProfile(DictationProfile profile)
    {
        if (dictation.IsBusy || dictation.IsRecording || updating) return;
        activeProfileId = profile.Id; ShowActiveProfile();
        Status.Text = $"Profile {profile.Name} is active for your dictations.";
    }
    internal string? ActiveProfileShown => ProfileChip.Visibility == Visibility.Visible ? ProfileChipText.Text : null;
    // The chip on Dictate names the active profile; a profile deleted or renamed by a save follows.
    private void ShowActiveProfile()
    {
        var profile = ActiveProfile();
        if (profile is null) activeProfileId = "";
        ProfileChip.Visibility = profile is null ? Visibility.Collapsed : Visibility.Visible;
        ProfileChipText.Text = profile is null ? "" : $"Profile {profile.Name} active";
        AutomationProperties.SetName(ProfileChip, profile is null ? "" : $"Profile {profile.Name} active. Press to end it.");
        UpdateContext(); UpdateUnsaved();
    }
    private void EndProfileClick(object sender, RoutedEventArgs e) => EndProfile();
    internal void EndProfile()
    {
        if (activeProfileId.Length == 0) return;
        activeProfileId = ""; ShowActiveProfile();
        Status.Text = "Profile ended. Dictations use your preferences again.";
    }
    internal static string DroppedShortcutsMessage(IEnumerable<(string Owner, ActivationShortcut Shortcut)> dropped) =>
        string.Join(" ", dropped.Select(each => $"{ShortcutName(each.Shortcut)} was removed from {each.Owner}: {each.Shortcut.Problem}")) + " Choose another one under Settings.";
    // Shortcuts Settings.Load cleared because this version refuses them: named once on a card under Shortcuts, which the status line
    // points to, and in the tray, as the window starts hidden; then stored cleared, so the next start names none.
    private const string ShortcutsRemovedKey = "shortcuts-removed-at-start";
    private void ReportDroppedShortcuts()
    {
        var message = DroppedShortcutsMessage(settings.DroppedShortcuts);
        ShortcutsNotices.Report(new(ShortcutsRemovedKey, NoticeKind.Warning, "Shortcuts removed", NoticeText.Short(message), NoticeText.Detail(message)));
        tray.ShowBalloon(10000, "Private Flow", message, Forms.ToolTipIcon.Warning);
        try { settings.SaveAs(settings.Snapshot()); } catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
    }
    // A settings.json that could not be read was set aside and the app started with the defaults (Settings.Load). Said on Dictate until
    // the next successful Save preferences, which stores the preferences shown then, and in the tray, as the window starts hidden.
    private const string SettingsUnreadableKey = "settings-unreadable";
    private const string MissingEndpointKey = "missing-api-endpoint";
    private const string UpdateSourceChangedKey = "update-source-changed";
    private void ReportUnreadableSettings(Settings.UnreadableFile unread)
    {
        var text = $"Private Flow started with the default preferences. Your file is kept unchanged as {System.IO.Path.GetFileName(unread.KeptAs)} in the data folder; to use it again, correct it, quit Private Flow and rename it to settings.json.";
        DictateNotices.Report(new(SettingsUnreadableKey, NoticeKind.Error, "Your settings could not be read", text, "Reason: " + unread.Reason, Dismissable: false));
        tray.ShowBalloon(10000, "Private Flow", "Your settings could not be read, so Private Flow started with the default preferences. Open it for details.", Forms.ToolTipIcon.Error);
    }
    private void RefreshProfiles()
    {
        RegisterProfileShortcuts();
        tray.SetProfiles(settings.Profiles, SelectProfile);
    }
    private void RegisterProfileShortcuts()
    {
        if (App.DiagnosticMode) return;
        foreach (var identifier in profileShortcuts) shortcuts.Unregister(identifier);
        profileShortcuts.Clear();
        var taken = new List<string>();
        foreach (var profile in settings.Profiles)
        {
            var shortcut = new ActivationShortcut(profile.ShortcutModifiers, profile.ShortcutKey);
            if (!shortcut.IsValid) continue;
            if (shortcuts.Register(shortcut, () => ProfileShortcutPressed(profile)) is { } identifier) profileShortcuts.Add(identifier);
            else taken.Add($"“{profile.Name}” ({ShortcutName(shortcut)})");
        }
        if (taken.Count == 0) pages.ProfilesNotices.Clear("profile-shortcuts-taken");
        else pages.ProfilesNotices.Report(new("profile-shortcuts-taken", NoticeKind.Warning, "Profile shortcuts used by another app",
            $"These do not work until you choose others: {string.Join(", ", taken)}."));
    }
    private void RecoverClick(object sender, RoutedEventArgs e) => RecoverLast();
    private void RecoverLast()
    {
        if (dictation.LastResult is not { } lastResult) { DictateNotices.Report(new(NothingRecoveredKey, NoticeKind.Note, "Nothing to recover", "No result in memory yet.")); OpenPage("Dictate"); return; }
        Original.Text = lastResult.Original; Transcript.Text = lastResult.Final;
        ShowComparison(lastResult.Original, lastResult.Final);
        dictation.ShowNotices(lastResult);
        DictateNotices.Clear(NothingRecoveredKey);
        Status.Text = "Recovered latest result from memory."; OpenPage("Dictate");
    }
    private async void ImportClick(object sender, RoutedEventArgs e)
    {
        if (pages.OperationActive)
        { DictateNotices.Report(new(DictationController.RefusedKey, NoticeKind.Warning, "No file transcribed", "Finish the meeting, or the setup or check under Speech recognition, first.")); return; }
        var picker = new Microsoft.Win32.OpenFileDialog { Filter = "Audio files|*.wav;*.mp3;*.m4a;*.wma;*.flac;*.aac|All files|*.*" };
        if (picker.ShowDialog(this) != true) return;
        await dictation.TranscribeFileAsync(picker.FileName);
    }
    private void ExportClick(object sender, RoutedEventArgs e)
    {
        var segments = dictation.LastFileSegments;
        var picker = new Microsoft.Win32.SaveFileDialog { Filter = segments is null ? "Text|*.txt|Markdown|*.md" : "Text|*.txt|Markdown|*.md|Original timestamped subtitles|*.srt", DefaultExt = ".txt", FileName = "transcription" };
        if (picker.ShowDialog(this) != true) return;
        try { MeetingArchive.WriteExport(picker.FileName, picker.FilterIndex == 3 && segments is not null ? MeetingArchive.ExportSrt(segments) : Transcript.Text); DictateNotices.Clear(ExportFailedKey); Status.Text = picker.FilterIndex == 3 ? "Original speech segments exported with timestamps." : "Text exported."; }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { DictateNotices.Report(new(ExportFailedKey, NoticeKind.Error, "Export failed", ex.Message)); }
    }
}

// A memo as the Dictate page lists it.
internal sealed class MemoRow(VoiceMemo memo)
{
    public VoiceMemo Memo { get; } = memo;
    public string Text => Memo.Text;
    public string When => MeetingHistory.When(Memo.Created, DateTimeOffset.Now);
    public string CopyName => $"Copy the memo of {When}";
    public string DeleteName => $"Delete the memo of {When}";
}

// One row per stored term: a term stored twice is two rows, and deleting one removes only the row selected.
internal sealed class VocabularyRow(string text)
{
    public string Text { get; } = text;
    public override string ToString() => Text;
}
