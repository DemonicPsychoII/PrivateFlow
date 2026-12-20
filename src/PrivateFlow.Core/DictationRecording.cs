using System.Threading.Channels;

namespace PrivateFlow.Core;

// Switchable dictations keep microphone windows only in memory until Stop chooses exactly one destination.
public sealed class DictationRecording(bool waveFile)
{
    private readonly List<AudioChunk> windows = [];
    public bool WaveFile { get; private set; } = waveFile;
    public void Switch() => WaveFile = !WaveFile;
    public async Task CollectAsync(ChannelReader<AudioChunk> input, CancellationToken token)
    {
        await foreach (var chunk in input.ReadAllAsync(token)) windows.Add(chunk);
    }

    public ChannelReader<AudioChunk> ForRecognition()
    {
        if (WaveFile) throw new InvalidOperationException("Audio-only recordings cannot be transcribed.");
        var chunks = Channel.CreateUnbounded<AudioChunk>(new() { SingleWriter = true, SingleReader = true });
        foreach (var chunk in windows) chunks.Writer.TryWrite(chunk);
        chunks.Writer.Complete();
        windows.Clear();
        return chunks.Reader;
    }

    public static DirectoryInfo OpenFolder(string folder)
    {
        var directory = new DirectoryInfo(Path.GetFullPath(folder));
        if (directory.Parent is { Exists: true } parent && parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("The recording data folder cannot be a link or junction.");
        directory.Create();
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("The Recordings folder must be a local folder without a link or junction.");
        return directory;
    }

    public string Save(string folder, CancellationToken token)
    {
        if (!WaveFile) throw new InvalidOperationException("Text dictations cannot write a recording.");
        token.ThrowIfCancellationRequested();
        var samples = windows.Sum(chunk => (long)chunk.Samples.Length);
        if (samples == 0) throw new InvalidOperationException("The microphone supplied no audio.");
        if (samples > (uint.MaxValue - 36) / 2) throw new IOException("The recording exceeds the WAV file size limit.");
        var directory = OpenFolder(folder);
        var path = Path.Combine(directory.FullName, $"Recording-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.wav");
        var partial = path + ".partial";
        using var buffer = new MemoryStream(44);
        var bytes = (uint)(samples * 2);
        using (var header = new BinaryWriter(buffer, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            header.Write("RIFF"u8); header.Write(36u + bytes); header.Write("WAVEfmt "u8); header.Write(16);
            header.Write((short)1); header.Write((short)1); header.Write(16000); header.Write(32000);
            header.Write((short)2); header.Write((short)16); header.Write("data"u8); header.Write(bytes);
        }
        var created = false;
        try
        {
            using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                buffer.Position = 0;
                buffer.CopyTo(file);
                var pcm = new byte[8192];
                foreach (var window in windows)
                    for (int index = 0; index < window.Samples.Length;)
                    {
                        token.ThrowIfCancellationRequested();
                        var count = Math.Min(pcm.Length / 2, window.Samples.Length - index);
                        for (var offset = 0; offset < count; offset++)
                        {
                            var sample = (short)Math.Clamp(MathF.Round(window.Samples[index++] * 32768), short.MinValue, short.MaxValue);
                            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(offset * 2), sample);
                        }
                        file.Write(pcm, 0, count * 2);
                    }
                file.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(partial, path);
            created = false;
            return path;
        }
        finally { if (created) File.Delete(partial); }
    }
}
