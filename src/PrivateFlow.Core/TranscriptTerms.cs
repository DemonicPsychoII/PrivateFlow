namespace PrivateFlow.Core;

// Names and terms in transcript edits saved on the History page, offered for the vocabulary as Learn correction teaches a correction from
// the Dictate page: only edits made in Private Flow are read, and nothing is added before the user presses the offer. Only the term is
// stored, never a correction, and the recognizer, Local polish and Concise only prefer it as a spelling. A technical term is offered
// wherever it was written; a name only in place of a near spelling of it where its capital marks a name, as German nouns are capitalized
// like names: not at the start of a sentence, not after an article, and not when the meeting writes either spelling as an ordinary word.
// Rewording, punctuation and capitalization of ordinary words are not offered.
public static class TranscriptTerms
{
    public const string OfferKey = "history-vocabulary-offer";
    // A longer replacement is rewording; a term is as short as MeetingVocabulary takes into a meeting's prompt.
    private const int MaximumReplacedWords = 6, MaximumTermWords = 4, MaximumTermLength = 40;
    // A shorter name is too often a different name ("Tim" for Tom).
    private const int MinimumNearLength = 4;
    private static readonly char[] Opening = ['"', '\'', '“', '”', '‘', '’', '„', '«', '»', '(', '[', '{', '¿', '¡'];
    private static readonly char[] Closing = ['"', '\'', '“', '”', '‘', '’', '„', '«', '»', ')', ']', '}', '.', ',', ';', ':', '!', '?', '…', '—', '–'];
    // Capitalized like names in English and German, but said in every meeting.
    private static readonly HashSet<string> CalendarWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday", "Montag", "Dienstag", "Mittwoch", "Donnerstag", "Freitag", "Samstag", "Sonntag",
        "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December",
        "Januar", "Februar", "März", "Mai", "Juni", "Juli", "Oktober", "Dezember",
    };
    // A capital after one of these starts a noun ("die Daten", "das Projekt"). "A", "an", "am", "sein" and "ihr" are left out, as they
    // also come before names: "Llamé a Mariano", "Schick es an Mariano", "I am Mariana", "Habt ihr Mariano gesehen?".
    private static readonly HashSet<string> Articles = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "this", "these", "those", "my", "our", "your", "their",
        "der", "die", "das", "den", "dem", "des", "ein", "eine", "einen", "einem", "einer", "eines", "kein", "keine", "keinen", "keinem", "keiner", "keines",
        "dieser", "diese", "dieses", "diesen", "diesem", "jeder", "jede", "jedes", "jeden", "jedem", "mein", "meine", "meinen", "meinem", "meiner",
        "unser", "unsere", "unseren", "unserem", "unserer", "im", "zum", "zur", "vom", "beim",
    };

    private sealed record Word(string Text, bool StartsSentence, bool AfterArticle);

    // rows are all of the meeting's rows as they were and as saved now, as the whole meeting tells which words it writes as ordinary words.
    public static List<string> Find(IEnumerable<(string Before, string After)> rows, string? vocabulary)
    {
        var known = VocabularyTerms.Split(vocabulary).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var edited = rows.ToList();
        var meeting = edited.Select(row => Words(row.After)).ToList();
        var terms = new List<string>();
        foreach (var (before, after) in edited.Where(row => row.Before != row.After))
            foreach (var (removed, added) in Replacements(Words(before), Words(after)))
            {
                if (removed.Count > MaximumReplacedWords || added.Count > MaximumReplacedWords || Letters(removed) == Letters(added)) continue;
                var caseOnly = string.Equals(Letters(removed), Letters(added), StringComparison.OrdinalIgnoreCase);
                var heard = Phrase(removed);
                foreach (var run in Runs(added))
                {
                    var term = Phrase(run);
                    if (run.Count > MaximumTermWords || term.Length > MaximumTermLength || term.IndexOfAny([',', ';']) >= 0) continue;
                    var name = !caseOnly && run.Count == added.Count && Near(heard, term) && !run[0].StartsSentence && !run[0].AfterArticle
                        && !WrittenAsWord(meeting, heard) && !WrittenAsWord(meeting, term);
                    if ((name || run.Any(word => IsTechnical(word.Text))) && !known.Contains(term) && !terms.Contains(term, StringComparer.OrdinalIgnoreCase)) terms.Add(term);
                }
            }
        return terms;
    }
    // The vocabulary with the offered terms it lacks, appended as the Vocabulary page appends a pasted list, and the terms it gained.
    public static (string Vocabulary, List<string> Added) Learn(IReadOnlyList<string> terms, string? vocabulary)
    {
        var added = VocabularyTerms.Additions(VocabularyTerms.Split(vocabulary), VocabularyTerms.Join(terms)).Added;
        return (added.Count == 0 ? vocabulary ?? "" : VocabularyTerms.Join(VocabularyTerms.Split(vocabulary).Concat(added)), added);
    }
    // The card History shows after Save edits found terms; add stores them.
    public static Notice Offer(IReadOnlyList<string> terms, Action add)
    {
        if (terms is [var only])
            return new(OfferKey, NoticeKind.Note, $"{only} is not in the vocabulary",
                "In the vocabulary, it helps later meetings and dictations spell it as your edit does. With the Concise style, the vocabulary goes to your API with each dictation and transcribed file.", Action: new($"Add {only} to the vocabulary", add));
        return new(OfferKey, NoticeKind.Note, $"{terms.Count} names and terms are not in the vocabulary",
            $"Your edits wrote {List(terms)}. In the vocabulary, they help later meetings and dictations spell them the same way. With the Concise style, the vocabulary goes to your API with each dictation and transcribed file.", Action: new("Add them to the vocabulary", add));
    }
    // The status line after the offer was added.
    public static string Added(IReadOnlyList<string> added) =>
        added.Count > 0 ? $"{List(added)} added to the vocabulary." : "The vocabulary already has these names and terms.";

    private static string List(IReadOnlyList<string> items) => items.Count == 1 ? items[0] : string.Join(", ", items.SkipLast(1)) + " and " + items[^1];
    // The words of a row without the punctuation around them, and whether each starts a sentence. A possessive is the name it belongs to.
    private static List<Word> Words(string text)
    {
        var words = new List<Word>();
        var startsSentence = true;
        foreach (var token in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var word = token.TrimStart(Opening).TrimEnd(Closing);
            if (word.Length > 3 && (word.EndsWith("'s", StringComparison.Ordinal) || word.EndsWith("’s", StringComparison.Ordinal))) word = word[..^2];
            if (word.Length > 0) words.Add(new(word, startsSentence, !startsSentence && words.Count > 0 && Articles.Contains(words[^1].Text)));
            startsSentence = token.TrimEnd('"', '\'', '”', '’', '»', ')', ']') is { Length: > 0 } end && end[^1] is '.' or '!' or '?' or '…';
        }
        return words;
    }
    // The places where the saved row replaced words of the earlier one, from the longest common sequence of words. Words only added or
    // only removed are no replacement.
    private static List<(List<Word> Removed, List<Word> Added)> Replacements(List<Word> before, List<Word> after)
    {
        var common = new int[before.Count + 1, after.Count + 1];
        for (var b = before.Count - 1; b >= 0; b--)
            for (var a = after.Count - 1; a >= 0; a--)
                common[b, a] = before[b].Text == after[a].Text ? common[b + 1, a + 1] + 1 : Math.Max(common[b + 1, a], common[b, a + 1]);
        var replacements = new List<(List<Word>, List<Word>)>();
        List<Word> removed = [], added = [];
        void Close()
        {
            if (removed.Count > 0 && added.Count > 0) replacements.Add((removed, added));
            removed = []; added = [];
        }
        int inBefore = 0, inAfter = 0;
        while (inBefore < before.Count || inAfter < after.Count)
        {
            if (inBefore < before.Count && inAfter < after.Count && before[inBefore].Text == after[inAfter].Text) { Close(); inBefore++; inAfter++; }
            else if (inAfter < after.Count && (inBefore == before.Count || common[inBefore, inAfter + 1] >= common[inBefore + 1, inAfter])) added.Add(after[inAfter++]);
            else removed.Add(before[inBefore++]);
        }
        Close();
        return replacements;
    }
    // Letters, digits and a language's sign only, so an edit of punctuation, spaces or hyphens alone compares equal.
    private static string Letters(IEnumerable<Word> words) => string.Concat(words.SelectMany(word => word.Text.Where(letter => char.IsLetterOrDigit(letter) || letter is '#' or '+')));
    private static string Phrase(IEnumerable<Word> words) => string.Join(" ", words.Select(word => word.Text));
    // Where the words hold the phrase, in any case.
    private static IEnumerable<int> Places(List<Word> words, string phrase)
    {
        var parts = phrase.Split(' ');
        return Enumerable.Range(0, Math.Max(0, words.Count - parts.Length + 1))
            .Where(start => parts.Select((part, offset) => string.Equals(part, words[start + offset].Text, StringComparison.OrdinalIgnoreCase)).All(same => same));
    }
    // Whether the saved meeting writes the phrase as an ordinary word anywhere: in small letters within a sentence, or after an article.
    private static bool WrittenAsWord(List<List<Word>> meeting, string phrase) =>
        meeting.Any(row => Places(row, phrase).Any(start => row[start].AfterArticle || !row[start].StartsSentence && char.IsLower(row[start].Text[0])));
    // The runs of names and technical terms among the words a replacement wrote; an ordinary word ends a run, and a number continues one
    // ("IEC 62304", "Python 3").
    private static List<List<Word>> Runs(List<Word> words)
    {
        var runs = new List<List<Word>>();
        List<Word>? run = null;
        foreach (var word in words)
        {
            if (IsTechnical(word.Text) || IsName(word.Text)) { if (run is null) { run = []; runs.Add(run); } run.Add(word); }
            else if (run is not null && word.Text.Any(char.IsDigit) && !word.Text.Any(char.IsLetter)) run.Add(word);
            else run = null;
        }
        return runs;
    }
    // "x86", "STM32", "PyTorch", "GitHub", "IEC", "C#": a digit after a first letter, small letters with a capital after the first letter,
    // three capitals, or a language's sign. "5pm", "3rd" and "OK" are not.
    private static bool IsTechnical(string word) =>
        word.Length > 0 && char.IsLetter(word[0]) && word.Any(char.IsDigit)
        || word.Any(char.IsLower) && word.Skip(1).Any(char.IsUpper)
        || !word.Any(char.IsLower) && word.Count(char.IsUpper) >= 3
        || word.Any(char.IsLetter) && (word.EndsWith('#') || word.EndsWith("++", StringComparison.Ordinal));
    // "Mariana", "Joaquín", "Müller", "Node.js": a capital and then a small letter; weekdays and months are not names.
    private static bool IsName(string word) => word.Length >= 2 && char.IsUpper(word[0]) && char.IsLower(word[1]) && !CalendarWords.Contains(word);
    // A misspelling of the term rather than another word: at most one edit in three letters, and not the same word with an ending added
    // or dropped ("Besprechung", "Besprechungen").
    private static bool Near(string heard, string term)
    {
        var (spoken, written) = (Folded(heard), Folded(term));
        if (written.Length < MinimumNearLength
            || spoken.StartsWith(written, StringComparison.Ordinal) || written.StartsWith(spoken, StringComparison.Ordinal)) return false;
        return Distance(spoken, written) <= Math.Max(spoken.Length, written.Length) / 3;
    }
    private static string Folded(string text) => new([.. text.ToLowerInvariant().Where(char.IsLetterOrDigit)]);
    // The number of letters to insert, delete or replace to turn one text into the other.
    private static int Distance(string first, string second)
    {
        var previous = Enumerable.Range(0, second.Length + 1).ToArray();
        for (var row = 1; row <= first.Length; row++)
        {
            var current = new int[second.Length + 1];
            current[0] = row;
            for (var column = 1; column <= second.Length; column++)
                current[column] = Math.Min(Math.Min(current[column - 1], previous[column]) + 1, previous[column - 1] + (first[row - 1] == second[column - 1] ? 0 : 1));
            previous = current;
        }
        return previous[second.Length];
    }
}

// What the History page offers for each meeting: every save compares the meeting with its rows as they were before its first save since
// Private Flow started, so an edit saved back offers nothing and a typo corrected again offers only the final spelling.
public sealed class TranscriptOffers
{
    private readonly Dictionary<string, Dictionary<string, string>> originals = [];

    // savedBefore holds the rows' texts as stored before this save, by row; rows are the meeting as saved now.
    public List<string> Saved(string meetingId, IReadOnlyDictionary<string, string> savedBefore, IEnumerable<MeetingSegment> rows, string? vocabulary)
    {
        if (!originals.TryGetValue(meetingId, out var original) && savedBefore.Count > 0) originals[meetingId] = original = new(savedBefore);
        return TranscriptTerms.Find(rows.Select(row => (original?.GetValueOrDefault(row.Id, row.Text) ?? row.Text, row.Text)), vocabulary);
    }
    // After the offer is dismissed or the meeting is transcribed again, the next save starts from the meeting as it is then.
    public void Forget(string meetingId) => originals.Remove(meetingId);
}
