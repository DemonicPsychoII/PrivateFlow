using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PrivateFlow.Core;

// One section of a template's notes. Kind is the shape of its points: summary (sentences), points (text, citations and, with Person,
// who said it), actions (text, owner, due date, citations) or times (time, text, citations). Key names the section in the model's answer;
// Heading heads it in notes a model wrote, RuleHeading in notes built by rules. Rules names what the rules list there: the summary rows,
// the decisions, action items, open questions or times they find, or "cues", the statements, and with Questions also the questions, that
// say one of Cues outside the phrases of NotCues ("as far as I am concerned" says no concern). A cue right after one of NegationsBefore,
// with at most two words between, is negated ("not fixed", "can't get it deployed"); the sentence is listed when it says a cue that is not.
// A transcript row with one of Negations or a question in any of its sentences is not listed, and where NegatedIn names another section,
// it is listed there instead: a safeguard said with "not", "missing", "switched off" or a word like them, also in the next sentence
// ("We have an alarm. But it is disabled."), or asked about, is a hazard candidate and never a mitigation.
// Point and Points name one point and several, as the prompt and the notices name them.
public sealed record NotesSection(string Key, string Kind, string Heading, string RuleHeading, string Rules, string Instruction,
    string? Point = null, string? Points = null, bool Person = false, List<string>? Cues = null, List<string>? NotCues = null,
    List<string>? NegationsBefore = null, List<string>? Negations = null, string? NegatedIn = null, bool Questions = false)
{
    // The cues not right after one of NegationsBefore.
    [JsonIgnore] internal Regex? CuePattern { get; init; }
    [JsonIgnore] internal Regex? NotCuePattern { get; init; }
    [JsonIgnore] internal Regex? NegationPattern { get; init; }
    // The section whose sentences with one of its Negations are listed here.
    [JsonIgnore] internal NotesSection? NegatedFrom { get; init; }
}

// The sections the notes of one kind of meeting have, the same for the notes built by rules and for those a model writes. RuleCaveat heads
// the notes built by rules, as exported, and says what they miss; RuleNotice says it in short on the Notes tab. ModelCaveat, where given,
// follows the opening of the notes a model writes, so the Notes tab, Copy notes, the exports and the notes folder carry it with them.
public sealed record NotesTemplate(string Id, string Name, string Description, string RuleCaveat, string RuleNotice, List<NotesSection> Sections, string? ModelCaveat = null)
{
    public NotesSection? Actions => Sections.FirstOrDefault(section => section.Kind == NotesTemplates.ActionsKind);
}

// The templates are the JSON files in NotesTemplates, built into this assembly like the term packs. A meeting names its template by Id;
// meetings from earlier versions, and a template this version does not know, have the general notes.
public static class NotesTemplates
{
    public const string GeneralId = "general";
    public const string SummaryKind = "summary", PointsKind = "points", ActionsKind = "actions", TimesKind = "times";
    public const string CueRules = "cues";
    // A section of a user's template without words to look for: only a model writes it, and the rule-based notes say so.
    public const string ModelOnlyRules = "model";
    // The rules each kind of section may list.
    private static readonly Dictionary<string, string[]> RulesByKind = new(StringComparer.Ordinal)
    {
        [SummaryKind] = ["summary"], [PointsKind] = ["summary", "decisions", "openQuestions", CueRules, ModelOnlyRules], [ActionsKind] = ["actions"], [TimesKind] = ["times"],
    };
    // A cue is matched as a whole phrase; a trailing * lets its last word go on ("mitigat*" for "mitigation"). Every pattern is bounded.
    private const int MatchTimeoutMilliseconds = 1000;

