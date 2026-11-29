using PrivateFlow.Core;
using static Fixtures;
using static Harness;

static class DictationChecks
{
    public static void VerifyInsertionPolicy()
    {
        var policy = new DictationPolicy();
        var session = policy.Begin(SelectedTarget);
        Check(policy.CanInsert(session, SelectedTarget, false, "hello"), "unchanged selected field may receive text");
        Check(!policy.CanInsert(session, OtherTarget, false, "hello"), "different window cannot receive text");
        Check(policy.CanInsert(session, SelectedTarget with { Control = 99 }, false, "hello"), "control identity changes within the selected window still paste");
        Check(policy.CanInsert(session, SelectedTarget with { AccessibleId = "new-field" }, false, "hello"), "browser accessibility identity changes within the selected window still paste");
        Check(!policy.CanInsert(session, SelectedTarget with { Process = 99 }, false, "hello"), "a reused window handle in another process cannot receive text");
        Check(!policy.CanInsert(session, SelectedTarget with { Password = PasswordField.Yes }, false, "hunter2"), "password field at paste time is refused");
        Check(!policy.CanInsert(session, SelectedTarget, true, "hello"), "held modifiers prevent insertion");
        Check(!policy.CanInsert(session, SelectedTarget, false, "  "), "empty transcription cannot be inserted");
        Check(policy.CanInsert(session, SelectedTarget, false, "hello\nworld"), "multiline text is pasted, never typed as Enter");
        Check(policy.Target == SelectedTarget, "policy remembers the field selected at start");
        session = policy.Begin(SelectedTarget);
        policy.Cancel();
        Check(!policy.IsCurrent(session), "cancel invalidates a late transcription result");
        Check(!policy.CanInsert(session, SelectedTarget, false, "hello"), "cancel prevents pending insertion");
        var fresh = policy.Begin(SelectedTarget);
        Check(!policy.IsCurrent(session) && policy.IsCurrent(fresh), "new recording rejects previous result");
        policy.Complete(session);
        Check(policy.IsCurrent(fresh), "old completion cannot stop the new session");
        policy.Complete(fresh);
        Check(!policy.IsCurrent(fresh), "completed session cannot insert twice");
        session = policy.Begin(SelectedTarget with { OwnWindow = true });
        Check(!policy.CanInsert(session, SelectedTarget, false, "secret"), "password field or Private Flow selected at start uses the clipboard fallback");
        session = policy.Begin(SelectedTarget with { Window = 0 });
        Check(!policy.CanInsert(session, SelectedTarget with { Window = 0 }, false, "hello"), "no foreground window uses the clipboard fallback");

        // A field whose kind is unknown is never pasted into: at the start or at paste time.
        session = policy.Begin(SelectedTarget with { Password = PasswordField.Unknown });
        Check(!policy.CanInsert(session, SelectedTarget, false, "hello"), "a field that could not be checked at the start uses the clipboard fallback");
        session = policy.Begin(SelectedTarget);
        Check(!policy.CanInsert(session, SelectedTarget with { Password = PasswordField.Unknown }, false, "hello"), "a field that cannot be checked at paste time uses the clipboard fallback");
        // UI Automation and the Win32 edit control: a password field by either blocks; otherwise one that says no decides; neither, unknown.
        var no = PasswordField.No; var yes = PasswordField.Yes; var unknown = PasswordField.Unknown;
        var table = new (PasswordField Automation, PasswordField Edit, PasswordField Expected)[]
        {
            (no, no, no), (no, yes, yes), (no, unknown, no), (yes, no, yes), (yes, yes, yes), (yes, unknown, yes), (unknown, no, no), (unknown, yes, yes), (unknown, unknown, unknown),
        };
        foreach (var (automation, edit, expected) in table)
            Check(PasswordFields.Combine(automation, edit) == expected, $"UI Automation {automation} and the edit control {edit} make the field {expected}");
        Check(PasswordFields.FromEditControl("Edit", 0x20, null) == yes && PasswordFields.FromEditControl("RICHEDIT50W", 0, '*') == yes && PasswordFields.FromEditControl("Edit", 0, 0) == no
            && PasswordFields.FromEditControl("RichEditD2DPT", 0, 0) == no && PasswordFields.FromEditControl("WindowsForms10.EDIT.app.0.141b42a_r6_ad1", 0x20, 0) == yes
            && PasswordFields.FromEditControl("Edit", 0, null) == unknown && PasswordFields.FromEditControl("Chrome_RenderWidgetHostHWND", 0x20, '*') == unknown
            && PasswordFields.FromEditControl("ConsoleWindowClass", 0, 0) == unknown,
            "an edit or rich edit control says by ES_PASSWORD or its password character; one that does not answer in time, and any other window class, cannot say");
        Check(new FocusTarget(1, 2, 3, false, no).Safe && !new FocusTarget(1, 2, 3, false, unknown).Safe && !new FocusTarget(1, 2, 3, false, yes).Safe
            && !new FocusTarget(1, 2, 3, true, no).Safe && !new FocusTarget(0, 2, 3, false, no).Safe, "only a known ordinary field of another app's window in front is safe");
        // The reason the not-pasted notice gives.
        Check(DictationPolicy.NotPastedReason(SelectedTarget with { Password = unknown }, SelectedTarget, false) == "could not check whether this is a password field"
            && DictationPolicy.NotPastedReason(SelectedTarget, SelectedTarget with { Password = unknown }, false) == "could not check whether this is a password field"
            && DictationPolicy.NotPastedReason(SelectedTarget with { Password = yes }, SelectedTarget, false) == "password field or Private Flow itself"
            && DictationPolicy.NotPastedReason(SelectedTarget, SelectedTarget with { OwnWindow = true }, false) == "password field or Private Flow itself"
            && DictationPolicy.NotPastedReason(SelectedTarget, OtherTarget with { Password = unknown }, false) == "the selected window is no longer in front"
            && DictationPolicy.NotPastedReason(SelectedTarget, SelectedTarget, false) == "the focus moved or Windows blocked the paste"
            && DictationPolicy.NotPastedReason(SelectedTarget, SelectedTarget with { Control = SelectedTarget.Control + 1 }, false) == "the focus moved or Windows blocked the paste"
            && DictationPolicy.NotPastedReason(SelectedTarget, SelectedTarget, false, keysHeld: true) == "Ctrl, Alt, Shift or Windows was still held"
            && DictationPolicy.NotPastedReason(SelectedTarget, OtherTarget, false, keysHeld: true) == "Ctrl, Alt, Shift or Windows was still held"
            && DictationPolicy.NotPastedReason(SelectedTarget with { Password = yes }, SelectedTarget, false, keysHeld: true) == "password field or Private Flow itself"
            && DictationPolicy.NotPastedReason(SelectedTarget, SelectedTarget, true) == "the clipboard could not be saved"
            && DictationPolicy.NotPastedReason(SelectedTarget with { Window = 0, Password = unknown }, SelectedTarget, false) == "no window was in front at the start",
            "the not-pasted notice names why: an unchecked field, a password field or Private Flow, a held modifier key, another window in front, the clipboard, or a moved focus or Windows within the same window");
        // The clipboard before a paste: an unreadable one is never replaced, by the paste or by the copy left when it fails.
        Check(ClipboardSnapshot.Classify(true, []) == ClipboardCopy.Empty && ClipboardSnapshot.Classify(true, [true, true, true]) == ClipboardCopy.Complete
            && ClipboardSnapshot.Classify(false, []) == ClipboardCopy.Incomplete && ClipboardSnapshot.Classify(true, [true, false, true]) == ClipboardCopy.Incomplete
            && ClipboardSnapshot.AllowsPaste(ClipboardCopy.Empty) && ClipboardSnapshot.AllowsPaste(ClipboardCopy.Complete) && !ClipboardSnapshot.AllowsPaste(ClipboardCopy.Incomplete),
            "a clipboard that stayed locked, or held a format that could not be read or read as no data, is not saved completely, so nothing replaces it; an empty or completely saved one may be");
        // One observation: the field classified must still have the focus right before Ctrl+V, and a probe that timed out knows nothing.
        var other = SelectedTarget with { Window = 77, Control = 78, Process = 79 };
        Check(!DictationPolicy.SameFocus(SelectedTarget, other) && !DictationPolicy.SameFocus(SelectedTarget, SelectedTarget with { Control = 99 })
            && DictationPolicy.SameFocus(SelectedTarget, SelectedTarget with { Password = unknown, AccessibleId = "x" }),
            "classified A with the focus now on B, even another control of the same window, is not pasted; the same window, control and process are");
        var element = SelectedTarget with { AccessibleId = "42.7" };
        Check(DictationPolicy.SameElement(element, element with { AccessibleId = null }, "42.7") && !DictationPolicy.SameElement(element, element, "42.8")
            && !DictationPolicy.SameElement(element, element, null) && !DictationPolicy.SameElement(element, other, "42.7") && DictationPolicy.SameElement(SelectedTarget with { AccessibleId = null }, SelectedTarget, null),
            "right before Ctrl+V the accessibility element must be the one classified too: a move into the password field beside it in the same browser window is not pasted");
        Check(PasswordFields.Settle(SelectedTarget, other).Password == unknown && !PasswordFields.Settle(SelectedTarget, other).Safe && PasswordFields.Settle(SelectedTarget, SelectedTarget) == SelectedTarget,
            "a field whose focus moved while its password state was asked becomes unknown and is not safe; an unmoved one keeps its answer");
        Check(PasswordFields.Combine(no, unknown, editControlTimedOut: true) == unknown && PasswordFields.Combine(no, no, editControlTimedOut: true) == unknown
            && !new FocusTarget(1, 2, 3, false, PasswordFields.Combine(no, unknown, editControlTimedOut: true)).Safe,
            "an edit control that does not answer in time leaves the field unknown, which is not pasted into, whatever UI Automation said");
    }

