using PrivateFlow.Core;
using static Harness;

static class VocabularyChecks
{
    public static void VerifyVocabularyValidation()
    {
        var aliases = new[] { new PhraseRule { Original = "code x", Replacement = "Codex" } };
        var germanOnly = new[] { new PhraseRule { Original = "Hallo", Replacement = "Guten Tag", Language = "de" } };
        Same(new PreparedDictation("Hallo", germanOnly, [], "en", false, false).Text, "Hallo", "language-scoped dictionary does not leak into another language");
        Same(new PreparedDictation("STRAẞE", [new PhraseRule { Original = "Straße", Replacement = "Weg" }], [], "de", false, false).Text,
            "Weg", "a capital sharp S matches the same phrase in the regex and the replacement lookup");
        var spanishOnly = new[] { new PhraseRule { Original = "hola", Replacement = "Buenos días", Language = "es" } };
        TextLibraryValidation.Validate(spanishOnly, []);
        Same(new PreparedDictation("hola", spanishOnly, [], "es", false, false).Text, "Buenos días", "Spanish-scoped dictionary applies to Spanish dictation");
        Same(new PreparedDictation("hola", spanishOnly, [], "de", false, false).Text, "hola", "Spanish-scoped dictionary does not leak into German");
        Reject(() => TextLibraryValidation.Validate([new() { Original = "bonjour", Replacement = "hello", Language = "fr" }], []), "library entries accept only offered languages");
        Reject(() => TextLibraryValidation.Validate(aliases, [new() { Original = "code x", Replacement = "collision" }]), "colliding alias and snippet require explicit resolution");
    }

