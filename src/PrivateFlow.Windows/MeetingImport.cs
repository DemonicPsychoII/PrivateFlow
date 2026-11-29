using System.IO;
using NAudio.Wave;
using PrivateFlow.Core;

namespace PrivateFlow.Windows;

// A file that is not imported, with the reason the card on the Meetings page gives.
internal sealed class ImportRefusedException(string message) : Exception(message);

// A meeting's chunk file as capture and import write it: 16-bit mono WAV at 16 kHz, flushed to the disk before it takes its name, so
// a crash leaves either a whole chunk or a .partial one.
internal static class MeetingChunkFile
{
    public static MeetingChunk Write(MeetingArchive archive, string meetingId, string channel, int number, double offset, float[] samples, int count)
    {
        if (new DriveInfo(Path.GetPathRoot(archive.Root)!).AvailableFreeSpace < 256 * 1024 * 1024) throw new IOException("less than 256 MB free disk space.");
        var name = $"{channel}-{number:D6}.wav"; var file = archive.ChunkPath(meetingId, name); var partial = file + ".partial";
        var peak = 0f;
        using (var writer = new WaveFileWriter(partial, new WaveFormat(SpeechSegmentation.SampleRate, 16, 1)))
            for (var index = 0; index < count; index++)
            {
                // A damaged file or a driver can deliver NaN or infinity, which 16-bit audio cannot hold and the meeting file cannot save as a peak.
                var sample = float.IsFinite(samples[index]) ? Math.Clamp(samples[index], -1f, 1f) : 0f;
                peak = Math.Max(peak, Math.Abs(sample)); writer.WriteSample(sample);
            }
        using (var durable = new FileStream(partial, FileMode.Open, FileAccess.Write, FileShare.None)) durable.Flush(true);
        File.Move(partial, file);
        return new MeetingChunk { File = name, Channel = channel, Offset = offset, Duration = count / (double)SpeechSegmentation.SampleRate, Peak = Math.Round(peak, 6) };
    }
}

// A recording the user already has, made a meeting on this PC: its audio decoded into the chunk files a recorded meeting writes, so the
// final pass, History, search and notes treat it as one. The file itself is only read.
internal static class MeetingImport
{
    // The label of an imported recording's rows: its one channel holds everyone, so no row is known to be the user's.
    public const string Speaker = "Speaker";
    // The share of the progress bar for reading the file; the final pass takes the rest.
    public const double ReadingShare = 0.05;
    // Media Foundation reads these on Windows besides WAV, also the sound of a video recording.
    public const string FileFilter = "Recordings|*.wav;*.mp3;*.m4a;*.mp4;*.wma;*.flac;*.aac|All files|*.*";
    private const string Channel = "mic";
    // The longest recording imported: a whole working day of meetings, about 0.9 GB of chunks.
    public static readonly TimeSpan Longest = TimeSpan.FromHours(8);
    // Above these a header describes no recording; the conversion to 16 kHz mono would read that many channels at that rate.
    private const int MostChannels = 32, HighestSampleRate = 384_000;
    // The file is read a tenth of a second at a time, so what one read holds stays small at any rate and channel count.
    private const int ReadSamples = SpeechSegmentation.SampleRate / 10;

    // Why an import cannot start now, or null when it can: it waits for what a meeting start waits for.
    public static string? Refusal(bool capturing, bool finishing, bool dictationActive, bool otherOperation, bool updating) =>
        updating ? UpdateGate.StartRefusal
        : capturing ? "A meeting is recording. Stop it first, then import the recording."
        : finishing ? "A meeting transcript is being finished. Import the recording once it is saved."
        : dictationActive ? "Dictation is running. Import the recording once it has finished."
        : otherOperation ? "A setup, check or model removal is running under Settings. Import the recording once it has finished."
        : null;
    public static string Unreadable(string path, string reason) => $"“{Path.GetFileName(path)}” could not be read as audio: {reason}";
    public static string NoSpeech(string path) => $"No speech was found in “{Path.GetFileName(path)}”, so nothing was imported.";
    public static string TooLong(string path) => $"“{Path.GetFileName(path)}” is longer than {Longest.TotalHours:0} hours, the longest recording Private Flow imports.";
    public static string Reading(string path) => $"Reading “{Path.GetFileName(path)}”";

