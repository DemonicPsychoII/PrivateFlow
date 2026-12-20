using System.Text;
using System.Text.RegularExpressions;

namespace PrivateFlow.Core;

public sealed class PreparedDictation
{
    private readonly Dictionary<string, string> snippets = new(StringComparer.Ordinal);
    // Code the code commands wrote, by the token that stands for it until Clean is done.
    private readonly Dictionary<string, string> code = new(StringComparer.Ordinal);
    public string Text { get; private set; }
    public PreparedDictation(string text, IEnumerable<PhraseRule> aliases, IEnumerable<PhraseRule> expansions,
        string language, bool literal, bool formatting, bool codeCommands = false)
    {
        // Corrections run first: technical spans below hide the numbers and units they compare.
        Text = literal ? text : OutsideQuotes(SpokenCorrections.Apply(text), part =>
        {
            var expanded = Replace(part, expansions, language, (_, body) =>
            {
                var token = "[[S" + Guid.NewGuid().ToString("N") + "]]";
                snippets.Add(token, body);
                return token;
            });
            expanded = Replace(expanded, aliases, language, (_, body) => body);
            return formatting ? SpokenFormatting.Apply(expanded) : expanded;
        }, part =>
        {
            // Spelled letters and digits, and digits inside identifiers, would otherwise be protected as technical tokens first.
            var spelled = formatting ? SpokenFormatting.Spell(part) : part;
            if (!codeCommands) return spelled;
            // Snippet triggers and the folder names of a path with spaces are no commands: they stand as tokens until the code is written.
            var hidden = new Dictionary<string, string>(StringComparer.Ordinal);
            string Hide(string original)
            {
                var token = "[[H" + Guid.NewGuid().ToString("N") + "]]";
                hidden.Add(token, original);
                return token;
            }
            foreach (var (start, end) in Enumerable.Reverse(TechnicalSpans.PathRanges(spelled)))
                spelled = spelled[..start] + Hide(spelled[start..end]) + spelled[end..];
            var commanded = CodeCommands.Apply(Replace(spelled, expansions, language, (trigger, _) => Hide(trigger)), formatting, written =>
            {
                var token = "[[C" + Guid.NewGuid().ToString("N") + "]]";
                code.Add(token, written);
                return token;
            });
            foreach (var (token, original) in hidden) commanded = commanded.Replace(token, original, StringComparison.Ordinal);
            return commanded;
        });
    }
    // Clean has run on the tokens, so it neither capitalizes nor drops code; the rewrite styles get the code itself.
    public string WithCode(string text)
    {
        foreach (var (token, written) in code) text = text.Replace(token, written, StringComparison.Ordinal);
        return text;
    }
    // A rewrite keeps every piece of code as often as it was written, letter for letter; an identifier must not grow into a longer one.
    public bool PreservesCode(string output) => code.Values.GroupBy(written => written, StringComparer.Ordinal)
        .All(group => RewriteIntegrity.WholeCount(output, group.Key) >= group.Count());
    public string Restore(string output)
    {
        foreach (var (token, body) in snippets)
        {
            if (Count(output, token) != 1) throw new InvalidOperationException("Rewrite changed a snippet.");
            output = output.Replace(token, body, StringComparison.Ordinal);
        }
        return output;
    }
    public bool PreservesSnippets(string output) => snippets.Keys.All(token => Count(output, token) == 1);
    private static int Count(string text, string value) => (text.Length - text.Replace(value, "", StringComparison.Ordinal).Length) / value.Length;