    public static void VerifyVocabularyLibraryFile()
    {
        // The Vocabulary page's save, Import, Export and Learn correction rules, with the messages its cards show.
        string? Refusal(Action action) { try { action(); return null; } catch (InvalidOperationException exception) { return exception.Message; } }
        const string EntryRule = "Each entry needs a spoken phrase (up to 200 characters), replacement text (up to 10,000), and language auto/en/de/es. Internal markers are reserved.";
        var tooManyEntries = Enumerable.Range(0, 1001).Select(index => new PhraseRule { Original = "phrase " + index, Replacement = "text" }).ToList();
        Check(Refusal(() => TextLibraryValidation.Validate(tooManyEntries, tooManyEntries.Select(rule => new PhraseRule { Original = "snippet " + rule.Original, Replacement = "text" }))) == "Use at most 2,000 library entries."
            && Refusal(() => TextLibraryValidation.Validate(tooManyEntries.Take(1000), tooManyEntries.Take(1000).Select(rule => new PhraseRule { Original = "snippet " + rule.Original, Replacement = "text" }))) is null,
            "saving corrections and snippets allows 2,000 entries together and refuses more");
        foreach (var (entry, description) in new (PhraseRule Entry, string Description)[]
        {
            (new() { Original = "  ", Replacement = "text" }, "a blank spoken phrase"), (new() { Original = new string('a', 201), Replacement = "text" }, "a spoken phrase over 200 characters"),
            (new() { Original = "phrase", Replacement = "" }, "empty replacement text"), (new() { Original = "phrase", Replacement = new string('a', 10001) }, "replacement text over 10,000 characters"),
            (new() { Original = "phrase", Replacement = "text", Language = "fr" }, "a language other than auto/en/de/es"), (new() { Original = "a [[ marker", Replacement = "text" }, "an internal marker in the spoken phrase"),
            (new() { Original = "phrase", Replacement = "text [[S1]]" }, "a snippet marker in the replacement"), (new() { Original = "phrase", Replacement = "text [[Q1]]" }, "a quotation marker in the replacement"),
        })
            Check(Refusal(() => TextLibraryValidation.Validate([entry], [])) == EntryRule, "saving corrections and snippets refuses " + description + " and names the entry rule");
        Check(Refusal(() => TextLibraryValidation.Validate([new() { Original = new string('a', 200), Replacement = new string('b', 10000), Language = "es" }], [])) is null,
            "a spoken phrase of 200 characters and replacement text of 10,000 are allowed");
        Check(Refusal(() => TextLibraryValidation.Validate([new() { Original = "Code X", Replacement = "Codex", Language = "en" }], [new() { Original = " code x ", Replacement = "snippet", Language = "en" }])) == "A spoken phrase collides across corrections/snippets: Code X"
            && Refusal(() => TextLibraryValidation.Validate([new() { Original = "hola", Replacement = "Hello", Language = "auto" }, new() { Original = "Hola", Replacement = "Hallo", Language = "de" }], [])) == "A spoken phrase collides across corrections/snippets: hola"
            && Refusal(() => TextLibraryValidation.Validate([new() { Original = "hola", Replacement = "Hello", Language = "en" }, new() { Original = "Hola", Replacement = "Hallo", Language = "de" }], [])) is null,
            "a spoken phrase twice in one language or once as Automatic collides, named as trimmed, in any case; the same phrase in two languages does not");
        var libraryCorrections = new List<PhraseRule> { new() { Original = "code x", Replacement = "Codex", Language = "en" } };
        var librarySnippets = new List<PhraseRule> { new() { Original = "my address", Replacement = "Musterstraße 1\n12345 Musterstadt", Language = "auto" } };
        var exported = TextLibraryFile.Export(libraryCorrections, librarySnippets);
        var exportedBack = TextLibraryFile.Import(exported, [], []);
        Check(exported.Contains("\n") && exported.Contains("\"Corrections\"") && exported.Contains("\"Snippets\"")
            && exportedBack.Corrections is [{ Original: "code x", Replacement: "Codex", Language: "en" }] && exportedBack.Snippets is [{ Original: "my address", Replacement: "Musterstraße 1\n12345 Musterstadt", Language: "auto" }],
            "Export writes indented JSON with Corrections and Snippets that Import reads back unchanged");
        var importedFile = TextLibraryFile.Import("{\"Corrections\":[{\"Original\":\"pie torch\",\"Replacement\":\"PyTorch\",\"Language\":\"auto\"}]}", libraryCorrections, librarySnippets);
        Check(importedFile.Corrections is [{ Original: "pie torch", Replacement: "PyTorch" }] && importedFile.Snippets.Count == 0 && libraryCorrections.Count == 1 && librarySnippets.Count == 1,
            "Import returns only the file's entries for appending, with a missing list read as empty, and leaves the current entries alone");
        bool ImportThrowsJson(string json) { try { TextLibraryFile.Import(json, [], []); return false; } catch (System.Text.Json.JsonException) { return true; } }
        Check(ImportThrowsJson("{\"Corrections\":[{\"Original\":\"pie torch\"") && ImportThrowsJson("[1, 2]") && Refusal(() => TextLibraryFile.Import("null", [], [])) == "Not a file of corrections and snippets."
            && Refusal(() => TextLibraryFile.Import("{\"Corrections\":[{\"Original\":\"code x\",\"Replacement\":\"Code X\",\"Language\":\"en\"}]}", libraryCorrections, librarySnippets)) == "A spoken phrase collides across corrections/snippets: code x"
            && Refusal(() => TextLibraryFile.Import("{\"Snippets\":[{\"Original\":\"sig\",\"Replacement\":\"\"}]}", libraryCorrections, librarySnippets)) == EntryRule,
            "Import refuses a damaged file, a file that is not a library, and entries that collide with the current ones or break the entry rule");
        Check(Refusal(() => TextLibraryFile.CheckLength(TextLibraryFile.MaximumBytes + 1)) == "The file is too large." && Refusal(() => TextLibraryFile.CheckLength(TextLibraryFile.MaximumBytes)) is null,
            "Import accepts a file of up to 2 MiB and refuses a larger one");
        var loadedFromDictate = new PrivateFlow.Windows.DictationResult("Train it with pie torch.", "Train it with PyTorch.", null);
        Check(TextLibraryFile.LearnCorrection(loadedFromDictate.Original, loadedFromDictate.Final, "en", libraryCorrections, librarySnippets) is { Original: "Train it with pie torch.", Replacement: "Train it with PyTorch.", Language: "en" }
            && TextLibraryFile.LearnCorrection("  pie torch ", " PyTorch\n", "de", libraryCorrections, librarySnippets) is { Original: "pie torch", Replacement: "PyTorch", Language: "de" } && libraryCorrections.Count == 1,
            "Learn correction keeps the texts Load from Dictate filled in, or the reduced phrases, trimmed, in the dictation's language, without changing the current entries");
        Check(Refusal(() => TextLibraryFile.LearnCorrection("pie torch", " pie torch ", "en", libraryCorrections, librarySnippets)) == "Choose a changed phrase of at most 200 characters."
            && Refusal(() => TextLibraryFile.LearnCorrection(new string('a', 201), "b", "en", libraryCorrections, librarySnippets)) == "Choose a changed phrase of at most 200 characters."
            && Refusal(() => TextLibraryFile.LearnCorrection("  ", "PyTorch", "en", libraryCorrections, librarySnippets)) == EntryRule
            && Refusal(() => TextLibraryFile.LearnCorrection("Code X", "Codecs", "en", libraryCorrections, librarySnippets)) == "A spoken phrase collides across corrections/snippets: code x",
            "Learn correction refuses an unchanged or overlong phrase, a blank one, and one that collides with a current entry");
    }

