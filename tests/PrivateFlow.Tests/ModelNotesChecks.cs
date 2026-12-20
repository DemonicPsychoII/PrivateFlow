using PrivateFlow.Core;
using static Fixtures;
using static Harness;

static class ModelNotesChecks
{
    public static async Task VerifyModelNotes()
    {
        // Model-written meeting notes: only points citing rows of the transcript survive, and every failure shows the extractive notes with its reason.
        {
            var planning = new MeetingDocument { Title = "Planning", Languages = "en,es", Vocabulary = "Lumen",
                Segments = [new() { Start = 3725, Speaker = "Ben", Text = "I will send the report by 12:30." }, new() { Start = 5.4, Speaker = "Ana", Text = "We decided to ship Lumen on Friday." },
                    new() { Start = 5.9, Speaker = "Remote speaker", Text = "Agreed." }, new() { Start = 65, Speaker = "Carla", Text = "¿Quién revisa el presupuesto?" }] };
            var request = ModelNotes.Request(planning);
            Check(request.Contains("[00:05#1] Ana:") && request.Contains("[00:05#2] Remote speaker:") && request.IndexOf("[01:05] Carla:") < request.IndexOf("[62:05] Ben:")
                && request.Contains("Languages spoken: English, Spanish") && request.Contains("Vocabulary: Lumen"), "the notes request contains every row in order with its timestamp, the languages and the vocabulary");
            string Citation(int index) => new EvidenceHit(planning.Id, planning.Title, planning.Segments[index], 0).Citation;
            var written = ModelNotes.Read("""
                Here are the notes:
                ```json
                {"summary": ["The team planned the Lumen release.", " ", "Ben reports at 12:30."],
                 "decisions": [{"text": "Ship Lumen on Friday.", "citations": ["[00:05#1]"]}, {"text": "Hire two people.", "citations": ["09:99"]}, {"text": "Invented.", "citations": ["10:00"]}],
                 "actionItems": [{"text": "Send the report.", "owner": "Ben", "due": "12:30", "citations": ["62:05"]}, {"text": "No source.", "citations": []}, null],
                 "openQuestions": [{"text": "Who reviews the budget?", "citations": ["1:05", "10:00"]}],
                 "timesMentioned": [{"time": "12:30", "text": "Report due.", "citations": ["62:05"]}]}
                ```
                """, planning, "test-model");
            Check(written.Dropped == 5 && written.Text.StartsWith("Written by the model test-model from the transcript. Check every point against the transcript before relying on it.\n5 points without a matching transcript row were left out.\n\nSummary\nThe team planned the Lumen release. Ben reports at 12:30.\n\n")
                && !new[] { "Hire two people", "Invented", "No source", "Who reviews" }.Any(written.Text.Contains), "points citing no row, an invented or malformed timestamp are dropped and counted");
            const string repeated = """{"summary":["Summary"],"decisions":[],"openQuestions":[],"timesMentioned":[],"actionItems":[{"text":"Send the report","citations":["62:05"]}]}""";
            var deduplicated = ModelNotes.Combine([(repeated, null), (repeated, null)], planning, "test-model", NotesTemplates.Of(planning));
            Check(deduplicated.Actions?.Length == 1, "identical model actions citing the same evidence appear once");
            var fullWidthCitation = ModelNotes.Read("""{"summary": [], "decisions": [{"text": "Ship Lumen on Friday.", "citations": ["[00:05#1]"]}, {"text": "Hire two people.", "citations": ["[０:05]"]}], "actionItems": [], "openQuestions": [], "timesMentioned": []}""", planning, "test-model");
            Check(fullWidthCitation.Dropped == 1 && fullWidthCitation.Text.Contains("- Ship Lumen on Friday.") && !fullWidthCitation.Text.Contains("Hire two people"),
                "a timestamp in full-width digits cites no row: its point is dropped and counted, and the other points are read");
            Check(written.Text.Contains($"Decisions\n- Ship Lumen on Friday. {Citation(1)}\n\n") && written.Text.Contains($"Action items — check owner and due date against the cited rows\n- Send the report. · Owner: Ben · Due: 12:30 {Citation(0)}\n\n")
                && written.Text.Contains("Open questions\nNone identified.\n\n") && written.Text.EndsWith($"Times mentioned\n- 12:30 · Report due. {Citation(0)}"), "kept points carry the app's citation of every row at their timestamp");
            void Unusable(string answer, string reason, string description)
            { try { ModelNotes.Read(answer, planning, "test-model"); Check(false, description); } catch (InvalidOperationException ex) { Same(ex.Message, reason, description); } }
            Unusable("I cannot help with that.", "The model's answer was not JSON.", "an answer without JSON is rejected");
            Unusable("{\"summary\": \"one string\"}", "The model's answer was not the requested JSON.", "JSON in another shape is rejected");
            Unusable("{\"summary\": [\"Made up.\"], \"decisions\": [{\"text\": \"Made up.\", \"citations\": [\"99:00\"]}], \"actionItems\": [], \"openQuestions\": [], \"timesMentioned\": []}", "None of the model's points cited a row of the transcript (1 dropped).", "an answer whose every point is unsupported is rejected");
            Unusable("{}", "The model's answer left out sections of the notes.", "an empty answer is rejected");
            Unusable("{\"summary\": [\"I cannot produce the requested notes.\"]}", "The model's answer left out sections of the notes.", "an answer with only a summary is rejected instead of passing as notes");
            var nothingAtAll = ModelNotes.Read("{\"summary\": [], \"decisions\": [], \"actionItems\": [], \"openQuestions\": [], \"timesMentioned\": []}", planning, "test-model");
            var summaryOnly = ModelNotes.Read("{\"summary\": [\"Sounds plausible.\"], \"decisions\": [], \"actionItems\": [], \"openQuestions\": [], \"timesMentioned\": []}", planning, "test-model");
            Check(nothingAtAll == new WrittenNotes("", 0, 0, true) && summaryOnly == new WrittenNotes("", 0, 0, true),
                "an answer that lists no point and drops none found nothing to note: a result, not a failure, and its unchecked summary alone is not kept as notes");
            Same(ModelNotes.Fallback(planning, "API timed out."), "Model-written notes unavailable: API timed out. Showing the extractive notes.\n\n" + MeetingArchive.Notes(planning), "the fallback is the extractive notes headed by the reason");
            var unsetKey = new PrivateFlow.Windows.Settings { MeetingNotesStyle = MeetingNotesStyle.Api, RewriteEndpoint = "https://example.invalid/v1", RewriteKeyVariable = "PRIVATE_FLOW_TEST_KEY_" + Guid.NewGuid().ToString("N") };
            var withoutKey = await PrivateFlow.Windows.MeetingNotesWriter.WriteAsync(planning, unsetKey, CancellationToken.None);
            Check(!withoutKey.Written && withoutKey.FallbackReason == "API key variable is not set." && withoutKey.Text == ModelNotes.Fallback(planning, "API key variable is not set."), "without a key the notes writer returns the extractive notes and the reason instead of throwing");
            unsetKey.RewriteEndpoint = "";
            var withoutEndpoint = await PrivateFlow.Windows.MeetingNotesWriter.WriteAsync(planning, unsetKey, CancellationToken.None);
            Check(!withoutEndpoint.Written && withoutEndpoint.FallbackReason!.StartsWith("No API base URL configured.") && withoutEndpoint.Text == ModelNotes.Fallback(planning, withoutEndpoint.FallbackReason), "without an endpoint API notes use the extractive fallback and explain why without making a request");
            var overlap = ModelNotes.Read("""
                {"summary": [], "decisions": [], "openQuestions": [], "timesMentioned": [], "actionItems": [
                {"text":"Check this · Due: Friday","due":"Friday","citations":["00:05#2"]},
                {"text":"Ambiguous","citations":["00:05"]}]}
                """, planning, "test-model");
            planning.WrittenNotes = new() { Text = overlap.Text, Actions = overlap.Actions };
            Check(overlap.Dropped == 1 && overlap.DueDatesLeftOut == 1 && ActionItems.Of(planning) is [{ Due: null, Rows: [var only] }]
                && only == planning.Segments[2].Id && !MeetingCalendar.Write(planning, DateTimeOffset.UtcNow)!.Contains("\nDUE"),
                "overlapping speakers need distinct citations and literal deadline labels never create calendar deadlines");
            planning.WrittenNotes = null;
            var longMeeting = new MeetingDocument { Segments = [new() { Start = 1, End = 2, Text = new string('a', 60_000) },
                new() { Start = 3, End = 4, Text = new string('b', 60_000) }] };
            var calls = 0;
            Task<string> AnswerPart(string system, string request, CancellationToken cancellation)
            {
                calls++;
                var time = request.Contains("[00:01]") ? "00:01" : "00:03";
                return Task.FromResult($$"""{"summary":["Summary"],"decisions":[],"openQuestions":[],"timesMentioned":[],"actionItems":[{"text":"Task {{time}}","citations":["{{time}}"]}]}""");
            }
            var limit = ModelNotes.Transcript(longMeeting).Length;
            Check(ModelNotes.Parts(longMeeting, limit).Count == 1 && ModelNotes.Parts(longMeeting, limit + 1).Count == 1
                && ModelNotes.Parts(longMeeting, limit - 1).Count == 2, "one request at or below the exact limit, two immediately above it");
            var refused = await PrivateFlow.Windows.MeetingNotesWriter.WriteAsync(longMeeting, unsetKey, CancellationToken.None, AnswerPart);
            Check(!refused.Written && calls == 0, "no part of a long API meeting is sent before confirming the request count");
            var combined = await PrivateFlow.Windows.MeetingNotesWriter.WriteAsync(longMeeting, unsetKey, CancellationToken.None, AnswerPart, 2);
            Check(combined.Written && calls == 2 && combined.Actions?.Length == 2 && longMeeting.Segments.All(row => combined.Text.Contains(row.Id)),
                "confirmed parts include both ends with original evidence");
            var tooLong = await PrivateFlow.Windows.MeetingNotesWriter.WriteAsync(new MeetingDocument { Segments = [new() { Text = new string('a', ModelNotes.MaximumTranscriptCharacters) }] }, unsetKey, CancellationToken.None);
            Check(!tooLong.Written && tooLong.FallbackReason!.StartsWith("The transcript is too long for one request") && tooLong.Text.Contains(ExtractiveNotes.Header), "a transcript too long for one request falls back before anything is sent");
            var empty = await PrivateFlow.Windows.MeetingNotesWriter.WriteAsync(new MeetingDocument(), unsetKey, CancellationToken.None);
            Check(!empty.Written && empty.FallbackReason == "The meeting has no transcript yet.", "a meeting without transcript falls back before anything is sent");
            Check(withoutKey.Notice == MeetingArchive.ExtractiveNoticeText && tooLong.Notice == MeetingArchive.ExtractiveNoticeText && empty.Notice is null, "a fallback to the extractive notes carries the notice unless there is no transcript");
            var extractive = await PrivateFlow.Windows.MeetingNotesWriter.WriteAsync(planning, new PrivateFlow.Windows.Settings(), CancellationToken.None);
            Check(extractive == new PrivateFlow.Windows.MeetingNotesResult(MeetingArchive.Notes(planning), false, 0, null, MeetingArchive.ExtractiveNoticeText)
                && (await PrivateFlow.Windows.MeetingNotesWriter.WriteAsync(new MeetingDocument(), new PrivateFlow.Windows.Settings(), CancellationToken.None)).Notice is null,
                "the default style shows the extractive notes with the notice, without a fallback reason, and no notice before there is a transcript");
            var missingFolder = Path.Combine(Path.GetTempPath(), "PrivateFlow-missing-" + Guid.NewGuid().ToString("N"));
            var localNotInstalled = new PrivateFlow.Windows.Settings { MeetingNotesStyle = MeetingNotesStyle.LocalModel, MeetingNotesEnginePath = Path.Combine(missingFolder, "llama-server.exe"), MeetingNotesModelPath = Path.Combine(missingFolder, "model.gguf") };
            var localMissing = await PrivateFlow.Windows.MeetingNotesWriter.WriteAsync(planning, localNotInstalled, CancellationToken.None);
            Check(!localMissing.Written && localMissing.FallbackReason == "The meeting notes model is not installed." && localMissing.Text == ModelNotes.Fallback(planning, localMissing.FallbackReason) && localMissing.Notice == MeetingArchive.ExtractiveNoticeText,
                "the local style without the notes model shows the extractive notes with the reason and the notice");
            Check(!PrivateFlow.Windows.MeetingNotesModel.IsInstalled(localNotInstalled), "the interface sees that no notes model is installed");
            Check(ModelNotes.UnsuitableLocalModel(new PrivateFlow.Windows.Settings().MeetingNotesModelPath, ModelCatalogue.Model(ModelCatalogue.NotesModel).Bytes) is null
                && PrivateFlow.Windows.MeetingNotesModel.DownloadBytes > ModelCatalogue.Model(ModelCatalogue.NotesModel).Bytes
                && ModelNotes.MaximumLocalTranscriptCharacters(new PrivateFlow.Windows.Settings().MeetingNotesContextTokens) >= 80_000,
                "the pinned notes model is not refused, its download includes the runtime, and its default context holds a meeting of more than an hour");
            var stockLocal = await PrivateFlow.Windows.MeetingNotesWriter.WriteAsync(planning, new PrivateFlow.Windows.Settings { MeetingNotesStyle = MeetingNotesStyle.LocalModel,
                MeetingNotesEnginePath = Path.Combine(missingFolder, "llama-server.exe"), MeetingNotesModelPath = Path.Combine(missingFolder, "Qwen3-4B-Q4_K_M.gguf") }, CancellationToken.None);
            Check(!stockLocal.Written && stockLocal.FallbackReason == ModelNotes.UnsuitableLocalModel("Qwen3-4B-Q4_K_M.gguf", null) && stockLocal.FallbackReason!.StartsWith("The Local polish model (Qwen3-4B) is not used for meeting notes")
                && stockLocal.Text.StartsWith("Model-written notes unavailable: The Local polish model") && ModelNotes.UnsuitableLocalModel(Path.Combine(missingFolder, "Qwen3-14B-Q4_K_M.gguf"), null) is null,
                "the model Local polish installs is refused for notes with the reason shown; another local model is tried");
            var renamedStock = Path.Combine(Path.GetTempPath(), "PrivateFlow-renamed-" + Guid.NewGuid().ToString("N") + ".gguf");
            using (var sparse = File.Create(renamedStock)) sparse.SetLength(ModelNotes.LocalPolishModelBytes);
            try
            {
                var renamed = await PrivateFlow.Windows.MeetingNotesWriter.WriteAsync(planning, new PrivateFlow.Windows.Settings { MeetingNotesStyle = MeetingNotesStyle.LocalModel,
                    MeetingNotesEnginePath = Path.Combine(missingFolder, "llama-server.exe"), MeetingNotesModelPath = renamedStock }, CancellationToken.None);
                Check(!renamed.Written && renamed.FallbackReason == ModelNotes.UnsuitableLocalModel("", ModelNotes.LocalPolishModelBytes) && ModelNotes.UnsuitableLocalModel(renamedStock, ModelNotes.LocalPolishModelBytes + 1) is null,
                    "a renamed copy of the Local polish model is refused by the size of the pinned download");
            }
            finally { File.Delete(renamedStock); }
            using (var schema = System.Text.Json.JsonDocument.Parse(ModelNotes.AnswerSchema))
                Check(schema.RootElement.GetProperty("required").EnumerateArray().Select(name => name.GetString()).SequenceEqual(["summary", "decisions", "actionItems", "openQuestions", "timesMentioned"])
                    && System.Text.RegularExpressions.Regex.IsMatch("62:05", schema.RootElement.GetProperty("$defs").GetProperty("citations").GetProperty("items").GetProperty("pattern").GetString()!)
                    && !System.Text.RegularExpressions.Regex.IsMatch("Ben: 'I will send it.'", schema.RootElement.GetProperty("$defs").GetProperty("citations").GetProperty("items").GetProperty("pattern").GetString()!),
                    "the local answer schema requires every section the notes read and allows only timestamps as citations");
            var localLimit = ModelNotes.MaximumLocalTranscriptCharacters(localNotInstalled.MeetingNotesContextTokens);
            var localTooLong = await PrivateFlow.Windows.MeetingNotesWriter.WriteAsync(new MeetingDocument { Segments = [new() { Text = new string('a', localLimit) }] }, localNotInstalled, CancellationToken.None);
            var localFits = await PrivateFlow.Windows.MeetingNotesWriter.WriteAsync(new MeetingDocument { Segments = [new() { Text = new string('a', localLimit - 40) }] }, localNotInstalled, CancellationToken.None);
            Check(localTooLong.FallbackReason!.StartsWith("The transcript is too long for the local model") && localFits.FallbackReason == "The meeting notes model is not installed.",
                "a transcript beyond the notes model's context falls back before the model starts; one that fits goes on to the model");
            Check(ModelNotes.MaximumLocalTranscriptCharacters(8192) == (8192 - ModelNotes.MaximumLocalAnswerTokens - 1024) * 3 && ModelNotes.MaximumLocalTranscriptCharacters(65536) > ModelNotes.MaximumLocalTranscriptCharacters(32768)
                && ModelNotes.MaximumLocalTranscriptCharacters(0) == 0, "the local transcript limit follows the context, leaving the answer and the prompt their tokens at 3 characters per token");
            Check(new[] { "10:30", "4 pm", "9 a.m.", "16 Uhr", "12.30 Uhr", "noon", "Friday", "el viernes", "Thursday, March 12", "12 de marzo", "3. Mai", "March 3rd", "2026-03-12", "12/03/2026", "Mittwoch um 9:00" }.All(ModelNotes.IsClockTimeOrDate)
                && !new[] { "2.5", "version 3.10", "1.2.3", "this week", "a week before release", "next month", "March", "Q3", "2027", "3 minutes", "3 amounts", "", null }.Any(ModelNotes.IsClockTimeOrDate),
                "only clock times, weekdays, dates with their day and numeric dates count as times; version numbers, durations and vague spans do not");
            var vagueTimes = ModelNotes.Read("""
                {"summary": ["Planning."], "decisions": [], "actionItems": [], "openQuestions": [], "timesMentioned": [{"time": "12:30", "text": "Report due.", "citations": ["62:05"]}, {"time": "2.5", "text": "Version.", "citations": ["00:05#1"]},
                 {"time": "this week", "text": "Soon.", "citations": ["00:05#1"]}, {"time": "Friday", "text": "Lumen ships.", "citations": ["00:05#1"]}, {"text": "No time.", "citations": ["00:05#1"]}]}
                """, planning, "test-model");
            Check(vagueTimes.NotTimes == 3 && vagueTimes.Dropped == 0 && vagueTimes.Text.Contains("\n3 mentioned times were left out because they were not a clock time, date or weekday.\n")
                && vagueTimes.Text.EndsWith($"Times mentioned\n- 12:30 · Report due. {Citation(0)}\n- Friday · Lumen ships. {Citation(1)}"), "times that are no clock time or date are left out and counted apart from uncited points");
            Check(ModelNotes.System.Contains("Never list version numbers, durations, amounts or vague spans"), "the prompt asks for clock times and dates only");
            var mostlySpanish = new MeetingDocument { Languages = "es,en", Segments = [new() { Text = "Vale, lanzamos la campaña el 3 de diciembre y no a finales de noviembre." },
                new() { Start = 5, Text = "Okay, that works for me." }, new() { Start = 9, Text = "Entonces el evento es online, no en Valencia." }] };
            var spanishRequest = ModelNotes.Request(mostlySpanish);
            Check(ModelNotes.MainLanguage(mostlySpanish) == "es" && spanishRequest.Contains("Notes language: Spanish" + Environment.NewLine) &&spanishRequest.EndsWith("</transcript>"),
                "the notes language is the one most of the transcript is spoken in, named once before the transcript");
            Check(ModelNotes.MainLanguage(new MeetingDocument { Languages = "de", Segments = [new() { Text = "The plan is fine." }] }) == "de"
                && ModelNotes.MainLanguage(new MeetingDocument { Languages = "en,de", Segments = [new() { Text = "Wir bleiben bei dem Stecker, das ist entschieden." }] }) == "de",
                "a meeting held in one chosen language gets notes in that language; among several the transcript decides");
        }
    }

