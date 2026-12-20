using PrivateFlow.Core;
using PrivateFlow.Windows;
using static Harness;

static class PreferenceStoreChecks
{
    public static void Verify()
    {
        VerifyPartialStore();
        VerifyUnchangedGroups();
        VerifyNotesFolderDependency();
        VerifyWaitingOrder();
        VerifyRepeatedPasses();
        VerifyShortcutOrder();
        VerifyMutuallyBlockedShortcuts();
        VerifyFinalReason();
        VerifyAcceptedProfileCopy();
    }

    private static void VerifyPartialStore()
    {
        var stored = new Settings { Profiles = [new DictationProfile { Name = "Existing" }] };
        var shown = stored.Snapshot();
        shown.Language = "es";
        shown.MeetingRetentionDays = 0;
        shown.Profiles = [new DictationProfile { Name = "Code" }, new DictationProfile { Name = "Code" }];
        shown.AutoInsert = false;
        shown.Vocabulary = "unlisted";
        shown.SpeechSetupVersion = "shown only";
        var shownBefore = shown.Snapshot();
        var storedBefore = stored.Snapshot();

        var outcome = PreferenceSections.Storable(shown, stored,
            [[nameof(Settings.Profiles)], [nameof(Settings.Language)], [nameof(Settings.MeetingRetentionDays)], [nameof(Settings.AutoInsert)]]);
        var expected = storedBefore.Snapshot();
        expected.Language = "es";
        expected.AutoInsert = false;

        Check(outcome.Stored.SequenceEqual([nameof(Settings.Language), nameof(Settings.AutoInsert)]), "independent changes are stored in group order despite other refusals");
        Check(outcome.Refused.Count == 2, "each invalid group produces its own refusal");
        CheckRefusal(outcome.Refused.ElementAtOrDefault(0), PreferenceSections.Profiles,
            "Profile names must be unique, and every profile needs a language.", [nameof(Settings.Profiles)]);
        CheckRefusal(outcome.Refused.ElementAtOrDefault(1), PreferenceSections.MeetingDefaults,
            "Keep completed meetings for: choose 1 to 3650 days.", [nameof(Settings.MeetingRetentionDays)]);
        Check(Settings.Differences(outcome.Next, expected).Count == 0, "the next settings retain all refused and unlisted values as stored");
        Check(Settings.Differences(shown, shownBefore).Count == 0 && Settings.Differences(stored, storedBefore).Count == 0,
            "evaluating mixed changes leaves both inputs untouched");

        outcome.Next.Profiles[0].Name = "Edited";
        outcome.Next.Profiles.Clear();
        Check(Settings.Differences(stored, storedBefore).Count == 0 && Settings.Differences(shown, shownBefore).Count == 0,
            "editing the retained profile and its list leaves both inputs untouched");
    }

    private static void VerifyUnchangedGroups()
    {
        var stored = new Settings { MeetingRetentionDays = 0, Profiles = [new DictationProfile { Name = "Existing" }] };
        var shown = stored.Snapshot();
        shown.Language = "es";

        var outcome = PreferenceSections.Storable(shown, stored, [[nameof(Settings.Profiles)], [nameof(Settings.MeetingRetentionDays)]]);
        Check(outcome.Stored.Count == 0 && outcome.Refused.Count == 0, "unchanged groups are omitted even with distinct but equal lists and an invalid stored value");
        Check(Settings.Differences(outcome.Next, stored).Count == 0, "with no changed group every next value equals the stored value");
        Check(!ReferenceEquals(outcome.Next, stored) && !ReferenceEquals(outcome.Next, shown), "a no-op still returns a separate settings object");
    }

    private static void VerifyNotesFolderDependency()
    {
        var folder = Directory.CreateTempSubdirectory("PrivateFlow-preference-store-");
        try
        {
            var stored = new Settings();
            var shown = stored.Snapshot();
            shown.WriteNotesToFolder = true;
            shown.NotesFolder = folder.FullName;

            var enableFirst = PreferenceSections.Storable(shown, stored, [[nameof(Settings.WriteNotesToFolder)], [nameof(Settings.NotesFolder)]]);
            var folderFirst = PreferenceSections.Storable(shown, stored, [[nameof(Settings.NotesFolder)], [nameof(Settings.WriteNotesToFolder)]]);
            Check(enableFirst.Stored.SequenceEqual([nameof(Settings.NotesFolder), nameof(Settings.WriteNotesToFolder)]) && enableFirst.Refused.Count == 0,
                "enabling notes waits for the folder and is recorded after it");
            Check(folderFirst.Stored.SequenceEqual([nameof(Settings.NotesFolder), nameof(Settings.WriteNotesToFolder)]) && folderFirst.Refused.Count == 0,
                "enabling notes succeeds when the folder is already accepted in the same pass");
            Check(Settings.Differences(enableFirst.Next, shown).Count == 0 && Settings.Differences(folderFirst.Next, shown).Count == 0,
                "both orders store the folder and enable writing notes");
        }
        finally
        {
            folder.Delete();
        }
    }

