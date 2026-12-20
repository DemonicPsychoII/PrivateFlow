using System.Text.RegularExpressions;

namespace PrivateFlow.Core;

// The shared names and terms as a list. Settings keep them as one string, joined as the single text field once took them,
// so a term cannot contain a separator.
public static partial class VocabularyTerms
{
    public static List<string> Split(string? vocabulary) => [.. (vocabulary ?? "").Split([',', ';', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];
    public static string Join(IEnumerable<string> terms) => string.Join(", ", terms);

    // Whisper keeps about 220 tokens. The actual number of terms depends on their spelling.
    public const int EstimatedPromptTerms = 60;

    public static bool NeedsUnpromptedCheck(string vocabulary, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var terms = Split(vocabulary);
        if (terms.Any(term => text.Contains(term, StringComparison.OrdinalIgnoreCase))) return false;

        // A crowded prompt can omit speech even when none of its terms are spoken. A transcript
        // with no recognized numbers or negations can be checked without displacing either.
        if (terms.Count > EstimatedPromptTerms && !RewriteIntegrity.HasNumberOrNegation(text)) return true;

        // Numbered identifiers can also make unrelated spoken numbers run together.
        if (!StandaloneNumber().IsMatch(vocabulary) || !StandaloneNumber().IsMatch(text)) return false;
        var numbers = Digits().Matches(text);
        return numbers.Count == 1 && !Digits().Matches(vocabulary).Any(match => match.Value == numbers[0].Value);
    }

    public static bool PreferUnprompted(string prompted, string unprompted)
    {
        if (string.IsNullOrWhiteSpace(unprompted)) return false;
        if (!RewriteIntegrity.HasNumberOrNegation(prompted))
        {
            var words = Words().Matches(prompted);
            var candidate = Words().Matches(unprompted);
            if (candidate.Count <= words.Count || words.Count == 0) return false;
            var index = 0;
            foreach (Match word in candidate)
                if (word.Value.Equals(words[index].Value, StringComparison.OrdinalIgnoreCase) && ++index == words.Count) return true;
            return false;
        }
        var original = Digits().Matches(prompted);
        var separate = Digits().Matches(unprompted);
        if (original.Count != 1 || separate.Count != 2) return false;
        var first = separate[0];
        var gap = unprompted[(first.Index + first.Length)..separate[1].Index];
        return original[0].Value == first.Value + separate[1].Value
            && gap.Any(char.IsLetter) && gap.All(character => char.IsLetter(character) || char.IsWhiteSpace(character))
            && prompted[..original[0].Index].Trim().Equals(unprompted[..first.Index].Trim(), StringComparison.OrdinalIgnoreCase)
            && prompted[(original[0].Index + original[0].Length)..].Trim().Equals(
                unprompted[(separate[1].Index + separate[1].Length)..].Trim(), StringComparison.OrdinalIgnoreCase)
            && RewriteIntegrity.PreservesMeaning(Digits().Replace(prompted, " "), Digits().Replace(unprompted, " "), false);
    }

    [GeneratedRegex(@"[\p{L}\p{M}\d]+")]
    private static partial Regex Words();
    [GeneratedRegex(@"\b\d{2,}\b")]
    private static partial Regex StandaloneNumber();
    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();

    // The terms of a typed or pasted entry the list lacks, each once, and those it already has, both ignoring case.
    public static (List<string> Added, List<string> Present) Additions(IEnumerable<string> list, string entry)
    {
        var known = list.ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<string> added = [], present = [];
        foreach (var term in Split(entry)) (known.Add(term) ? added : present).Add(term);
        return (added, present);
    }
}
