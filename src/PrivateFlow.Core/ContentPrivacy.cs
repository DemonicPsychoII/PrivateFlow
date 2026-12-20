namespace PrivateFlow.Core;

// Which features are set up to send text to the configured API; audio is never sent. The window shows it at the top, so it must
// never say "On this PC" while one of them can send.
public sealed record ContentPrivacy(bool ConciseTextStyle, IReadOnlyList<string> ConciseProfiles, bool ApiMeetingNotes)
{
    // Literal mode skips the rewrite of Concise, so such a style or profile sends nothing (DictationPipeline).
    public static ContentPrivacy Of(OutputStyle textStyle, bool literalMode, IEnumerable<DictationProfile> profiles, MeetingNotesStyle notesStyle)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        var conciseProfiles = profiles.Where(profile => profile.OutputStyle == OutputStyle.Concise && !profile.Literal)
            .Select(profile => string.IsNullOrWhiteSpace(profile.Name) ? "unnamed" : profile.Name).Distinct(StringComparer.Ordinal).ToArray();
        return new(textStyle == OutputStyle.Concise && !literalMode, conciseProfiles, notesStyle == MeetingNotesStyle.Api);
    }

    public bool WritesNotes { get; init; }
    public bool NetworkNotes { get; init; }
    public bool UsesApi => ConciseTextStyle || ConciseProfiles.Count != 0 || ApiMeetingNotes;
    public bool StaysOnThisPc => !UsesApi && !WritesNotes;

    public ContentPrivacy WithFolder(bool enabled, string folder)
    {
        var network = folder.StartsWith(@"\\", StringComparison.Ordinal) || folder.StartsWith("//", StringComparison.Ordinal);
        if (enabled && !network && OperatingSystem.IsWindows() && Path.IsPathFullyQualified(folder))
        {
            try { network = new DriveInfo(Path.GetPathRoot(folder)!).DriveType == DriveType.Network; }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { }
        }
        return this with { WritesNotes = enabled, NetworkNotes = enabled && network };
    }

    public string Label => UsesApi ? "API in use" : NetworkNotes ? "Network notes" : WritesNotes ? "Notes folder" : "On this PC";

    public ContentPrivacy Or(ContentPrivacy other) =>
        new(ConciseTextStyle || other.ConciseTextStyle, ConciseProfiles.Union(other.ConciseProfiles, StringComparer.Ordinal).ToArray(), ApiMeetingNotes || other.ApiMeetingNotes)
        { WritesNotes = WritesNotes || other.WritesNotes, NetworkNotes = NetworkNotes || other.NetworkNotes };

    public string Explanation(string? endpoint)
    {
        if (StaysOnThisPc) return "Audio and text stay on this PC.";
        var folder = !WritesNotes ? "" : NetworkNotes ? "Meeting notes are written automatically to a network folder."
            : "Meeting notes are written automatically to your chosen folder. Sync software may copy them elsewhere.";
        if (!UsesApi) return folder;
        var host = Uri.TryCreate(endpoint, UriKind.Absolute, out var address) && (address.Scheme == Uri.UriSchemeHttp || address.Scheme == Uri.UriSchemeHttps) ? address.Authority : "your API";
        var parts = new List<string>();
        if (ConciseTextStyle) parts.Add("with the Concise text style");
        if (ConciseProfiles.Count > 0) parts.Add($"with the profile{(ConciseProfiles.Count == 1 ? "" : "s")} {Listed(ConciseProfiles)}");
        if (ApiMeetingNotes) parts.Add("with a meeting's notes when you press its notes button");
        var details = (ConciseTextStyle || ConciseProfiles.Count != 0 ? " Concise includes your vocabulary." : "")
            + (ApiMeetingNotes ? " Meeting notes include the title, languages, vocabulary, transcript and any custom template instructions and point headings." : "");
        return $"Text, never audio, goes to {host} {Listed(parts)}.{details}" + (folder.Length > 0 ? " " + folder : "");
    }

    private static string Listed(IReadOnlyList<string> items) => items.Count == 1 ? items[0] : $"{string.Join(", ", items.Take(items.Count - 1))} and {items[^1]}";
}