    public static void VerifyDueDates()
    {
        // A model's due date stays only where the rows its action cites name that day or time, resolved against the day of the meeting.
        {
            var thursday = new DateOnly(2026, 11, 19); var friday = thursday.AddDays(1);
            bool Supports(string due, string row, DateOnly? day = null) => DueDates.Supported(due, [row], day ?? thursday);
            Check(Supports("Friday", "I'll send the report by Friday.") && Supports("Friday", "Schickst du mir die Liste bis Freitag?") && Supports("Friday", "Confirmo la reserva antes del viernes.")
                && Supports("by Friday", "Am Freitagabend ist alles fertig.") && !Supports("Monday", "I'll book the room on Friday.") && !Supports("Montag", "Lo entrego el viernes."),
                "a weekday in a cited row supports the same weekday in any of the three languages; another weekday does not");
            Check(Supports("tomorrow", "Ich mache das morgen.") && Supports("Friday", "Ich mache das morgen.") && Supports("Friday", "Mañana lo tienes.")
                && Supports("Saturday", "Pasado mañana la tienes.") && Supports("the day after tomorrow", "Übermorgen schicke ich sie.") && !Supports("Saturday", "I'll do it tomorrow.")
                && !Supports("Friday", "I'll do it today.") && Supports("today", "Heute noch.", friday),
                "a relative day resolves against the meeting's day: on a Thursday \"morgen\" and \"mañana\" are Friday, \"pasado mañana\" is Saturday");
            Check(Supports("Friday", "Please send it today.", friday) && Supports("today", "I'll send it Friday.", friday) && Supports("Friday, November 27", "I'll send it Friday.", friday)
                && !Supports("next Friday", "Please send it today.", friday) && !Supports("Thursday", "Please send it today.", friday),
                "on a Friday, \"Friday\" may be that day or the next one, and \"next Friday\" is not that day");
            Check(!Supports("tomorrow", "Ich schicke es am Morgen.") && !Supports("tomorrow", "Heute Morgen kam die Liste.") && !Supports("Friday", "Jeden Morgen um neun.")
                && Supports("tomorrow", "Morgen schicke ich es.") && Supports("Friday", "Ich schicke es morgen früh."),
                "the German \"Morgen\" of \"am Morgen\", \"heute Morgen\" and \"jeden Morgen\" is the morning, not tomorrow");
            Check(Supports("next week", "La semana que viene lo reviso.") && Supports("end of the week", "Bis Ende der Woche.") && Supports("this week", "Esta semana sin falta.")
                && !Supports("Monday", "Next week.") && !Supports("Friday", "By the end of the week.") && !Supports("next week", "this week"),
                "a span supports the same span only: a single day inside it is more than the row says");
            Check(Supports("Friday", "Next Friday works for me.") && Supports("next Friday", "El viernes que viene.") && Supports("next Monday", "Nächsten Montag dann.")
                && Supports("Friday, November 27", "Next Friday works for me.") && !Supports("Friday, December 4", "Next Friday works for me."),
                "\"next Friday\" may mean the coming Friday or the one after, and supports either");
            Check(Supports("March 12", "Lo reviso antes del 12 de marzo.") && Supports("12 March", "Bis zum 12. März.") && Supports("2027-03-12", "Deadline 12.03.2027.")
                && Supports("March 12", "On the 12th of March.") && !Supports("March 13", "Bis zum 12. März.") && !Supports("Thursday", "Bis zum 12. März."),
                "a date in a cited row supports the same date in another notation or language, and nothing else");
            Check(!Supports("March 12, 2028", "Send it by March 12, 2027.") && Supports("March 12, 2027", "Send it by March 12, 2027.") && Supports("March 12", "Send it by March 12, 2027.")
                && !Supports("March 12", "Send it by March 12, 2028.") && Supports("2027-03-12", "Lo envío el 12 de marzo de 2027.") && !Supports("2028-03-12", "Bis zum 12. März 2027.")
                && !Supports("early March 2028", "Anfang März 2027."),
                "a year either side names is compared; a date without one is the next such date");
            Check(!Supports("16:30", "Send it at 4:30 a.m.") && !Supports("4:30 pm", "Send it at 4:30 a.m.") && Supports("4:30", "Send it at 4:30 a.m.") && Supports("16:30", "At 4.30 p.m.")
                && !Supports("16:30", "Send it at 04:30.") && !Supports("04:30", "Um 16:30 Uhr."),
                "a clock time with a.m., p.m. or a leading zero is that time only");
            const string twoActions = "Send it Monday at 10:00 and book the room Tuesday at 16:00.";
            Check(!Supports("Monday 16:00", twoActions) && Supports("Monday 10:00", twoActions) && Supports("Tuesday 16:00", twoActions)
                && !Supports("lunes 16:00", "Lo mando el lunes a las 10:00 y reservo la sala el martes a las 16:00.") && !DueDates.Supported("Monday 16:00", ["Send it Monday at 10:00.", "Tuesday at 16:00."], thursday)
                && Supports("Friday 16:00", "Kannst du es bis Freitag schicken? Ja, um 16 Uhr.") && DueDates.Supported("Friday 4 pm", ["By Friday?", "Yes, at 4 pm."], thursday)
                && Supports("martes 10:30", "El martes a las diez y media."),
                "a day and a time said together stay together; a day and a time from clauses that name nothing else may be combined");
            Check(Supports("Friday, March 27 at 4 pm", "Friday, March 27 at 4 pm.") && Supports("Friday 4 pm", "Friday, November 27 at 4 pm.")
                && Supports("Freitag, 27. November um 16 Uhr", "Freitag, den 27. November um 16 Uhr.") && Supports("Friday, November 27 at 4 pm", "Friday, November 27, 2026 at 4 pm.")
                && Supports("viernes 16:00", "El viernes, el 27 de noviembre a las 16:00.") && !Supports("Friday 10 am", "Friday, March 27 at 4 pm, and Monday at 10 am."),
                "a comma inside one date (\"Friday, March 27\", \"Freitag, den 27. November\") keeps its day and time in one clause");
            Check(!Supports("Friday 10 am", "Meet at 4 p.m. on Friday and at 10 a.m. on Monday.") && Supports("Friday 4 pm", "Meet at 4 p.m. on Friday and at 10 a.m. on Monday.")
                && !Supports("Monday 4 pm", "Send it at 10 a.m. on Monday and book the room at 4 p.m. on Tuesday.") && !Supports("Friday 10 am", "Meet at 4 p.m. Friday and at 10 a.m. Monday.")
                && !Supports("Monday 4 pm", "Send it Monday at 10 a.m. Book the room Tuesday at 4 p.m.") && DueDates.Supported("Friday 4 pm", ["By Friday?", "Yes, at 4 p.m."], thursday),
                "the dot of a.m. or p.m. belongs to the time and ends a clause only before a new sentence");
            Check(!Supports("Monday 4 pm", "I can do Monday at 10 am but Tuesday at 4 pm.") && !Supports("Monday 4 pm", "Monday at 10 am whereas Tuesday at 4 pm.")
                && !Supports("Montag 16:00", "Montag um 10 Uhr aber Dienstag um 16 Uhr.") && !Supports("Montag 16:00", "Montag um 10 Uhr sowie Dienstag um 16 Uhr.")
                && !Supports("Montag 16:00", "Nicht Montag um 10 Uhr sondern Dienstag um 16 Uhr.") && !Supports("Montag 16:00", "Montag um 10 Uhr, während Dienstag um 16 Uhr.")
                && !Supports("Montag 16:00", "Montag um 10 Uhr während Dienstag um 16 Uhr.") && !Supports("lunes 16:00", "El lunes a las 10:00 pero el martes a las 16:00.")
                && !Supports("lunes 16:00", "No el lunes a las 10:00 sino el martes a las 16:00.") && !Supports("lunes 16:00", "El lunes a las 10:00 mientras el martes a las 16:00.")
                && Supports("Tuesday 4 pm", "I can do Monday at 10 am but Tuesday at 4 pm."),
                "\"but\", \"whereas\", \"aber\", \"sondern\", \"sowie\", \"während\", \"pero\", \"sino\" and \"mientras\" end a clause like \"and\"");
            Check(Supports("12:30", "I will send the report by 12:30.") && Supports("4 pm", "Um 16 Uhr ist Schluss.") && Supports("4 pm", "We meet at 4:00.") && Supports("noon", "a las 12:00")
                && !Supports("3 pm", "Um 16 Uhr ist Schluss.") && !Supports("Friday 4 pm", "I'll send it by Friday.") && Supports("Friday 4 pm", "Friday at 4 p.m."),
                "a clock time is supported by the same time in a cited row; a day and a time need both");
            Check(!Supports("ASAP", "As soon as possible.") && !Supports("next sprint", "In the next sprint.") && !Supports("Friday", "") && !DueDates.Supported("Friday", [], thursday),
                "a due date that names no day or clock time, or rows that name none, support nothing");

            var meeting = new MeetingDocument { Title = "Planning", Languages = "en,de,es", Started = new DateTimeOffset(2026, 11, 19, 12, 0, 0, TimeSpan.Zero),
                Segments = [new() { Start = 5, Speaker = "Ben", Text = "I'll send the report by Friday." }, new() { Start = 20, Speaker = "Ana", Text = "Ben, can you update the slides as well?" },
                    new() { Start = 35, Speaker = "Jonas", Text = "Ich rufe den Lieferanten morgen an." }, new() { Start = 50, Speaker = "Carmen", Text = "Pasado mañana confirmo la reserva." },
                    new() { Start = 65, Speaker = "Ana", Text = "I'll book the room on Friday." }] };
            string Citation(int index) => new EvidenceHit(meeting.Id, meeting.Title, meeting.Segments[index], 0).Citation;
            var notes = ModelNotes.Read("""
                {"summary": ["Planning."], "decisions": [], "openQuestions": [], "timesMentioned": [], "actionItems": [
                 {"text": "Send the report.", "owner": "Ben", "due": "Friday", "citations": ["00:05"]},
                 {"text": "Update the slides.", "owner": "Ben", "due": "Friday", "citations": ["00:20"]},
                 {"text": "Call the supplier.", "owner": "Jonas", "due": "Friday", "citations": ["00:35"]},
                 {"text": "Confirm the booking.", "owner": "Carmen", "due": "the day after tomorrow", "citations": ["00:50"]},
                 {"text": "Book the room.", "owner": "Ana", "due": "Monday", "citations": ["01:05"]},
                 {"text": "Share the minutes.", "owner": "Ana", "due": "ASAP", "citations": ["01:05"]}]}
                """, meeting, "test-model");
            Check(notes.DueDatesLeftOut == 3 && notes.Dropped == 0 && notes.Text.Contains("\n3 due dates were left out because the rows their actions cite do not name those days or times.\n")
                && notes.Text.Contains($"- Send the report. · Owner: Ben · Due: Friday {Citation(0)}\n") && notes.Text.Contains($"- Update the slides. · Owner: Ben {Citation(1)}\n")
                && notes.Text.Contains($"- Call the supplier. · Owner: Jonas · Due: Friday {Citation(2)}\n") && notes.Text.Contains($"- Confirm the booking. · Owner: Carmen · Due: the day after tomorrow {Citation(3)}\n")
                && notes.Text.Contains($"- Book the room. · Owner: Ana {Citation(4)}\n") && notes.Text.Contains($"- Share the minutes. · Owner: Ana {Citation(4)}\n"),
                "in the notes, a due date the action's own rows support stays, also from a German or Spanish row in English notes; one from another action's row, a conflicting weekday and a vague one are left out and counted, and the action stays");
            var single = ModelNotes.Read("""{"summary": [], "decisions": [], "openQuestions": [], "timesMentioned": [], "actionItems": [{"text": "Book the room.", "owner": "Ana", "due": "Monday", "citations": ["01:05"]}]}""", meeting, "test-model");
            Check(single.DueDatesLeftOut == 1 && single.Text.Contains("\n1 due date was left out because the rows its action cites do not name that day or time.\n"), "one due date left out is said in the singular");
            var fullWidth = ModelNotes.Read("""{"summary": [], "decisions": [], "openQuestions": [], "timesMentioned": [], "actionItems": [{"text": "Send the report.", "owner": "Ben", "due": "２０２６-１１-２０", "citations": ["00:05"]}]}""", meeting, "test-model");
            Check(fullWidth.DueDatesLeftOut == 1 && fullWidth.Text.Contains($"- Send the report. · Owner: Ben {Citation(0)}\n")
                && Supports("Friday", "Bis Freitag, spätestens ２０２６-１１-２０.") && !Supports("２０２６-１１-２０", "Bis ２０２６-１１-２０."),
                "a date in full-width digits names no day, in the due date or in a cited row: the due date is left out and the notes are read");

            // Replayed on the invented meetings of the notes evaluation: each due date as their ground truth writes it, in each accepted
            // form, against only the rows tagged with its action. These are kept. The ones listed are not: their day stands in a
            // neighbouring row, such as the question the action answers ("Bis Donnerstag." before "Kannst du mir dann eine Mail
            // schreiben?"), which the model then has to cite as well; "Oktober" is a month without a day, which the parsers do not read.
            var dues = NotesReport.Development.Concat(NotesReport.HeldBack).SelectMany(synthetic => synthetic.Actions.Values.Where(action => action.Due is not null)
                .SelectMany(action => action.Due!.Split('/').Select(due => (Meeting: synthetic.Name, Due: due.Trim(),
                    Rows: synthetic.Document.Segments.Where(segment => synthetic.ActionRows[action.Key].Contains(segment.Id)).Select(segment => segment.Text).ToArray())))).ToList();
            var unsupported = dues.Where(due => !DueDates.Supported(due.Due, due.Rows, thursday)).Select(due => $"{due.Meeting}: {due.Due}").ToList();
            Check(dues.Count == 44 && unsupported.SequenceEqual(["short-de: Donnerstag", "german-long: Donnerstag 3. April", "german-long: Oktober", "german-long: Montag", "planning: September 5",
                    "escalation: hoy 11:00", "escalation: 11:00", "stand-up: Mittwoch", "stand-up: Mittwoch 14:00"]),
                $"the ground-truth due dates of the invented meetings stay where the action's own rows name them: {dues.Count - unsupported.Count} of {dues.Count} (left out: {string.Join(", ", unsupported)})");
        }
    }