    // The audio of an opened file as 16 kHz mono and its length, or a refusal: a header with no sample rate or more channels than a
    // recording has, a length the header cannot give or one above Longest.
    public static (ISampleProvider Samples, TimeSpan Length) Open(string path, ISampleProvider source, Func<TimeSpan> length, Func<ISampleProvider, ISampleProvider> mono16Khz)
    {
        var format = source.WaveFormat;
        if (format.SampleRate is < 1 or > HighestSampleRate || format.Channels is < 1 or > MostChannels)
            throw new ImportRefusedException(Unreadable(path, $"its header gives {format.Channels} channels at {format.SampleRate} Hz, which no recording has."));
        TimeSpan total; ISampleProvider samples;
        try { total = length(); samples = mono16Khz(source); }
        catch (Exception ex) { throw new ImportRefusedException(Unreadable(path, ex.Message)); }
        if (total > Longest) throw new ImportRefusedException(TooLong(path));
        return (samples, total);
    }

    // Decodes samples, the file at path as 16 kHz mono, into the chunks of a new meeting titled after the file. The meeting ends when the
    // file was last written and starts its length before; its retention counts from now, the import. It is saved as Importing while the file is read and as Finalizing once it has
    // all of it, for the final pass. A refusal, a cancel or a failure leaves no meeting. progress gets the share read, 0 to 1, of length.
    // A file that turns out longer than longest, Longest unless the checks pass less, is refused. template is the notes template chosen on
    // the Meetings page; without one the meeting has the general notes.
    public static MeetingDocument Decode(MeetingArchive archive, string path, ISampleProvider samples, TimeSpan length, string languages, bool retainAudio,
        IProgress<double>? progress, CancellationToken token, TimeSpan? longest = null, string? template = null)
    {
        var name = Path.GetFileName(path); var title = Path.GetFileNameWithoutExtension(path).Trim();
        var ended = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
        var mostSamples = (long)(longest ?? Longest).TotalSeconds * SpeechSegmentation.SampleRate;
        var document = new MeetingDocument
        {
            Title = title.Length > 0 ? title : MeetingVocabulary.DefaultTitle, Status = MeetingArchive.Importing, RetainAudio = retainAudio, ImportedFrom = name, Imported = DateTimeOffset.UtcNow,
            Template = NotesTemplates.Find(template)?.Id ?? NotesTemplates.GeneralId,
            Languages = string.Join(",", SpeechLanguages.Parse(languages)) is { Length: > 0 } chosen ? chosen : SpeechLanguages.Offered
        };
        archive.Save(document);
        try
        {
            var buffer = new float[AudioWindows.ChunkSamples]; long total = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var filled = Fill(samples, buffer, path, token);
                if (filled == 0) break;
                if (total + filled > mostSamples) throw new ImportRefusedException(TooLong(path));
                document.Chunks.Add(MeetingChunkFile.Write(archive, document.Id, Channel, document.Chunks.Count, total / (double)SpeechSegmentation.SampleRate, buffer, filled));
                total += filled;
                progress?.Report(length > TimeSpan.Zero ? Math.Min(1, total / (double)SpeechSegmentation.SampleRate / length.TotalSeconds) : 0);
            }
            if (total == 0) throw new ImportRefusedException($"“{name}” holds no audio.");
            if (document.Chunks.All(chunk => chunk.Peak < SilenceWatch.Threshold)) throw new ImportRefusedException($"“{name}” is silent, so there is nothing to transcribe.");
            document.Ended = ended; document.Started = ended.AddSeconds(-total / (double)SpeechSegmentation.SampleRate); document.Status = "Finalizing";
            archive.Save(document);
            return document;
        }
        catch { Discard(archive, document); throw; }
    }
    // A meeting the import does not keep goes with its audio, whatever stage it reached. It is marked discarded first, which hides it, so
    // one that cannot be deleted now, such as while a scanner holds its meeting file or audio, is deleted later (MeetingArchive.DeleteDiscardedImports).
    public static void Discard(MeetingArchive archive, MeetingDocument document)
    {
        try { archive.MarkDiscarded(document.Id); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        try { archive.DeleteDiscarded(document.Id); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
    }
    private static int Fill(ISampleProvider samples, float[] buffer, string path, CancellationToken token)
    {
        // Each read fills a buffer of its own from its start, as WhisperEngine.Mono16Khz needs.
        var block = new float[ReadSamples]; var filled = 0;
        try
        {
            for (int read; filled < buffer.Length && (read = samples.Read(block, 0, Math.Min(ReadSamples, buffer.Length - filled))) > 0;)
            { Array.Copy(block, 0, buffer, filled, read); filled += read; token.ThrowIfCancellationRequested(); }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw new ImportRefusedException(Unreadable(path, ex.Message)); }
        return filled;
    }
}