    public static string OutsideQuotes(string text, Func<string, string> transform, Func<string, string>? beforeTechnicalSpans = null)
    {
        var protectedQuotes = new Dictionary<string, string>();
        var protectedText = TextCleanup.ReplaceQuotations(text, quote =>
        {
            var token = "[[Q" + Guid.NewGuid().ToString("N") + "]]";
            protectedQuotes.Add(token, quote);
            return token;
        });
        if (beforeTechnicalSpans is not null) protectedText = beforeTechnicalSpans(protectedText);
        var technical = new List<string>();
        protectedText = TechnicalSpans.Protect(protectedText, technical, '\ue700', '\ue701');
        var result = transform(protectedText);
        for (var i = 0; i < technical.Count; i++) result = result.Replace($"\ue700{i}\ue701", technical[i], StringComparison.Ordinal);
        foreach (var (token, quote) in protectedQuotes) result = result.Replace(token, quote, StringComparison.Ordinal);
        return result;
    }

    // replacement gets the words as spoken and the rule's replacement.
    private static string Replace(string text, IEnumerable<PhraseRule> rules, string language, Func<string, string, string> replacement)
    {
        // Invariant regex case matching folds to lowercase, including ẞ and ß which OrdinalIgnoreCase distinguishes.
        static string PhraseKey(string phrase) => phrase.Trim().ToLowerInvariant();
        var active = rules.Where(r => !string.IsNullOrWhiteSpace(r.Original) &&
            (r.Language is "" or "auto" || r.Language == language)).OrderByDescending(r => r.Original.Length)
            .GroupBy(r => PhraseKey(r.Original)).Select(g => g.First()).ToArray();
        if (active.Length == 0) return text;
        var byPhrase = active.ToDictionary(r => PhraseKey(r.Original));
        var pattern = @"(?<![\p{L}\p{N}_/\\\ue700\ue701])(?:" + string.Join("|", active.Select(r => Regex.Escape(r.Original.Trim()))) + @")(?![\p{L}\p{N}_/\\\ue700\ue701])";
        return Regex.Replace(text, pattern, m => replacement(m.Value, byPhrase[PhraseKey(m.Value)].Replacement), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
    }
}

public static partial class SpokenFormatting
{
    public static string Apply(string text)
    {
        var result = Paragraph().Replace(text, "\n\n");
        result = NewLine().Replace(result, "\n");
        result = Bullet().Replace(result, "\n• ");
        // Numbered before punctuation: "Punkt" of "nummerierter Punkt" is no full stop.
        var number = 0;
        result = Numbered().Replace(result, _ => $"\n{++number}. ");
        result = Punctuation().Replace(result, m => m.Value.Trim().ToLowerInvariant() switch
        {
            "comma" or "komma" => ",", "colon" or "doppelpunkt" => ":", "semicolon" or "semikolon" => ";",
            "question mark" or "fragezeichen" => "?", "exclamation mark" or "ausrufezeichen" => "!", _ => "."
        });
        result = Spell(result);
        return result.Trim();
    }
    // A dictated email reads as one line: "Hi Anna, thanks … Best regards, Alex". A greeting at
    // the start (with a name) and a closing at the end, each set off by a comma, get their own lines. Only these
    // fixed phrases count, so "Hi" or "Grüße" inside a sentence stay where they are. English
    // continues the body with a capital letter, German (after "Hallo Anna,") with lower case.
    // Runs on the final text, after Clean or a rewrite: fillers are gone by then and dictated
    // "comma"/"full stop" are real punctuation. The greeting and closing must appear, with their
    // commas, in what was dictated (spoken); Clean may then have dropped a comma together with a
    // filler ("Hi Anna, uh, thanks" becomes "Hi Anna thanks"), so the final text may lack it.
    public static string Email(string text, string? spoken = null)
    {
        spoken ??= text;
        var result = text;
        // The greeting found in the dictated text is reused verbatim; guessing the name again on
        // the final text took capitalised body words into it ("Hi Anna I, will send…").
        var greeting = Greeting().Match(spoken);
        var opening = greeting.Groups["greeting"].Value;
        if (greeting.Success && text.StartsWith(opening, StringComparison.Ordinal) && text.Length > opening.Length && text[opening.Length] is ',' or ' ' or '\t')
        {
            var body = text[opening.Length..].TrimStart(',').TrimStart(' ', '\t');
            // A snippet or dictated code stands as a token ("[[…]]") in what was dictated and keeps its case, also once a rewrite wrote it out.
            var dictatedToken = greeting.Groups["body"].Value == "[[";
            if (body.Length > 0 && (char.IsLetter(body[0]) || body.StartsWith("[[", StringComparison.Ordinal)))
                result = opening + ",\n\n" + (greeting.Groups["english"].Success && !dictatedToken && !StartsTechnical(body) ? char.ToUpperInvariant(body[0]) + body[1..] : body);
        }
        // Whisper often runs the closing on after a comma ("by Friday, best regards, Alex.").
        return !Closing().IsMatch(spoken) ? result : LooseClosing().Replace(result, m =>
            (m.Groups["end"].Value is "" or "," ? "." : m.Groups["end"].Value) + "\n\n" +
            char.ToUpperInvariant(m.Groups["closing"].Value[0]) + m.Groups["closing"].Value[1..] + ",\n" + m.Groups["name"].Value);
    }
    // Case is the meaning of a unit or file name ("mm", "config.json"); the body keeps it.
    private static bool StartsTechnical(string body)
    {
        var first = body.Split([' ', '\t', '\n'], 2)[0];
        var spans = new List<string>();
        TechnicalSpans.Protect(first, spans, (char)0xE702, (char)0xE703);
        return spans.Count > 0;
    }
    private const string GreetingWords = @"(?<greeting>(?:(?<english>Hi|Hello|Hey|Dear|Good morning|Good afternoon)|Hallo|Liebe[rs]?|Sehr geehrte[rs]?|Guten Morgen|Guten Tag|Servus|Moin)" +
        @"(?:(?>[ \t]+)(?:(?:Mr|Mrs|Ms|Dr)\.?(?>[ \t]+)|(?:Herr|Frau)(?>[ \t]+))?\p{Lu}[\p{L}'-]*){1,3}|Sehr geehrte Damen und Herren|(?<english>Dear Sir or Madam))";
    private const string ClosingWords = @"(?<closing>(?i:best regards|kind regards|regards|best wishes|many thanks)|Viele Grüße|Beste Grüße|Liebe Grüße|Herzliche Grüße|Schöne Grüße|Mit freundlichen Grüßen|Freundliche Grüße)" +
        @"(?>[ \t]*),(?>\s*)(?<name>\p{Lu}[\p{L}'-]*(?:[ \t]\p{Lu}[\p{L}'-]*)?)\.?(?>\s*)$";
    public static string Spell(string text) => Spelling().Replace(text, m => string.Concat(m.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
    // Whether a command of Apply starts at position; an identifier of the code commands ends there.
    internal static bool CommandAt(string text, int position) => Command().IsMatch(text, position);
    private const string ParagraphWords = "new paragraph|neuer absatz|neuen absatz", NewLineWords = "new line|neue zeile",
        BulletWords = "bullet point|bullet|aufzählungspunkt", NumberedWords = "numbered item|numbered point|nummerierter punkt|nummerierten punkt",
        PunctuationWords = "comma|komma|colon|doppelpunkt|semicolon|semikolon|question mark|fragezeichen|exclamation mark|ausrufezeichen|full stop|punkt";
    [GeneratedRegex(@"\G(?:" + ParagraphWords + "|" + NewLineWords + "|" + BulletWords + "|" + NumberedWords + "|" + PunctuationWords + @")\b", RegexOptions.IgnoreCase)] private static partial Regex Command();
    [GeneratedRegex(@"\s*\b(?:" + ParagraphWords + @")\b[,.:]?\s*", RegexOptions.IgnoreCase)] private static partial Regex Paragraph();
    [GeneratedRegex(@"\s*\b(?:" + NewLineWords + @")\b[,.:]?\s*", RegexOptions.IgnoreCase)] private static partial Regex NewLine();
    [GeneratedRegex(@"\s*\b(?:" + BulletWords + @")\b[,.:]?\s*", RegexOptions.IgnoreCase)] private static partial Regex Bullet();
    [GeneratedRegex(@"\s*\b(?:" + NumberedWords + @")\b[,.:]?\s*", RegexOptions.IgnoreCase)] private static partial Regex Numbered();
    [GeneratedRegex("^" + GreetingWords + @",(?>\s+)(?<body>\p{L}|\[\[)")] private static partial Regex Greeting();
    [GeneratedRegex(@"(?<end>[.!?,])(?>\s+)" + ClosingWords)] private static partial Regex Closing();
    [GeneratedRegex(@"(?<end>[.!?,])?(?<=[\p{L}\p{N}.!?,])(?>\s+)" + ClosingWords)] private static partial Regex LooseClosing();
    [GeneratedRegex(@"\s*\b(?:" + PunctuationWords + @")\b", RegexOptions.IgnoreCase)] private static partial Regex Punctuation();
    [GeneratedRegex(@"\b(?:spell|buchstabiere)\s+((?:[\p{L}\p{N}]\s+)+[\p{L}\p{N}])\s+(?:end spelling|buchstabieren ende)\b", RegexOptions.IgnoreCase)] private static partial Regex Spelling();
}

// Code dictation in Technical mode. A casing name ("camel case motor speed") turns the words after it into one identifier
// (motorSpeed). The identifier ends at "end case" / "Case Ende", at punctuation after a word, at a line break, a spoken symbol,
// another casing name, a Spoken formatting command while that is on, or the end of the dictation; the first word after the casing
// name always belongs to it. A casing name in a sentence about code style names the style ("use camel case for methods") or is
// its subject ("snake case reads well"), so unless "end case" or a symbol only code has (open paren) closes the identifier, prose
// words around it or a verb right after it keep the words as spoken.
// So does a casing name followed by a single word without a digit, unless "end case" or a spoken symbol is beside it.
// Spoken symbols are joined the way code is written: motor->speed, std::vector, call(x), buffer[0],
// "struct Motor {", "maxSpeed = 5". Arrow, Pfeil, equals, underscore and dot are ordinary words too, so they become symbols only
// next to code. German has no word for the dot: "Punkt" is the full stop of Spoken formatting.
// Runs before technical spans are protected, so that digits Whisper wrote stay words of an identifier. keep gets each run of code
// and returns what stands for it until Clean is done, so that no later step changes it.
internal static partial class CodeCommands
{
    private enum Casing { Camel, Pascal, Snake, Kebab, Constant }
    private sealed record Symbol(string Text, bool JoinsLeft, bool JoinsRight, bool OrdinaryWord = false);
    // Spoken commands are looked up in lower case without spaces, hyphens or underscores: "camel case", "CamelCase", "camel-case".
    private static readonly Dictionary<string, Casing> Casings = new(StringComparer.Ordinal)
    {
        ["camelcase"] = Casing.Camel, ["pascalcase"] = Casing.Pascal, ["snakecase"] = Casing.Snake, ["kebabcase"] = Casing.Kebab,
        ["allcaps"] = Casing.Constant, ["screamingsnakecase"] = Casing.Constant,
    };
    private static readonly HashSet<string> Ends = new(StringComparer.Ordinal) { "endcase", "caseende" };
    // Words of a sentence, in lower case, among the words after a casing name: "Pascal case for types", "all caps is rude",
    // "camel case and snake case", "Pascal case und …".
    private static readonly HashSet<string> ProseWords = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "this", "that", "it", "is", "are", "was", "were", "be", "and", "or", "but", "not", "than", "then",
        "for", "to", "into", "in", "on", "of", "with", "from", "by", "at", "as", "like",
        "der", "die", "das", "den", "dem", "ein", "eine", "einen", "und", "oder", "aber", "nicht", "als", "wie",
        "für", "zu", "zum", "zur", "im", "mit", "von", "vom", "auf", "bei", "aus", "nach", "ist", "sind", "wird",
    };
    // Per the owner's decision (2026-11-23), a verb right after a casing name makes the style the subject of a sentence: "Snake case
    // reads well.", "Kebab case breaks URLs.", "Camel case liest sich gut." Its position alone cannot tell that from "camel case motor
    // speed", so the list stays short and a verb not on it still gives an identifier. Is, are, was, ist and sind are prose words
    // already. Verbs that often start an identifier (has, needs, can: hasValue) are left out.
    private static readonly HashSet<string> VerbsAfterCasingName = new(StringComparer.Ordinal)
    {
        "reads", "looks", "works", "breaks", "beats", "makes", "seems", "feels", "sounds", "fits", "helps", "wins",
        "sieht", "liest", "wirkt", "passt", "klingt", "funktioniert", "macht", "bricht", "hilft", "bleibt", "war", "waren",
    };
    // Words right before a casing name that make it the name of a style: "use camel case everywhere", "in all caps", "the snake case
    // name". "And" or "or" there joins two identifiers, unless it follows another casing name: "Pascal case or camel case here".
    private static readonly HashSet<string> StyleNameBefore = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "this", "that", "is", "are", "was", "were", "be", "for", "to", "into", "in", "on", "of", "with", "from", "by",
        "as", "like", "than", "use", "uses", "using", "prefer", "prefers", "write", "writes", "written",
        "der", "die", "das", "den", "dem", "ein", "eine", "einen", "als", "wie", "für", "zu", "zur", "in", "im", "mit", "von", "ist", "sind",
        "nutze", "nutzen", "verwende", "verwenden", "benutze", "benutzen", "schreibe", "schreiben",
    };
    private static readonly Dictionary<string, Symbol> Symbols = new(StringComparer.Ordinal)
    {
        ["arrow"] = new("->", true, true, true), ["pfeil"] = new("->", true, true, true),
        ["doublecolon"] = new("::", true, true), ["doppelterdoppelpunkt"] = new("::", true, true),
        ["openparen"] = new("(", true, true), ["openparenthesis"] = new("(", true, true), ["klammerauf"] = new("(", true, true),
        ["closeparen"] = new(")", true, false), ["closeparenthesis"] = new(")", true, false), ["klammerzu"] = new(")", true, false),
        ["openbracket"] = new("[", true, true), ["opensquarebracket"] = new("[", true, true), ["eckigeklammerauf"] = new("[", true, true),
        ["closebracket"] = new("]", true, false), ["closesquarebracket"] = new("]", true, false), ["eckigeklammerzu"] = new("]", true, false),
        ["openbrace"] = new("{", false, false), ["opencurlybrace"] = new("{", false, false), ["geschweifteklammerauf"] = new("{", false, false),
        ["closebrace"] = new("}", false, false), ["closecurlybrace"] = new("}", false, false), ["geschweifteklammerzu"] = new("}", false, false),
        ["equals"] = new("=", false, false, true), ["gleichheitszeichen"] = new("=", false, false),
        ["underscore"] = new("_", true, true, true), ["unterstrich"] = new("_", true, true),
        ["dot"] = new(".", true, true, true),
    };
    private static readonly char[] SentencePunctuation = ['.', ',', '!', '?', ';', ':', '…'];
    private readonly record struct Token(string Text, string Separator, int Start)
    {
        public string Core => Text.TrimEnd(SentencePunctuation) is { Length: > 0 } core ? core : Text;
        public string Trailing => Text[Core.Length..];
        // Punctuation or a line break after a token parts it from the next one.
        public bool Open => Trailing.Length == 0 && !Separator.Contains('\n');
    }
    private sealed record Piece(string Text, string Trailing, string Separator, bool Code, bool JoinsLeft = false, bool JoinsRight = false);