    // The templates the app ships: the general notes first, then the others by name.
    public static IReadOnlyList<NotesTemplate> BuiltIn { get; } = [.. typeof(NotesTemplates).Assembly.GetManifestResourceNames()
        .Where(name => name.StartsWith("NotesTemplates/", StringComparison.Ordinal)).Select(ReadEmbedded).Select(Parse)
        .OrderBy(template => template.Id != GeneralId).ThenBy(template => template.Name, StringComparer.Ordinal)];
    // The shipped templates, then the user's own (UserNotesTemplates), replaced as a whole so a reader on another thread sees one list.
    private static volatile IReadOnlyList<NotesTemplate> current = BuiltIn;
    public static IReadOnlyList<NotesTemplate> All => current;
    // Templates whose identifier is already taken, by a shipped one or an earlier one of the list, are left out.
    public static void UseUserTemplates(IEnumerable<NotesTemplate> templates)
    {
        var kept = new List<NotesTemplate>(BuiltIn);
        foreach (var template in templates)
            if (kept.All(known => known.Id != template.Id)) kept.Add(template);
        current = kept;
    }
    public static bool IsBuiltIn(string? id) => BuiltIn.Any(template => template.Id == id);
    public static NotesTemplate General => BuiltIn[0];
    public static NotesTemplate? Find(string? id) => All.FirstOrDefault(template => template.Id == id);
    public static NotesTemplate Of(MeetingDocument document) => Find(document.Template) ?? General;
    // The template the notes a model wrote for the meeting were written with; notes from before templates were kept are general notes.
    public static NotesTemplate Of(MeetingWrittenNotes notes) => Find(notes.Template) ?? General;
    // Every heading of action items ends so, in notes a model wrote and in the rule-based ones, and no other heading does (Parse): the list
    // of action items across meetings finds them by it, also in notes written with a user's template that was changed or deleted since.
    public const string ActionsHeadingEnding = " — check owner and due date against the cited rows",
        ActionsRuleHeadingEnding = " — owner is the speaker or the person addressed, due date only as spoken";
    public static bool IsActionHeading(string line) =>
        line.Length > ActionsHeadingEnding.Length && line.EndsWith(ActionsHeadingEnding, StringComparison.Ordinal)
        || line.Length > ActionsRuleHeadingEnding.Length && line.EndsWith(ActionsRuleHeadingEnding, StringComparison.Ordinal);

