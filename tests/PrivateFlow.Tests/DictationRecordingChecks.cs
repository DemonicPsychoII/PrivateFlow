using PrivateFlow.Core;
using static Harness;

static class DictationRecordingChecks
{
    internal static async Task Verify()
    {
        var folder = Directory.CreateTempSubdirectory("PrivateFlow-recording-").FullName;
        try
        {
            var input = new AudioWindows { KeepShortTail = true };
            var recording = new DictationRecording(false);
            var collect = recording.CollectAsync(input.Chunks, CancellationToken.None);
            short[] samples = [short.MinValue, -1, .. new short[AudioWindows.ChunkSamples], 1, short.MaxValue];
            foreach (var sample in samples[..^2]) input.Add(sample / 32768f);
            recording.Switch();
            foreach (var sample in samples[^2..]) input.Add(sample / 32768f);
            input.Finish(null);
            await collect;
            var path = recording.Save(folder, CancellationToken.None);
            var bytes = File.ReadAllBytes(path);
            Check(Path.IsPathFullyQualified(path) && bytes.Length == 44 + samples.Length * 2
                && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) && BitConverter.ToInt32(bytes, 4) == bytes.Length - 8
                && bytes.AsSpan(8, 8).SequenceEqual("WAVEfmt "u8) && BitConverter.ToInt32(bytes, 16) == 16
                && BitConverter.ToInt16(bytes, 20) == 1 && BitConverter.ToInt16(bytes, 22) == 1 && BitConverter.ToInt32(bytes, 24) == 16000
                && BitConverter.ToInt32(bytes, 28) == 32000 && BitConverter.ToInt16(bytes, 32) == 2 && BitConverter.ToInt16(bytes, 34) == 16
                && bytes.AsSpan(36, 4).SequenceEqual("data"u8) && BitConverter.ToInt32(bytes, 40) == samples.Length * 2
                && samples.Select((sample, index) => sample == BitConverter.ToInt16(bytes, 44 + index * 2)).All(match => match),
                "one PCM WAV preserves every microphone sample, silence and audio on both sides of a mid-recording switch");
            try { recording.ForRecognition(); Check(false, "WAV cannot reach recognition"); }
            catch (InvalidOperationException) { Check(true, "WAV never releases its audio for recognition"); }

            var tail = new AudioWindows { KeepShortTail = true };
            tail.Add(0); tail.Add(0); tail.Finish(null);
            var silent = new DictationRecording(true);
            await silent.CollectAsync(tail.Chunks, CancellationToken.None);
            var other = silent.Save(folder, CancellationToken.None);
            Check(path != other && new FileInfo(other).Length == 48, "a second, silent, sub-10 ms WAV gets a distinct name and keeps its tail");
            try { silent.Save(path, CancellationToken.None); Check(false, "a file cannot be the recordings folder"); }
            catch (IOException) { Check(File.ReadAllBytes(path).SequenceEqual(bytes), "a blocked folder leaves previous audio untouched"); }
            var retried = silent.Save(folder, CancellationToken.None);
            Check(File.ReadAllBytes(retried).SequenceEqual(File.ReadAllBytes(other)), "a failed WAV save can retry with the entire recording");
            File.Delete(retried);
            try { silent.Save(folder, new CancellationToken(true)); Check(false, "cancel stops the save"); }
            catch (OperationCanceledException) { Check(true, "cancel stops the save"); }
            try { new DictationRecording(true).Save(folder, CancellationToken.None); Check(false, "missing samples cannot create a WAV"); }
            catch (InvalidOperationException) { Check(true, "missing samples cannot create a WAV"); }
            recording.Switch();
            try { recording.Save(folder, CancellationToken.None); Check(false, "text mode cannot persist audio"); }
            catch (InvalidOperationException) { Check(true, "text mode cannot persist audio"); }
            var replay = new List<float>();
            await foreach (var window in recording.ForRecognition().ReadAllAsync()) replay.AddRange(window.Samples);
            Check(replay.SequenceEqual(samples.Select(sample => sample / 32768f)) && Directory.GetFiles(folder).Length == 2,
                "switching back to text replays all windows exactly once and unsuccessful saves leave no temporary files");
            Check(DictationTable.RecordingInsertion(false, true) == DictationInsertion.CopyPath
                && DictationTable.RecordingInsertion(true, true) == DictationInsertion.Paste
                && DictationTable.RecordingInsertion(false, false) == DictationInsertion.PasteRefused
                && DictationTable.RecordingInsertion(true, false) == DictationInsertion.PasteRefused,
                "manual insertion copies only the path and diagnostic runs never paste or copy");
            var policy = new DictationPolicy();
            var target = new FocusTarget(1, 2, 3, false, PasswordField.No);
            var session = policy.Begin(target);
            Check(policy.CanInsert(session, target, false, path) && !policy.CanInsert(session, target with { Window = 4 }, false, path)
                && !policy.CanInsert(session, target with { OwnWindow = true }, false, path)
                && !policy.CanInsert(session, target with { Password = PasswordField.Yes }, false, path)
                && !policy.CanInsert(session, target, true, path)
                && DictationTable.CopiesWhenNotPasted(DictationInsertion.Paste)
                && !DictationTable.CopiesWhenNotPasted(DictationInsertion.Paste, true),
                "automatic path delivery requires the same safe target and leaves an unreadable clipboard alone");
            policy.Cancel();
            Check(!policy.CanInsert(session, target, false, path), "cancelled sessions cannot paste a saved path");
        }
        finally { Directory.Delete(folder, true); }
    }
}
