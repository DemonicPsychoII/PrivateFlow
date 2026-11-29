using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PrivateFlow.Core;

// A section of a template the user made, as the template editor shows it. Kind is one of UserNotesTemplates.Kinds; Words are the
// phrases the rule-based notes look for in a section of points, none for a section only a model writes.
public sealed record UserNotesSection(string Heading, string Kind, string Instruction, List<string>? Words = null);

// A notes template the user made (the owner, 2026-11-27). It becomes a NotesTemplate like the shipped ones, checked by the same rules,
// and works with the rule-based notes, the meeting notes model on this PC and the API alike.
public sealed record UserNotesTemplate(string Id, string Name, string Description, List<UserNotesSection> Sections);

public static class UserNotesTemplates
{
    public const string IdPrefix = "user-";
    public const string SummaryKind = "summary", PointsKind = "points", PersonPointsKind = "personPoints", ActionsKind = "actions";
    public static readonly (string Kind, string Label)[] Kinds =
        [(PointsKind, "Points"), (PersonPointsKind, "Points with the person who said them"), (ActionsKind, "Action items with owner and due date"), (SummaryKind, "Summary in sentences")];
    public const int MaximumSections = 8, MaximumNameLength = 60, MaximumDescriptionLength = 200, MaximumHeadingLength = 80, MaximumInstructionLength = 400,
        MaximumWords = 60, MaximumWordLength = 60;
    // The local notes model's context leaves the prompt about 1,024 tokens (ModelNotes.MaximumLocalTranscriptCharacters), which the
    // longest shipped prompt fits; a user's template may not ask for a longer one.
    public static int MaximumPromptCharacters { get; } = NotesTemplates.BuiltIn.Max(template => ModelNotes.SystemFor(template).Length);

    // A new identifier, never one of a shipped template: "user-" and 16 random letters.
    public static string NewId() => IdPrefix + string.Concat(Enumerable.Range(0, 16).Select(_ => (char)('a' + RandomNumberGenerator.GetInt32(26))));