    // Throws JsonException for a damaged file and InvalidOperationException for a template that is not valid.
    public static NotesTemplate Parse(string json)
    {
        var template = JsonSerializer.Deserialize<NotesTemplate>(json) ?? throw new InvalidOperationException("Not a notes template.");
        if (string.IsNullOrWhiteSpace(template.Id) || !Regex.IsMatch(template.Id, "^[a-z]+(?:-[a-z]+)*$", RegexOptions.CultureInvariant)
            || new[] { template.Name, template.Description, template.RuleCaveat, template.RuleNotice }.Any(string.IsNullOrWhiteSpace) || template.Sections is not { Count: > 0 })
            throw new InvalidOperationException("A notes template needs an identifier in lower case, a name, a description, the caveats of its rule-based notes and sections.");
        var sections = new List<NotesSection>();
        foreach (var section in template.Sections)
        {
            string Named(string problem) => $"{template.Id}, {section?.Key ?? "a section"}: {problem}";
            if (section is null || string.IsNullOrWhiteSpace(section.Key) || !Regex.IsMatch(section.Key, "^[a-z][A-Za-z]*$", RegexOptions.CultureInvariant))
                throw new InvalidOperationException(Named("a section needs a key in camel case."));
            if (section.Kind is null || !RulesByKind.TryGetValue(section.Kind, out var rules) || !rules.Contains(section.Rules))
                throw new InvalidOperationException(Named($"the kind “{section.Kind}” cannot list “{section.Rules}”."));
            if (new[] { section.Heading, section.RuleHeading, section.Instruction }.Any(string.IsNullOrWhiteSpace) || section.Heading.Contains('\n') || section.RuleHeading.Contains('\n'))
                throw new InvalidOperationException(Named("a section needs one-line headings and an instruction for the model."));
            var endsAsActions = section.Heading.Length > ActionsHeadingEnding.Length && section.Heading.EndsWith(ActionsHeadingEnding, StringComparison.Ordinal)
                && section.RuleHeading.Length > ActionsRuleHeadingEnding.Length && section.RuleHeading.EndsWith(ActionsRuleHeadingEnding, StringComparison.Ordinal);
            if (section.Kind == ActionsKind ? !endsAsActions : IsActionHeading(section.Heading) || IsActionHeading(section.RuleHeading))
                throw new InvalidOperationException(Named($"only the headings of action items, and all of them, end with “{ActionsHeadingEnding.Trim()}” and “{ActionsRuleHeadingEnding.Trim()}”."));
            if (section.Kind != SummaryKind && (string.IsNullOrWhiteSpace(section.Point) || string.IsNullOrWhiteSpace(section.Points)))
                throw new InvalidOperationException(Named("a section with points needs the name of one point and of several."));
            if (section.Person && section.Kind != PointsKind) throw new InvalidOperationException(Named("only points name a person."));
            var cues = section.Rules == CueRules;
            List<string>?[] phrases = [section.Cues, section.NotCues, section.NegationsBefore, section.Negations];
            if (cues != (section.Cues is { Count: > 0 }) || !cues && (section.Questions || phrases.Skip(1).Any(list => list is { Count: > 0 })) || phrases.SelectMany(list => list ?? []).Any(phrase => !IsCue(phrase)))
                throw new InvalidOperationException(Named("cues, negations and questions are given only for sections listed by cues, and cues and negations are lower-case phrases."));
            if (section.NegatedIn is not null && section.Negations is not { Count: > 0 }) throw new InvalidOperationException(Named("only a section with negations lists its negated sentences in another."));
            sections.Add(section with { CuePattern = CuePattern(section.Cues, section.NegationsBefore), NotCuePattern = Pattern(section.NotCues, Letters), NegationPattern = Pattern(section.Negations, LettersAndHyphen) });
        }
        foreach (var negating in sections.Where(section => section.NegatedIn is not null).ToArray())
        {
            var index = sections.FindIndex(section => section.Key == negating.NegatedIn && section.Key != negating.Key && section.Rules == CueRules && section.NegatedFrom is null);
            if (index < 0) throw new InvalidOperationException($"{template.Id}, {negating.Key}: negated sentences go to one other section listed by cues.");
            sections[index] = sections[index] with { NegatedFrom = negating };
        }
        if (sections.GroupBy(section => section.Key).FirstOrDefault(group => group.Count() > 1) is { } repeated)
            throw new InvalidOperationException($"{template.Id}: the key “{repeated.Key}” is listed twice.");
        // The headings start each section's block, and the list of action items finds a meeting's by its heading.
        if (sections.SelectMany(section => new[] { section.Heading, section.RuleHeading }.Distinct()).GroupBy(heading => heading).FirstOrDefault(group => group.Count() > 1) is { } heading)
            throw new InvalidOperationException($"{template.Id}: the heading “{heading.Key}” is used twice.");
        if (sections.Count(section => section.Kind == ActionsKind) > 1 || sections.Count(section => section.Kind == SummaryKind) > 1 || sections.Count(section => section.Kind == TimesKind) > 1)
            throw new InvalidOperationException($"{template.Id}: a template has at most one summary, one list of action items and one of times.");
        return template with { Sections = sections };
    }