    public static void VerifyPreparedDictation()
    {
        var aliases = new[] { new PhraseRule { Original = "code x", Replacement = "Codex" } };
        var snippets = new[] { new PhraseRule { Original = "my signature", Replacement = "Alex\nTest Engineer" }, new PhraseRule { Original = "signature", Replacement = "short" } };
        var prepared = new PreparedDictation("Use code x. my signature", aliases, snippets, "en", false, false);
        Same(prepared.Restore(prepared.Text), "Use Codex. Alex\nTest Engineer", "aliases apply with longest nonrecursive snippet expansion");
        Check(!prepared.PreservesSnippets("changed text"), "missing snippet token is rejected");
        Reject(() => prepared.Restore(prepared.Text + prepared.Text), "duplicated snippet tokens are rejected");
        prepared = new PreparedDictation("quote code x end quote and code x", aliases, [], "en", false, false);
        Same(prepared.Restore(prepared.Text), "\"code x\" and Codex", "spoken quotations protect aliases");
        prepared = new PreparedDictation("code x my signature new paragraph", aliases, snippets, "en", true, true);
        Same(prepared.Text, "code x my signature new paragraph", "literal mode disables libraries and commands");
        prepared = new PreparedDictation("Open C:/new paragraph/comma.txt. new paragraph Next comma okay", [], [], "en", false, true);
        Same(prepared.Text, "Open C:/new paragraph/comma.txt.\n\nNext, okay", "formatting preserves unquoted paths while composing text");
        Same(SpokenFormatting.Apply("Start neuer Absatz Weiter Komma fertig"), "Start\n\nWeiter, fertig", "German paragraph and punctuation formatting");
        Same(SpokenFormatting.Apply("spell A B C 1 end spelling"), "ABC1", "explicit spelling joins character identifiers");
    }

