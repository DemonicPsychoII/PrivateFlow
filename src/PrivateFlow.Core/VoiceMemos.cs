using System.Text.Json;
using System.Text.RegularExpressions;

namespace PrivateFlow.Core;

// One voice memo: its text, never audio, and when it was saved.
public sealed record VoiceMemo(string Id, DateTimeOffset Created, string Text);

// The voice memos in memos.json of the data folder (the owner, 2026-11-23): only the last Capacity saved are kept, the one saved last
// first, until deleted. Their order in the file decides which are kept, not their times, which a clock set back puts out of order.
// Each change reads the file, changes it and writes it again, so a file deleted by hand counts as no memos.
public sealed class VoiceMemos(string folder)
{
    public const int Capacity = 5;
    public const string FileName = "memos.json";
    public string FilePath => Path.Combine(folder, FileName);
    private static readonly Regex OwnPartialName = new(@"^memos\.json\.[0-9a-f]{32}\.partial$", RegexOptions.CultureInvariant);

    // The memos, the one saved last first. A file that is missing, cannot be read or is damaged shows no memos.
    public IReadOnlyList<VoiceMemo> List()
    {
        try { return Read(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    public VoiceMemo Add(string text, DateTimeOffset created)
    {
        var memo = new VoiceMemo(Guid.NewGuid().ToString("N"), created, text);
        Write(Kept(Read().Prepend(memo)));
        return memo;
    }

    public void Delete(string id) => Write(Read().Where(memo => memo.Id != id).ToList());

    // The partial files go first, so one that cannot be deleted fails Delete all with the memos still listed for another try.
    public void DeleteAll() { RemoveLeftoverWrites(true); Write([]); }

    // A partial file left by a crash before its rename holds memo text. The start removes those it can; Delete all fails on one it cannot.
    // Only names Write gives are removed: a file merely named like one, such as memos.json.backup.partial, is not the app's.
    public void RemoveLeftoverWrites(bool failWhenUndeletable = false)
    {
        if (!Directory.Exists(folder)) return;
        foreach (var leftover in Directory.EnumerateFiles(folder, FileName + ".*.partial").Where(path => OwnPartialName.IsMatch(Path.GetFileName(path))))
            try { File.Delete(leftover); } catch (Exception ex) when (!failWhenUndeletable && ex is IOException or UnauthorizedAccessException) { }
    }

    // A file that is missing or damaged counts as no memos, and the next change replaces it; one that cannot be read fails the change,
    // so it never writes over memos it could not read.
    private List<VoiceMemo> Read()
    {
        try { return Kept(JsonSerializer.Deserialize<List<VoiceMemo?>>(File.ReadAllText(FilePath)) ?? []); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException or NotSupportedException) { return []; }
    }

    private static List<VoiceMemo> Kept(IEnumerable<VoiceMemo?> memos) =>
        memos.OfType<VoiceMemo>().Where(memo => !string.IsNullOrWhiteSpace(memo.Id) && !string.IsNullOrWhiteSpace(memo.Text)).Take(Capacity).ToList();

    // Written to its own file beside memos.json, flushed to the disk and renamed over it, so a crash or power loss leaves the old
    // file or the new one, never one cut short.
    private void Write(IReadOnlyList<VoiceMemo> memos)
    {
        Directory.CreateDirectory(folder);
        var partial = Path.Combine(folder, $"{FileName}.{Guid.NewGuid():N}.partial");
        try
        {
            using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(JsonSerializer.SerializeToUtf8Bytes(memos, new JsonSerializerOptions { WriteIndented = true }));
                stream.Flush(true);
            }
            File.Move(partial, FilePath, true);
        }
        finally { if (File.Exists(partial)) File.Delete(partial); }
    }
}
