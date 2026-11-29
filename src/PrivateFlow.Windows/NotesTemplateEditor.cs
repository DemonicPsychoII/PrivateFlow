using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using PrivateFlow.Core;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using TextBox = System.Windows.Controls.TextBox;

namespace PrivateFlow.Windows;

// The editor of a notes template the user makes, over the app's own window: its name, description and sections, each with a heading,
// its kind, what the model should list there and, for points, the words the rule-based notes look for. Save hands the template to save,
// which stores it or returns why it cannot be used; the editor stays open with that reason. Escape and Cancel leave it unchanged.
internal sealed class NotesTemplateEditor
{
    public const string AutomationName = "Notes template editor";
    private readonly string id;
    private readonly TextBox name, description;
    private readonly StackPanel sectionRows = new();
    private readonly List<SectionFields> sections = [];
    private readonly TextBlock problem = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new(0, 0, 0, 12) };
    private readonly Button addSection;
    private readonly WindowOverlay overlay;
    private readonly Func<UserNotesTemplate, string?> save;

    private sealed record SectionFields(Border Row, TextBox Heading, ComboBox Kind, TextBox Instruction, TextBox Words);

    private NotesTemplateEditor(Window window, UserNotesTemplate template, bool isNew, Func<UserNotesTemplate, string?> save)
    {
        id = template.Id; this.save = save;
        problem.Foreground = WorkspacePages.Theme<Brush>("DangerText");
        AutomationProperties.SetName(problem, "Why the template cannot be saved");
        name = WorkspacePages.Field("Template name", template.Name);
        description = WorkspacePages.Field("Template description", template.Description);
        name.MaxLength = UserNotesTemplates.MaximumNameLength; description.MaxLength = UserNotesTemplates.MaximumDescriptionLength;
        addSection = WorkspacePages.Button("Add section", () => AddSection(new("", UserNotesTemplates.PointsKind, "")));
        foreach (var section in template.Sections) AddSection(section);

        var heading = new TextBlock { Text = isNew ? "New notes template" : "Edit notes template", Style = WorkspacePages.Theme("SectionHeading"), FontSize = 17, Margin = new(0, 0, 0, 8) };
        var privacy = Hint("The rule-based notes and the meeting notes model on this PC send nothing anywhere. Notes written through the API send this template's "
            + "instructions for its sections and the headings of its sections of points with the meeting's transcript text, never audio, and only when you press Write notes.");
        var body = WorkspacePages.Stack(heading, privacy, Label("Name"), name, Label("Description (optional)"), description,
            new TextBlock { Text = "Sections", Style = WorkspacePages.Theme("RowTitle"), Margin = new(0, 18, 0, 6) }, sectionRows, addSection);
        addSection.HorizontalAlignment = System.Windows.HorizontalAlignment.Left; addSection.Margin = new(0, 8, 0, 0);
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = new Border { Padding = new(24, 22, 24, 22), Child = body } };

        var cancel = new Button { Content = "Cancel", Style = WorkspacePages.Theme("Ghost"), IsCancel = true };
        var saveButton = new Button { Content = "Save template", Style = WorkspacePages.Theme("Primary"), MinWidth = 120 };
        var buttons = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(cancel, Dock.Left); DockPanel.SetDock(saveButton, Dock.Right);
        buttons.Children.Add(cancel); buttons.Children.Add(saveButton);
        // The reason stays in view above the buttons, however far the sections are scrolled.
        var footer = new Border { Padding = new(24, 14, 24, 14), BorderBrush = WorkspacePages.Theme<Brush>("Line"), BorderThickness = new(0, 1, 0, 0), Child = WorkspacePages.Stack(problem, buttons) };
        var content = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom); content.Children.Add(footer); content.Children.Add(scroll);
        var card = new Border
        {
            Width = 620, MaxHeight = Math.Max(360, window.ActualHeight - 60),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Background = WorkspacePages.Theme<Brush>("Surface"), BorderBrush = WorkspacePages.Theme<Brush>("Edge"), BorderThickness = new(1), CornerRadius = new(14), Child = content
        };
        overlay = new WindowOverlay(window, card, AutomationName);
        cancel.Click += (_, _) => overlay.Close();
        saveButton.Click += (_, _) => Save();
        card.KeyDown += (_, e) => { if (e.Key != Key.Escape) return; e.Handled = true; overlay.Close(); };
        name.Focus();
    }

    // Opens the editor; the task ends when it closes, true when the template was saved.
    public static Task<bool> EditAsync(DependencyObject source, UserNotesTemplate template, bool isNew, Func<UserNotesTemplate, string?> save)
    {
        var window = source as Window ?? Window.GetWindow(source) ?? throw new InvalidOperationException("The editor needs a window.");
        if (WindowOverlay.IsShown(window, AutomationName)) return Task.FromResult(false);
        var editor = new NotesTemplateEditor(window, template, isNew, save);
        var closed = new TaskCompletionSource<bool>();
        Shown = editor;
        editor.overlay.Closed += () => { if (Shown == editor) Shown = null; closed.TrySetResult(editor.Saved); };
        return closed.Task;
    }
    // The editor open now, for the workspace verification.
    internal static NotesTemplateEditor? Shown { get; private set; }
    public bool Saved { get; private set; }

    // What the fields hold, as the template stores it.
    internal UserNotesTemplate Template => new(id, name.Text, description.Text, [.. sections.Select(section =>
        new UserNotesSection(section.Heading.Text, (string)((ComboBoxItem)section.Kind.SelectedItem).Tag, section.Instruction.Text,
            IsPoints(section.Kind) ? UserNotesTemplates.Words(section.Words.Text) : null))]);
    internal string? Problem => problem.Visibility == Visibility.Visible ? problem.Text : null;
    internal TextBox NameField => name;
    internal IReadOnlyList<(TextBox Heading, ComboBox Kind, TextBox Instruction, TextBox Words)> SectionFieldsShown =>
        [.. sections.Select(section => (section.Heading, section.Kind, section.Instruction, section.Words))];
    internal void AddSectionForCheck() => AddSection(new("", UserNotesTemplates.PointsKind, ""));
    internal void SaveForCheck() => Save();
    internal void CancelForCheck() => overlay.Close();

    private void Save()
    {
        if (save(Template) is { } reason)
        {
            problem.Text = reason; problem.Visibility = Visibility.Visible;
            return;
        }
        Saved = true;
        overlay.Close();
    }

    private void AddSection(UserNotesSection section)
    {
        var number = sections.Count + 1;
        var heading = WorkspacePages.Field($"Section {number} heading", section.Heading);
        heading.MaxLength = UserNotesTemplates.MaximumHeadingLength;
        var kind = WorkspacePages.Choice($"Section {number} kind", section.Kind, UserNotesTemplates.Kinds);
        kind.Width = double.NaN;
        var instruction = new TextBox { Text = section.Instruction, AcceptsReturn = false, TextWrapping = TextWrapping.Wrap, MinHeight = 54, MaxLength = UserNotesTemplates.MaximumInstructionLength };
        AutomationProperties.SetName(instruction, $"Section {number}: what the model should list");
        var words = new TextBox { Text = string.Join(", ", section.Words ?? []), TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetName(words, $"Section {number}: words to look for");
        var wordsLabel = Label("Words the rule-based notes look for, separated by commas (optional; a * ends a word that may go on, as in risk*)");
        var remove = new Button { Content = "Remove section", Style = WorkspacePages.Theme("Ghost"), Foreground = WorkspacePages.Theme<Brush>("DangerText"), HorizontalAlignment = System.Windows.HorizontalAlignment.Left };
        AutomationProperties.SetName(remove, $"Remove section {number}");
        var row = new Border
        {
            BorderBrush = WorkspacePages.Theme<Brush>("Line"), BorderThickness = new(1), CornerRadius = new(10), Padding = new(14, 10, 14, 10), Margin = new(0, 0, 0, 10),
            Child = WorkspacePages.Stack(Label("Heading"), heading, Label("Kind"), kind, Label("What the model should list"), instruction, wordsLabel, words, remove),
        };
        var fields = new SectionFields(row, heading, kind, instruction, words);
        void FollowKind() { var points = IsPoints(kind); words.IsEnabled = points; wordsLabel.Opacity = words.Opacity = points ? 1 : 0.5; }
        kind.SelectionChanged += (_, _) => FollowKind();
        FollowKind();
        remove.Click += (_, _) => { sections.Remove(fields); sectionRows.Children.Remove(row); FollowCount(); };
        sections.Add(fields); sectionRows.Children.Add(row);
        FollowCount();
    }
    private void FollowCount()
    {
        addSection.IsEnabled = sections.Count < UserNotesTemplates.MaximumSections;
        foreach (var section in sections) ((Button)((StackPanel)section.Row.Child).Children[^1]).IsEnabled = sections.Count > 1;
    }
    private static bool IsPoints(ComboBox kind) => (string)((ComboBoxItem)kind.SelectedItem).Tag is UserNotesTemplates.PointsKind or UserNotesTemplates.PersonPointsKind;
    private static TextBlock Label(string text) => new() { Text = text, Foreground = WorkspacePages.Theme<Brush>("Secondary"), Margin = new(0, 10, 0, 4), TextWrapping = TextWrapping.Wrap };
    private static TextBlock Hint(string text) => new() { Text = text, Foreground = WorkspacePages.Theme<Brush>("Secondary"), TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
}