    public static void VerifyStartingCapture()
    {
        // From its pill on, a start ends as a running recording does: every event in the starting state, for both features.
        string Outcomes(Func<StartingEvent, StartingOutcome> decide) => string.Join(", ", Enum.GetValues<StartingEvent>().Select(startingEvent => $"{startingEvent} {decide(startingEvent)}"));
        Check(Outcomes(StartingCapture.Dictation) == "Press Cancel, HeldRepeat Continue, Release Discard, Escape Cancel, Cancel Cancel, Stop Cancel, Quit Cancel, WindowClosed Continue, OpenFailed Fail",
            $"a starting dictation ends without opening the microphone on a second press, Escape, Cancel, Stop or Quit; a hold-to-talk release is a tap; a held shortcut's repeat and the window closed to the tray leave it; a failed open fails it ({Outcomes(StartingCapture.Dictation)})");
        Check(Outcomes(StartingCapture.Meeting) == "Press Cancel, HeldRepeat Continue, Release Continue, Escape Cancel, Cancel Cancel, Stop Cancel, Quit Cancel, WindowClosed RefuseClose, OpenFailed Fail",
            $"a starting meeting ends without opening its devices on the meeting shortcut, Stop and finish or Quit; closing the window is refused as while it records; a failed open fails it ({Outcomes(StartingCapture.Meeting)})");
        var gate = new StartingGate(); var first = gate.Begin(); var keptWhileStarting = gate.Keeps(first) && gate.IsStarting;
        gate.End(); var keptAfterEnd = gate.Keeps(first); var second = gate.Begin();
        Check(keptWhileStarting && !keptAfterEnd && !gate.Keeps(first) && gate.Keeps(second),
            "a device open that returns after its start ended, also when another start has begun, is closed at once");
    }

    public static void VerifyPolishWarmStart()
    {
        // A Local polish dictation in toggle on the processor, which starts the server at once; each case below changes one fact.
        var toggle = new PolishWarmStartFacts(OutputStyle.LocalPolish, LiteralMode: false, HoldToTalk: false, Recorded: TimeSpan.Zero, PolishOnGpu: false, SpeechModelLoaded: false, LocalModelBusy: false);
        Check(PolishWarmStart.Starts(toggle), "a Local polish dictation in toggle starts the polish server on the processor as soon as it records, before the speech model has loaded");
        Check(!PolishWarmStart.Starts(toggle with { LiteralMode = true }) && !PolishWarmStart.Starts(toggle with { LiteralMode = true, Recorded = TimeSpan.FromSeconds(30), SpeechModelLoaded = true }),
            "Literal mode, which keeps the words as spoken and is never polished, starts no polish server");
        foreach (var style in new[] { OutputStyle.Exact, OutputStyle.Clean, OutputStyle.Concise })
            Check(!PolishWarmStart.Starts(toggle with { Style = style }), $"{style} starts no Local polish server");
        var held = toggle with { HoldToTalk = true };
        Check(!PolishWarmStart.Starts(held) && !PolishWarmStart.Starts(held with { Recorded = TimeSpan.FromSeconds(0.29) })
            && PolishWarmStart.Starts(held with { Recorded = HeldShortcut.MinimumHold }) && PolishWarmStart.Starts(held with { Recorded = TimeSpan.FromSeconds(12) }),
            "a hold-to-talk press starts the polish server only once it has passed the 0.3 s tap limit, which a discarded tap never does");
        var gpu = toggle with { PolishOnGpu = true };
        Check(!PolishWarmStart.Starts(gpu) && !PolishWarmStart.Starts(gpu with { Recorded = TimeSpan.FromSeconds(20) }) && PolishWarmStart.Starts(gpu with { SpeechModelLoaded = true }),
            "on the GPU the polish server starts only once the speech model has loaded, so the two loads do not compete for GPU memory");
        Check(!PolishWarmStart.Starts(toggle with { LocalModelBusy = true }) && !PolishWarmStart.Starts(gpu with { SpeechModelLoaded = true, LocalModelBusy = true }),
            "while meeting notes or another task hold the local models, no polish server starts and the polish waits as before");
        var allGuards = held with { PolishOnGpu = true, Recorded = TimeSpan.FromSeconds(0.5), SpeechModelLoaded = true };
        Check(PolishWarmStart.Starts(allGuards), "a hold-to-talk dictation past the tap limit with the speech model loaded starts the polish server on the GPU");

        Check(!PolishWarmStart.Unloads(KeepPolishWarm.FiveMinutes, TimeSpan.FromSeconds(299)) && PolishWarmStart.Unloads(KeepPolishWarm.FiveMinutes, TimeSpan.FromMinutes(5)),
            "kept warm for 5 minutes, the default, an idle polish server is unloaded after five minutes, as before the setting");
        Check(!PolishWarmStart.Unloads(KeepPolishWarm.ThirtyMinutes, TimeSpan.FromMinutes(5)) && !PolishWarmStart.Unloads(KeepPolishWarm.ThirtyMinutes, TimeSpan.FromSeconds(1799))
            && PolishWarmStart.Unloads(KeepPolishWarm.ThirtyMinutes, TimeSpan.FromMinutes(30)), "kept warm for 30 minutes, it is unloaded after thirty idle minutes");
        Check(!PolishWarmStart.Unloads(KeepPolishWarm.UntilQuit, TimeSpan.FromMinutes(30)) && !PolishWarmStart.Unloads(KeepPolishWarm.UntilQuit, TimeSpan.FromDays(30)),
            "kept warm until Quit, an idle polish server is never unloaded for being idle");
    }

