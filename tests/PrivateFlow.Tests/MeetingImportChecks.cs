using NAudio.Wave;
using PrivateFlow.Core;
using PrivateFlow.Windows;
using static Harness;

// Import recording: a file decoded into the chunk files of a new meeting (MeetingImport.Decode, which the app feeds from Media Foundation
// and these checks from a synthetic WAV), the files and moments it refuses, and an import an earlier run left unfinished.
static class MeetingImportChecks
{
    public static void VerifyMeetingImport()
    {
        var root = Path.Combine(Path.GetTempPath(), "PrivateFlow-import-" + Guid.NewGuid().ToString("N"));
        try
        {
            var archive = new MeetingArchive(Path.Combine(root, "meetings"));
            var recordings = Path.Combine(root, "recordings"); Directory.CreateDirectory(recordings);
            string Wave(string name, float[] samples)
            {
                var path = Path.Combine(recordings, name);
                using (var writer = new WaveFileWriter(path, new WaveFormat(SpeechSegmentation.SampleRate, 16, 1))) writer.WriteSamples(samples, 0, samples.Length);
                return path;
            }
            MeetingDocument Decode(string path, string languages = "en,de", bool retain = false, IProgress<double>? progress = null, CancellationToken token = default)
            {
                using var reader = new WaveFileReader(path);
                return MeetingImport.Decode(archive, path, reader.ToSampleProvider(), reader.TotalTime, languages, retain, progress, token);
            }
            string Refused(Func<MeetingDocument> import)
            {
                try { import(); return ""; }
                catch (ImportRefusedException refused) { return refused.Message; }
            }
            int Meetings() => Directory.EnumerateDirectories(archive.Root).Count();

            // 45 s of a tone whose level rises, so every chunk has its own samples and peak.
            const int Rate = SpeechSegmentation.SampleRate;
            var samples = Enumerable.Range(0, 45 * Rate).Select(index => (float)(0.1 + 0.8 * index / (45.0 * Rate)) * MathF.Sin(index * 0.05f)).ToArray();
            var call = Wave("Supplier call.wav", samples);
            var written = new DateTime(2026, 11, 20, 9, 45, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(call, written);
            var original = File.ReadAllBytes(call);
            var shares = new List<double>();
            var document = Decode(call, progress: new Recorder(shares.Add));
            var stored = archive.Load(document.Id);
            Check(stored.Chunks.Select(chunk => (chunk.File, chunk.Channel, chunk.Offset, chunk.Duration, chunk.Transcribed))
                    .SequenceEqual([("mic-000000.wav", "mic", 0.0, 20.0, false), ("mic-000001.wav", "mic", 20.0, 20.0, false), ("mic-000002.wav", "mic", 40.0, 5.0, false)]),
                $"a 45 s file becomes the chunk files a recorded meeting writes, 20 s each from the start and the rest in the last, none transcribed yet ({string.Join(", ", stored.Chunks.Select(chunk => $"{chunk.File} {chunk.Offset}+{chunk.Duration}"))})");
            var audio = new ChannelAudio(stored.Chunks.Select(chunk => (archive.ChunkPath(stored.Id, chunk.File), chunk.Offset, chunk.Duration)));
            var read = audio.Read(0, audio.Length);
            Check(read.Length == samples.Length && read.Zip(samples).All(pair => Math.Abs(pair.First - pair.Second) < 1e-4),
                "the chunks, read as one channel the way the final pass reads them, hold the file's samples at 16-bit precision");
            var peaks = stored.Chunks.Select((chunk, index) => Math.Round(samples.Skip(index * AudioWindows.ChunkSamples).Take(AudioWindows.ChunkSamples).Max(Math.Abs), 6)).ToArray();
            Check(stored.Chunks.Select(chunk => chunk.Peak ?? -1).Zip(peaks).All(pair => Math.Abs(pair.First - pair.Second) < 1e-4),
                $"each chunk keeps its peak, as a recorded chunk does, within the 16-bit precision of the file ({string.Join(", ", stored.Chunks.Select(chunk => chunk.Peak))})");
            Check(stored is { Title: "Supplier call", ImportedFrom: "Supplier call.wav", Status: "Finalizing", Languages: "en,de", RetainAudio: false, MicrophoneDevice: "", PlaybackDevice: "", Segments.Count: 0 }
                    && stored.Ended == new DateTimeOffset(written) && stored.Started == new DateTimeOffset(written).AddSeconds(-45) && MeetingHistory.Duration(stored) == TimeSpan.FromSeconds(45)
                    && MeetingArchive.SilentChannels(stored).Count == 0,
                $"the meeting takes the file's name as its title, ends when the file was last written and starts its length before, keeps the page's languages and audio choice and names no device, and waits for the final pass ({stored.Started:O} to {stored.Ended:O})");
            Check(shares.Count == 3 && shares.Zip(shares.Skip(1)).All(pair => pair.Second > pair.First) && shares[^1] == 1, $"reading reports the share of the file done after each chunk, up to all of it ({string.Join(", ", shares)})");
            Check(File.Exists(call) && File.ReadAllBytes(call).SequenceEqual(original) && File.GetLastWriteTimeUtc(call) == written
                    && Directory.EnumerateFiles(archive.DirectoryFor(stored.Id)).Select(Path.GetFileName).Order(StringComparer.Ordinal).SequenceEqual(["meeting.json", "mic-000000.wav", "mic-000001.wav", "mic-000002.wav"]),
                "the file stays where it was, unchanged, and the meeting's folder holds the files of a recorded meeting, without a copy of the file or a chunk left half written");
            var kept = Decode(Wave(".wav", samples[..Rate]), languages: "", retain: true);
            Check(kept is { Title: MeetingVocabulary.DefaultTitle, ImportedFrom: ".wav", RetainAudio: true, Languages: SpeechLanguages.Offered },
                "a file name without a name before its extension gives the default title; no languages chosen gives the offered ones; the audio choice to keep it is kept");
            archive.Delete(kept.Id);

            // Retention counts from the import: an old recording is not expired the moment it arrives, and expires its retention days later.
            var oldCall = Wave("Call from last year.wav", samples[..Rate]);
            File.SetLastWriteTimeUtc(oldCall, DateTime.UtcNow.AddDays(-400));
            var importStart = DateTimeOffset.UtcNow;
            var old = Decode(oldCall);
            var importEnd = DateTimeOffset.UtcNow;
            old.Status = "Complete"; archive.Save(old);
            var recorded = new MeetingDocument { Title = "Recorded last year", Status = "Complete", Started = importStart.AddDays(-400), Ended = importStart.AddDays(-400).AddMinutes(30) };
            archive.Save(recorded);
            var storedOld = archive.Load(old.Id);
            Check(storedOld.Imported is { } imported && imported >= importStart && imported <= importEnd && storedOld.Ended < importStart.AddDays(-399)
                    && MeetingArchive.RetentionStart(storedOld) == storedOld.Imported && MeetingArchive.RetentionStart(recorded) == recorded.Ended,
                "an imported meeting keeps the time it was imported in its file next to the recording's own times, and retention counts from the import; a recorded meeting's from its end");
            var expiredNow = archive.Expired(90, DateTimeOffset.UtcNow).Select(document => document.Id).ToArray();
            var expiredLater = archive.Expired(90, DateTimeOffset.UtcNow.AddDays(91)).Select(document => document.Id).ToArray();
            Check(!expiredNow.Contains(old.Id) && expiredNow.Contains(recorded.Id) && expiredLater.Contains(old.Id),
                "an imported recording older than the retention period is not expired when it is imported, only its retention days after the import; a recorded meeting of the same age is expired");
            archive.Delete(old.Id); archive.Delete(recorded.Id);
            MeetingDocument Unfinished(bool imported) => new() { ImportedFrom = imported ? "call.m4a" : "" };
            Same(MeetingArchive.UnfinishedTranscripts([Unfinished(true)]), "it has no transcript yet", "an unfinished imported meeting has no transcript, as nothing transcribes it while it is read");
            Same(MeetingArchive.UnfinishedTranscripts([Unfinished(true), Unfinished(true)]), "they have no transcripts yet", "unfinished imported meetings have no transcripts");
            Same(MeetingArchive.UnfinishedTranscripts([Unfinished(false)]), "its transcript is only the live preview, which can miss parts", "an unfinished recorded meeting has its live preview");
            Same(MeetingArchive.UnfinishedTranscripts([Unfinished(false), Unfinished(true)]), "their transcripts are only the live preview, which can miss parts, or none yet for an imported recording",
                "unfinished recorded and imported meetings together say which have a live preview");

            var meetings = Meetings();
            Same(Refused(() => Decode(Wave("empty.wav", []))), "“empty.wav” holds no audio.", "a file without audio is refused");
            Same(Refused(() => Decode(Wave("silence.wav", new float[3 * Rate]))), "“silence.wav” is silent, so there is nothing to transcribe.", "a silent file is refused");
            Same(Refused(() => Decode(Wave("hum.wav", Enumerable.Repeat(SilenceWatch.Threshold / 2, 3 * Rate).ToArray()))), "“hum.wav” is silent, so there is nothing to transcribe.",
                "a file below the silence level of a microphone is refused as silent");
            Same(Refused(() => MeetingImport.Decode(archive, Path.Combine(recordings, "broken.mp3"), new FailingSamples(samples[..AudioWindows.ChunkSamples]), TimeSpan.FromMinutes(1), "en", false, null, CancellationToken.None)),
                "“broken.mp3” could not be read as audio: Damaged frame.", "a file whose decoding fails after its first chunk is refused with the decoder's reason");
            using (var cancellation = new CancellationTokenSource())
            {
                var cancelled = false;
                try { Decode(call, progress: new Recorder(_ => cancellation.Cancel()), token: cancellation.Token); }
                catch (OperationCanceledException) { cancelled = true; }
                Check(cancelled, "a cancel while the file is read ends the import");
            }
            Check(Meetings() == meetings && archive.List().Select(listed => listed.Id).SequenceEqual([stored.Id]), "a refused or cancelled import leaves no meeting and no audio behind");
            Same(MeetingImport.Unreadable(Path.Combine(recordings, "call.m4a"), "The data is invalid."), "“call.m4a” could not be read as audio: The data is invalid.",
                "a file that cannot be opened is named without its folder");
            Same(MeetingImport.NoSpeech("call.m4a"), "No speech was found in “call.m4a”, so nothing was imported.", "a file whose final pass finds no speech is refused");

            string? Busy(bool capturing = false, bool finishing = false, bool dictation = false, bool operation = false, bool updating = false) =>
                MeetingImport.Refusal(capturing, finishing, dictation, operation, updating);
            Check(Busy() is null, "an import starts while no meeting records or is finished, no dictation, setup, check or model removal and no update runs");
            Same(Busy(capturing: true) ?? "", "A meeting is recording. Stop it first, then import the recording.", "an import is refused while a meeting records");
            Same(Busy(finishing: true) ?? "", "A meeting transcript is being finished. Import the recording once it is saved.", "an import is refused while a final pass runs, such as another import");
            Same(Busy(capturing: true, updating: true) ?? "", UpdateGate.StartRefusal, "an import is refused while an update runs, as a meeting start is");
            Same(Busy(dictation: true) ?? "", "Dictation is running. Import the recording once it has finished.",
                "an import is refused while a dictation runs, as the meeting shortcut is, also one started while the file was being picked");
            Same(Busy(operation: true) ?? "", "A setup, check or model removal is running under Settings. Import the recording once it has finished.",
                "an import is refused while a setup, a check or a model removal runs, as the meeting shortcut is");

            // Damaged audio: NaN and infinity become silence in the chunk and its peak, as in a recorded meeting, so the meeting still saves.
            var damaged = Path.Combine(recordings, "Damaged.wav");
            using (var writer = new WaveFileWriter(damaged, WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1)))
                writer.WriteSamples([.. samples[..Rate], float.NaN, float.PositiveInfinity, float.NegativeInfinity, 2f, -3f, 0.25f], 0, Rate + 6);
            var withDamage = Decode(damaged); var damagedStored = archive.Load(withDamage.Id);
            var damagedSamples = new ChannelAudio([(archive.ChunkPath(withDamage.Id, "mic-000000.wav"), 0, damagedStored.Chunks[0].Duration)]).Read(0, Rate + 6);
            Check(damagedStored.Chunks is [{ Peak: 1 }] && damagedSamples[Rate..].Zip(new[] { 0f, 0f, 0f, 1f, -1f, 0.25f }).All(pair => Math.Abs(pair.First - pair.Second) < 1e-3),
                $"a float file with NaN and infinity is imported: those samples are silence, samples beyond full scale are full scale, and the peak is 1 ({string.Join(", ", damagedSamples[Rate..])})");
            archive.Delete(withDamage.Id);

            // Recordings at other rates and channel counts go through the app's conversion to 16 kHz mono into the chunks sample by sample as
            // the conversion gives them read a tenth of a second at a time from the start of a buffer: below 16 kHz, NAudio's resampler
            // filters the start of the buffer it fills whatever the offset.
            foreach (var (rate, channels) in new[] { (8000, 1), (48000, 2) })
            {
                var converted = Path.Combine(recordings, $"Call at {rate} Hz.wav");
                using (var writer = new WaveFileWriter(converted, new WaveFormat(rate, 16, channels)))
                    for (var frame = 0; frame < 25 * rate; frame++)
                        for (var channel = 0; channel < channels; channel++)
                            writer.WriteSample((float)(0.3 * Math.Sin(2 * Math.PI * 440 * (channel + 1) * frame / rate) + 0.2 * Math.Sin(2 * Math.PI * 3100 * frame / rate)));
                MeetingDocument import;
                using (var reader = new WaveFileReader(converted))
                    import = MeetingImport.Decode(archive, converted, WhisperEngine.Mono16Khz(reader.ToSampleProvider()), reader.TotalTime, "en", false, null, CancellationToken.None);
                var expected = new List<float>();
                using (var reader = new WaveFileReader(converted))
                {
                    var conversion = WhisperEngine.Mono16Khz(reader.ToSampleProvider()); var block = new float[Rate / 10];
                    for (int got; (got = conversion.Read(block, 0, block.Length)) > 0;) expected.AddRange(block.AsSpan(0, got));
                }
                var chunks = new ChannelAudio(import.Chunks.Select(chunk => (archive.ChunkPath(import.Id, chunk.File), chunk.Offset, chunk.Duration)));
                var chunkSamples = chunks.Read(0, chunks.Length);
                var wrong = chunkSamples.Zip(expected).Count(pair => Math.Abs(pair.First - pair.Second) > 1e-4);
                Check(import.Chunks.Count == 2 && chunkSamples.Length == expected.Count && wrong == 0,
                    $"a {channels}-channel recording at {rate} Hz is imported as the conversion to 16 kHz mono gives it ({wrong} of {expected.Count} samples differ)");
                archive.Delete(import.Id);
            }

            // Damaged headers and long files are refused before any audio is written, and the file is read a tenth of a second at a time.
            string Header(string name, int channels, int rate)
            {
                var path = Path.Combine(recordings, name);
                using var writer = new BinaryWriter(File.Create(path));
                var data = new byte[channels * 2 * 16];
                writer.Write("RIFF"u8); writer.Write(36 + data.Length); writer.Write("WAVEfmt "u8); writer.Write(16); writer.Write((short)1); writer.Write((short)channels);
                writer.Write(rate); writer.Write(rate * channels * 2); writer.Write((short)(channels * 2)); writer.Write((short)16); writer.Write("data"u8); writer.Write(data.Length); writer.Write(data);
                return path;
            }
            string Opened(string path, Func<TimeSpan>? length = null)
            {
                using var reader = new WaveFileReader(path);
                try { MeetingImport.Open(path, reader.ToSampleProvider(), length ?? (() => reader.TotalTime), source => source); return ""; }
                catch (ImportRefusedException refused) { return refused.Message; }
            }
            meetings = Meetings();
            Same(Opened(Header("No rate.wav", 1, 0)), "“No rate.wav” could not be read as audio: its header gives 1 channels at 0 Hz, which no recording has.",
                "a header with a sample rate of 0 is refused, which made its length overflow");
            Same(Opened(Header("Many channels.wav", 3000, Rate)), "“Many channels.wav” could not be read as audio: its header gives 3000 channels at 16000 Hz, which no recording has.",
                "a header with 3000 channels is refused, which made the conversion to mono hold gigabytes");
            Check(Opened(Header("Eight channels.wav", 8, 48000)) == "", "a header of a real recording, 8 channels at 48 kHz, is opened");
            Same(Opened(call, () => TimeSpan.FromHours(9)), "“Supplier call.wav” is longer than 8 hours, the longest recording Private Flow imports.", "a file longer than 8 hours is refused by its length");
            Same(Opened(call, () => throw new OverflowException("TimeSpan overflowed because the duration is too long.")),
                "“Supplier call.wav” could not be read as audio: TimeSpan overflowed because the duration is too long.", "a length the header cannot give is refused");
            Same(Refused(() => { using var reader = new WaveFileReader(call); return MeetingImport.Decode(archive, call, reader.ToSampleProvider(), TimeSpan.Zero, "en", false, null, CancellationToken.None, TimeSpan.FromSeconds(30)); }),
                "“Supplier call.wav” is longer than 8 hours, the longest recording Private Flow imports.", "a file found longer than the limit while it is read is refused, also when its header gave no length");
            var requests = new List<int>();
            using (var reader = new WaveFileReader(call)) archive.Delete(MeetingImport.Decode(archive, call, new Requests(reader.ToSampleProvider(), requests), reader.TotalTime, "en", false, null, CancellationToken.None).Id);
            Check(requests.Count > 0 && requests.Max() <= Rate / 10, $"the file is read at most a tenth of a second at a time, so a header with many channels cannot make one read hold gigabytes (largest {requests.Max()} samples)");
            Check(Meetings() == meetings, "a refused header or length leaves no meeting");

            // An import a crash ended while the file was read holds part of it: it goes at the next start. One that had all of it waits as an
            // unfinished meeting, as a recorded one does.
            MeetingDocument Imported(string status)
            {
                var document = new MeetingDocument { Status = status, ImportedFrom = "long call.m4a" }; archive.Save(document);
                File.WriteAllBytes(archive.ChunkPath(document.Id, "mic-000000.wav"), File.ReadAllBytes(archive.ChunkPath(stored.Id, "mic-000002.wav")));
                return document;
            }
            var interrupted = Imported(MeetingArchive.Importing);
            var listed = archive.List();
            Check(archive.DeleteDiscardedImports(listed) is null && !Directory.Exists(archive.DirectoryFor(interrupted.Id)) && listed.Select(found => found.Id).SequenceEqual([stored.Id])
                    && archive.Unfinished(listed).Select(found => found.Document.Id).SequenceEqual([stored.Id]),
                "at start, an import an earlier run left while reading the file is deleted with its audio and leaves the list; one with all of its audio stays unfinished to be finished");
            Check(MeetingArchive.UnfinishedReasonText(interrupted).StartsWith("Private Flow ended while importing it"), "an interrupted import that could not be deleted says why it holds only part of the file");

            // A discarded import whose audio cannot be deleted now, such as while a scanner holds it, whatever stage it reached: read,
            // finished with an error, or finished without speech. It is hidden at once and deleted once its audio is free, at the next start.
            var stages = new[] { MeetingArchive.Importing, "Finalizing", "Interrupted", "Complete" }.Select(Imported).ToArray();
            var holds = stages.Select(stage => Hold(archive, stage.Id)).ToArray();
            foreach (var stage in stages) MeetingImport.Discard(archive, stage);
            var waiting = archive.List();
            var failure = archive.DeleteDiscardedImports(waiting);
            Check(failure is { Length: > 0 } && stages.All(stage => archive.Discarded().Contains(stage.Id) && archive.AudioBytes(stage.Id) > 0)
                    && waiting.Select(found => found.Id).SequenceEqual([stored.Id]) && archive.Unfinished().Count == 1,
                $"a discarded import that cannot be deleted is marked as one to delete, whatever stage it reached, and neither History nor the unfinished meetings show it ({failure})");
            foreach (var hold in holds) hold.Dispose();
            Check(archive.DeleteDiscardedImports(archive.List()) is null && stages.All(stage => !Directory.Exists(archive.DirectoryFor(stage.Id))) && archive.Discarded().Count == 0
                    && archive.List().Select(found => found.Id).SequenceEqual([stored.Id]),
                "once its audio is free, the next start deletes each discarded import with its audio, and then its mark");

            // A reader such as a scanner holds the meeting file open while the import is cancelled in its final pass, alone or with a chunk: the
            // file can be neither saved nor deleted, yet the import stays hidden, a start says it is not deleted, and the first start after
            // they are free deletes it with its audio.
            foreach (var withChunk in new[] { false, true })
            {
                var cancelled = Imported("Finalizing");
                var holding = withChunk ? new[] { HoldManifest(archive, cancelled.Id), Hold(archive, cancelled.Id) } : [HoldManifest(archive, cancelled.Id)];
                MeetingImport.Discard(archive, cancelled);
                var restarted = new MeetingArchive(archive.Root); var shown = restarted.List(); var notDeleted = restarted.DeleteDiscardedImports(shown);
                var (held, are) = withChunk ? ("its meeting file and a chunk", "are") : ("its meeting file", "is");
                Check(notDeleted is { Length: > 0 } && Directory.Exists(archive.DirectoryFor(cancelled.Id)) && shown.Select(found => found.Id).SequenceEqual([stored.Id])
                        && restarted.Unfinished().Select(found => found.Document.Id).SequenceEqual([stored.Id]),
                    $"an import cancelled while {held} {are} held open is hidden from History and the unfinished meetings at the next start, which says it was not deleted ({notDeleted})");
                foreach (var hold in holding) hold.Dispose();
                restarted = new MeetingArchive(archive.Root); shown = restarted.List();
                Check(restarted.DeleteDiscardedImports(shown) is null && !Directory.Exists(archive.DirectoryFor(cancelled.Id)) && !Directory.EnumerateFiles(archive.Root).Any()
                        && shown.Select(found => found.Id).SequenceEqual([stored.Id]),
                    $"once {held} {are} free, the next start deletes that import with its audio and leaves no mark behind");
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    // Keeps a meeting's audio from being deleted: held open as a scanner holds it on Windows, a link the archive refuses to follow elsewhere.
    private static IDisposable Hold(MeetingArchive archive, string meetingId)
    {
        if (OperatingSystem.IsWindows()) return new FileStream(archive.ChunkPath(meetingId, "mic-000000.wav"), FileMode.Open, FileAccess.Read, FileShare.None);
        var link = Path.Combine(archive.DirectoryFor(meetingId), "held");
        Directory.CreateSymbolicLink(link, Path.GetTempPath());
        return new Release(() => Directory.Delete(link));
    }
    // Keeps a meeting file from being replaced or deleted while it can still be read: open as a reader such as a scanner holds it on
    // Windows, a link where its next save would be written elsewhere.
    private static IDisposable HoldManifest(MeetingArchive archive, string meetingId)
    {
        var manifest = Path.Combine(archive.DirectoryFor(meetingId), "meeting.json");
        if (OperatingSystem.IsWindows()) return new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.Read);
        var link = manifest + ".partial";
        File.CreateSymbolicLink(link, manifest);
        return new Release(() => File.Delete(link));
    }
    private sealed class Release(Action release) : IDisposable { public void Dispose() => release(); }

    // Records how many samples each read asks for.
    private sealed class Requests(ISampleProvider source, List<int> counts) : ISampleProvider
    {
        public WaveFormat WaveFormat => source.WaveFormat;
        public int Read(float[] buffer, int offset, int count) { counts.Add(count); return source.Read(buffer, offset, count); }
    }

    private sealed class Recorder(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    // A decoder that hands out one chunk and then fails, as Media Foundation does on a damaged frame.
    private sealed class FailingSamples(float[] first) : ISampleProvider
    {
        private bool served;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SpeechSegmentation.SampleRate, 1);
        public int Read(float[] buffer, int offset, int count)
        {
            if (served) throw new IOException("Damaged frame.");
            served = true;
            var length = Math.Min(count, first.Length);
            Array.Copy(first, 0, buffer, offset, length);
            return length;
        }
    }
}
