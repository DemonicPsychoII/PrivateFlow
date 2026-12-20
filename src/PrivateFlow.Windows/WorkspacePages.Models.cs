using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using PrivateFlow.Core;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;

namespace PrivateFlow.Windows;

// Settings → Models: every downloadable model in one list with its size, state, where it runs and its Install and Remove, then which
// model each feature uses. Install and Remove act at once; the choices are stored as they are made, like every other preference.
internal sealed partial class WorkspacePages
{
    private readonly NoticeStack modelsNotices = new("Models notices");
    private readonly Action<string> openSettings;
    public WorkspacePage Models { get; }
    // A model list row's parts that follow the settings and the running operations.
    private sealed record ModelRow(ListedModel Model, TextBlock Sizes, TextBlock State, TextBlock RunsOn, System.Windows.Shapes.Ellipse Dot, Button Install, Button Remove, SetupProgressView Progress);
    private readonly List<ModelRow> modelRows = [];
    // The model whose setup runs now, and every bar and button that shows it, wherever it is offered.
    private string? installingKey;
    private readonly Dictionary<string, List<SetupProgressView>> progressViews = ModelList.All.ToDictionary(model => model.Key, _ => new List<SetupProgressView>());
    private readonly List<(string Key, Button Button, string Label, bool NamedByModel)> installButtons = [];
    // Why the last install of the meeting notes model ended without it: a card here and on the Notes tab until it is installed.
    private string? notesInstallFailure;
    private Action refreshUsedFor = () => { };
    // The local choice rows, which stand in the local processing card and follow whether preferences can change.
    private readonly List<UIElement> choiceRowsInCard = [];
    // An install or a removal ended, so what is installed may have changed.
    public event Action? ModelsChanged;
    private const string ModelInstallFailedKey = "model-install-failed", ModelRemoveRefusedKey = "model-remove-refused", ModelRemoveFailedKey = "model-remove-failed",
        NotesInstallRefusedKey = "notes-install-refused", NotesInstallTitle = "Installing the meeting notes model",
        NotesModelForNotesKey = "notes-model-for-notes", NotesModelForPolishKey = "notes-model-for-polish";
    private System.Windows.Controls.ComboBox? polishChoice;

    private static Grid ModelColumns(FrameworkElement name, FrameworkElement size, FrameworkElement state, FrameworkElement action)
    {
        var grid = new System.Windows.Controls.Grid();
        foreach (var width in new[] { GridLength.Auto, new GridLength(72), new GridLength(110), new GridLength(85) })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        grid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
        var cells = new[] { name, size, state, action };
        for (var index = 0; index < cells.Length; index++)
        {
            var cell = cells[index];
            System.Windows.Controls.Grid.SetColumn(cell, index);
            cell.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(cell);
        }
        action.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
        return grid;
    }