    public static string Apply(string text, bool formatting, Func<string, string> keep)
    {
        var tokens = Tokenize(text);
        var pieces = new List<Piece>();
        for (var i = 0; i < tokens.Count;)
        {
            if (IdentifierAt(text, tokens, i, formatting) is { } identifier)
            {
                pieces.Add(new(identifier.Code, tokens[identifier.Next - 1].Trailing, tokens[identifier.Next - 1].Separator, true));
                i = identifier.Next;
            }
            else if (PhraseAt(tokens, i, Symbols.ContainsKey) is { } spoken && Symbols[spoken.Key] is var symbol
                && (!symbol.OrdinaryWord || NextToCode(text, tokens, pieces, spoken.End, formatting)))
            {
                pieces.Add(new(symbol.Text, tokens[spoken.End - 1].Trailing, tokens[spoken.End - 1].Separator, true, symbol.JoinsLeft, symbol.JoinsRight));
                i = spoken.End;
            }
            else
            {
                pieces.Add(new(tokens[i].Core, tokens[i].Trailing, tokens[i].Separator, false));
                i++;
            }
        }
        // Pieces joined without a space form one run; a run with code in it is kept whole.
        var output = new StringBuilder(text.Length);
        var run = new StringBuilder();
        var runHasCode = false;
        for (var p = 0; p < pieces.Count; p++)
        {
            run.Append(pieces[p].Text);
            runHasCode |= pieces[p].Code;
            if (p + 1 < pieces.Count && Joins(pieces[p], pieces[p + 1])) continue;
            output.Append(runHasCode ? keep(run.ToString()) : run.ToString()).Append(pieces[p].Trailing).Append(pieces[p].Separator);
            run.Clear();
            runHasCode = false;
        }
        return output.ToString();
    }