    public static void VerifyTermPacks()
    {
        string? Refusal(Action action) { try { action(); return null; } catch (InvalidOperationException exception) { return exception.Message; } }
        var names = Enumerable.Range(1, VocabularyTerms.EstimatedPromptTerms).Select(index => $"Project{index}").ToList();
        var crowded = VocabularyTerms.Join(names.Append("Northwind"));
        Check(!VocabularyTerms.NeedsUnpromptedCheck(VocabularyTerms.Join(names), "See the report.")
            && VocabularyTerms.NeedsUnpromptedCheck(crowded, "See the report.")
            && !VocabularyTerms.NeedsUnpromptedCheck(crowded, "See the Northwind report.")
            && !VocabularyTerms.NeedsUnpromptedCheck(crowded, "")
            && !VocabularyTerms.NeedsUnpromptedCheck(crowded, "Do not send it.")
            && !VocabularyTerms.NeedsUnpromptedCheck(crowded, "Never send 3 copies."),
            "only an unsupported crowded prompt without a recognized fact needs the ordinary local decode");
        Check(VocabularyTerms.PreferUnprompted("Send the report.", "Do not send the report.")
            && VocabularyTerms.PreferUnprompted("See the report.", "See the report from 1998.")
            && !VocabularyTerms.PreferUnprompted("Do not send it.", "Send it.")
            && !VocabularyTerms.PreferUnprompted("Send the full report tomorrow.", "Send.")
            && !VocabularyTerms.PreferUnprompted("Send the report.", "Delete the report at noon.")
            && !VocabularyTerms.PreferUnprompted("See the report.", " "),
            "an ordinary local decode may restore missing speech but cannot remove a negation or replace speech with silence");
        const string numbered = "Drawing 8421, Plan 2025, River";
        Check(VocabularyTerms.NeedsUnpromptedCheck(numbered, "Page 712 is missing.")
            && VocabularyTerms.NeedsUnpromptedCheck("Plan 940; Spares", "Seite 510 fehlt."),
            "unrelated numbers beside numbered vocabulary qualify for an independent decode");
        Check(!VocabularyTerms.NeedsUnpromptedCheck("USB, I2C", "Page 712 is missing.")
            && !VocabularyTerms.NeedsUnpromptedCheck(numbered, "Page 8421 is missing.")
            && !VocabularyTerms.NeedsUnpromptedCheck(numbered, "The river is 751 miles long.")
            && !VocabularyTerms.NeedsUnpromptedCheck(numbered, "Page 7 of 12 is missing.")
            && !VocabularyTerms.NeedsUnpromptedCheck(numbered, "The total is 7.12.")
            && !VocabularyTerms.NeedsUnpromptedCheck(numbered, "Use revision X712.")
            && !VocabularyTerms.NeedsUnpromptedCheck(numbered, "Page seven is missing."),
            "matching names or identifiers, separate numbers, decimals and words leave the first decode alone");
        Check(VocabularyTerms.PreferUnprompted("Page 712 is missing.", "Page 7 of 12 is missing.")
            && VocabularyTerms.PreferUnprompted("Seite 510 fehlt nicht.", "Seite 5 von 10 fehlt nicht.")
            && VocabularyTerms.PreferUnprompted("No faltan 256.", "No faltan 2 de 56."),
            "an independent decode can separate numbers with intervening speech");
        Check(!VocabularyTerms.PreferUnprompted("Page 712.", "Page 712 of 800.")
            && !VocabularyTerms.PreferUnprompted("Page 712.", "Page 4 of 12.")
            && !VocabularyTerms.PreferUnprompted("Page 712.", "Page 7 of 99.")
            && !VocabularyTerms.PreferUnprompted("Page 712.", "Page 7 of 123.")
            && !VocabularyTerms.PreferUnprompted("Page 712.", "Page 7 of -12.")
            && !VocabularyTerms.PreferUnprompted("Use 712 mg.", "Use 7 of 12 g.")
            && !VocabularyTerms.PreferUnprompted("Page 712.", "Page 7.12.")
            && !VocabularyTerms.PreferUnprompted("Page 712.", "Page 7 of 12 on 4 copies.")
            && !VocabularyTerms.PreferUnprompted("Page 712.", "Page seven.")
            && !VocabularyTerms.PreferUnprompted("Do not change 712.", "Change 7 of 12.")
            && !VocabularyTerms.PreferUnprompted("Seite 510 fehlt.", "Seite 5 von 10 fehlt nicht."),
            "new values, formatting, a missing number and changed negations do not justify replacing the first decode");
        TermPack Pack(string name) => TermPacks.All.Single(pack => pack.Name == name);
        static bool Has(TermPack pack, params string[] terms) => terms.All(pack.Terms.Contains);
        Check(TermPacks.All.Select(pack => pack.Name).SequenceEqual(["Embedded systems", "Medical devices (English)", "Medical devices (German)", "Medical devices (Spanish)", "Software development"]),
            $"the app ships the embedded, medical-device and software packs, medical devices in English, German and Spanish ({string.Join(", ", TermPacks.All.Select(pack => pack.Name))})");
        Check(Has(Pack("Embedded systems"), "UART", "SPI", "I2C", "DMA", "CAN bus", "GPIO", "RTOS", "Zephyr", "FreeRTOS", "CMSIS", "JTAG", "SWD", "firmware", "bootloader")
            && TermPacks.All.Where(pack => pack.Name.StartsWith("Medical devices")).All(pack => Has(pack, "IEC 62304", "IEC 60601", "ISO 13485", "ISO 14971", "MDR", "FDA", "SOUP"))
            && Has(Pack("Medical devices (English)"), "hazardous situation") && Has(Pack("Medical devices (German)"), "Gefährdungssituation") && Has(Pack("Medical devices (Spanish)"), "situación peligrosa")
            && Has(Pack("Software development"), "pull request", "merge request", "CI", "repository", "commit"),
            "each pack holds the terms of its field, the risk-management terms in each pack's language");
        // Whisper keeps only the last 223 tokens of its prompt; the packs measured 29 to 78 tokens with whisper.cpp 1.9.2's tokenizer.
        foreach (var pack in TermPacks.All)
        {
            var prompt = VocabularyTerms.Join(pack.Terms);
            Check(pack.Terms.Count <= 20 && prompt.Length <= 220 && MeetingVocabulary.Prompt("", MeetingVocabulary.DefaultTitle, prompt, []) == prompt && Refusal(() => TextLibraryValidation.Validate(pack.Corrections, [])) is null,
                $"{pack.Name} parses, is small ({pack.Terms.Count} terms, {prompt.Length} characters), reaches a meeting prompt term for term and has no colliding corrections");
        }

        // A correction applies to every dictation in its language, so a pack's must leave ordinary text alone.
        var software = Pack("Software development");
        var everyCorrection = TermPacks.All.SelectMany(pack => pack.Corrections).ToList();
        string Corrected(string text) => new PreparedDictation(text, everyCorrection, [], "en", false, false).Text;
        Check(software.Terms.Contains("pull request") && Corrected("The poll requests your ZIP code.") == "The poll requests your ZIP code."
            && Corrected("The poll request went to the elections office.") == "The poll request went to the elections office.",
            "the software pack has \"pull request\" as a term, and no pack's correction rewrites \"poll request\" or \"poll requests\" in ordinary English");

        // Adding a pack, then adding it again: the second time adds nothing. No pack shipped corrects, so a test pack has two corrections.
        var embedded = Pack("Embedded systems");
        var corrective = software with { Name = "Test", Corrections = [new() { Original = "git hub", Replacement = "GitHub", Language = "en" }, new() { Original = "git lab", Replacement = "GitLab", Language = "en" }] };
        var first = TermPacks.Additions(corrective, ["Okafor", "GITHUB"], [], []);
        var listed = new List<string> { "Okafor", "GITHUB" }; listed.InsertRange(0, first.Terms);
        var corrections = first.Corrections.ToList();
        var second = TermPacks.Additions(corrective, listed, corrections, []);
        Check(first.Terms.SequenceEqual(software.Terms.Where(term => term != "GitHub")) && first.PresentTerms.SequenceEqual(["GitHub"]) && first.Corrections.Count == 2
            && second.Terms.Count == 0 && second.Corrections.Count == 0 && second.PresentTerms.SequenceEqual(software.Terms),
            "a pack adds its terms the list lacks, names a listed one in any case, adds its corrections, and adding it twice changes nothing");
        Check(!ReferenceEquals(first.Corrections[0], corrective.Corrections[0]) && TermPacks.Additions(embedded, ["zephyr"], [], []) is { Corrections.Count: 0, PresentTerms: ["Zephyr"] } added && added.Terms.Count == embedded.Terms.Count - 1,
            "a pack's corrections are copies, so an edit in the list leaves the pack alone; a pack without corrections adds only terms");
        var sameInEveryLanguage = new PhraseRule { Original = "Git Hub ", Replacement = "GitHub", Language = "auto" };
        Check(TermPacks.Additions(corrective, [], [sameInEveryLanguage], []).Corrections.Select(rule => rule.Original).SequenceEqual(["git lab"]),
            "a correction of the user's that already makes the pack's, here in every language, is skipped instead of reported");

        // A pack with a user's colliding correction or snippet is refused with the collision named, as Import refuses a file.
        const string Collision = "A spoken phrase collides across corrections/snippets: ";
        Check(Refusal(() => TermPacks.Additions(corrective, [], [new() { Original = "git hub", Replacement = "get hub", Language = "en" }], [])) == Collision + "git hub"
            && Refusal(() => TermPacks.Additions(corrective, [], [new() { Original = "Git hub", Replacement = "GH", Language = "auto" }], [])) == Collision + "Git hub"
            && Refusal(() => TermPacks.Additions(corrective, [], [], [new() { Original = "git hub", Replacement = "snippet", Language = "auto" }])) == Collision + "git hub"
            && Refusal(() => TermPacks.Additions(corrective, [], [new() { Original = "git hub", Replacement = "GitHub", Language = "de" }], [])) is null,
            "a pack whose correction collides with the user's correction or snippet is refused and the phrase named; the same phrase in another language does not collide");

        // Pack files: a damaged file, a blank, padded, separated or repeated term and colliding corrections are refused.
        static string PackFile(string terms, string corrections = "[]") => $"{{\"Name\":\"Test\",\"Terms\":[{terms}],\"Corrections\":{corrections}}}";
        bool Damaged(string json) { try { TermPacks.Parse(json); return false; } catch (System.Text.Json.JsonException) { return true; } }
        Check(TermPacks.Parse(PackFile("\"UART\", \"I2C\"")) is { Terms: ["UART", "I2C"], Corrections: [] } && TermPacks.Parse("{\"Name\":\"Test\",\"Terms\":[\"UART\"]}").Corrections.Count == 0
            && Damaged("{\"Name\":\"Test\",\"Terms\":[") && Refusal(() => TermPacks.Parse("null")) == "Not a term pack." && Refusal(() => TermPacks.Parse(PackFile(""))) == "A term pack needs a name and terms."
            && Refusal(() => TermPacks.Parse(PackFile("\"UART\", \" \""))) == "Test: a term is blank, padded or holds a separator." && Refusal(() => TermPacks.Parse(PackFile("\" UART\""))) == "Test: a term is blank, padded or holds a separator."
            && Refusal(() => TermPacks.Parse(PackFile("\"SPI, I2C\""))) == "Test: a term is blank, padded or holds a separator." && Refusal(() => TermPacks.Parse(PackFile("\"UART\", \"uart\""))) == "Test: “UART” is listed twice."
            && Refusal(() => TermPacks.Parse(PackFile("\"UART\"", "[{\"Original\":\"you art\",\"Replacement\":\"UART\"},{\"Original\":\"You Art\",\"Replacement\":\"U-ART\",\"Language\":\"en\"}]"))) == "A spoken phrase collides across corrections/snippets: you art",
            "a pack file is read with missing corrections as none, and refused when damaged, empty, with a blank, padded, separated or repeated term or with colliding corrections");
    }