    private static Border MeasuredChoice(string title, string summary, string measurement, UIElement choice)
    {
        var details = Description(measurement);
        details.Visibility = Visibility.Collapsed;
        details.Margin = new(0, 8, 0, 0);
        var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("How this was measured")) { Foreground = Theme<System.Windows.Media.Brush>("NoteText") };
        link.Click += (_, _) =>
        {
            Show(details, details.Visibility != Visibility.Visible);
            link.Inlines.Clear();
            link.Inlines.Add(details.Visibility == Visibility.Visible ? "Hide measurement" : "How this was measured");
        };
        var description = Description(summary + " ");
        description.Inlines.Add(link);
        var line = new DockPanel();
        DockPanel.SetDock(choice, Dock.Right);
        line.Children.Add(choice);
        line.Children.Add(Stack(new TextBlock { Text = title, Style = Theme("RowTitle") }, description));
        return BodyRow(Stack(line, details));
    }

    private WorkspacePage BuildModels()
    {
        var rows = new List<Border> { BodyRow(ModelColumns(Description("Model"), Description("Size"), Description("State"), new TextBlock())) };
        foreach (var model in ModelList.All)
        {
            var sizes = Description("");
            var state = Description("");
            var runsOn = Description("");
            var (install, progress) = Offer(model, "Install");
            install.Padding = new(9, 3, 9, 3);
            progress.Margin = new(0, 6, 0, 0);
            var remove = Button("•••", () => { }, "Ghost");
            var delete = new System.Windows.Controls.MenuItem { Header = "Remove " + model.Pinned.Name, Foreground = Theme<System.Windows.Media.Brush>("DangerText") };
            delete.Click += (_, _) => _ = RemoveAsync(model);
            remove.ContextMenu = new System.Windows.Controls.ContextMenu { PlacementTarget = remove, Items = { delete } };
            remove.Click += (_, _) => remove.ContextMenu.IsOpen = true;
            AutomationProperties.SetName(remove, "Actions for " + model.Pinned.Name);
            var dot = new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, StrokeThickness = 1.5, Margin = new(0, 0, 6, 0) };
            modelRows.Add(new(model, sizes, state, runsOn, dot, install, remove, progress));
            var name = Stack(new TextBlock { Text = model.Pinned.Name, Style = Theme("RowTitle") }, Description(model.Purpose));
            name.Margin = new(0, 0, 10, 0);
            var status = new DockPanel { Children = { dot, state } };
            var columns = ModelColumns(name, sizes, status, Actions(install, remove));
            columns.ToolTip = runsOn;
            rows.Add(BodyRow(Stack(columns, progress)));
        }
        settings.Saved += RefreshModels;
        var (speechRow, choiceRows) = BuildUsedFor();
        // The choice rows were built in one panel; in the card they stand as its rows.
        var choices = choiceRows.Children.OfType<Border>().ToList();
        choiceRows.Children.Clear(); choiceRowsInCard.AddRange(choices);
        var content = Page(
            modelsNotices,
            Card([.. rows]),
            Section("How they run"),
            Card([.. choices, speechRow]),
            BuildRecommended());
        RefreshModels();
        // The PC is read when the section is first shown, not at start.
        content.IsVisibleChanged += (_, _) => { if (content.IsVisible && recommendation is null && !recommending) _ = RefreshRecommendationAsync(); };
        return new(content, null);
    }
    private SetupProgressView NewProgress(string key)
    {
        var view = new SetupProgressView();
        progressViews[key].Add(view);
        return view;
    }
    // An Install button with its bar, wherever a model is offered: a row of the list, next to a choice, on the Notes tab. Pressed while its
    // model installs, the button cancels the install. A screen reader hears the model's name unless the label already says which it is.
    private Button InstallButton(ListedModel model, string label, bool namedByModel = true)
    {
        var button = Button(label, () => PressInstall(model), "Primary");
        installButtons.Add((model.Key, button, label, namedByModel));
        return button;
    }
    private InstallOffer Offer(ListedModel model, string label, bool namedByModel = true) => new(InstallButton(model, label, namedByModel), NewProgress(model.Key));
    // Every Install of a model lands here, also Try again and the Local polish cards.
    private void PressInstall(ListedModel model)
    {
        if (installingKey == model.Key) { busyCancellation?.Cancel(); return; }
        var notes = model.Use == ModelUse.Notes;
        // The notes model is also offered on the Notes tab, away from what keeps it waiting, so a press that cannot start says why.
        if (OperationRunning() is { } other)
        {
            if (notes) modelsNotices.Report(new(NotesInstallRefusedKey, NoticeKind.Warning, "Not installed while another setup runs", $"{other} runs first; install the meeting notes model once it has finished."));
            return;
        }
        if (notes && meetings.IsRecording)
        { modelsNotices.Report(new(NotesInstallRefusedKey, NoticeKind.Warning, "Not installed while a meeting runs", "Finish the meeting before installing the meeting notes model.")); return; }
        var failedTitle = $"{model.Pinned.Name} was not installed";
        switch (model.Use)
        {
            case ModelUse.Notes: _ = InstallNotesModelAsync(); break;
            case ModelUse.Polish: InstallPolish(modelsNotices, ModelInstallFailedKey, failedTitle); break;
            default: _ = SetupAsync("setup-engine.ps1", "Installing " + model.Pinned.Name, model.Key, (modelsNotices, ModelInstallFailedKey, failedTitle), progressViews[model.Key], null, false, "-Download", model.Key); break;
        }
    }
    // The model chosen for Local polish, installed unless it is there or installing; "Set up Local polish" on its cards lands here.
    public void InstallForLocalPolish(ListedModel model)
    {
        if (ModelList.IsInstalled(settings, model) || installingKey == model.Key) return;
        PressInstall(model);
    }
    // Set up Local polish under Speech recognition and Install under Models run this one setup; the failure card stands where it was pressed.
    private void InstallPolish(NoticeStack notices, string failedKey, string failedTitle) =>
        _ = SetupAsync("setup-rewrite.ps1", "Setting up Local polish", ModelCatalogue.PolishModel, (notices, failedKey, failedTitle), progressViews[ModelCatalogue.PolishModel], null, false);
    // The meeting notes model from any of its offers, and as the local processing step of Install recommended.
    private Task<string?> InstallNotesModelAsync(Action<string, double>? step = null, bool partOfRun = false) =>
        SetupAsync("setup-rewrite.ps1", NotesInstallTitle, ModelCatalogue.NotesModel, (modelsNotices, NotesStatus.InstallFailedKey, "The meeting notes model was not installed"),
            progressViews[ModelCatalogue.NotesModel], step, partOfRun, "-Part", "notes");

    // Installing the meeting notes model leaves notes rule-based (or with the API) and Local polish on its own model; the Write notes button
    // on the Notes tab shows only once the model writes the notes. Right after the install, a card offers each switch. Like Install, the
    // offer acts at once: it chooses the model below, which is stored like a click there.
    private void OfferNotesModel()
    {
        // The figures are those of the GPU; on the processor the first polish took 14 s, longer than with the Local polish model.
        if (SpeechSetup.HasNvidiaGpu && ModelList.IsCudaBuild(settings.MeetingNotesEnginePath) && settings.MeetingNotesGpuLayers != 0
            && settings.LocalPolishModel == LocalPolishModel.PolishModel && ShownPolishModel() == LocalPolishModel.PolishModel)
            modelsNotices.Report(new(NotesModelForPolishKey, NoticeKind.Note, "Use the meeting notes model for Local polish too?",
                "On the GPU the first polish took 4.8 to 5.0 s instead of about 10 s with the Local polish model, then 0.42 s; it holds about 3.1 GB of GPU memory while loaded.",
                Action: new("Use it for Local polish", () =>
                {
                    ChoosePolishModel(LocalPolishModel.MeetingNotesModel);
                    Report("Local polish uses the meeting notes model from now on. Undo takes the choice back.");
                })));
        // In front of the pile, as it is the one the install was for.
        if (settings.MeetingNotesStyle != MeetingNotesStyle.LocalModel && meetings.ShownNotesStyle != MeetingNotesStyle.LocalModel)
            modelsNotices.Report(new(NotesModelForNotesKey, NoticeKind.Note, "Write meeting notes with the new model?",
                (settings.MeetingNotesStyle == MeetingNotesStyle.Api ? "Notes are still written through the API." : "Notes are still built by rules, so the Notes tab has no Write notes button.")
                , Action: new("Use it for meeting notes", () =>
                {
                    meetings.ChooseNotesStyle(MeetingNotesStyle.LocalModel);
                    Report("Meeting notes are written by the meeting notes model from now on. Undo takes the choice back.");
                })));
    }
    // An offer ends once its choice is shown or saved, or once the model is gone.
    private void FollowNotesModelOffers()
    {
        var installed = MeetingNotesModel.IsInstalled(settings);
        if (!installed || settings.MeetingNotesStyle == MeetingNotesStyle.LocalModel || meetings.ShownNotesStyle == MeetingNotesStyle.LocalModel) modelsNotices.Clear(NotesModelForNotesKey);
        if (!installed || settings.LocalPolishModel == LocalPolishModel.MeetingNotesModel || ShownPolishModel() == LocalPolishModel.MeetingNotesModel) modelsNotices.Clear(NotesModelForPolishKey);
    }
    // " Models offers to use it for meeting notes and Local polish." while those offers stand, for the line that says the install ended.
    private string NotesModelOffered(string model)
    {
        var uses = new[] { (NotesModelForNotesKey, "meeting notes"), (NotesModelForPolishKey, "Local polish") }.Where(offer => modelsNotices.Notices.Find(offer.Item1) is not null).Select(offer => offer.Item2).ToList();
        return uses.Count == 0 ? "" : $" Models offers to use {model} for {string.Join(" and ", uses)}.";
    }
    private LocalPolishModel ShownPolishModel() =>
        polishChoice?.SelectedItem is ComboBoxItem { Tag: string shown } ? Enum.Parse<LocalPolishModel>(shown) : settings.LocalPolishModel;
    private void ChoosePolishModel(LocalPolishModel model) =>
        polishChoice!.SelectedItem = polishChoice.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == model.ToString());

    // What runs now and keeps a model from being removed, or null.
    // The one gate of the page: an install, a removal, Apply or a check runs, and every other one waits until it has finished.
    private bool removing;
    private string? OperationRunning() =>
        recommendedRun is not null ? "Installing the recommended models" : busy ? "A setup or a check" : removing ? "Removing a model"
        : installingKey == ModelCatalogue.NotesModel ? NotesInstallTitle : null;
    private string? RunningOperation() =>
        !enabled ? "A dictation or a file transcription" : meetings.IsRecording ? "A meeting" : OperationRunning()
        ?? (LocalRewriter.Running is { } task ? (task == LocalRewriter.NotesTask ? "Writing meeting notes" : "Local polish") : null);
    // The stored preferences and what the next dictation would use, which includes a text style chosen but not saved yet.
    internal Func<Settings> NextDictation { get; set; } = () => new();
    private string? RemoveRefusal(ListedModel model) =>
        ModelList.RemoveRefusal(settings, model, RunningOperation()) ?? ModelList.NeededBy(NextDictation(), model);
    private async Task RemoveAsync(ListedModel model)
    {
        var name = model.Pinned.Name;
        modelsNotices.Clear(ModelRemoveFailedKey);
        void Refuse(string reason) => modelsNotices.Report(new(ModelRemoveRefusedKey, NoticeKind.Warning, $"{name} was not removed", NoticeText.Short(reason), NoticeText.Detail(reason)));
        if (RemoveRefusal(model) is { } refusal) { Refuse(refusal); return; }
        modelsNotices.Clear(ModelRemoveRefusedKey);
        var file = ModelList.OwnFile(model);
        var modelBytes = new FileInfo(file).Length;
        // The llama.cpp runtime of a language model goes with it unless another model still runs from it.
        var runtime = ModelList.RuntimeToRemove(settings, model);
        var runtimeBytes = runtime is null ? 0 : ModelFiles.FolderBytes(runtime);
        var question = runtime is null ? $"Deletes the model file ({ModelList.Size(modelBytes)}) from this PC. Install downloads it again."
            : $"Deletes the model file ({ModelList.Size(modelBytes)}) and its llama.cpp runtime ({ModelList.Size(runtimeBytes)}) from this PC. Install downloads both again.";
        if (!await ConfirmationDialog.AskAsync(owner, $"Remove {name}?", question, "Remove")) return;
        // Asked again: something may have started while the question was open.
        if (RemoveRefusal(model) is { } later) { Refuse(later); return; }
        removing = true;
        try
        {
            // A local model server holds its files open: both stay stopped until the files are gone, and a dictation's polish waits meanwhile.
            using var localModels = model.Use is ModelUse.Polish or ModelUse.Notes ? await LocalRewriter.ReserveAsync(LocalRewriter.RemovalTask) : null;
            if (model.Use is ModelUse.Polish or ModelUse.Notes && localModels is null) { Refuse("The local model is in use. Remove it once it has finished."); return; }
            // Decided again on the real path right before deleting: a link put in place meanwhile is refused too.
            if (ModelFiles.DeletionRefusal(file, Settings.Root) is { } unsafeFile) { Refuse(unsafeFile); return; }
            File.Delete(file);
            var freed = modelBytes;
            if (runtime is not null)
            {
                void RuntimeKept(string reason) => modelsNotices.Report(new(ModelRemoveFailedKey, NoticeKind.Error, $"The llama.cpp runtime of {name} was not removed", NoticeText.Short(reason), NoticeText.Detail(reason)));
                if (ModelFiles.RuntimeDeletionRefusal(runtime, Settings.Root) is { } unsafeRuntime) RuntimeKept(unsafeRuntime);
                else
                    try { ModelFiles.DeleteRuntime(runtime); freed += runtimeBytes; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { RuntimeKept(ex.Message); }
            }
            Report($"{name} removed; {ModelList.Size(freed)} freed.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { modelsNotices.Report(new(ModelRemoveFailedKey, NoticeKind.Error, $"{name} was not removed", NoticeText.Short(ex.Message), NoticeText.Detail(ex.Message))); }
        finally { removing = false; OperationEnded?.Invoke(); }
        RefreshModels(); ModelsChanged?.Invoke();
    }

    private void RefreshModels()
    {
        if (modelRows.Count == 0) return;
        var nvidia = SpeechSetup.HasNvidiaGpu;
        var free = enabled && !meetings.IsRecording && OperationRunning() is null;
        // Apply, Set up Local polish and the check under Speech recognition wait too.
        SpeechEngine.Content.IsEnabled = enabled && OperationRunning() is null;
        foreach (var row in modelRows)
        {
            var model = row.Model;
            var installed = ModelList.IsInstalled(settings, model);
            var installing = installingKey == model.Key;
            var onDisk = installed && File.Exists(ModelList.ModelPath(settings, model)) ? new FileInfo(ModelList.ModelPath(settings, model)).Length : model.Pinned.Bytes;
            var download = ModelList.Size(ModelList.DownloadBytes(model, nvidia));
            row.Sizes.Text = installed ? ModelList.Size(onDisk) : download;
            row.State.Text = installing ? "Installing" : installed ? "Installed" : "Not installed";
            row.State.Foreground = Theme<System.Windows.Media.Brush>("Secondary");
            row.Dot.Stroke = installed ? Theme<System.Windows.Media.Brush>("Ready") : Theme<System.Windows.Media.Brush>("Muted");
            row.Dot.Fill = installed ? row.Dot.Stroke : null;
            var usage = installed ? ModelList.NeededBy(settings, model) ?? "Nothing uses it now." : "";
            row.RunsOn.Text = $"{ModelList.RunsOn(settings, model, nvidia)} {usage} Download {download}."
                + (installed ? $" {ModelList.Size(onDisk)} on disk for the model file." : "");
            row.RunsOn.MaxWidth = 340;
            AutomationProperties.SetHelpText(row.State, row.RunsOn.Text);
            AutomationProperties.SetHelpText(row.Remove, row.RunsOn.Text);
            AutomationProperties.SetHelpText(row.Install, row.RunsOn.Text);
            row.Install.ToolTip = $"Download {download} for {model.Pinned.Name}";
            Show(row.Remove, installed && !installing);
            row.Remove.IsEnabled = free;
            Show(row.Install, !installed || installing);
        }
        foreach (var (key, button, label, namedByModel) in installButtons)
        {
            var installing = installingKey == key;
            button.Content = installing ? (label == "Install" ? "Cancel" : "Cancel installing") : label;
            AutomationProperties.SetName(button, !namedByModel ? (string)button.Content : (installing ? "Cancel installing " : "Install ") + ModelCatalogue.Model(key).Name);
            if (installing) button.ClearValue(FrameworkElement.StyleProperty); else button.Style = Theme("Primary");
            button.IsEnabled = installing || free;
        }
        foreach (var row in choiceRowsInCard) row.IsEnabled = enabled;
        if (notesInstallFailure is null || installingKey == ModelCatalogue.NotesModel || MeetingNotesModel.IsInstalled(settings)) modelsNotices.Clear(NotesStatus.InstallFailedKey);
        else modelsNotices.Raise(new(NotesStatus.InstallFailedKey, NoticeKind.Error, "The meeting notes model was not installed", NoticeText.Short(notesInstallFailure), NoticeText.Detail(notesInstallFailure),
            new("Try again", () => PressInstall(ModelList.Find(ModelCatalogue.NotesModel)))));
        if (!meetings.IsRecording) modelsNotices.Clear(NotesInstallRefusedKey);
        meetings.FollowNotesInstall();
        UpdateRecommended();
        refreshUsedFor();
    }
    private static void Show(UIElement element, bool shown) => element.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
    // The rows as shown, for the verification.
    internal IReadOnlyList<(string Key, string State, string RunsOn, bool InstallShown, bool RemoveShown)> ModelRowsShown =>
        modelRows.Select(row => (row.Model.Key, row.State.Text, row.RunsOn.Text, row.Install.Visibility == Visibility.Visible, row.Remove.Visibility == Visibility.Visible)).ToList();
    internal SetupProgressView ModelProgress(string key) => modelRows.Single(row => row.Model.Key == key).Progress;
    internal Button ModelInstall(string key) => modelRows.Single(row => row.Model.Key == key).Install;
    // The install of the meeting notes model in its row, for the verification: the step while it runs, and the text of its card.
    internal (string? Progress, double Share, string? Failure) NotesInstallInModels =>
        (ModelProgress(ModelCatalogue.NotesModel) is { Shown: true } shown ? shown.Text : null, ModelProgress(ModelCatalogue.NotesModel).Share, modelsNotices.Notices.Find(NotesStatus.InstallFailedKey)?.Text);

    // Which model each feature uses. Speech is chosen with Apply under Speech recognition and only shown here; Local polish, where the meeting
    // notes model runs and how meeting notes are written are preferences.
    private (Border SpeechRow, StackPanel ChoiceRows) BuildUsedFor()
    {
        var speech = Description("");
        var openSpeech = Button("Open Speech recognition", () => openSettings(MainWindow.SpeechRecognitionTitle));
        var polishChoice = this.polishChoice = Choice("Local polish model", settings.LocalPolishModel.ToString(),
            (nameof(LocalPolishModel.PolishModel), "Local polish model, on the processor"), (nameof(LocalPolishModel.MeetingNotesModel), "Meeting notes model"));
        var notesRunsOn = Choice("Meeting notes model runs on", NotesLayersTag(settings.MeetingNotesGpuLayers), ("-1", "GPU, as many layers as fit"), ("0", "Processor only"));
        // A layer count entered in settings.json by hand stays as it is.
        void OfferStoredLayers(int layers)
        {
            if (layers > 0 && notesRunsOn.Items.OfType<ComboBoxItem>().All(item => (string)item.Tag != layers.ToString()))
                notesRunsOn.Items.Add(new ComboBoxItem { Content = $"GPU, {layers} layers (set in settings.json)", Tag = layers.ToString() });
            notesRunsOn.SelectedItem = notesRunsOn.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == NotesLayersTag(layers));
        }
        OfferStoredLayers(settings.MeetingNotesGpuLayers);
        int ShownLayers() => int.Parse((string)((ComboBoxItem)notesRunsOn.SelectedItem).Tag);
        // The chosen Local polish model without its files: says so, with its install next to it.
        var polishMissingText = Description("");
        var polishProgress = NewProgress(ModelCatalogue.PolishModel); polishProgress.Margin = new(0, 6, 0, 0);
        var polishInstall = InstallButton(ModelList.Find(ModelCatalogue.PolishModel), $"Install ({ModelList.Size(ModelList.DownloadBytes(ModelList.Find(ModelCatalogue.PolishModel), SpeechSetup.HasNvidiaGpu))})");
        var notesForPolish = Offer(ModelList.Find(ModelCatalogue.NotesModel), $"Install ({ModelList.Size(MeetingNotesModel.DownloadBytes)})", false);
        notesForPolish.Progress.Margin = new(0, 6, 0, 0);
        var polishMissing = Row(Stack(polishMissingText, polishProgress, notesForPolish.Progress), Actions(polishInstall, notesForPolish.Button));
        var notesRunsOnRow = MeasuredChoice("Meeting notes model runs on", "GPU memory use depends on the layers loaded.",
            "Measured with a synthetic 50-minute meeting of 106 rows on an 8 GB NVIDIA GPU: notes in 28 s on the GPU, 166 s on the processor only, within the time limit of about 18 minutes. " +
                "Local polish with this model: 0.4 s typical on the GPU, 2.5 s on the processor.", notesRunsOn);
        refreshUsedFor = () =>
        {
            var gpu = SpeechSetup.Processor(settings.EnginePath) == "GPU";
            speech.Text = !File.Exists(settings.EnginePath) || !File.Exists(settings.ModelPath) ? "Not set up yet: choose a processor and a model under Speech recognition and press Apply."
                : $"Dictation: {SpeechSetup.ModelName(settings.ModelPath)} on the {(gpu ? "GPU" : "processor")}" + (settings.SpeechPathsCustom ? ", from a path entered by hand" : "") +
                  $". Final pass of meetings and files: {(File.Exists(settings.MeetingModelPath) ? SpeechSetup.ModelName(settings.MeetingModelPath) : "the dictation model")}. " +
                  $"Runs on: {(settings.SpeechBackend == "auto" ? "Automatic" : gpu ? "GPU" : "processor")}. These are chosen under Speech recognition and set up with Apply.";
            var shownPolish = ModelList.Find(ShownPolishModel() == LocalPolishModel.MeetingNotesModel ? ModelCatalogue.NotesModel : ModelCatalogue.PolishModel);
            var polishInstalled = ModelList.IsInstalled(settings, shownPolish);
            var polishInstalling = installingKey == shownPolish.Key;
            Show(polishMissing, !polishInstalled || polishInstalling);
            polishMissingText.Text = $"The {(shownPolish.Use == ModelUse.Notes ? "meeting notes model" : "Local polish model")} is not installed, so Local polish uses Clean until it is.";
            Show(polishInstall, shownPolish.Use == ModelUse.Polish);
            Show(notesForPolish.Button, shownPolish.Use == ModelUse.Notes && (!polishInstalled || polishInstalling));
            // The CUDA build of llama.cpp is what can choose; the processor build runs on the processor whatever is chosen.
            Show(notesRunsOnRow, File.Exists(settings.MeetingNotesEnginePath) ? ModelList.IsCudaBuild(settings.MeetingNotesEnginePath) : SpeechSetup.HasNvidiaGpu);
            FollowNotesModelOffers();
        };
        polishChoice.SelectionChanged += (_, _) => { refreshUsedFor(); Changed(); };
        notesRunsOn.SelectionChanged += (_, _) => Changed();
        preferenceControls.AddRange([
            new([nameof(Settings.LocalPolishModel)], source => polishChoice.SelectedItem = polishChoice.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == source.LocalPolishModel.ToString()),
                target => target.LocalPolishModel = ShownPolishModel()),
            new([nameof(Settings.MeetingNotesGpuLayers)], source => OfferStoredLayers(source.MeetingNotesGpuLayers), target => target.MeetingNotesGpuLayers = ShownLayers())]);
        preferencesStored.Add(_ => RefreshModels());
        var speechRow = Row(Stack(new TextBlock { Text = "Speech recognition in use", Style = Theme("RowTitle") }, speech), openSpeech);
        var notesStyle = BodyRow(Stack(new TextBlock { Text = "Meeting notes", Style = Theme("RowTitle") },
            Description("Choose a default writer. A model runs only when you choose it for a meeting in History."),
            meetings.NotesStyleChoice));
        return (speechRow, Stack(
                MeasuredChoice("Local polish uses", "Clean until installed.",
                    "The two models are about the same size, so the meeting notes model lets one download serve notes and polish. Measured with the app's own checks: " +
                        "the meeting notes model polished 33 of 36 test dictations, 0.4 s typical on the GPU, where it holds about 3.1 GB while it stays loaded, and 2.5 s on the processor only; " +
                        "the Local polish model polished 20 of 22 in an earlier test with other cases, 0.5 to 1.6 s on the processor. These times are with the model loaded. After Private Flow starts, " +
                        "or once the model was unloaded, it loads while you dictate: about 10 s for the Local polish model on the processor. Keep Local polish warm under Speech recognition sets how long it stays loaded. " +
                        "A dictation still waits while meeting notes are written.", polishChoice),
                polishMissing,
                notesRunsOnRow,
                notesStyle));
    }
    private static string NotesLayersTag(int layers) => Math.Max(-1, layers).ToString();
}

// An Install button with its bar, placed wherever a model is offered; WorkspacePages labels, enables and fills them while its setup runs.
internal sealed record InstallOffer(Button Button, SetupProgressView Progress);
// The install of the meeting notes model as the History page and the notes style choice show it: its offers there, whether it runs and
// why the last one ended without the model. Settings → Models runs it with every other setup.
internal sealed record NotesModelInstall(InstallOffer OnNotesTab, InstallOffer NextToStyle, Func<bool> Running, Func<string?> Failure);