    public static async Task VerifyDictationPipeline()
    {
        // The dictation pipeline per output style, with nothing installed and no network.
        var pipelineVariable = "PRIVATE_FLOW_TEST_KEY_" + Guid.NewGuid().ToString("N");
        var pipelineRoot = Path.Combine(Path.GetTempPath(), "PrivateFlow-pipeline-" + Guid.NewGuid().ToString("N"));
        PrivateFlow.Windows.Settings Styled(OutputStyle style, Action<PrivateFlow.Windows.Settings>? change = null)
        {
            var styled = new PrivateFlow.Windows.Settings { OutputStyle = style, RewriteEndpoint = "https://example.invalid/v1", RewriteKeyVariable = pipelineVariable,
                LocalRewriteEnginePath = Path.Combine(pipelineRoot, "llama-server.exe"), LocalRewriteModelPath = Path.Combine(pipelineRoot, "model.gguf") };
            change?.Invoke(styled); return styled;
        }
        const string corrected = "Um, meet at 3 pm, no wait, 4 pm.";
        var exact = await PrivateFlow.Windows.DictationPipeline.ProcessAsync(corrected, Styled(OutputStyle.Exact), CancellationToken.None);
        Check(exact.Final == corrected && exact.Notice is null && exact.Original == corrected, "Exact pastes the spoken words, fillers and corrections included");
        var clean = await PrivateFlow.Windows.DictationPipeline.ProcessAsync(corrected, Styled(OutputStyle.Clean), CancellationToken.None);
        Same(clean.Final, "Meet at 4 pm.", "Clean removes fillers and applies the spoken correction");
        var noKey = await PrivateFlow.Windows.DictationPipeline.ProcessAsync(corrected, Styled(OutputStyle.Concise), CancellationToken.None);
        Check(noKey.Final == clean.Final && noKey.Notice == "Used Clean: API key variable is not set.", "Concise without a key pastes Clean and says why");
        var noEndpoint = await PrivateFlow.Windows.DictationPipeline.ProcessAsync(corrected, Styled(OutputStyle.Concise, settings => settings.RewriteEndpoint = ""), CancellationToken.None);
        Check(noEndpoint.Final == clean.Final && noEndpoint.Notice!.StartsWith("Used Clean: No API base URL configured."), "Concise without an endpoint uses Clean and explains why without making a request");
        var notInstalled = await PrivateFlow.Windows.DictationPipeline.ProcessAsync(corrected, Styled(OutputStyle.LocalPolish), CancellationToken.None);
        Check(notInstalled.Final == clean.Final && notInstalled.Notice == "Used Clean: " + PrivateFlow.Windows.LocalRewriter.PolishMissing, "Local polish that is not installed pastes Clean and says why");
        Check(PrivateFlow.Windows.DictationPipeline.PolishNotSetUp(notInstalled.Notice) && !PrivateFlow.Windows.DictationPipeline.PolishNotSetUp(noKey.Notice)
            && !PrivateFlow.Windows.DictationPipeline.PolishNotSetUp("Used Clean: rewriting unavailable.") && !PrivateFlow.Windows.DictationPipeline.PolishNotSetUp(null),
            "the Used Clean card offers the Local polish setup only when its model is missing");
        var literalClean = await PrivateFlow.Windows.DictationPipeline.ProcessAsync(corrected, Styled(OutputStyle.Clean, styled => styled.LiteralMode = true), CancellationToken.None);
        var literalConcise = await PrivateFlow.Windows.DictationPipeline.ProcessAsync(corrected, Styled(OutputStyle.Concise, styled => styled.LiteralMode = true), CancellationToken.None);
        var literalPolish = await PrivateFlow.Windows.DictationPipeline.ProcessAsync(corrected, Styled(OutputStyle.LocalPolish, styled => styled.LiteralMode = true), CancellationToken.None);
        Check(literalClean.Final.Contains("no wait") && literalConcise.Final == literalClean.Final && literalConcise.Notice is null
            && literalPolish.Final == literalClean.Final && literalPolish.Notice is null, "Literal mode keeps the spoken correction and skips the Concise and Local polish rewrite");
        var longText = string.Concat(Enumerable.Repeat("We ship on Friday. ", 700));
        Environment.SetEnvironmentVariable(pipelineVariable, "synthetic-key");
        try
        {
            var tooLong = await PrivateFlow.Windows.DictationPipeline.ProcessAsync(longText, Styled(OutputStyle.Concise, styled => styled.RewriteEndpoint = "https://example.invalid/v1"), CancellationToken.None);
            Check(tooLong.Notice == "Used Clean: Long transcript uses Clean; select smaller sections for rewriting." && tooLong.Final == longText.Trim(), "a transcript over 12,000 characters is never sent for rewriting");
        }
        finally { Environment.SetEnvironmentVariable(pipelineVariable, null); }
        var signature = new[] { new PhraseRule { Original = "my signature", Replacement = "Alex\nTest Engineer" } };
        var expanded = await PrivateFlow.Windows.DictationPipeline.ProcessAsync("Please add my signature.", Styled(OutputStyle.Clean, styled => styled.Snippets = [.. signature]), CancellationToken.None);
        Same(expanded.Final, "Please add Alex\nTest Engineer.", "Clean expands a snippet with its stored line breaks");
        var exactSnippet = await PrivateFlow.Windows.DictationPipeline.ProcessAsync("Please add my signature.", Styled(OutputStyle.Exact, styled => styled.Snippets = [.. signature]), CancellationToken.None);
        Same(exactSnippet.Final, "Please add my signature.", "Exact leaves snippet phrases as spoken");
        var mail = await PrivateFlow.Windows.DictationPipeline.ProcessAsync("Hi Anna, uh, thanks for the update. Best regards, Alex.", Styled(OutputStyle.Clean, styled => styled.SpokenFormatting = true), CancellationToken.None);
        Same(mail.Final, "Hi Anna,\n\nThanks for the update.\n\nBest regards,\nAlex", "spoken formatting lays out an email after Clean");
        var literal = await PrivateFlow.Windows.DictationPipeline.ProcessAsync(corrected, Styled(OutputStyle.Clean, styled => { styled.LiteralMode = true; styled.SpokenFormatting = true; }), CancellationToken.None);
        Same(literal.Final, "Meet at 3 pm, no wait, 4 pm.", "literal mode keeps the spoken correction and skips formatting while Clean still drops fillers");
        var spanishSnippet = new[] { new PhraseRule { Original = "mi firma", Replacement = "Saludos, Alex", Language = "es" } };
        Same((await PrivateFlow.Windows.DictationPipeline.ProcessAsync("Añade mi firma.", Styled(OutputStyle.Clean, styled => { styled.Language = "es"; styled.Snippets = [.. spanishSnippet]; }), CancellationToken.None)).Final,
            "Añade Saludos, Alex.", "a Spanish snippet applies to Spanish dictation");
        Same((await PrivateFlow.Windows.DictationPipeline.ProcessAsync("Add mi firma.", Styled(OutputStyle.Clean, styled => { styled.Language = "en"; styled.Snippets = [.. spanishSnippet]; }), CancellationToken.None)).Final,
            "Add mi firma.", "a Spanish snippet stays out of English dictation");
        try { await PrivateFlow.Windows.DictationPipeline.ProcessAsync(corrected, Styled(OutputStyle.Clean), new CancellationToken(true)); Check(false, "a cancelled dictation pastes nothing"); }
        catch (OperationCanceledException) { Check(true, "a cancelled dictation pastes nothing"); }
    }

