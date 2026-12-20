using System.IO.Compression;
using System.Text.Json;

namespace PrivateFlow.Core;

public sealed partial class MeetingArchive
{
    private static void ValidateRetainedAudio(MeetingDocument document, IEnumerable<string> names)
    {
        if (!document.RetainAudio) return;
        var available = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (document.Chunks.Any(chunk => !available.Contains(chunk.File)))
            throw new InvalidDataException("Retained meeting audio is missing. Restore the missing WAV from an intact copy and try again.");
    }

    private static void ValidateScreenshot(Stream picture)
    {
        Span<byte> header = stackalloc byte[16];
        Span<byte> end = stackalloc byte[12];
        if (picture.Length < 57) throw new InvalidDataException("Incomplete screenshot in backup.");
        picture.ReadExactly(header);
        picture.Seek(-end.Length, SeekOrigin.End);
        picture.ReadExactly(end);
        if (!header.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82 })
            || !end.SequenceEqual(new byte[] { 0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130 }))
            throw new InvalidDataException("Invalid screenshot in backup.");
    }

    public void CleanInterruptedRestores()
    {
        EnsurePlain(Root);
        foreach (var marker in Directory.EnumerateFiles(Root, ".restore-*.lock"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(marker)[".restore-".Length..], "N", out _)) continue;
            EnsurePlain(marker);
            var staging = marker[..^".lock".Length];
            try
            {
                using var lease = File.Open(marker, FileMode.Open, FileAccess.Read, FileShare.None);
                if (lease.Length != 0) continue;
                RemoveStaging(staging);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) == 32 || OperatingSystem.IsLinux() && ex.HResult == 11) { continue; }
            File.Delete(marker);
        }
    }

    private static void RemoveStaging(string staging)
    {
        if (!Directory.Exists(staging)) return;
        EnsurePlain(staging);
        VerifyTree(staging);
        Directory.Delete(staging, true);
    }

    // Restore into a new identity so a backup can never overwrite the meeting it came from.
    public MeetingDocument Restore(string backup, CancellationToken token = default)
    {
        using var input = File.OpenRead(backup);
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Leave room for the rewritten manifest and other writes while restoring.
        var available = new DriveInfo(Path.GetPathRoot(Root)!).AvailableFreeSpace - 128L * 1024 * 1024;
        foreach (var entry in zip.Entries)
        {
            if (!names.Add(entry.FullName) || entry.Name != entry.FullName || entry.FullName.Contains('\\') ||
                entry.FullName.Contains('/') || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000)
                throw new InvalidDataException("This backup contains an unexpected path or duplicate file.");
            // WindowCapture limits each dimension to 16384 pixels. Allow four bytes per pixel plus PNG overhead.
            if (MeetingMarks.IsScreenshotName(entry.FullName) && entry.Length > 16384L * 16384 * 4 + 16 * 1024 * 1024)
                throw new InvalidDataException("A screenshot exceeds the maximum capture size.");
            if (entry.Length > available) throw new IOException("There is not enough free space to restore this backup.");
            available -= entry.Length;
        }
        var record = zip.GetEntry("meeting.json") ?? throw new InvalidDataException("The backup has no meeting record.");
        if (record.Length > 64 * 1024 * 1024) throw new InvalidDataException("The meeting record is too large.");
        EnsurePlain(Root);
        var staging = Path.Combine(Root, ".restore-" + Guid.NewGuid().ToString("N"));
        var marker = staging + ".lock";
        using var lease = File.Open(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            var temporary = new MeetingArchive(staging);
            static void Copy(ZipArchiveEntry entry, string destination, CancellationToken token)
            {
                using var source = entry.Open();
                using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                var buffer = new byte[81920];
                long remaining = entry.Length;
                while (remaining > 0)
                {
                    token.ThrowIfCancellationRequested();
                    var count = source.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                    if (count == 0) throw new InvalidDataException("A backup entry is incomplete.");
                    output.Write(buffer, 0, count);
                    remaining -= count;
                }
                if (source.ReadByte() != -1) throw new InvalidDataException("A backup entry exceeds its declared size.");
                output.Flush(true);
            }
            var manifest = Path.Combine(staging, "meeting.json");
            Copy(record, manifest, token);
            using var parsed = JsonDocument.Parse(File.ReadAllBytes(manifest));
            if (!parsed.RootElement.TryGetProperty("Id", out var identity) || identity.GetString() is not { } id)
                throw new InvalidDataException("Invalid meeting record.");
            var directory = temporary.DirectoryFor(id);
            Directory.CreateDirectory(directory);
            File.Move(manifest, Path.Combine(directory, "meeting.json"));
            var document = temporary.Load(id);
            if (document.Status is not ("Complete" or "Recording" or "Finalizing" or "Interrupted" or "Stopped"))
                throw new InvalidDataException("This backup does not contain a recoverable meeting.");
            ValidateRetainedAudio(document, names);
            var pictures = document.Marks.Select(mark => mark.Screenshot).Where(name => name.Length > 0).ToHashSet(StringComparer.Ordinal);
            foreach (var entry in zip.Entries)
            {
                var name = entry.FullName;
                if (name is "meeting.json" or BackupNotes) continue;
                if (pictures.Contains(name))
                {
                    var path = temporary.ScreenshotPath(id, name);
                    Copy(entry, path, token);
                    using var picture = File.OpenRead(path);
                    ValidateScreenshot(picture);
                }
                else
                {
                    if (document.Status == "Complete" && !document.RetainAudio)
                        throw new InvalidDataException("This backup contains audio that the meeting did not retain.");
                    var path = temporary.ChunkPath(id, name);
                    Copy(entry, path, token);
                    if (!CompleteWave(path)) throw new InvalidDataException("Invalid recording in backup.");
                }
            }
            if (!pictures.IsSubsetOf(names)) throw new InvalidDataException("A marked screenshot is missing from this backup.");
            document.Id = Guid.NewGuid().ToString("N");
            var restored = temporary.DirectoryFor(document.Id);
            Directory.Move(directory, restored);
            temporary.Save(document, token);
            token.ThrowIfCancellationRequested();
            Directory.Move(restored, DirectoryFor(document.Id));
            return document;
        }
        finally
        {
            RemoveStaging(staging);
            lease.Dispose();
            File.Delete(marker);
        }
    }
}