    // The words of a section as the editor's field holds them, one phrase per comma or line.
    public static List<string> Words(string text) => [.. text.Split([',', '\n', '\r', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(word => Regex.Replace(word.Normalize(System.Text.NormalizationForm.FormC).ToLowerInvariant().Replace('’', '\''), @"\s+", " ")).Distinct(StringComparer.Ordinal)];

    // The template the notes use. Throws InvalidOperationException with a reason the editor shows. others are the templates whose names
    // it may not take.
    public static NotesTemplate ToTemplate(UserNotesTemplate user, IEnumerable<NotesTemplate> others)
    {
        var name = user.Name?.Trim() ?? ""; var description = user.Description?.Trim() ?? "";
        if (user.Id is null || !user.Id.StartsWith(IdPrefix, StringComparison.Ordinal) || !Regex.IsMatch(user.Id, "^[a-z]+(?:-[a-z]+)*$", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("The template's identifier is damaged.");
        if (name.Length == 0) throw new InvalidOperationException("Give the template a name.");
        if (name.Length > MaximumNameLength || name.Contains('\n')) throw new InvalidOperationException($"The name is one line of at most {MaximumNameLength} characters.");
        if (description.Length > MaximumDescriptionLength) throw new InvalidOperationException($"The description has at most {MaximumDescriptionLength} characters.");
        var otherTemplates = others.Where(template => template.Id != user.Id).ToArray();
        if (otherTemplates.Any(template => template.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Another template is already called “{name}”.");
        if (user.Sections is not { Count: > 0 }) throw new InvalidOperationException("Add at least one section.");
        if (user.Sections.Count > MaximumSections) throw new InvalidOperationException($"A template has at most {MaximumSections} sections.");
        var sections = new List<NotesSection>();
        foreach (var (section, index) in user.Sections.Select((section, index) => (section, index)))
        {
            var heading = section?.Heading?.Trim() ?? ""; var instruction = section?.Instruction?.Trim() ?? "";
            string Named(string problem) => $"Section {index + 1}{(heading.Length > 0 ? $" “{heading}”" : "")}: {problem}";
            if (heading.Length == 0) throw new InvalidOperationException(Named("give it a heading."));
            if (heading.Length > MaximumHeadingLength || heading.Contains('\n')) throw new InvalidOperationException(Named($"the heading is one line of at most {MaximumHeadingLength} characters."));
            if (heading.EndsWith(NotesTemplates.ActionsHeadingEnding.Trim(), StringComparison.Ordinal) || heading.EndsWith(NotesTemplates.ActionsRuleHeadingEnding.Trim(), StringComparison.Ordinal))
                throw new InvalidOperationException(Named("this ending marks action items in the notes; choose another heading."));
            if (instruction.Length == 0) throw new InvalidOperationException(Named("say what the model should list in it."));
            if (instruction.Length > MaximumInstructionLength) throw new InvalidOperationException(Named($"the instruction has at most {MaximumInstructionLength} characters."));
            var words = section!.Words?.Select(word => word?.Trim() ?? "").Where(word => word.Length > 0).ToList() ?? [];
            if (words.Count > MaximumWords || words.Any(word => word.Length > MaximumWordLength))
                throw new InvalidOperationException(Named($"at most {MaximumWords} words to look for, each of at most {MaximumWordLength} characters."));
            if (words.Any(word => word != word.ToLowerInvariant() || word.TrimEnd('*').Length == 0 || word.TrimEnd('*').Contains('*')))
                throw new InvalidOperationException(Named("words to look for are in lower case, and a * may only end one (“risk*” finds “risks”)."));
            var key = "section" + (char)('A' + index);
            var points = section.Kind is PointsKind or PersonPointsKind;
            if (!points && words.Count > 0) throw new InvalidOperationException(Named("only sections of points look for words."));
            var built = section.Kind switch
            {
                SummaryKind => new NotesSection(key, NotesTemplates.SummaryKind, heading, heading + " — quoted rows", "summary", instruction),
                ActionsKind => new NotesSection(key, NotesTemplates.ActionsKind, heading + NotesTemplates.ActionsHeadingEnding, heading + NotesTemplates.ActionsRuleHeadingEnding, "actions",
                    instruction + " Give owner and due only when the transcript says who does it and by when; otherwise null. Never guess them.", "action item", "action items"),
                PointsKind or PersonPointsKind => new NotesSection(key, NotesTemplates.PointsKind, heading,
                    words.Count > 0 ? heading + " candidates — verify against the cited rows" : heading + " — written only by a model",
                    words.Count > 0 ? NotesTemplates.CueRules : NotesTemplates.ModelOnlyRules,
                    instruction + (section.Kind == PersonPointsKind ? " person is who said it, as the transcript names them; otherwise null." : ""),
                    $"point of “{heading}”", $"points of “{heading}”", Person: section.Kind == PersonPointsKind, Cues: words.Count > 0 ? words : null),
                _ => throw new InvalidOperationException(Named("choose what kind of section it is.")),
            };
            sections.Add(built);
        }
        if (user.Sections.GroupBy(section => section.Heading.Trim(), StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1) is { } repeated)
            throw new InvalidOperationException($"Two sections are called “{repeated.Key}”.");
        if (sections.Count(section => section.Kind == NotesTemplates.ActionsKind) > 1) throw new InvalidOperationException("A template has at most one section of action items.");
        if (sections.Count(section => section.Kind == NotesTemplates.SummaryKind) > 1) throw new InvalidOperationException("A template has at most one summary.");
        // A model's notes are kept only for points that cite the transcript; a summary alone is never checked against it.
        if (sections.All(section => section.Kind == NotesTemplates.SummaryKind)) throw new InvalidOperationException("Add a section of points or action items besides the summary.");
        var template = new NotesTemplate(user.Id, name, description.Length > 0 ? description : "Your own template.", RuleCaveat(name, sections), RuleNotice(sections), sections);
        // The same checks as the shipped templates, which also build the patterns of the words to look for.
        try { template = NotesTemplates.Parse(JsonSerializer.Serialize(template)); }
        catch (InvalidOperationException ex) { throw new InvalidOperationException("The template cannot be used: " + ex.Message, ex); }
        if (ModelNotes.SystemFor(template).Length > MaximumPromptCharacters)
            throw new InvalidOperationException("The instructions are too long for the meeting notes model on this PC; shorten them.");
        return template;
    }

    private static string RuleCaveat(string name, List<NotesSection> sections)
    {
        var parts = new List<string> { $"Built by rules on this PC, without a model, for your template “{name}”." };
        var cued = sections.Where(section => section.Rules == NotesTemplates.CueRules).Select(section => $"“{section.Heading}”").ToArray();
        var modelOnly = sections.Where(section => section.Rules == NotesTemplates.ModelOnlyRules).Select(section => $"“{section.Heading}”").ToArray();
        if (sections.Any(section => section.Kind == NotesTemplates.ActionsKind)) parts.Add("Listed action items are usually right, but some are missing.");
        if (cued.Length > 0) parts.Add($"{Joined(cued)} list only sentences with the words you gave, so some are missing.");
        if (modelOnly.Length > 0) parts.Add($"{Joined(modelOnly)} are written only by a model.");
        parts.Add("Every point quotes the transcript rows it cites, so check it there.");
        if (sections.Any(section => section.Kind == NotesTemplates.ActionsKind)) parts.Add("An owner is the row's speaker label or the person addressed; a due date is only words of the task's own rows.");
        return string.Join(" ", parts);
    }
    private static string RuleNotice(List<NotesSection> sections) =>
        "Built by rules on this PC without a model. " + (sections.Any(section => section.Rules == NotesTemplates.ModelOnlyRules)
            ? "Sections without words to look for are filled only by a model." : "It lists only sentences with the words you gave, and misses others.");
    private static string Joined(string[] names) => names.Length == 1 ? names[0] : string.Join(", ", names[..^1]) + " and " + names[^1];

    // A new template with one empty section of points.
    public static UserNotesTemplate Blank() => new(NewId(), "", "", [new("", PointsKind, "")]);
}

// The user's templates in notes-templates.json of the data folder, kept until deleted. A template the app cannot use is left out of the
// list but kept in the file. A damaged file is never written over, so templates in it are not lost; the reason says which file to repair.
public sealed class UserNotesTemplateStore(string folder)
{
    public const string FileName = "notes-templates.json";
    public string FilePath => Path.Combine(folder, FileName);
    private static readonly Regex OwnPartialName = new(@"^notes-templates\.json\.[0-9a-f]{32}\.partial$", RegexOptions.CultureInvariant);

    public IReadOnlyList<UserNotesTemplate> Stored() => Read();

    // The usable templates, after the shipped ones, and why the others cannot be used. A file that cannot be read gives none, with the reason.
    public (IReadOnlyList<NotesTemplate> Templates, IReadOnlyList<string> Problems) Load()
    {
        RemoveLeftoverWrites();
        List<UserNotesTemplate> stored;
        try { stored = Read(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return ([], [ex.Message]); }
        var templates = new List<NotesTemplate>(); var problems = new List<string>();
        foreach (var user in stored)
            try { templates.Add(UserNotesTemplates.ToTemplate(user, [.. NotesTemplates.BuiltIn, .. templates])); }
            catch (InvalidOperationException ex) { problems.Add($"“{user.Name}”: {ex.Message}"); }
        return (templates, problems);
    }

    // Adds the template or replaces the one with its identifier, after checking it against the shipped ones and the others stored.
    public NotesTemplate Save(UserNotesTemplate template)
    {
        var stored = Read();
        var others = stored.Where(other => other.Id != template.Id).ToList();
        var usable = new List<NotesTemplate>();
        foreach (var other in others)
            try { usable.Add(UserNotesTemplates.ToTemplate(other, [.. NotesTemplates.BuiltIn, .. usable])); } catch (InvalidOperationException) { }
        var built = UserNotesTemplates.ToTemplate(template, [.. NotesTemplates.BuiltIn, .. usable]);
        var index = stored.FindIndex(other => other.Id == template.Id);
        if (index >= 0) stored[index] = template; else stored.Add(template);
        Write(stored);
        return built;
    }

    // The partial files go first: one left by a crash may still hold the template, so Delete fails while it cannot be removed.
    public void Delete(string id)
    {
        RemoveLeftoverWrites(true);
        var stored = Read();
        if (stored.RemoveAll(template => template.Id == id) > 0) Write(stored);
    }

    // A partial file left by a crash before its rename holds the templates as they were then. Only names Write gives are removed.
    private void RemoveLeftoverWrites(bool failWhenUndeletable = false)
    {
        string[] leftovers;
        try { leftovers = Directory.Exists(folder) ? [.. Directory.EnumerateFiles(folder, FileName + ".*.partial").Where(path => OwnPartialName.IsMatch(Path.GetFileName(path)))] : []; }
        catch (Exception ex) when (!failWhenUndeletable && ex is IOException or UnauthorizedAccessException) { return; }
        Exception? kept = null;
        foreach (var leftover in leftovers)
            try { File.Delete(leftover); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { kept ??= ex; }
        if (failWhenUndeletable && kept is not null) throw kept;
    }

    // A missing file holds no templates; a damaged one throws, so nothing is written over it.
    private List<UserNotesTemplate> Read()
    {
        string json;
        try { json = File.ReadAllText(FilePath); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return []; }
        try { return (JsonSerializer.Deserialize<List<UserNotesTemplate?>>(json) ?? []).OfType<UserNotesTemplate>().ToList(); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        { throw new InvalidOperationException($"{FileName} in the data folder is damaged, so your notes templates cannot be read. Repair or delete it.", ex); }
    }

    // Written beside the file, flushed and renamed over it, so a crash leaves the old file or the new one.
    private void Write(List<UserNotesTemplate> templates)
    {
        Directory.CreateDirectory(folder);
        var partial = Path.Combine(folder, $"{FileName}.{Guid.NewGuid():N}.partial");
        try
        {
            using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(JsonSerializer.SerializeToUtf8Bytes(templates, new JsonSerializerOptions { WriteIndented = true }));
                stream.Flush(true);
            }
            File.Move(partial, FilePath, true);
        }
        finally { if (File.Exists(partial)) File.Delete(partial); }
    }
}