    public static async Task VerifyCodeCommands()
    {
        string Code(string spoken, bool formatting = false, string language = "en")
        {
            var prepared = new PreparedDictation(spoken, [], [], language, false, formatting, codeCommands: true);
            return prepared.WithCode(prepared.Text);
        }
        foreach (var (spoken, expected) in new[]
        {
            ("camel case motor speed", "motorSpeed"), ("Pascal case motor speed", "MotorSpeed"), ("snake case motor speed", "motor_speed"),
            ("kebab case motor speed", "motor-speed"), ("all caps motor speed", "MOTOR_SPEED"), ("screaming snake case motor speed", "MOTOR_SPEED"),
            ("camelCase motor speed", "motorSpeed"), ("Camel case Motor Speed.", "motorSpeed."), ("snake_case motor speed", "motor_speed"),
            ("kebab-case motor speed", "motor-speed"), ("ALL CAPS max speed", "MAX_SPEED"), ("camel case real-time clock", "realTimeClock"),
            ("snake case motorSpeed limit", "motor_speed_limit"),
        })
            Same(Code(spoken), expected, "a casing name turns the words after it into one identifier: " + spoken);
        foreach (var (spoken, expected) in new[]
        {
            ("Set camel case motor speed end case to 500.", "Set motorSpeed to 500."),
            ("Rename snake case motor speed, then save.", "Rename motor_speed, then save."),
            ("Return all caps max speed. Then build.", "Return MAX_SPEED. Then build."),
            ("snake case motor speed pascal case motor driver", "motor_speed MotorDriver"),
            ("camel case motor speed arrow camel case value", "motorSpeed->value"),
            ("Nimm camel case Motor Drehzahl Case Ende als Namen.", "Nimm motorDrehzahl als Namen."),
            ("camel case end case", "endCase"),
            ("camel case, motor speed", "camel case, motor speed"),
        })
            Same(Code(spoken), expected, "an identifier ends at end case, punctuation, a symbol or another casing name: " + spoken);
        Same(Code("camel case motor speed comma next", formatting: true), "motorSpeed, next", "with Spoken formatting on, its command ends an identifier");
        Same(Code("Camel Case Motor Drehzahl Komma fertig", formatting: true, language: "de"), "motorDrehzahl, fertig", "a German Spoken formatting command ends an identifier");
        Same(Code("camel case motor speed comma next"), "motorSpeedCommaNext", "without Spoken formatting, comma is a word of the identifier");
        foreach (var (spoken, expected) in new[]
        {
            ("camel case motor speed 2", "motorSpeed2"), ("snake case uart 2 baud rate", "uart_2_baud_rate"), ("all caps buffer 16 size", "BUFFER_16_SIZE"),
            ("camel case uart2 baud", "uart2Baud"), ("Pascal case sensor 3 reading", "Sensor3Reading"), ("kebab case h264 decoder", "h264-decoder"),
        })
            Same(Code(spoken), expected, "digits Whisper wrote stay digits inside an identifier: " + spoken);
        foreach (var (spoken, expected) in new[]
        {
            ("std double colon vector", "std::vector"), ("call open paren x close paren", "call(x)"), ("call open paren close paren;", "call();"),
            ("buffer open bracket 0 close bracket", "buffer[0]"), ("struct Motor open brace", "struct Motor {"), ("close brace", "}"),
            ("camel case max speed equals 500", "maxSpeed = 500"), ("uart2 arrow value", "uart2->value"), ("node arrow camel case next", "node->next"),
            ("underscore underscore init underscore underscore", "__init__"), ("camel case motor dot camel case speed", "motor.speed"),
            ("config.json dot backup", "config.json.backup"), ("x equals MAX_SPEED", "x = MAX_SPEED"),
        })
            Same(Code(spoken), expected, "a spoken symbol is written the way code is: " + spoken);
        foreach (var (spoken, expected) in new[]
        {
            ("std doppelter Doppelpunkt vector", "std::vector"), ("aufruf Klammer auf x Klammer zu", "aufruf(x)"), ("Puffer eckige Klammer auf 0 eckige Klammer zu", "Puffer[0]"),
            ("struct Motor geschweifte Klammer auf", "struct Motor {"), ("Motor Unterstrich Drehzahl", "Motor_Drehzahl"), ("x Gleichheitszeichen 5", "x = 5"),
            ("camel case Knoten Pfeil camel case nächster", "knoten->nächster"),
        })
            Same(Code(spoken, language: "de"), expected, "German spoken symbols: " + spoken);
        foreach (var prose in new[]
        {
            "Keep the arrow keys, the dot matrix display and the equals sign as they are.", "This equals that, and we underscore the point.",
            "Set the timeout to 500 ms and do not change the UART baud rate.", "The snake ate. Case closed.", "Open the bracket drawer and the brace.",
            "Der Pfeil zeigt nach oben, die Klammer hält und 5 V liegen an.", "The cost equals 5V, so the dot stays.",
        })
            Same(Code(prose), prose, "prose without commands stays as spoken in Technical mode: " + prose);
        Same(new PreparedDictation("camel case motor speed arrow value", [], [], "en", true, true, codeCommands: true).Text, "camel case motor speed arrow value",
            "Literal mode skips code commands");
        Same(new PreparedDictation("camel case motor speed", [], [], "en", false, false).Text, "camel case motor speed", "without Technical mode no code command applies");
        Same(Code("He said quote camel case motor speed end quote and camel case motor speed"), "He said \"camel case motor speed\" and motorSpeed",
            "a quotation stays as spoken");
        var signature = new[] { new PhraseRule { Original = "my snippet", Replacement = "camel case stays" } };
        var withSnippet = new PreparedDictation("Add my snippet and snake case motor speed", [], signature, "en", false, false, codeCommands: true);
        Same(withSnippet.Restore(withSnippet.WithCode(withSnippet.Text)), "Add camel case stays and motor_speed", "a snippet body stays as stored");
        Same(Code("spell M 2 end spelling camel case motor speed", formatting: true), "M2 motorSpeed", "spelling still joins characters beside code commands");
        Same(Code("Open C:/camel case/motor speed.txt now"), "Open C:/camel case/motor speed.txt now", "a path with spaces is no command");
        Same(Code("Open C:/Projects/some camel case motor speed/doc.txt and snake case motor speed"), "Open C:/Projects/some camel case motor speed/doc.txt and motor_speed",
            "the words of a path with spaces are no command");
        var trigger = new PreparedDictation("Say camel case ready now", [], [new PhraseRule { Original = "camel case ready", Replacement = "SNIPPET" }], "en", false, false, codeCommands: true);
        Same(trigger.Restore(trigger.WithCode(trigger.Text)), "Say SNIPPET now", "a snippet trigger comes before the code commands");
        foreach (var prose in new[]
        {
            "Use camel case for public methods.", "Typing in all caps is considered shouting.", "In Python we use snake case for functions and Pascal case for classes.",
            "Prefer kebab case in URLs.", "Is this camel case or snake case?", "Convert snake case to camel case.", "Camel case looks nicer than snake case.",
            "Use camel case everywhere.", "Is it Pascal case or camel case here?", "Benutze camel case für Methoden.",
            "Wir schreiben Klassen in Pascal case und Konstanten in all caps.",
        })
            Same(Code(prose), prose, "a casing name in prose about code style keeps the words after it: " + prose);
        foreach (var prose in new[]
        {
            "We discussed camel case yesterday.", "The team likes snake case names.", "Camel case beats snake case.", "He said camel case works.",
            "Wir mögen Pascal case sehr.",
        })
            Same(Code(prose), prose, "a casing name followed by a single word without a digit keeps its words: " + prose);
        foreach (var prose in new[]
        {
            "Snake case reads well.", "Kebab case looks odd.", "Kebab case breaks URLs.", "Camel case seems fine here.",
            "Camel case liest sich gut.", "Kebab case wirkt seltsam.", "Snake case funktioniert überall.",
        })
            Same(Code(prose), prose, "a casing name followed by a verb is the subject of a sentence and keeps its words: " + prose);
        Same(Code("snake case disk reads"), "disk_reads", "a verb later among the words stays a word of the identifier");
        foreach (var (spoken, expected) in new[]
        {
            ("camel case to string end case", "toString"), ("Use camel case motor speed end case here.", "Use motorSpeed here."),
            ("camel case reads count end case", "readsCount"),
            ("if camel case is enabled open paren close paren", "if isEnabled()"), ("Set camel case speed end case to 5.", "Set speed to 5."),
            ("Read camel case uart2.", "Read uart2."), ("Call camel case reset open paren close paren.", "Call reset()."),
        })
            Same(Code(spoken), expected, "end case, a digit or a code symbol makes an identifier of words that read as prose: " + spoken);
        foreach (var prose in new[] { "Use 5 ms equals the configured delay.", "A charge of 800 mAh equals three hours.", "In JavaScript arrow functions keep this.", "x equals y", "motorSpeed arrow value" })
            Same(Code(prose), prose, "units and other words of letters alone are no code, so a symbol word beside them stays a word: " + prose);

        var prepared = new PreparedDictation("Set camel case motor speed end case and kebab case motor speed.", [], [], "en", false, false, codeCommands: true);
        Check(prepared.PreservesCode("Set motorSpeed and motor-speed.") && !prepared.PreservesCode("Set motor speed and motor-speed.")
            && !prepared.PreservesCode("Set MotorSpeed and motor-speed.") && !prepared.PreservesCode("Set motorSpeedLimit and motor-speed."),
            "the rewrite guard requires every identifier letter for letter, as a whole word");
        var kebab = new PreparedDictation("Use kebab case motor speed end case.", [], [], "en", false, false, codeCommands: true);
        Check(kebab.PreservesCode("Use motor-speed.") && !kebab.PreservesCode("Use motor-speed-limit.") && !kebab.PreservesCode("Use e-motor-speed.")
            && !kebab.PreservesCode("Use motor-speed.limit."), "the rewrite guard requires the whole code token: a longer kebab-case identifier does not keep it");
        Check(new PreparedDictation("camel case max speed equals 5", [], [], "en", false, false, codeCommands: true).PreservesCode("maxSpeed=5"),
            "a symbol on its own needs no word boundary: a rewrite may close the spaces around it");
        foreach (var (name, adversarial) in new[] { ("identifier", "camel case " + string.Concat(Enumerable.Repeat("word ", 20000))),
            ("symbol chain", "x" + string.Concat(Enumerable.Repeat(" arrow camel case b", 5000))), ("casing names", string.Concat(Enumerable.Repeat("camel case ", 10000))) })
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Code(adversarial);
            Check(watch.ElapsedMilliseconds < SlowGuestBoundMs, $"code commands stay linear on a long {name} ({watch.ElapsedMilliseconds} ms)");
        }

