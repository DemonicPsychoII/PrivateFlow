using System.Text.Json;

namespace PrivateFlow.Core;

// Ready-made names and terms for a field of work, with corrections for misses the dictation evaluation measured. A correction
// applies to every dictation in its language, so a pack holds one only when its spoken phrase is never ordinary text: "poll
// request" is not one ("The poll requests your ZIP code.").
public sealed record TermPack(string Name, List<string> Terms, List<PhraseRule> Corrections);

// What adding a pack changes: the terms and corrections the lists lack, and the listed terms it repeats.
public sealed record TermPackAddition(List<string> Terms, List<string> PresentTerms, List<PhraseRule> Corrections);

// The packs are the JSON files in TermPacks, built into this assembly. The Vocabulary page adds one as typed terms and imported
// corrections are added: for review, kept only once saved.
public static class TermPacks
{
    public static IReadOnlyList<TermPack> All { get; } = [.. typeof(TermPacks).Assembly.GetManifestResourceNames()
        .Where(name => name.StartsWith("TermPacks/", StringComparison.Ordinal)).Select(ReadEmbedded).Select(Parse).OrderBy(pack => pack.Name, StringComparer.Ordinal)];

    // Throws JsonException for a damaged file and InvalidOperationException for a pack that is not valid.
    public static TermPack Parse(string json)
    {
        var file = JsonSerializer.Deserialize<TermPack>(json) ?? throw new InvalidOperationException("Not a term pack.");
        var pack = file with { Terms = file.Terms ?? [], Corrections = file.Corrections ?? [] };
        if (string.IsNullOrWhiteSpace(pack.Name) || pack.Terms.Count == 0) throw new InvalidOperationException("A term pack needs a name and terms.");
        if (!VocabularyTerms.Split(VocabularyTerms.Join(pack.Terms)).SequenceEqual(pack.Terms, StringComparer.Ordinal))
            throw new InvalidOperationException($"{pack.Name}: a term is blank, padded or holds a separator.");
        if (pack.Terms.GroupBy(term => term, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1) is { } repeated)
            throw new InvalidOperationException($"{pack.Name}: “{repeated.Key}” is listed twice.");
        TextLibraryValidation.Validate(pack.Corrections, []);
        return pack;
    }

    // Terms already listed, in any case, are skipped and named; a correction the current ones already make is skipped. Throws
    // InvalidOperationException, as Import does, when a correction collides with a current correction or snippet.
    public static TermPackAddition Additions(TermPack pack, IEnumerable<string> listedTerms, IEnumerable<PhraseRule> corrections, IEnumerable<PhraseRule> snippets)
    {
        var (terms, present) = VocabularyTerms.Additions(listedTerms, VocabularyTerms.Join(pack.Terms));
        var current = corrections.ToList();
        var added = pack.Corrections.Where(rule => !current.Any(existing => Covers(existing, rule)))
            .Select(rule => new PhraseRule { Original = rule.Original, Replacement = rule.Replacement, Language = rule.Language }).ToList();
        TextLibraryValidation.Validate(current.Concat(added).ToList(), snippets.ToList());
        return new(terms, present, added);
    }

    // An existing correction covers a pack's when it replaces the same phrase with the same text in the pack's language or in all of them.
    private static bool Covers(PhraseRule existing, PhraseRule rule) =>
        string.Equals(existing.Original.Trim(), rule.Original.Trim(), StringComparison.OrdinalIgnoreCase) && existing.Replacement == rule.Replacement
        && (existing.Language == rule.Language || existing.Language == "auto");

    private static string ReadEmbedded(string name)
    {
        using var stream = typeof(TermPacks).Assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