    private static void VerifyWaitingOrder()
    {
        var stored = new Settings
        {
            ShortcutModifiers = 6, ShortcutKey = 'D',
            MarkShortcutModifiers = 6, MarkShortcutKey = 'K',
            Profiles = [new DictationProfile { Name = "Code", ShortcutModifiers = 6, ShortcutKey = 'C' }, new DictationProfile { Name = "Mail", ShortcutModifiers = 6, ShortcutKey = 'M' }],
        };
        var shown = stored.Snapshot();
        shown.ShortcutKey = 'C';
        shown.MarkShortcutKey = 'M';
        shown.Profiles[0].ShortcutKey = 'X';
        shown.Profiles[1].ShortcutKey = 'Y';
        string[] dictation = [nameof(Settings.ShortcutModifiers), nameof(Settings.ShortcutKey)], mark = [nameof(Settings.MarkShortcutModifiers), nameof(Settings.MarkShortcutKey)];
        var outcome = PreferenceSections.Storable(shown, stored, [dictation, mark, [nameof(Settings.Profiles)]]);

        Check(outcome.Stored.SequenceEqual([nameof(Settings.Profiles), .. dictation, .. mark]),
            "groups waiting on the same fix are retried in their original order");
        Check(outcome.Refused.Count == 0 && Settings.Differences(outcome.Next, shown).Count == 0, "the profiles giving up their combinations unblock both shortcuts");
    }

    private static void VerifyRepeatedPasses()
    {
        var stored = new Settings
        {
            ShortcutModifiers = 6, ShortcutKey = 'D',
            MeetingShortcutModifiers = 6, MeetingShortcutKey = 'M',
            Profiles = [new DictationProfile { Name = "Code", ShortcutModifiers = 6, ShortcutKey = 'C' }],
        };
        var shown = stored.Snapshot();
        shown.ShortcutKey = 'C';
        shown.Profiles[0].ShortcutKey = 'M';
        shown.MeetingShortcutKey = 'N';

        var outcome = PreferenceSections.Storable(shown, stored,
            [[nameof(Settings.ShortcutModifiers), nameof(Settings.ShortcutKey)], [nameof(Settings.Profiles)],
                [nameof(Settings.MeetingShortcutModifiers), nameof(Settings.MeetingShortcutKey)]]);

        Check(outcome.Stored.SequenceEqual([nameof(Settings.MeetingShortcutModifiers), nameof(Settings.MeetingShortcutKey),
                nameof(Settings.Profiles), nameof(Settings.ShortcutModifiers), nameof(Settings.ShortcutKey)]),
            "the meeting shortcut frees the profile on the second pass, then the profile frees the dictation shortcut on the third pass");
        Check(outcome.Refused.Count == 0 && Settings.Differences(outcome.Next, shown).Count == 0,
            "all changes in the shortcut dependency chain are stored");
    }

    private static void VerifyShortcutOrder()
    {
        var stored = new Settings { ShortcutModifiers = 3, ShortcutKey = 'D' };
        var shown = stored.Snapshot();
        shown.ShortcutModifiers = 6;
        shown.ShortcutKey = 'C';
        shown.Profiles = [new DictationProfile { Name = "Code", ShortcutModifiers = 6, ShortcutKey = 'C' }];
        IReadOnlyList<string> dictation = [nameof(Settings.ShortcutKey), nameof(Settings.ShortcutModifiers)];
        IReadOnlyList<string> profiles = [nameof(Settings.Profiles)];
        const string message = "The profile “Code” has the dictation shortcut. Choose another one for it.";

        var shortcutFirst = PreferenceSections.Storable(shown, stored, [dictation, profiles]);
        Check(shortcutFirst.Stored.SequenceEqual(dictation) && shortcutFirst.Next is { ShortcutModifiers: 6, ShortcutKey: 'C', Profiles.Count: 0 },
            "accepting the shortcut first stores both settings in the group's given name order");
        CheckRefusal(shortcutFirst.Refused.Count == 1 ? shortcutFirst.Refused[0] : null, PreferenceSections.Profiles, message, profiles);

        var profileFirst = PreferenceSections.Storable(shown, stored, [profiles, dictation]);
        Check(profileFirst.Stored.SequenceEqual(profiles) && profileFirst.Next is { ShortcutModifiers: 3, ShortcutKey: 'D' }
                && Settings.Differences(profileFirst.Next, shown, new HashSet<string>(profiles)).Count == 0,
            "accepting the profile first stores it and leaves both settings of the conflicting shortcut as stored");
        CheckRefusal(profileFirst.Refused.Count == 1 ? profileFirst.Refused[0] : null, PreferenceSections.Profiles, message, dictation);
    }