        // The pipeline: Clean keeps the code as written, also at a sentence start, and the rewrite styles get the code and must keep it.
        var root = Path.Combine(Path.GetTempPath(), "PrivateFlow-code-commands-" + Guid.NewGuid().ToString("N"));
        var variable = "PRIVATE_FLOW_TEST_KEY_" + Guid.NewGuid().ToString("N");
        PrivateFlow.Windows.Settings Technical(OutputStyle style, string endpoint = "https://example.invalid/v1") => new()
        {
            OutputStyle = style, TechnicalMode = true, RewriteEndpoint = endpoint, RewriteKeyVariable = variable,
            LocalRewriteEnginePath = Path.Combine(root, "llama-server.exe"), LocalRewriteModelPath = Path.Combine(root, "model.gguf")
        };
        const string dictated = "Um, kebab case motor speed end case is set. Set camel case motor speed end case to 500.";
        var clean = await PrivateFlow.Windows.DictationPipeline.ProcessAsync(dictated, Technical(OutputStyle.Clean), CancellationToken.None);
        Same(clean.Final, "motor-speed is set. Set motorSpeed to 500.", "Clean drops fillers but neither capitalizes nor splits the code");
        foreach (var (transcript, expected) in new[]
        {
            ("Set camel case motor speed end case to 500 and call snake case reset driver open paren close paren.", "Set motorSpeed to 500 and call reset_driver()."),
            ("Setz Camel Case Motor Drehzahl Case Ende auf 500.", "Setz motorDrehzahl auf 500."),
        })
            Same((await PrivateFlow.Windows.DictationPipeline.ProcessAsync(transcript, Technical(OutputStyle.Clean), CancellationToken.None)).Final, expected,
                "the dictation evaluation's code cases, as Whisper writes them, give their edited text: " + transcript);
        var mail = Technical(OutputStyle.Clean);
        mail.SpokenFormatting = true;
        Same((await PrivateFlow.Windows.DictationPipeline.ProcessAsync("Hi Anna, kebab case motor speed end case is set. Best regards, Alex.", mail, CancellationToken.None)).Final,
            "Hi Anna,\n\nmotor-speed is set.\n\nBest regards,\nAlex", "a greeting followed by code keeps its email layout, and the code its case");
        Same(SpokenFormatting.Email("Hi Anna, motor-speed is set.", "Hi Anna, [[Cabc]] is set."), "Hi Anna,\n\nmotor-speed is set.",
            "after a rewrite, code at the start of the email body keeps its case");
        var exact = await PrivateFlow.Windows.DictationPipeline.ProcessAsync(dictated, Technical(OutputStyle.Exact), CancellationToken.None);
        Same(exact.Final, dictated, "Exact skips code commands");
        var literalSettings = Technical(OutputStyle.Clean);
        literalSettings.LiteralMode = true;
        var literal = await PrivateFlow.Windows.DictationPipeline.ProcessAsync(dictated, literalSettings, CancellationToken.None);
        Check(literal.Final.Contains("camel case motor speed end case"), "Literal mode with Technical mode keeps the commands as spoken");
        var withoutTechnical = await PrivateFlow.Windows.DictationPipeline.ProcessAsync("Set camel case motor speed to 500.", new PrivateFlow.Windows.Settings { OutputStyle = OutputStyle.Clean }, CancellationToken.None);
        Same(withoutTechnical.Final, "Set camel case motor speed to 500.", "without Technical mode the pipeline leaves the words");