    // Quotations, snippet triggers and paths with spaces stand as tokens here and come back after the code is written, so code never joins them.
    private static bool Joins(Piece left, Piece right) => (left.JoinsRight || right.JoinsLeft) && left.Trailing.Length == 0 && !left.Separator.Contains('\n')
        && !left.Text.Contains("[[", StringComparison.Ordinal) && !right.Text.Contains("[[", StringComparison.Ordinal);

    // A casing name followed by its words: the identifier and the token after its last one. A single word continues a sentence
    // ("we discussed camel case yesterday", "camel case beats snake case") unless it has a digit or a spoken symbol is beside it
    // ("node arrow camel case next").
    private static (string Code, int Next)? IdentifierAt(string text, List<Token> tokens, int i, bool formatting)
    {
        if (PhraseAt(tokens, i, Casings.ContainsKey) is not { } name || !tokens[name.End - 1].Open) return null;
        var words = new List<string>();
        var next = name.End;
        var closed = false;
        var symbolAfter = false;
        while (next < tokens.Count && Word().IsMatch(tokens[next].Core))
        {
            if (words.Count > 0)
            {
                if (PhraseAt(tokens, next, Ends.Contains) is { } end) return (Cased(words, Casings[name.Key]), end.End);
                if (PhraseAt(tokens, next, Symbols.ContainsKey) is { } symbol) { closed = !Symbols[symbol.Key].OrdinaryWord; symbolAfter = true; break; }
                if (PhraseAt(tokens, next, Casings.ContainsKey) is not null || (formatting && SpokenFormatting.CommandAt(text, tokens[next].Start))) break;
            }
            words.AddRange(WordPart().Split(tokens[next].Core).Where(part => part.Length > 0).Select(part => part.ToLowerInvariant()));
            if (!tokens[next++].Open) break;
        }
        var oneWord = words.Count == 1 && !words[0].Any(char.IsDigit) && !symbolAfter
            && !Enumerable.Range(1, 3).Any(back => i >= back && tokens[i - 1].Open && PhraseAt(tokens, i - back, Symbols.ContainsKey)?.End == i);
        if (words.Count == 0 || oneWord
            || (!closed && (words.Any(ProseWords.Contains) || VerbsAfterCasingName.Contains(words[0]) || NamesStyle(tokens, i)))) return null;
        return (Cased(words, Casings[name.Key]), next);
    }
    private static bool NamesStyle(List<Token> tokens, int i)
    {
        if (i == 0 || !tokens[i - 1].Open) return false;
        var before = tokens[i - 1].Core.ToLowerInvariant();
        return StyleNameBefore.Contains(before) || (before is "and" or "or" or "und" or "oder"
            && Enumerable.Range(2, 3).Any(back => i >= back && PhraseAt(tokens, i - back, Casings.ContainsKey)?.End == i - 1));
    }