    public static void VerifyNotesLanguageAndSetup()
    {
        // The notes language counts only what was said; the times list says when its cap cut it; the notes button names a port that is not the
        // scheme's default; the Notes tab drops only the header of the rule-based notes; a failed setup says why.
        {
            var labelled = new MeetingDocument { Languages = "en,de", Segments = [new() { Speaker = "You", Text = "Morgen ist Freitag." }, new() { Start = 5, Speaker = "You", Text = "Die Liste ist fertig." }] };
            Check(ModelNotes.MainLanguage(labelled) == "de", "the notes language counts the spoken words only, so the speaker label \"You\" does not make a German meeting English");
            var timed = new MeetingDocument { Title = "Timetable", Segments = [new() { Start = 5, Speaker = "Ana", Text = "The trains leave at 9:00, 9:30 and so on." }] };
            string TimesAnswer(int count) => "{\"summary\": [], \"decisions\": [], \"actionItems\": [], \"openQuestions\": [], \"timesMentioned\": ["
                + string.Join(", ", Enumerable.Range(0, count).Select(index => $"{{\"time\": \"{index % 24}:00\", \"text\": \"Train.\", \"citations\": [\"00:05\"]}}")) + "]}";
            var capped = ModelNotes.Read(TimesAnswer(25), timed, "test-model"); var full = ModelNotes.Read(TimesAnswer(19), timed, "test-model");
            using (var schema = System.Text.Json.JsonDocument.Parse(ModelNotes.AnswerSchema))
                Check(schema.RootElement.GetProperty("properties").GetProperty("timesMentioned").GetProperty("maxItems").GetInt32() == ModelNotes.MaximumTimesMentioned
                    && capped.Text.Contains("\nTimes mentioned stop at 20; the transcript may name more.\n") && capped.Text.Split("\n- ").Length - 1 == 20
                    && !full.Text.Contains("Times mentioned stop at"), "model notes list at most 20 times and say so when the list reached that cap; a shorter list says nothing");
            PrivateFlow.Windows.Settings Endpoint(string address) => new() { MeetingNotesStyle = MeetingNotesStyle.Api, RewriteModel = "test-model", RewriteEndpoint = address };
            Check(PrivateFlow.Windows.MeetingNotesWriter.Destination(Endpoint("https://notes.example:8443/v1")) == "test-model at notes.example:8443"
                && PrivateFlow.Windows.MeetingNotesWriter.Destination(Endpoint("https://notes.example/v1")) == "test-model at notes.example"
                && PrivateFlow.Windows.MeetingNotesWriter.Destination(Endpoint("https://notes.example:443/v1")) == "test-model at notes.example"
                && PrivateFlow.Windows.MeetingNotesWriter.Destination(Endpoint("http://127.0.0.1:8080/v1")) == "test-model at 127.0.0.1:8080",
                "the notes button names the host with its port when the port is not the scheme's default");
            var silentMicrophone = new MeetingDocument { MicrophoneDevice = "Headset", Status = "Complete", Chunks = [new() { File = "mic-000000.wav", Channel = "mic", Duration = 20, Peak = 0 }],
                Segments = [new() { Start = 1, End = 2, Speaker = "Remote speaker", Channel = "system", Text = "We meet at 12:30." }] };
            var onPage = MeetingHistory.RuleNotesOnPage(silentMicrophone);
            Check(onPage.StartsWith("The microphone “Headset” delivered no sound") && !onPage.Contains(ExtractiveNotes.Header) && onPage.Contains(ExtractiveNotes.SummaryHeading)
                && MeetingHistory.RuleNotesOnPage(new MeetingDocument { Segments = silentMicrophone.Segments }).StartsWith(ExtractiveNotes.SummaryHeading),
                "the Notes tab drops the header of the rule-based notes also when a silent channel is reported before it, and keeps that report");
            Same(PrivateFlow.Windows.SpeechSetup.FailureMessage("curl: (6) Could not resolve host: huggingface.co\r\nPinned range download failed; nothing installed.\r\nAt line:1 char:1\r\n"),
                "Setup failed: curl: (6) Could not resolve host: huggingface.co. Check network, available disk space and pinned download availability.", "a failed setup names the first error the script wrote");
            Same(PrivateFlow.Windows.SpeechSetup.FailureMessage(""), "Setup failed. Check network, available disk space and pinned download availability.", "a failed setup without an error text keeps the general advice");
            Same(PrivateFlow.Windows.SpeechSetup.FailureMessage("Access to the path 'C:\\Users\\<user>\\AppData\\Local\\PrivateFlow\\models\\model.gguf.partial' is denied.\r\n"),
                "Setup failed: Access to the path 'model.gguf.partial' is denied. Check network, available disk space and pinned download availability.", "a quoted path in a setup error shows only its file name");
            Same(PrivateFlow.Windows.SpeechSetup.FailureMessage("Expand-Archive : C:\\Users\\<user>\\AppData\\Local\\PrivateFlow\\downloads\\llama.zip is not a valid archive"),
                "Setup failed: Expand-Archive : llama.zip is not a valid archive. Check network, available disk space and pinned download availability.", "an unquoted path in a setup error shows only its file name");
            var readable = MeetingHistory.ReadableNotes($"- Ship it. [Design · review · 00:04:30 · You · {new string('a', 32)}] [Design · review · 01:02:05 · Remote speaker · {new string('b', 32)}]"
                + $" [Design · review · 00:00:07 · Anna [PM] · Lab · {new string('c', 32)}]\nNone.", "Design · review");
            Check(string.Concat(readable.Select(piece => piece.Text)) == "- Ship it. [04:30 · You] [1:02:05 · Remote speaker] [00:07 · Anna [PM] · Lab]\nNone."
                && readable.Where(piece => piece.SegmentId is not null).Select(piece => piece.SegmentId).SequenceEqual([new string('a', 32), new string('b', 32), new string('c', 32)])
                && MeetingHistory.ReadableNotes("No citations here [12:30].", "Design · review").Single() == new NotesPiece("No citations here [12:30].", null)
                && MeetingHistory.ReadableNotes($"- Check [the list]. [[Draft] Sprint [12] · 00:00:05 · Ana · {new string('c', 32)}]", "[Draft] Sprint [12]") is [{ Text: "- Check [the list]. ", SegmentId: null }, { Text: "[00:05 · Ana]" } bracketed]
                && bracketed.SegmentId == new string('c', 32),
                "on the Notes tab a citation reads as its time and speaker, also a speaker with brackets or “ · ” and a title with brackets, and keeps the row it leads to; other brackets stay text");
            string[] fullWidthTimes = [$"- Ship it. [Design review · ００:００:０５ · You · {new string('d', 32)}]", $"- Ship it. [Design review · 0０:00:05 · You · {new string('d', 32)}] [０:05]"];
            string ReadOrFailure(string notes)
            {
                try { return string.Concat(MeetingHistory.ReadableNotes(notes, "Design review").Select(piece => piece.SegmentId is null ? piece.Text : $"<{piece.Text}>")); }
                catch (FormatException ex) { return "throws: " + ex.Message; }
            }
            var renamedFullWidth = new MeetingDocument { Title = "Design review", WrittenNotes = new() { Text = fullWidthTimes[0] } };
            MeetingHistory.Rename(renamedFullWidth, "Design review with Acme");
            Check(fullWidthTimes.All(notes => ReadOrFailure(notes) == notes) && renamedFullWidth.WrittenNotes.Text == fullWidthTimes[0],
                $"a citation-shaped text whose time has full-width digits stays text on the Notes tab and through a rename ({string.Join("; ", fullWidthTimes.Select(ReadOrFailure))}; renamed: {renamedFullWidth.WrittenNotes.Text})");
            // A re-transcription gives every row a new identifier and may start a row a little later; the citation then leads to the row
            // of its speaker at its time.
            var cited = new MeetingSegment { Start = 270.4, End = 274, Speaker = "You", Text = "Eleven then." };
            var citation = MeetingHistory.ReadableNotes($"- Eleven. {new EvidenceHit("meeting", "Design review", cited, 0).Citation}", "Design review").Single(piece => piece.SegmentId is not null);
            MeetingSegment Row(double start, double end, string speaker) => new() { Start = start, End = end, Speaker = speaker, Text = "Again." };
            MeetingSegment[] retranscribed = [Row(262, 269.8, "You"), Row(270.1, 273.5, "Remote speaker"), Row(271.3, 274.2, "You"), Row(290, 295, "You")];
            var sameSecond = Row(270.9, 271.2, "You");
            // A re-transcription may also merge the cited speech into a longer row that starts earlier.
            var merged = Row(264, 271, "You");
            Check(citation is { Time.TotalSeconds: 270, Speaker: "You" } && MeetingHistory.CitedRow([cited, .. retranscribed], citation) == cited
                && MeetingHistory.CitedRow([.. retranscribed, sameSecond], citation) == sameSecond && MeetingHistory.CitedRow(retranscribed, citation) == retranscribed[2]
                && MeetingHistory.CitedRow([merged, retranscribed[1], retranscribed[2]], citation) == merged
                && MeetingHistory.CitedRow([retranscribed[0], retranscribed[1], retranscribed[3]], citation) is null && MeetingHistory.CitedRow(retranscribed, new("[04:30]", null)) is null,
                "a citation leads to the row it names; once that row is gone, to its speaker's row said during its second, even a longer merged one, otherwise starting up to 2 s off, never to another speaker's or a more distant row");
            var setupRoot = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "PrivateFlow-setup-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                Directory.CreateDirectory(Path.Combine(setupRoot, "models")); Directory.CreateDirectory(Path.Combine(setupRoot, "downloads"));
                string[] leftovers = [Path.Combine(setupRoot, "models", PrivateFlow.Windows.MeetingNotesModel.FileName + ".partial"), Path.Combine(setupRoot, "models", PrivateFlow.Windows.MeetingNotesModel.FileName + ".range"),
                    Path.Combine(setupRoot, "downloads", "llama-b11577-bin-win-cuda-12.4-x64.zip.partial"), Path.Combine(setupRoot, "downloads", "cudart-llama-bin-win-cuda-12.4-x64.zip.partial")];
                // Verified files, and partial downloads of the speech setup and of the processor build the notes setup does not fetch on this PC.
                string[] kept = [Path.Combine(setupRoot, "models", "ggml-large-v3.bin"), Path.Combine(setupRoot, "downloads", "llama-b11577-bin-win-cpu-x64.zip"),
                    Path.Combine(setupRoot, "models", "ggml-large-v3-turbo.bin.partial"), Path.Combine(setupRoot, "downloads", "whisper-blas-bin-x64.zip.partial"),
                    Path.Combine(setupRoot, "downloads", "llama-b11577-bin-win-cpu-x64.zip.partial"), Path.Combine(setupRoot, "downloads", "other.range")];
                foreach (var file in leftovers.Concat(kept)) File.WriteAllText(file, "x");
                var notesModel = PrivateFlow.Windows.ModelList.Find(ModelCatalogue.NotesModel);
                PrivateFlow.Windows.ModelList.RemovePartialDownloads(setupRoot, notesModel, nvidiaGpu: true);
                PrivateFlow.Windows.ModelList.RemovePartialDownloads(Path.Combine(setupRoot, "missing"), notesModel, nvidiaGpu: true);
                var processorBuildKept = File.Exists(Path.Combine(setupRoot, "downloads", "llama-b11577-bin-win-cpu-x64.zip.partial"));
                PrivateFlow.Windows.ModelList.RemovePartialDownloads(setupRoot, notesModel, nvidiaGpu: false);
                Check(!leftovers.Any(File.Exists) && processorBuildKept && kept.Where(file => !file.EndsWith("cpu-x64.zip.partial")).All(File.Exists)
                    && !File.Exists(Path.Combine(setupRoot, "downloads", "llama-b11577-bin-win-cpu-x64.zip.partial")),
                    "a cancelled notes model install removes only its own partial downloads and keeps every verified file and the partial downloads of another setup");
            }
            finally { Directory.Delete(setupRoot, true); }
        }
    }

    public static async Task VerifyGpuMemoryWait()
    {
        // A final pass waiting for GPU memory: one last load after the wait, fewer tries while the meeting notes hold the GPU, and a step that
        // follows what it waits for.
        {
            var memory = new GpuMemory(1_000_000_000, 8_000_000_000, 3_000_000_000);
            var timing = new MemoryWaitTiming(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10));
            async Task<(Exception? Ended, List<double> Pauses, List<bool> Steps, int Tries)> Wait(Func<double, bool> notes, Func<int, double, string?> attempt)
            {
                var now = 0.0; var pauses = new List<double>(); var steps = new List<bool>(); var tries = 0;
                var ended = await ModelAttempts.WaitForMemoryAsync(memory, timing, () => notes(now),
                    () => attempt(++tries, now) is { } failure ? Task.FromException(new InvalidOperationException(failure)) : Task.CompletedTask,
                    failure => failure.Message == "short" ? memory : null, (forNotes, _) => steps.Add(forNotes),
                    pause => { pauses.Add(pause.TotalSeconds); now += pause.TotalSeconds; return Task.CompletedTask; }, () => TimeSpan.FromSeconds(now), CancellationToken.None);
                return (ended, pauses, steps, tries);
            }
            var lastTry = await Wait(_ => false, (tries, _) => tries <= 10 ? "short" : null);
            Check(lastTry.Ended is null && lastTry.Tries == 11 && lastTry.Pauses.All(pause => pause == 3) && lastTry.Steps.SequenceEqual([false]),
                "after the wait for GPU memory ends, the pass tries one last load before it falls back");
            var afterNotes = await Wait(now => now < 45, (_, now) => now < 45 ? "short" : null);
            Check(afterNotes.Ended is null && afterNotes.Pauses.SequenceEqual([10.0, 10, 10, 10, 10]) && afterNotes.Steps.SequenceEqual([true]),
                "while the meeting notes hold the GPU the pass waits as long as they run and tries every 10 s instead of every 3 s");
            var stillShort = await Wait(now => now < 25, (_, _) => "short");
            Check(stillShort.Ended?.Message == "short" && stillShort.Steps.SequenceEqual([true, false]) && stillShort.Pauses.SequenceEqual([10.0, 10, 10]) && stillShort.Tries == 4,
                "when the notes end and the memory is still short, the step says so and the wait ends after its limit and one last try");
            var broken = await Wait(_ => false, (_, _) => "broken");
            Check(broken.Ended?.Message == "broken" && broken.Tries == 1, "a load that fails for another reason ends the wait at once");
            Same(SpeechRuntime.MemoryWaitStep("large-v3", memory, true), $"Waiting for the meeting notes being written on the GPU to finish ({SpeechRuntime.Gigabytes(1_000_000_000)} of {SpeechRuntime.Gigabytes(8_000_000_000)} GB free, about {SpeechRuntime.Gigabytes(3_000_000_000)} GB needed for large-v3)",
                "the step names the meeting notes when they hold the GPU");
            Check(SpeechRuntime.GpuMemoryLowLoading(memory).StartsWith("GPU memory is low (") && SpeechRuntime.GpuMemoryLowLoading(memory).EndsWith("so the speech model loads slowly"),
                "a dictation that loads into too little GPU memory can say so while it loads");
            var bars = new double[1];
            var restingMoves = WaveBars.Approach(bars, 0, 0, .02);
            var rising = WaveBars.Approach(bars, 0, .8, .02);
            var falls = 0; while (WaveBars.Approach(bars, 0, 0, .02) && falls < 1000) falls++;
            Check(!restingMoves && rising && bars[0] == 0 && falls < 100 && !WaveBars.Approach(bars, 0, 0, .02),
                "a wave bar at its level does not move, and a falling bar settles exactly on zero, so a silent meeting wave needs no redraw");
        }
    }

    public static async Task VerifyNotesModelCheck()
    {
        // The meeting notes check for their model before they take the local back end, so a missing model neither waits for a polish dictation
        // nor stops its warm server.
        {
            var polishRunning = await PrivateFlow.Windows.LocalRewriter.EnterAsync("the local polish", null, Timeout.InfiniteTimeSpan, CancellationToken.None);
            try
            {
                var absent = Path.Combine(Path.GetTempPath(), "PrivateFlow-missing-" + Guid.NewGuid().ToString("N"));
                var withoutNotesModel = new PrivateFlow.Windows.Settings { MeetingNotesEnginePath = Path.Combine(absent, "llama-server.exe"), MeetingNotesModelPath = Path.Combine(absent, "model.gguf") };
                var writing = PrivateFlow.Windows.LocalRewriter.WriteNotesAsync(withoutNotesModel, "", "", 16, TimeSpan.FromSeconds(1), "{}", CancellationToken.None);
                await Task.WhenAny(writing, Task.Delay(5000));
                Check(writing.IsFaulted && writing.Exception!.InnerException!.Message == PrivateFlow.Windows.LocalRewriter.NotesMissing && PrivateFlow.Windows.LocalRewriter.Running == "the local polish",
                    "meeting notes without their model fail at once with the reason instead of waiting for a running polish dictation");
            }
            finally { polishRunning.Dispose(); }
        }
    }

    public static async Task VerifySharedLocalBackend()
    {
        // The shared local back end: a Local polish dictation that arrives while the meeting notes hold the local model waits for them, hears at
        // once what it waits for and when the wait ends, keeps its Clean text when cancelled and otherwise runs when the notes are done. Without the
        // polish model it does not wait.
        {
            var installed = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "PrivateFlow-polish-" + Guid.NewGuid().ToString("N"))).FullName;
            // Empty stand-ins pass the installed check; the "engine" is no program, so starting it fails and the polish falls back to Clean.
            File.WriteAllText(Path.Combine(installed, "not-an-engine.txt"), ""); File.WriteAllText(Path.Combine(installed, "model.gguf"), "");
            var polishing = new PrivateFlow.Windows.Settings { OutputStyle = OutputStyle.LocalPolish, LocalRewriteEnginePath = Path.Combine(installed, "not-an-engine.txt"), LocalRewriteModelPath = Path.Combine(installed, "model.gguf") };
            var missing = Path.Combine(Path.GetTempPath(), "PrivateFlow-missing-" + Guid.NewGuid().ToString("N"));
            var notInstalledPolish = new PrivateFlow.Windows.Settings { OutputStyle = OutputStyle.LocalPolish, LocalRewriteEnginePath = Path.Combine(missing, "llama-server.exe"), LocalRewriteModelPath = Path.Combine(missing, "model.gguf") };
            try
            {
                var notesRunning = await PrivateFlow.Windows.LocalRewriter.EnterAsync(PrivateFlow.Windows.LocalRewriter.NotesTask, null, Timeout.InfiniteTimeSpan, CancellationToken.None);
                string? heard = null;
                bool? waitEnded = null;
                using var skip = new CancellationTokenSource();
                var skippable = PrivateFlow.Windows.DictationPipeline.ProcessAsync("um, Please polish this sentence.", polishing, CancellationToken.None, busy => heard = busy, skip.Token, polishRuns => waitEnded = polishRuns);
                Check(heard == "the meeting notes" && !skippable.IsCompleted && waitEnded is null && PrivateFlow.Windows.LocalRewriter.Running == "the meeting notes",
                    "a Local polish dictation during the meeting notes is queued and hears at once that the meeting notes are still running");
                // The controller cancels a waiting dictation through the skip token only; its own token ends dictations that did not wait.
                var skippedAt = System.Diagnostics.Stopwatch.StartNew();
                skip.Cancel();
                var kept = await skippable;
                Check(skippedAt.Elapsed < TimeSpan.FromSeconds(1) && kept.Final == "Please polish this sentence." && kept.Notice == "Used Clean: " + PrivateFlow.Windows.DictationPipeline.PolishCancelled
                    && waitEnded is null && PrivateFlow.Windows.LocalRewriter.Running == "the meeting notes",
                    "Cancel while the polish waits for the notes ends the wait at once and keeps the recognized text as Clean with a note, without an end of the wait that would take Escape back, while the notes go on");
                string? notInstalledHeard = null;
                var withoutPolish = await PrivateFlow.Windows.DictationPipeline.ProcessAsync("Please polish this sentence.", notInstalledPolish, CancellationToken.None, busy => notInstalledHeard = busy);
                Check(notInstalledHeard is null && withoutPolish.Notice == "Used Clean: " + PrivateFlow.Windows.LocalRewriter.PolishMissing,
                    "without the polish model a dictation does not wait for the notes and uses Clean at once, saying where to set up Local polish");
                string? limitedHeard = null;
                polishing.PolishWaitSeconds = 1;
                var waitedOut = System.Diagnostics.Stopwatch.StartNew();
                var skipped = await PrivateFlow.Windows.DictationPipeline.ProcessAsync("um, Please polish this sentence.", polishing, CancellationToken.None, busy => limitedHeard = busy, waitEnded: polishRuns => waitEnded = polishRuns);
                Check(limitedHeard == "the meeting notes" && waitEnded == false && waitedOut.Elapsed >= TimeSpan.FromSeconds(0.9) && waitedOut.Elapsed < TimeSpan.FromSeconds(5)
                    && skipped.Final == "Please polish this sentence." && skipped.Notice == "Used Clean: Polish skipped because the wait for the meeting notes ran out."
                    && PrivateFlow.Windows.LocalRewriter.Running == "the meeting notes",
                    "past its wait limit a queued dictation hears that the wait ended without the polish, uses Clean and says the polish was skipped because the meeting notes were running, while the notes go on");
                polishing.PolishWaitSeconds = PrivateFlow.Windows.Settings.DefaultPolishWaitSeconds;
                heard = null; waitEnded = null;
                var afterNotes = PrivateFlow.Windows.DictationPipeline.ProcessAsync("Please polish this sentence.", polishing, CancellationToken.None, busy => heard = busy, waitEnded: polishRuns => waitEnded = polishRuns);
                Check(heard == "the meeting notes" && !afterNotes.IsCompleted && waitEnded is null, "a second queued dictation waits as well");
                notesRunning.Dispose();
                var polished = await afterNotes;
                Check(waitEnded == true && polished.Notice == "Used Clean: rewriting unavailable." && PrivateFlow.Windows.LocalRewriter.Running is null,
                    "once the notes are done the queued dictation hears that its wait ended and its polish runs, here falling back to Clean because the stand-in engine cannot start, and the back end is free again");
                string? notHeard = null; waitEnded = null;
                await PrivateFlow.Windows.DictationPipeline.ProcessAsync("Please polish this sentence.", polishing, CancellationToken.None, busy => notHeard = busy, waitEnded: polishRuns => waitEnded = polishRuns);
                Check(notHeard is null && waitEnded is null, "a dictation hears nothing when the local back end is free");
            }
            finally { Directory.Delete(installed, true); }
            var waitedPolicy = new DictationPolicy();
            var waitedSession = waitedPolicy.Begin(SelectedTarget);
            Check(waitedPolicy.CanInsert(waitedSession, SelectedTarget, false, "hello") && !waitedPolicy.CanInsert(waitedSession, OtherTarget, false, "hello"),
                "after the wait the text is pasted only while the selected window is still in front by itself");
        }
    }

    // The GPU memory estimate per model and decoding mode against the peaks measured with nvidia-smi on 2026-11-17 (VALIDATION.md,
    // "Transcription speed and GPU memory"), in MiB: large-v3-turbo-q8_0 dictating 1,150; large-v3 3,550 loaded and 4,310 after an
    // eight-beam decode. The documented ratios 1.38 and 1.46 of the file sizes hold for MiB only.
    private static void VerifyGpuMemoryEstimate()
    {
        const long MiB = 1024 * 1024;
        long turbo = ModelCatalogue.Model(ModelCatalogue.SpeechTurbo).Bytes, largeV3 = ModelCatalogue.Model(ModelCatalogue.SpeechFinalPass).Bytes;
        long turboDictating = 1_150 * MiB, largeV3Loaded = 3_550 * MiB, largeV3EightBeams = 4_310 * MiB;
        long Needed(long bytes, WhisperShape shape, int decoders) => SpeechRuntime.GpuMemoryNeeded(bytes, shape, decoders);
        bool Covers(long estimate, long peak) => estimate >= peak && estimate <= peak * 115 / 100;
        Check(Covers(Needed(turbo, WhisperShape.LargeTurbo, SpeechRuntime.GreedyDecoders), turboDictating)
            && Covers(Needed(largeV3, WhisperShape.Large, SpeechRuntime.FinalPassBeams), largeV3EightBeams),
            "the estimate covers each measured peak in its mode, dictating large-v3-turbo-q8_0 and large-v3 with eight beams, by at most 15 %");
        // The decoder caches alone explain the step from loaded to eight beams: whisper.cpp grows the self-attention cache from one to ten slots.
        var eightBeamStep = Needed(largeV3, WhisperShape.Large, SpeechRuntime.FinalPassBeams) - Needed(largeV3, WhisperShape.Large, 1);
        Check(eightBeamStep is >= 684 * MiB and <= 760 * MiB && Needed(largeV3, WhisperShape.Large, 1) >= largeV3Loaded,
            $"the computed eight-beam cache of large-v3 ({eightBeamStep / MiB} MiB) explains at least 90 % of the measured 760 MiB step, and large-v3 loaded fits the estimate with one decoder");
        string[] speechModels = [ModelCatalogue.SpeechBase, ModelCatalogue.SpeechMedium, ModelCatalogue.SpeechTurbo, ModelCatalogue.SpeechFinalPass];
        Check(speechModels.All(key => ModelCatalogue.Model(key).Bytes is var bytes && WhisperShape.OfCatalogueModel(key) is var shape
                && bytes < Needed(bytes, shape, 1) && Needed(bytes, shape, 1) < Needed(bytes, shape, SpeechRuntime.GreedyDecoders)
                && Needed(bytes, shape, SpeechRuntime.GreedyDecoders) == Needed(bytes, shape, SpeechRuntime.ShortMemoryBeams)
                && Needed(bytes, shape, SpeechRuntime.ShortMemoryBeams) < Needed(bytes, shape, SpeechRuntime.FinalPassBeams)),
            "every catalogue speech model needs more than its file, more with the greedy retry's five candidates, the same with five beams and more with eight");
        // A 5-bit large-v3 (ggml-large-v3-q5_0.bin, 1.08 GB) has large-v3's decoder: what large-v3 adds to its weights with eight beams,
        // 4,310 MiB less its 3.10 GB file, is 1.42 GB, so it needs about 2.5 GB (2,390 MiB in nvidia-smi), not 1.5 times its file.
        long fiveBitLargeV3 = 1_080_000_000, fiveBitPeak = fiveBitLargeV3 + largeV3EightBeams - largeV3;
        var fiveBitNeeded = Needed(fiveBitLargeV3, WhisperShape.Large, SpeechRuntime.FinalPassBeams);
        Check(Covers(fiveBitNeeded, fiveBitPeak),
            $"a 5-bit large-v3 file of 1.08 GB is estimated at {SpeechRuntime.Gigabytes(fiveBitNeeded)} GB with eight beams ({fiveBitNeeded / MiB} MiB), large-v3's measured addition included");

        // ggml headers as whisper_model_load reads them, with the values the installed large-v3 and large-v3-turbo-q8_0 files carry.
        byte[] Header(uint magic, int textWidth, int textLayers, int length = WhisperShape.HeaderBytes, int audioPositions = 1500, int textPositions = 448)
        {
            var header = new byte[length];
            int[] values = [51866, audioPositions, 1280, 20, 32, textPositions, textWidth, 20, textLayers, 128, 1];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header, magic);
            for (var index = 0; index < values.Length && 4 + index * 4 + 4 <= length; index++)
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4 + index * 4), values[index]);
            return header;
        }
        Check(WhisperShape.Read(Header(0x67676d6c, 1280, 32)) == WhisperShape.Large && WhisperShape.Read(Header(0x67676d6c, 1280, 4)) == WhisperShape.LargeTurbo
            && WhisperShape.Read(Header(0x46554747, 1280, 32)) is null && WhisperShape.Read(Header(0x67676d6c, 1280, 32, 40)) is null
            && WhisperShape.Read(Header(0x67676d6c, 1280, -1)) is null && WhisperShape.Read(Header(0x67676d6c, int.MaxValue, 32)) is null
            && WhisperShape.Read(Header(0x67676d6c, 1280, 32, audioPositions: 0)) is null && WhisperShape.Read(Header(0x67676d6c, 1280, 32, textPositions: 1 << 20)) is null,
            "the decoder's width and layers and the audio and text positions come from a Whisper model's ggml header; another file, a short header or impossible sizes give none");
        // whisper.cpp pads both lengths to 256: 1,500 audio positions to 1,536, 448 text positions to 512, 1,000 to 1,024.
        var longerContext = WhisperShape.Read(Header(0x67676d6c, 1280, 32, audioPositions: 1537, textPositions: 1000));
        long KeysAndValues(long positions) => 2L * 2 * 32 * 1280 * positions;
        Check(longerContext == WhisperShape.Large with { AudioPositions = 1537, TextPositions = 1000 }
            && Needed(largeV3, longerContext!, 1) - Needed(largeV3, WhisperShape.Large, 1) == KeysAndValues(1792 - 1536 + 1024 - 512)
            && Needed(largeV3, longerContext!, SpeechRuntime.FinalPassBeams) - Needed(largeV3, WhisperShape.Large, SpeechRuntime.FinalPassBeams) == KeysAndValues(1792 - 1536 + (1024 - 512) * 10)
            && Needed(largeV3, WhisperShape.Large with { TextPositions = 449 }, SpeechRuntime.FinalPassBeams) == Needed(largeV3, WhisperShape.Large, SpeechRuntime.FinalPassBeams),
            "the cross-attention cache follows the header's audio positions and the self-attention cache its text positions, each padded to 256 as whisper.cpp v1.9.2 allocates them");
        bool NoShape(string key) { try { WhisperShape.OfCatalogueModel(key); return false; } catch (ArgumentException) { return true; } }
        Check(speechModels.Select(WhisperShape.OfCatalogueModel).SequenceEqual([WhisperShape.Base, WhisperShape.Medium, WhisperShape.LargeTurbo, WhisperShape.Large])
            && NoShape(ModelCatalogue.VoiceDetection),
            "each Whisper model of the catalogue has its decoder's shape, and a model that is no Whisper model has none");

        // A load fits the estimate with the fewest decoders of its mode, or 1.5 times its file, the bound that admitted every load before.
        const long Total = 8_589_000_000;
        long five = Needed(largeV3, WhisperShape.Large, SpeechRuntime.ShortMemoryBeams), turboFive = Needed(turbo, WhisperShape.LargeTurbo, SpeechRuntime.ShortMemoryBeams);
        (GpuMemoryDecision Decision, GpuMemory Memory) Load(string key, long free, bool finalPass, long total = Total) =>
            SpeechRuntime.DecideSpeechLoad(free, total, ModelCatalogue.Model(key).Bytes, WhisperShape.OfCatalogueModel(key), finalPass);
        Check(Load(ModelCatalogue.SpeechFinalPass, five, true).Decision == GpuMemoryDecision.Load
            && Load(ModelCatalogue.SpeechFinalPass, five - 1, true) is (GpuMemoryDecision.Refuse, { Needed: var largeNeed, CanFree: true }) && largeNeed == five
            && turboFive > 1_330_000_000 && Load(ModelCatalogue.SpeechTurbo, 1_330_000_000, true).Decision == GpuMemoryDecision.Load
            && Load(ModelCatalogue.SpeechTurbo, turbo * 3 / 2 - 1, true) is (GpuMemoryDecision.Refuse, { Needed: var turboNeed }) && turboNeed == turbo * 3 / 2
            && Load(ModelCatalogue.SpeechBase, 300 * MiB, false, 512 * MiB) is (GpuMemoryDecision.LoadWithWarning, { CanFree: false })
            && Load(ModelCatalogue.SpeechTurbo, 0, false, turbo) is (GpuMemoryDecision.Refuse, { CanFree: false })
            && Load(ModelCatalogue.SpeechFinalPass, 0, true, 0).Decision == GpuMemoryDecision.Load,
            "a final pass of large-v3 loads with five beams' need and is refused below it; a cold turbo final pass with 1.33 GB free loads as before although the estimate wants more; a refusal names the lesser need; base dictation on a 512 MiB GPU loads with a warning; a model larger than the GPU by both is refused; an unknown GPU size loads");
        long[] totals = [512 * MiB, 2_000_000_000, 4_000_000_000, Total];
        var admittedBefore = (from key in speechModels from finalPass in new[] { true, false } from total in totals from step in Enumerable.Range(0, 201)
            let free = total * step / 200
            where SpeechRuntime.DecideGpuLoad(new(free, total, ModelCatalogue.Model(key).Bytes * 3 / 2), finalPass) != GpuMemoryDecision.Refuse
            select Load(key, free, finalPass, total).Decision).ToList();
        Check(admittedBefore.Count > 100 && !admittedBefore.Contains(GpuMemoryDecision.Refuse),
            $"none of the {admittedBefore.Count} loads of a catalogue speech model that 1.5 times its file admitted, for a final pass or a dictation on GPUs of 0.5 to 8.6 GB, is refused");

        // A warm worker chooses the beams of each decode from the memory free then: a dictation's greedy decode leaves one decoder's cache,
        // eight beams add large-v3's measured 760 MiB step to it and 280 MiB to five beams' cache, and a cache already held costs nothing.
        var warm = new FinalPassBeamChoice(WhisperShape.Large);
        int Decode(long free) { var beams = warm.Beams(free, Total); warm.Decoded(beams); return beams; }
        warm.Decoded(0);
        Check(SpeechRuntime.AddedByDecoders(WhisperShape.Large, 1, SpeechRuntime.FinalPassBeams) == largeV3EightBeams - largeV3Loaded
            && Decode(760 * MiB - 1) == SpeechRuntime.ShortMemoryBeams && Decode(280 * MiB - 1) == SpeechRuntime.ShortMemoryBeams
            && Decode(280 * MiB) == SpeechRuntime.FinalPassBeams && Decode(0) == SpeechRuntime.FinalPassBeams
            && new FinalPassBeamChoice(WhisperShape.Large).Beams(0, 0) == SpeechRuntime.FinalPassBeams,
            "a worker loaded by a dictation decodes with five beams when eight do not fit the memory free then; once memory frees up it decodes with eight again, and keeps them once it holds their cache; an unknown GPU size keeps eight");        Check(SpeechRuntime.FinalModelNote("", "large-v3", SpeechRuntime.FinalPassBeams) == "" && SpeechRuntime.FinalModelNote("", "large-v3", 0) == ""
            && SpeechRuntime.FinalModelNote("Fell back.", "turbo", SpeechRuntime.FinalPassBeams) == "Fell back."
            && SpeechRuntime.FinalModelNote("", "large-v3", 5) == "Too little GPU memory was free for large-v3 with 8 beams, so it decoded with 5; the transcript may be slightly less accurate."
            && SpeechRuntime.FinalModelNote("Fell back.", "turbo", 5).StartsWith("Fell back. Too little GPU memory was free for turbo with 8 beams"),
            "the final pass names fewer beams where it reports its model, after the reason for a fallback, and says nothing with eight beams or none");
        var fewerBeams = new MeetingDocument { TranscriptModel = "large-v3", TranscriptBeams = 5 };
        Check(MeetingArchive.Caveats(fewerBeams) == SpeechRuntime.FinalModelNote("", "large-v3", 5) + "\n\n"
            && MeetingArchive.Caveats(new MeetingDocument { TranscriptModel = "large-v3", TranscriptBeams = 8 }) == "" && MeetingArchive.Caveats(new MeetingDocument()) == "",
            "the notes of a meeting decoded with five beams start by saying so; with eight beams, and in meetings from earlier versions, they say nothing");
    }

    public static async Task VerifyGpuMemoryAndFinalPass()
    {
        GpuMemory shortMemory = new(1_000_000_000, 8_589_000_000, 4_640_000_000), tooLarge = new(7_500_000_000, 8_589_000_000, 24_000_000_000), enough = new(6_000_000_000, 8_589_000_000, 4_640_000_000);
        Same(SpeechRuntime.GpuMemoryShortMessage("large-v3", shortMemory),
            $"Not enough free GPU memory for large-v3: {SpeechRuntime.Gigabytes(1_000_000_000)} of {SpeechRuntime.Gigabytes(8_589_000_000)} GB free, about {SpeechRuntime.Gigabytes(4_640_000_000)} GB needed. " +
            "Other GPU work, such as a game, a local language model or meeting notes being written, is using the rest.",
            "a GPU memory shortage names the model and the free, total and needed memory, without claiming to know who holds the rest");
        Check(SpeechRuntime.GpuMemoryShortMessage("custom.bin", tooLarge).EndsWith("The GPU has too little memory for this model.") && shortMemory.CanFree && !tooLarge.CanFree,
            "a model larger than the whole GPU is not blamed on other work, and only a model that fits the GPU is worth waiting for");
        Check(SpeechRuntime.DecideGpuLoad(enough, true) == GpuMemoryDecision.Load && SpeechRuntime.DecideGpuLoad(enough, false) == GpuMemoryDecision.Load
            && SpeechRuntime.DecideGpuLoad(shortMemory, true) == GpuMemoryDecision.Refuse && SpeechRuntime.DecideGpuLoad(shortMemory, false) == GpuMemoryDecision.LoadWithWarning
            && SpeechRuntime.DecideGpuLoad(tooLarge, true) == GpuMemoryDecision.Refuse && SpeechRuntime.DecideGpuLoad(tooLarge, false) == GpuMemoryDecision.Refuse
            && SpeechRuntime.DecideGpuLoad(new(0, 0, 4_640_000_000), false) == GpuMemoryDecision.Load,
            "a model that fits loads; short memory is refused where a final pass can wait or fall back and loads with a warning for dictation; a model larger than the GPU is always refused; an unknown GPU size loads");
        VerifyGpuMemoryEstimate();
        // Scripted final passes: each work call and each wait takes the next outcome. "ok" succeeds (a wait that succeeds has loaded the model),
        // "memory" is a shortage other work can free, "large" a model larger than the GPU, anything else a failure with that message.
        // Limits lists, per work call, whether its requests get the shorter limit because another model is left.
        async Task<(string Model, string Fallback, string Error, string Calls, string Limits)> Attempts(string meeting, string[] work, string[] waits)
        {
            var calls = new List<string>(); var limits = new List<string>(); var works = new Queue<string>(work); var waiting = new Queue<string>(waits);
            Exception Failure(string kind)
            {
                var failure = new InvalidOperationException(kind);
                if (kind is "memory" or "large") failure.Data["memory"] = kind == "memory" ? shortMemory : tooLarge;
                return failure;
            }
            try
            {
                var result = await ModelAttempts.RunAsync(meeting, "speech",
                    async (model, otherModelLeft) =>
                    {
                        calls.Add("work " + model); limits.Add(otherModelLeft ? "shorter" : "five minutes");
                        await Task.Yield(); var outcome = works.Dequeue(); return outcome == "ok" ? model : throw Failure(outcome);
                    },
                    failure => failure.Data["memory"] as GpuMemory,
                    async (model, _) => { calls.Add("wait " + model); await Task.Yield(); var outcome = waiting.Dequeue(); return outcome == "ok" ? null : Failure(outcome); },
                    (step, retry) => { calls.Add((retry ? "retry " : "next ") + step); return Task.CompletedTask; }, model => model, CancellationToken.None);
                return (result.Model, result.Fallback, "", string.Join(" | ", calls), string.Join(" | ", limits));
            }
            catch (InvalidOperationException ex) { return ("", "", ex.Message, string.Join(" | ", calls), string.Join(" | ", limits)); }
        }
        var waitThenCrash = await Attempts("meeting", ["memory", "worker ended", "ok"], ["worker ended while loading"]);
        Check(waitThenCrash is { Model: "speech", Error: "" } && waitThenCrash.Fallback == "The meeting model meeting failed twice (worker ended), so the speech model speech produced this transcript."
            && waitThenCrash.Calls == "work meeting | wait meeting | retry Trying meeting again after an error (worker ended while loading) | work meeting | next Finishing with speech: meeting failed twice | work speech",
            $"a load that fails while waiting for GPU memory is tried once more with a fresh worker, then the speech model finishes with the reason ({waitThenCrash.Calls})");
        var waitThenFits = await Attempts("meeting", ["memory", "ok"], ["ok"]);
        Check(waitThenFits is { Model: "meeting", Fallback: "", Calls: "work meeting | wait meeting | work meeting" }, "once the GPU memory frees up during the wait, the meeting model runs the pass");
        var waitInVain = await Attempts("meeting", ["memory", "ok"], ["memory"]);
        Check(waitInVain.Model == "speech" && waitInVain.Fallback.Contains("were free because other GPU work was using the rest") && !waitInVain.Calls.Contains("retry"),
            "a meeting model that still does not fit after the wait gives way to the speech model at once, with the memory in the reason");
        var crashThenShort = await Attempts("meeting", ["memory", "memory", "ok"], ["worker ended"]);
        Check(crashThenShort.Model == "speech" && crashThenShort.Fallback.Contains("GB of GPU memory") && crashThenShort.Calls.Split(" | ").Count(call => call.StartsWith("wait")) == 1,
            "after a failed wait and a retry that is short of memory again, the speech model finishes without a second wait");
        var larger = await Attempts("meeting", ["large", "ok"], []);
        Check(larger.Model == "speech" && larger.Fallback.Contains("more than the") && !larger.Calls.Contains("wait"), "a meeting model larger than the GPU gives way at once without waiting");
        var crashOnce = await Attempts("meeting", ["timeout", "ok"], []);
        Check(crashOnce is { Model: "meeting", Fallback: "" } && crashOnce.Calls.Contains("retry Trying meeting again after an error"), "a failure other than memory is tried once more and the meeting model finishes");
        var nothingFits = await Attempts("", ["memory"], ["memory"]);
        Check(nothingFits.Error == "memory Close what uses the GPU or let it finish, then finish the transcript again.",
            "when only the speech model is left and it does not fit after the wait, the pass ends with the reason and says what to do");
        var failsTwice = await Attempts("", ["first", "second"], []);
        Check(failsTwice is { Error: "second" } && failsTwice.Calls.Contains("retry"), "the speech model alone is tried once more, then the pass ends with the last error");
        Check(waitThenCrash.Limits == "shorter | shorter | five minutes" && failsTwice.Limits == "five minutes | five minutes",
            $"only the meeting model's attempts, which the speech model can still take over, get the shorter request limit; the speech model's own attempts keep five minutes ({waitThenCrash.Limits}; {failsTwice.Limits})");

        // The time one speech worker request may take, from the pinned model files.
        const long Base = 147_951_465, Medium = 1_533_763_059, Turbo = 874_188_075, LargeV3 = 3_095_033_483;
        double Limit(double audioSeconds, long modelBytes, bool onGpu, bool otherModelLeft = true) => SpeechRuntime.SpeechRequestLimit(audioSeconds, modelBytes, onGpu, otherModelLeft).TotalSeconds;
        var largeOnGpu = Limit(30, LargeV3, true);
        Check(largeOnGpu is > 50 and < 75 && Limit(15.5, LargeV3, true) is > 10 * 1.8 and < 60,
            $"on the GPU a 30 s request of large-v3 gets about a minute ({largeOnGpu:0} s); its decode of 15.5 s, 1.8 s at full speed, gets more than ten times that and gives up long before the 170 s other GPU work once made it take");
        Check(Limit(20, Turbo, true) == 30 && Limit(0.1, LargeV3, true) is >= 30 and < 40 && Limit(30, Medium, true) is >= 30 and < 40,
            "short requests and the smaller models on the GPU get the half-minute floor, a hundred times what 20 s with large-v3-turbo take there");
        Check(Limit(20, Medium, false) == 300 && Limit(0.1, Medium, false) == 300 && Limit(30, Turbo, false) == 300 && Limit(30, LargeV3, false) == 300,
            "on the processor medium and larger models keep the five minutes every request had, more than twenty times the 14 s medium took for 20 s on a fast processor");
        var baseShort = Limit(0.1, Base, false); var baseLong = Limit(30, Base, false);
        Check(baseShort is > 60 and < 100 && Limit(20, Base, false) > 101.9 && baseLong is > 150 and < 300 && baseLong > baseShort,
            $"base on the processor gets {baseShort:0} to {baseLong:0} s, more for more audio: for 20 s of speech more than the 101.9 s a whole desktop step took on a busy test VM, against 1.6 s on a fast processor");
        Check(Limit(30, 100_000_000_000, false) == 300 && Limit(30, 100_000_000_000, true) == 300 && Limit(0, 1_000_000, false) == 30 && Limit(-5, Base, true) == 30,
            "no request gets more than five minutes or less than half a minute, whatever the model and the audio");
        Check(Limit(20, Turbo, true, otherModelLeft: false) == 300 && Limit(15.5, LargeV3, true, otherModelLeft: false) == 300 && Limit(0.1, Base, false, otherModelLeft: false) == 300,
            "a request no other model can take over, a dictation's or the speech model's in a final pass, keeps five minutes: stopped, it would leave no text, and a dictation slowed down by too little GPU memory still finishes");
    }
}