        async Task<(PrivateFlow.Windows.DictationResult Result, string Sent)> Concise(Func<string, string> answer)
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); listener.Start();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var sent = "";
            var server = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync(timeout.Token); using var stream = client.GetStream();
                var header = new List<byte>(); var one = new byte[1];
                while (!(header.Count > 3 && header.TakeLast(4).SequenceEqual(new byte[] { 13, 10, 13, 10 }))) { await stream.ReadExactlyAsync(one, timeout.Token); header.Add(one[0]); }
                var head = System.Text.Encoding.ASCII.GetString([.. header]);
                var body = new MemoryStream();
                if (System.Text.RegularExpressions.Regex.Match(head, @"Content-Length: (\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase) is { Success: true } length)
                { var bytes = new byte[int.Parse(length.Groups[1].Value)]; await stream.ReadExactlyAsync(bytes, timeout.Token); body.Write(bytes); }
                else
                    while (true)
                    {
                        var line = new List<byte>();
                        do { await stream.ReadExactlyAsync(one, timeout.Token); line.Add(one[0]); } while (one[0] != 10);
                        var size = Convert.ToInt32(System.Text.Encoding.ASCII.GetString([.. line]).Trim(), 16);
                        var chunk = new byte[size + 2]; await stream.ReadExactlyAsync(chunk, timeout.Token); body.Write(chunk, 0, size);
                        if (size == 0) break;
                    }
                using var request = System.Text.Json.JsonDocument.Parse(body.ToArray());
                sent = ConcisePrompt.Unwrap(request.RootElement.GetProperty("messages")[1].GetProperty("content").GetString() ?? "");
                var reply = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { choices = new[] { new { finish_reason = "stop", message = new { content = answer(sent) } } } });
                await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {reply.Length}\r\nConnection: close\r\n\r\n"), timeout.Token);
                await stream.WriteAsync(reply, timeout.Token);
            });
            Environment.SetEnvironmentVariable(variable, "synthetic-key");
            try
            {
                var result = await PrivateFlow.Windows.DictationPipeline.ProcessAsync(dictated,
                    Technical(OutputStyle.Concise, $"http://127.0.0.1:{((System.Net.IPEndPoint)listener.LocalEndpoint).Port}/v1"), timeout.Token);
                await server;
                return (result, sent);
            }
            finally { listener.Stop(); Environment.SetEnvironmentVariable(variable, null); }
        }
        var kept = await Concise(text => text);
        Check(kept.Sent.Contains("motor-speed") && kept.Sent.Contains("motorSpeed") && !kept.Sent.Contains("case", StringComparison.OrdinalIgnoreCase) && !kept.Sent.Contains("[[C"),
            $"the rewrite style receives the written code, not the commands or tokens (sent \"{kept.Sent}\")");
        Check(kept.Result.Notice is null && kept.Result.Final == clean.Final, $"a rewrite that keeps the code is used (got \"{kept.Result.Final}\", notice {kept.Result.Notice ?? "none"})");
        var split = await Concise(text => text.Replace("motor-speed", "Motor speed", StringComparison.Ordinal));
        Check(split.Result.Notice == "Used Clean: Rewrite changed dictated code." && split.Result.Final == clean.Final,
            $"a rewrite that changes an identifier falls back to Clean with the code as written (got \"{split.Result.Final}\", notice {split.Result.Notice ?? "none"})");
        var polish = await PrivateFlow.Windows.DictationPipeline.ProcessAsync(dictated, Technical(OutputStyle.LocalPolish), CancellationToken.None);
        Check(polish.Final == clean.Final && polish.Notice == "Used Clean: " + PrivateFlow.Windows.LocalRewriter.PolishMissing, "Local polish without its model pastes the Clean code");
    }
}
