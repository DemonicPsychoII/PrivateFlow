using PrivateFlow.Core;
using static Harness;

static class ContentPrivacyChecks
{
    public static void VerifyContentPrivacy()
    {
        VerifySettings();
        VerifyUnion();
        VerifyExplanations();
    }

    static void VerifySettings()
    {
        foreach (var (style, literal, sendsText) in new[]
        {
            (OutputStyle.Exact, false, false),
            (OutputStyle.Clean, false, false),
            (OutputStyle.LocalPolish, false, false),
            (OutputStyle.Concise, false, true),
            (OutputStyle.Concise, true, false),
        })
            Check(ContentPrivacy.Of(style, literal, [], MeetingNotesStyle.Extractive).ConciseTextStyle == sendsText,
                $"The {style} text style reports API use as {sendsText} with literal mode set to {literal}.");

        foreach (var (style, sendsText) in new[]
        {
            (MeetingNotesStyle.Extractive, false),
            (MeetingNotesStyle.LocalModel, false),
            (MeetingNotesStyle.Api, true),
        })
            Check(ContentPrivacy.Of(OutputStyle.Clean, false, [], style).ApiMeetingNotes == sendsText,
                $"The {style} meeting notes style reports API use as {sendsText}.");

        var privacy = ContentPrivacy.Of(OutputStyle.Concise, true,
        [
            new() { Name = "Mail", OutputStyle = OutputStyle.Concise },
            new() { Name = "Literal", OutputStyle = OutputStyle.Concise, Literal = true },
            new() { Name = "", OutputStyle = OutputStyle.Concise },
            new() { Name = "  Code  ", OutputStyle = OutputStyle.Concise },
            new() { Name = "Exact", OutputStyle = OutputStyle.Exact },
            new() { Name = "Mail", OutputStyle = OutputStyle.Concise },
            new() { Name = "Clean", OutputStyle = OutputStyle.Clean },
            new() { Name = " \t", OutputStyle = OutputStyle.Concise },
            new() { Name = "Local", OutputStyle = OutputStyle.LocalPolish },
            new() { Name = "mail", OutputStyle = OutputStyle.Concise },
        ], MeetingNotesStyle.Api);
        Check(privacy.ConciseProfiles.SequenceEqual(["Mail", "unnamed", "  Code  ", "mail"]),
            "Nonliteral Concise profiles keep their order and spelling, with blank names listed once as unnamed.");
        Check(!privacy.ConciseTextStyle && privacy.ApiMeetingNotes,
            "Global literal mode skips the Concise text style while API meeting notes remain enabled.");

        var rejectedNull = false;
        try
        {
            ContentPrivacy.Of(OutputStyle.Clean, false, null!, MeetingNotesStyle.Extractive);
        }
        catch (ArgumentNullException)
        {
            rejectedNull = true;
        }
        Check(rejectedNull, "A null profile sequence throws ArgumentNullException.");
    }

    static void VerifyUnion()
    {
        var left = new ContentPrivacy(true, new List<string> { "Mail", "Code" }, false);
        var right = new ContentPrivacy(false, new List<string> { "Code", "mail", "Notes" }, true);
        var union = left.Or(right);
        var reverseUnion = right.Or(left);
        Check(union.ConciseTextStyle && union.ApiMeetingNotes && reverseUnion.ConciseTextStyle && reverseUnion.ApiMeetingNotes,
            "A union includes both API flags regardless of which operand enables them.");
        Check(union.ConciseProfiles.SequenceEqual(["Mail", "Code", "mail", "Notes"])
            && reverseUnion.ConciseProfiles.SequenceEqual(["Code", "mail", "Notes", "Mail"]),
            "A union keeps the left profile order and appends new names from the right using ordinal comparison.");
        Check(left.ConciseTextStyle && !left.ApiMeetingNotes && left.ConciseProfiles.SequenceEqual(["Mail", "Code"]),
            "The original left operand keeps its flags and profile names.");
        Check(!right.ConciseTextStyle && right.ApiMeetingNotes && right.ConciseProfiles.SequenceEqual(["Code", "mail", "Notes"]),
            "The original right operand keeps its flags and profile names.");

        var local = new ContentPrivacy(false, [], false);
        var localUnion = local.Or(local);
        Check(!localUnion.ConciseTextStyle && !localUnion.ApiMeetingNotes && localUnion.ConciseProfiles.Count == 0,
            "A union of local settings has no API features.");
    }

    static void VerifyExplanations()
    {
        const string endpoint = "https://api.example.org:8443/v1";
        const string prefix = "Text, never audio, goes to api.example.org:8443 ";
        const string concise = "with the Concise text style";
        const string profile = "with the profile Code";
        const string notes = "with a meeting's notes when you press its notes button";
        var local = new ContentPrivacy(false, [], false);
        Check(local.StaysOnThisPc && local.Label == "On this PC", "Settings without API features are labeled On this PC.");
        Check(local.Explanation(endpoint) == "Audio and text stay on this PC."
            && local.Explanation(null) == "Audio and text stay on this PC.",
            "Local settings explain that audio and text stay on this PC even when an endpoint is configured.");

        var network = local.WithFolder(true, @"\\share\private");
        var combined = network.Or(new ContentPrivacy(false, [], true));
        Check(network.Label == "Network notes" && !network.StaysOnThisPc && combined.UsesApi &&
            combined.Explanation(endpoint).Contains("network folder") && !combined.Explanation(endpoint).Contains("private") &&
            local.WithFolder(true, "notes").Explanation(null).Contains("Sync software"), "automatic export is disclosed without showing paths");
        foreach (var (privacy, parts) in new (ContentPrivacy Privacy, string Parts)[]
        {
            (new(true, [], false), concise),
            (new(false, ["Code"], false), profile),
            (new(false, [], true), notes),
            (new(true, ["Code"], false), $"{concise} and {profile}"),
            (new(true, [], true), $"{concise} and {notes}"),
            (new(false, ["Code", "Mail"], true), $"with the profiles Code and Mail and {notes}"),
            (new(true, ["Code", "Mail", "Notes"], true), $"{concise}, with the profiles Code, Mail and Notes and {notes}"),
        })
        {
            Check(!privacy.StaysOnThisPc && privacy.Label == "API in use", $"Settings {parts} are labeled API in use.");
            Check(privacy.Explanation(endpoint).StartsWith(prefix + parts + ".") && privacy.Explanation(endpoint).Contains("vocabulary"), $"The API explanation lists text use {parts}.");
        }

        var concisePrivacy = new ContentPrivacy(true, [], false);
        Check(concisePrivacy.Explanation("http://local.example.org/v1").StartsWith($"Text, never audio, goes to local.example.org {concise}."),
            "The explanation uses the host of an absolute HTTP endpoint.");
        foreach (var (invalidEndpoint, description) in new (string? Endpoint, string Description)[]
        {
            (null, "null"),
            ("", "empty"),
            (" \t", "whitespace"),
            ("api.example.org/v1", "relative"),
            ("https://[broken/v1", "malformed"),
            ("ftp://api.example.org/v1", "non-HTTP"),
        })
            Check(concisePrivacy.Explanation(invalidEndpoint).StartsWith($"Text, never audio, goes to your API {concise}."),
                $"The explanation uses your API for a {description} endpoint.");
    }
}