    private static string Cased(List<string> words, Casing casing) => casing switch
    {
        Casing.Camel => words[0] + string.Concat(words.Skip(1).Select(Capitalized)),
        Casing.Pascal => string.Concat(words.Select(Capitalized)),
        Casing.Snake => string.Join('_', words),
        Casing.Kebab => string.Join('-', words),
        _ => string.Join('_', words).ToUpperInvariant(),
    };
    private static string Capitalized(string word) => char.ToUpperInvariant(word[0]) + word[1..];

    // Code right before or after an ordinary word: code a command wrote, a word that starts with a letter and has a digit, an
    // underscore or a code character (uart2, MAX_SPEED, config.json; not 5V), another spoken symbol or a casing name with its words.
    // Letters alone are no code, though Clean keeps their case: units (ms, mAh) and names (JavaScript, motorSpeed) stay prose.
    private static bool NextToCode(string text, List<Token> tokens, List<Piece> pieces, int end, bool formatting)
    {
        if (pieces.Count > 0 && pieces[^1] is { Trailing: "" } before && !before.Separator.Contains('\n') && (before.Code || IsCodeWord(before.Text))) return true;
        return end < tokens.Count && tokens[end - 1].Open && (IsCodeWord(tokens[end].Core) || PhraseAt(tokens, end, Symbols.ContainsKey) is not null
            || IdentifierAt(text, tokens, end, formatting) is not null);
    }
    private static bool IsCodeWord(string word) => word.Length > 0 && (char.IsLetter(word[0]) || word[0] == '_') && !word.All(char.IsLetter)
        && TechnicalSpans.IsTechnical(word);