    // "decision, action item, open question and time", or with "or" and the plural names: "decisions, action items, open questions or times".
    public static string PointNames(NotesTemplate template, bool plural, string conjunction)
    {
        var names = template.Sections.Where(section => section.Kind != SummaryKind).Select(section => plural ? section.Points! : section.Point!).ToArray();
        return names.Length == 1 ? names[0] : string.Join(", ", names[..^1]) + $" {conjunction} " + names[^1];
    }
    // The indexes of the sentences of one transcript row, in lower case, by which the section lists the row; questions marks the questions
    // among them. A row is listed by its sentences that say one of the section's cues (questions only where the section lists them), and
    // not at all where the section has negations and one of them, or a question, stands anywhere in the row. Such a row with a cue of that
    // section is listed in the section NegatedIn names, by its sentences with that cue, the negation or the question.
    public static IReadOnlyList<int> Listed(NotesSection section, IReadOnlyList<string> sentences, IReadOnlyList<bool> questions)
    {
        bool Negated(Regex negation) => questions.Contains(true) || sentences.Any(sentence => negation.IsMatch(sentence)
            || DisabledSafeguard.IsMatch(sentence));
        var listed = Enumerable.Range(0, sentences.Count).Where(index => (section.Questions || !questions[index]) && Says(section, sentences[index])).ToList();
        if (section.Key == "blockers")
            for (var index = 0; index < sentences.Count; index++)
                if (!listed.Contains(index) && BlockerException.IsMatch(sentences[index])) listed.Add(index);
        if (section.NegationPattern is { } own && Negated(own)) return [];
        if (section.NegatedFrom is { NegationPattern: { } negation } negated && Negated(negation) && sentences.Any(sentence => Says(negated, sentence)))
            return [.. Enumerable.Range(0, sentences.Count).Where(index => listed.Contains(index) || questions[index] || Says(negated, sentences[index]) || negation.IsMatch(sentences[index]))];
        return listed;
    }
    // A statement in lower case, as a row of its own.
    public static bool Cued(NotesSection section, string sentence) => Listed(section, [sentence], [false]).Count > 0;
    private static bool Says(NotesSection section, string sentence) =>
        section.CuePattern is { } cue && cue.IsMatch(section.NotCuePattern is { } notCue ? notCue.Replace(sentence, " ") : sentence);

    private static bool IsCue(string? cue) => !string.IsNullOrWhiteSpace(cue) && cue == cue.Trim() && cue == cue.ToLowerInvariant() && cue.TrimEnd('*').Length > 0 && !cue.TrimEnd('*').Contains('*');
    private const string Letters = @"\p{L}\p{N}";
    // A negation is a whole word also next to a hyphen: "fail-safe" and "broken-wire detection" say no "fail" or "broken". A phrase that
    // starts with 's joins the word before it ("the alarm's off").
    private const string LettersAndHyphen = @"\p{L}\p{N}-";
    private static string AnyOf(List<string> phrases, string letters) => "(?:" + string.Join("|", phrases.Select(phrase =>
        (phrase.StartsWith('\'') ? "" : $"(?<![{letters}])") + Regex.Escape(phrase.TrimEnd('*')) + (phrase.EndsWith('*') ? @"[\p{L}\p{N}]*" : "") + $"(?![{letters}])")) + ")";
    private static Regex? Pattern(List<string>? phrases, string letters) => phrases is not { Count: > 0 } ? null : Bounded(AnyOf(phrases, letters));
    // A cue right after a negation, with at most two words between and the negation's 's ("nothing's fixed"), is not matched.
    private static Regex? CuePattern(List<string>? cues, List<string>? negationsBefore) => cues is not { Count: > 0 } ? null
        : Bounded((negationsBefore is { Count: > 0 } ? "(?<!" + AnyOf(negationsBefore, LettersAndHyphen) + @"(?:'s)?(?:\s+[\p{L}\p{N}'-]+){0,2}\s+)" : "") + AnyOf(cues, Letters));
    private static readonly Regex BlockerException = Bounded(@"\b(?:no blockers? except|keine? blocker außer|ningún bloqueo (?:excepto|salvo))\b");
    private static readonly Regex DisabledSafeguard = Bounded(@"\b(?:(?:turn(?:ed|s)?|switch(?:ed|es)?|shut(?:s)?) (?:the |an? )?(?:alarm|interlock|watchdog|second sensor) off|schaltet(?:e|en|en wir)? (?:den |die |das )?(?:alarm|verriegelung|watchdog) (?:aus|ab))\b");
    private static Regex Bounded(string pattern) => new(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(MatchTimeoutMilliseconds));
    private static string ReadEmbedded(string name)
    {
        using var stream = typeof(NotesTemplates).Assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