    private static void VerifyFinalReason()
    {
        var stored = new Settings { ShortcutModifiers = 6, ShortcutKey = 'D' };
        var shown = stored.Snapshot();
        shown.Profiles = [new DictationProfile { Name = "Code", ShortcutModifiers = 6, ShortcutKey = 'D' }];
        shown.ShortcutKey = 'C';
        shown.MeetingShortcutModifiers = 6;
        shown.MeetingShortcutKey = 'D';
        var outcome = PreferenceSections.Storable(shown, stored,
            [[nameof(Settings.Profiles)], [nameof(Settings.ShortcutModifiers), nameof(Settings.ShortcutKey)],
                [nameof(Settings.MeetingShortcutModifiers), nameof(Settings.MeetingShortcutKey)]]);

        Check(outcome.Stored.SequenceEqual([nameof(Settings.ShortcutModifiers), nameof(Settings.ShortcutKey),
                nameof(Settings.MeetingShortcutModifiers), nameof(Settings.MeetingShortcutKey)]),
            "the existing dictation shortcut can move and the meeting shortcut can take its place");
        CheckRefusal(outcome.Refused.Count == 1 ? outcome.Refused[0] : null, PreferenceSections.Profiles,
            "The profile “Code” has the meeting shortcut. Choose another one for it.", [nameof(Settings.Profiles)]);
    }

    private static void VerifyMutuallyBlockedShortcuts()
    {
        var stored = new Settings
        {
            ShortcutModifiers = 6, ShortcutKey = 'D',
            Profiles = [new DictationProfile { Name = "Code", ShortcutModifiers = 6, ShortcutKey = 'C' }],
        };
        var shown = stored.Snapshot();
        shown.ShortcutKey = 'C';
        shown.Profiles[0].ShortcutKey = 'D';
        IReadOnlyList<string> profiles = [nameof(Settings.Profiles)];
        IReadOnlyList<string> dictation = [nameof(Settings.ShortcutModifiers), nameof(Settings.ShortcutKey)];
        var outcome = PreferenceSections.Storable(shown, stored, [profiles, dictation]);
        const string message = "The profile “Code” has the dictation shortcut. Choose another one for it.";

        Check(outcome.Stored.Count == 0 && Settings.Differences(outcome.Next, stored).Count == 0,
            "a shortcut swap stops when neither group can be accepted individually");
        Check(outcome.Refused.Count == 2, "both groups in the blocked shortcut swap are refused");
        CheckRefusal(outcome.Refused.ElementAtOrDefault(0), PreferenceSections.Profiles, message, profiles);
        CheckRefusal(outcome.Refused.ElementAtOrDefault(1), PreferenceSections.Profiles, message, dictation);
    }

    private static void VerifyAcceptedProfileCopy()
    {
        var stored = new Settings { Profiles = [new DictationProfile { Name = "Existing" }] };
        var shown = stored.Snapshot();
        shown.Profiles[0].Name = "Renamed";
        var shownBefore = shown.Snapshot();
        var storedBefore = stored.Snapshot();
        var outcome = PreferenceSections.Storable(shown, stored, [[nameof(Settings.Profiles)]]);

        Check(outcome.Stored.SequenceEqual([nameof(Settings.Profiles)]) && outcome.Refused.Count == 0
                && Settings.Differences(outcome.Next, shownBefore).Count == 0,
            "editing an item within the profiles list counts as a change and stores the list");
        Check(!ReferenceEquals(outcome.Next, stored) && !ReferenceEquals(outcome.Next, shown), "a store returns a separate settings object");
        outcome.Next.Profiles[0].Name = "Edited again";
        Check(Settings.Differences(shown, shownBefore).Count == 0 && Settings.Differences(stored, storedBefore).Count == 0,
            "editing an accepted profile in the next settings leaves both inputs untouched");
        outcome.Next.Profiles.Clear();
        Check(Settings.Differences(shown, shownBefore).Count == 0 && Settings.Differences(stored, storedBefore).Count == 0,
            "editing the accepted profiles list in the next settings leaves both inputs untouched");
    }

    private static void CheckRefusal(StoreRefusal? refusal, string section, string message, IReadOnlyList<string> names)
    {
        Check(refusal is not null && refusal.Section == section && refusal.Message == message && refusal.Names.SequenceEqual(names),
            $"the refusal for {string.Join(", ", names)} names {section} and gives the reason: {message}");
    }
}