    public static void VerifyTranscriptTerms()
    {
        // Rows of a meeting as last saved and as saved now; the offers read as "Term; Term".
        static string Shown(IEnumerable<string> terms) => string.Join("; ", terms);
        static string Offered(string vocabulary, params (string Before, string After)[] rows) => Shown(TranscriptTerms.Find(rows, vocabulary));
        static string Edit(string before, string after) => Offered("Private Flow, Qwen", (before, after));

        Same(Edit("Thanks, Mariano, for the update.", "Thanks, Mariana, for the update."), "Mariana", "a misspelled name is offered");
        Same(Edit("That is Lindquist's report.", "That is Lindqvist's report."), "Lindqvist", "a possessive offers the name it belongs to");
        Same(Edit("Ask oak a four about it.", "Ask Okafor about it."), "Okafor", "a name misheard as several words is offered");
        Same(Edit("The decoder is codecs.", "The decoder is Codex."), "Codex", "a name misheard as an ordinary word of near spelling is offered");
        Same(Offered("Private Flow, mariana", ("Thanks, Mariano.", "Thanks, Mariana.")), "", "a term already in the vocabulary, in any case, is not offered");
        Same(Edit("Ask Mariano— now.", "Ask Mariana— now.") + " / " + Offered("Mariana", ("Ask Mariano– now.", "Ask Mariana– now.")), "Mariana / ",
            "a name before an em dash is offered without the dash, and one before an en dash is found in the vocabulary");

        Same(Edit("Flash the s t m thirty two board.", "Flash the STM32 board."), "STM32", "a technical term with digits is offered");
        Same(Edit("Train it with pie torch.", "Train it with PyTorch."), "PyTorch", "a technical term misheard as two words is offered");
        Same(Edit("We certify against the standard.", "We certify against IEC 62304."), "IEC 62304", "a number continues a technical term");
        Same(Edit("Compile it for x eighty six.", "Compile it for x86-64."), "x86-64", "a hyphenated term with digits is offered");
        Same(Edit("The code is on github.", "The code is on GitHub."), "GitHub", "a technical term written in its capitals is offered");
        Same(Edit("Write it in c sharp.", "Write it in C#."), "C#", "a language's sign makes a term");
        Same(Edit("Write it in C.", "Write it in C#."), "C#", "a language's sign added to a letter makes a term");

        Same(Edit("Herr Muller kommt morgen.", "Herr Müller kommt morgen."), "Müller", "a German name with an umlaut is offered");
        Same(Edit("Hablé con Joaquin ayer.", "Hablé con Joaquín ayer."), "Joaquín", "a Spanish name with an accent is offered");
        Same(Edit("¿Hablaste con mariano?", "¿Hablaste con Mariana?"), "Mariana", "a Spanish name the recognizer wrote in lower case is offered");
        Same(Edit("Frau Gonzales übernimmt das.", "Frau González übernimmt das."), "González", "two accents in a name are still a near spelling");

        foreach (var (before, after, what) in new[]
        {
            ("Can we do the demo before lunch?", "Could we do the demo after lunch?", "English rewording"),
            ("We meet on Thursday.", "We meet on Friday.", "another weekday"),
            ("We meet next week.", "We meet next Friday.", "a weekday in place of an ordinary word"),
            ("Then we go.", "When we go.", "a function word at the start of a sentence"),
            ("We met him today.", "We met Mark today.", "a name in place of a pronoun"),
            ("Der Termin ist morgen.", "Das Treffen ist morgen.", "German rewording with capitalized nouns"),
            ("Wir sehen uns morgen.", "Wir sehen uns am Mittag.", "a German noun in place of a lowercase word"),
            ("Das ist gut.", "Das ist Mist.", "a German noun in place of an adjective"),
            ("Die Besprechung war gut.", "Die Besprechungen waren gut.", "a German noun with an ending added"),
            ("Nos vemos el lunes.", "Nos vemos el martes.", "Spanish rewording"),
            ("I talked to anna.", "I talked to Anna.", "a name only capitalized"),
            ("That is ok.", "That is OK.", "a short word only capitalized"),
            ("It takes fifteen minutes.", "It takes 15 minutes.", "a number written in digits"),
            ("Meet at five pm.", "Meet at 5pm.", "a time written in digits"),
            ("so yeah we will probably see each other again soon", "Mariana will send the final report to Lindqvist tomorrow", "a sentence written anew"),
            ("Tim and Tom are here.", "Tim and Tim are here.", "a short name changed to another"),
        })
            Same(Edit(before, after), "", $"{what} is not offered");
        foreach (var (before, after, what) in new[]
        {
            ("Thanks Mariana", "Thanks, Mariana.", "commas and a full stop"),
            ("Compile it for x86 64.", "Compile it for x86-64.", "a hyphen in place of a space"),
            ("The I.E.C. norm applies.", "The IEC norm applies.", "dots dropped from an abbreviation"),
            ("We certify against IEC 6 2 3 0 4.", "We certify against IEC 62304.", "spaces dropped from a number"),
            ("Send an e-mail.", "Send an email.", "a hyphen dropped"),
        })
            Same(Edit(before, after), "", $"an edit of punctuation or spacing only ({what}) is not offered");
        foreach (var (before, after, what) in new[]
        {
            ("Wir prüfen die Daten.", "Wir prüfen die Taten.", "a German noun after an article"),
            ("Der Vertrag ist fertig.", "Der Vortrag ist fertig.", "a German noun after an article at a sentence start"),
            ("Wir zeigen das Projekt morgen.", "Wir zeigen das Produkt morgen.", "a German noun two letters from another after an article"),
            ("Report the numbers today.", "Export the numbers today.", "an English word at the start of a sentence"),
            ("Review the draft first.", "Revise the draft first.", "an English verb at the start of a sentence"),
            ("Change the battery now.", "Charge the battery now.", "an English verb one letter from another at the start of a sentence"),
            ("Lindquist sends the test report.", "Lindqvist sends the test report.", "a name at the start of a sentence, where a capital says nothing"),
        })
            Same(Edit(before, after), "", $"{what} is not offered");
        Same(Offered("", ("Wir brauchen mehr Daten.", "Wir brauchen mehr Taten."), ("Die Daten fehlen noch.", "Die Daten fehlen noch.")), "",
            "a German noun without an article is not offered when the meeting writes the replaced word after one elsewhere");
        Same(Offered("", ("Wir brauchen mehr Daten.", "Wir brauchen mehr Taten."), ("Die Taten zählen.", "Die Taten zählen.")), "",
            "a German noun without an article is not offered when the meeting writes the new word after one elsewhere");
        Same(Offered("", ("Thanks, Mariano.", "Thanks, Mariana."), ("Ask Mariano too.", "Ask Mariano too.")), "Mariana",
            "a name is still offered when the meeting writes the misheard spelling elsewhere as a name");
        Same(Offered("", ("Thanks, Mariano.", "Thanks, Mariana."), ("Flash the s t m thirty two board.", "Flash the STM32 board."), ("Hablé con Joaquin ayer.", "Hablé con Joaquín ayer."),
                ("Mariano agreed.", "Mariano agreed."), ("We asked Lindquist.", "We asked Lindqvist."), ("Ask Lindkvist.", "Ask Lindqvist."), ("Ask mariano too.", "Ask Mariana too.")),
            "Mariana; STM32; Joaquín; Lindqvist", "several names in one save are offered once each in the order they appear");

        // A term is offered only as long as a meeting's prompt takes it: four words and 40 characters.
        var longestTerm = "STM32" + new string('A', 35);
        var limited = Offered("", ("Ask about the new board.", "Ask about the STM32 Nucleo Dev Kit."), ("Flash the board.", $"Flash the {longestTerm}."));
        var prompt = MeetingVocabulary.Prompt("", MeetingVocabulary.DefaultTitle, TranscriptTerms.Learn(TranscriptTerms.Find([("Ask about the new board.", "Ask about the STM32 Nucleo Dev Kit."), ("Flash the board.", $"Flash the {longestTerm}.")], ""), "").Vocabulary, []);
        Check(limited == $"STM32 Nucleo Dev Kit; {longestTerm}" && prompt == $"STM32 Nucleo Dev Kit, {longestTerm}"
            && Edit("Ask about the new board.", "Ask about the STM32 Nucleo Dev Kit Board.") == "" && Edit("Flash the board.", $"Flash the {longestTerm}A.") == "",
            $"a term of four words or 40 characters is offered and reaches a meeting's prompt, one of five words or 41 characters is not ({limited}; prompt {prompt})");

        var (vocabulary, added) = TranscriptTerms.Learn(["Mariana", "STM32", "Joaquín"], "Private Flow,Qwen ; Lumen");
        Check(vocabulary == "Private Flow, Qwen, Lumen, Mariana, STM32, Joaquín" && added.SequenceEqual(["Mariana", "STM32", "Joaquín"]),
            "adding appends the terms to the vocabulary as a pasted list is appended");
        var nothingNew = TranscriptTerms.Learn(["qwen"], "Private Flow,Qwen ; Lumen");
        Check(nothingNew.Vocabulary == "Private Flow,Qwen ; Lumen" && nothingNew.Added.Count == 0, "a term the vocabulary has by now keeps its text byte for byte");

        // Saves of a meeting's row one after another, each read as the offer its card shows; an empty offer closes the card.
        var tracked = new TranscriptOffers();
        string Saved(string meetingId, string before, string after) =>
            Shown(tracked.Saved(meetingId, new Dictionary<string, string> { ["row"] = before }, [new MeetingSegment { Id = "row", Text = after }], ""));
        Same(Saved("revert", "Thanks, Mariano.", "Thanks, Mariana.") + " / " + Saved("revert", "Thanks, Mariana.", "Thanks, Mariano."), "Mariana / ",
            "a name saved back to the recognizer's spelling offers nothing, in neither direction");
        Same(Saved("typo", "Thanks, Mariano.", "Thanks, Mariena.") + " / " + Saved("typo", "Thanks, Mariena.", "Thanks, Mariana."), "Mariena / Mariana",
            "a typo corrected in a later save offers only the final spelling");
        Same(Saved("term", "Flash the s t m thirty two board.", "Flash the STM32 board.") + " / " + Saved("term", "Flash the STM32 board.", "Flash the s t m thirty two board."), "STM32 / ",
            "a technical term saved back offers nothing");
        var beforeForget = Saved("again", "I asked Lindquist.", "I asked Lindqvist.");
        tracked.Forget("again");
        Same(beforeForget + " / " + Saved("again", "I asked Lindqvist.", "I asked Lindqvist today."), "Lindqvist / ",
            "after the meeting is transcribed again, a save compares with the new transcript");

        // A misheard name is offered as a term alone: the card names no correction, and adding stores the vocabulary and nothing else.
        var pressed = 0;
        var one = TranscriptTerms.Offer(TranscriptTerms.Find([("Thanks, Mariano.", "Thanks, Mariana.")], ""), () => pressed++);
        var several = TranscriptTerms.Offer(["Mariana", "STM32", "Joaquín"], () => pressed++);
        one.Action!.Invoke(); several.Action!.Invoke();
        Check(one is { Key: TranscriptTerms.OfferKey, Kind: NoticeKind.Note, Dismissable: true, Title: "Mariana is not in the vocabulary",
                Text: "In the vocabulary, it helps later meetings and dictations spell it as your edit does. With the Concise style, the vocabulary goes to your API with each dictation and transcribed file." }
            && one.Action.Label == "Add Mariana to the vocabulary"
            && several is { Title: "3 names and terms are not in the vocabulary",
                Text: "Your edits wrote Mariana, STM32 and Joaquín. In the vocabulary, they help later meetings and dictations spell them the same way. With the Concise style, the vocabulary goes to your API with each dictation and transcribed file." }
            && several.Action!.Label == "Add them to the vocabulary" && pressed == 2,
            $"one card lists the terms of a save, names no correction, and adds them only when pressed ({one.Text} {several.Text})");
        Same(TranscriptTerms.Added(added) + " " + TranscriptTerms.Added(nothingNew.Added), "Mariana, STM32 and Joaquín added to the vocabulary. The vocabulary already has these names and terms.",
            "the status line names what was added, or that the vocabulary had it");
    }
}