    // The longest command of up to three tokens that known accepts, starting at token i, and the token after it. Only its last
    // token may carry punctuation.
    private static (string Key, int End)? PhraseAt(List<Token> tokens, int i, Func<string, bool> known)
    {
        var key = new StringBuilder();
        (string Key, int End)? found = null;
        for (var n = 0; n < 3 && i + n < tokens.Count; n++)
        {
            if (n > 0 && !tokens[i + n - 1].Open) break;
            foreach (var character in tokens[i + n].Core) if (character is not ('-' or '_')) key.Append(char.ToLowerInvariant(character));
            if (known(key.ToString())) found = (key.ToString(), i + n + 1);
        }
        return found;
    }

    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var position = 0;
        while (position < text.Length)
        {
            var wordEnd = position;
            while (wordEnd < text.Length && text[wordEnd] is not (' ' or '\t' or '\n' or '\r')) wordEnd++;
            var gapEnd = wordEnd;
            while (gapEnd < text.Length && text[gapEnd] is ' ' or '\t' or '\n' or '\r') gapEnd++;
            tokens.Add(new(text[position..wordEnd], text[wordEnd..gapEnd], position));
            position = gapEnd;
        }
        return tokens;
    }
    // A word of an identifier: letters and digits, with hyphens inside ("real-time"). Hyphens and a capital after a lower-case
    // letter part it into words, so "motorSpeed" said within a camel case identifier stays two words.
    [GeneratedRegex(@"^[\p{L}\p{N}]+(?:-[\p{L}\p{N}]+)*$")] private static partial Regex Word();
    [GeneratedRegex(@"-|(?<=\p{Ll})(?=\p{Lu})")] private static partial Regex WordPart();
}
