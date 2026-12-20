using PrivateFlow.Core;

namespace PrivateFlow.Windows;

// A setting settings.json stores: the settings section or page whose controls store it, null when no control there reads it,
// and whether a setup installs it.
internal sealed record SettingDescription(string Name, string? Section, bool Installed = false);
// A group of settings that could not be stored: the section to fix it in and the reason, as Problem gives them, and the group's settings.
internal sealed record StoreRefusal(string Section, string Message, IReadOnlyList<string> Names);
// What a change stores. Next: the settings to store. Stored: the names of the settings taken from the shown ones. Refused: the groups left out.
internal sealed record StoreOutcome(Settings Next, IReadOnlyList<string> Stored, IReadOnlyList<StoreRefusal> Refused);

// The preferences the window stores as they are changed, by the settings section or page that shows them. A section shows a value
// not stored yet while a field is being typed in or a value was refused.
internal static class PreferenceSections
{
    public const string Audio = "Microphone and speakers", Shortcuts = "Shortcuts", LanguageAndPasting = "Language and pasting", TextStyle = "Text style",
        Profiles = "Profiles per app", MeetingDefaults = "Meeting defaults", Models = "Models", SpeechRecognition = "Speech recognition", Vocabulary = "Vocabulary";
    public const string DictationOwner = "the dictation shortcut", MeetingOwner = "the meeting shortcut", MarkOwner = "the mark shortcut", MemoOwner = "the memo shortcut", SwitchOutputOwner = "the output switch shortcut";
    // Which other of the five shortcuts of the Shortcuts section has the combination, named as the cards name it, or null; each field
    // refuses the combinations the other four show.
    public static string? ShortcutTakenBy(string field, ActivationShortcut candidate, ActivationShortcut dictation, ActivationShortcut? meeting, ActivationShortcut? mark, ActivationShortcut? memo, ActivationShortcut? switchOutput = null) =>
        new (string Owner, ActivationShortcut? Shortcut)[] { (DictationOwner, dictation), (MeetingOwner, meeting), (MarkOwner, mark), (MemoOwner, memo), (SwitchOutputOwner, switchOutput) }
            .FirstOrDefault(other => other.Owner != field && other.Shortcut == candidate).Owner;
    // Every stored setting, once, by section in the order of the settings popup, then those without a control. The checks fail for a
    // stored setting missing here, for a section's setting without exactly one control in the window, and for a setup script that
    // writes other settings than those installed here.
    public static readonly SettingDescription[] Table =
    [
        new(nameof(Settings.MicrophoneId), Audio), new(nameof(Settings.PlaybackDeviceId), Audio), new(nameof(Settings.SystemAudioColor), Audio),
        new(nameof(Settings.ShortcutModifiers), Shortcuts), new(nameof(Settings.ShortcutKey), Shortcuts), new(nameof(Settings.ShortcutBehavior), Shortcuts),
        new(nameof(Settings.MeetingShortcutModifiers), Shortcuts), new(nameof(Settings.MeetingShortcutKey), Shortcuts),
        new(nameof(Settings.MarkShortcutModifiers), Shortcuts), new(nameof(Settings.MarkShortcutKey), Shortcuts),
        new(nameof(Settings.SaveDictationAudio), Shortcuts),
        new(nameof(Settings.SwitchOutputShortcutModifiers), Shortcuts), new(nameof(Settings.SwitchOutputShortcutKey), Shortcuts),
        new(nameof(Settings.MemoShortcutModifiers), Shortcuts), new(nameof(Settings.MemoShortcutKey), Shortcuts),
        new(nameof(Settings.Language), LanguageAndPasting), new(nameof(Settings.AutoInsert), LanguageAndPasting), new(nameof(Settings.SpokenFormatting), LanguageAndPasting),
        new(nameof(Settings.TechnicalMode), LanguageAndPasting), new(nameof(Settings.LiteralMode), LanguageAndPasting),
        new(nameof(Settings.OutputStyle), TextStyle), new(nameof(Settings.PolishWaitSeconds), TextStyle), new(nameof(Settings.RewriteEndpoint), TextStyle),
        new(nameof(Settings.RewriteModel), TextStyle), new(nameof(Settings.RewriteKeyVariable), TextStyle),
        new(nameof(Settings.Profiles), Profiles),
        new(nameof(Settings.MeetingLanguages), MeetingDefaults), new(nameof(Settings.RetainMeetingAudio), MeetingDefaults), new(nameof(Settings.MeetingRetentionDays), MeetingDefaults),
        new(nameof(Settings.MarkScreenshots), MeetingDefaults),
        new(nameof(Settings.WriteNotesToFolder), MeetingDefaults), new(nameof(Settings.NotesFolder), MeetingDefaults),
        new(nameof(Settings.LocalPolishModel), Models), new(nameof(Settings.MeetingNotesGpuLayers), Models), new(nameof(Settings.MeetingNotesStyle), Models),
        new(nameof(Settings.SpeechDetection), SpeechRecognition), new(nameof(Settings.KeepModelWarm), SpeechRecognition), new(nameof(Settings.KeepPolishWarm), SpeechRecognition),
        new(nameof(Settings.KeepDictationClips), SpeechRecognition),
        new(nameof(Settings.EnginePath), SpeechRecognition, true), new(nameof(Settings.ModelPath), SpeechRecognition, true),
        new(nameof(Settings.LocalRewriteEnginePath), SpeechRecognition, true), new(nameof(Settings.LocalRewriteModelPath), SpeechRecognition, true),
        new(nameof(Settings.VadModelPath), SpeechRecognition, true),
        new(nameof(Settings.Vocabulary), Vocabulary),
        // Shown under Speech recognition and set up by Apply, which installs them; no control stores them.
        new(nameof(Settings.SpeechBackend), null, true), new(nameof(Settings.SpeechModel), null, true),
        // Written by a setup with the engine; paths typed in by hand empty the final-pass model and mark the paths (UsePathsEnteredByHand).
        new(nameof(Settings.MeetingModelPath), null, true), new(nameof(Settings.SpeechPathsCustom), null, true), new(nameof(Settings.SpeechSetupVersion), null, true),
        // The meeting notes model's files, written by its install under Models.
        new(nameof(Settings.MeetingNotesEnginePath), null, true), new(nameof(Settings.MeetingNotesModelPath), null, true),
        // Entered in settings.json by hand only.
        new(nameof(Settings.MeetingNotesContextTokens), null),
        // Stored by Save corrections and snippets on the Vocabulary page.
        new(nameof(Settings.Corrections), null), new(nameof(Settings.Snippets), null),
        // Set only on a dictation's copy by a profile, which is a session overlay and never stored as a preference.
        new(nameof(Settings.SelectedProfileId), null),
        // Read only from older files: Load moves it into Vocabulary.
        new(nameof(Settings.MeetingVocabulary), null),
        // Set by Load.
        new(nameof(Settings.SettingsVersion), null),
    ];
    private static readonly string[] Order = Table.Select(setting => setting.Section).OfType<string>().Distinct().ToArray();
    private static readonly HashSet<string> WithSection = Table.Where(setting => setting.Section is not null).Select(setting => setting.Name).ToHashSet();
    // The settings a setup may install, the only ones its result file may name.
    public static readonly string[] Installed = Table.Where(setting => setting.Installed).Select(setting => setting.Name).ToArray();
    public static List<string> Changed(Settings shown, Settings stored)
    {
        var differing = Settings.Differences(shown, stored, WithSection);
        return Order.Where(section => Table.Any(setting => setting.Section == section && differing.Contains(setting.Name))).ToList();
    }
    // Why the controls of the window, by the settings each one shows, do not cover every setting of a section exactly once; null when they do.
    public static string? ControlProblem(IEnumerable<string> controlled)
    {
        var counts = controlled.GroupBy(name => name).ToDictionary(group => group.Key, group => group.Count());
        var problems = Table.Where(setting => setting.Section is not null && counts.GetValueOrDefault(setting.Name) != 1).Select(setting => $"{setting.Name} has {counts.GetValueOrDefault(setting.Name)} controls")
            .Concat(counts.Keys.Where(name => !Table.Any(setting => setting.Name == name && setting.Section is not null)).Select(name => $"{name} has a control but no section")).ToList();
        return problems.Count == 0 ? null : string.Join("; ", problems);
    }
    // Why the shown preferences cannot be stored, with the section to fix them in; null when they can. Each rule is asked only when
    // a setting it concerns changed, so a file edited by hand, or a notes folder that is gone, does not block storing something else,
    // such as turning the screenshots of marks off.
    public static (string Section, string Message)? Problem(Settings shown, Settings stored)
    {
        bool Differs(params string[] names) => Settings.Differences(shown, stored, names.ToHashSet()).Count > 0;
        if (Differs(nameof(Settings.RewriteEndpoint)) && shown.RewriteEndpoint.Length > 0 &&
            (!Uri.TryCreate(shown.RewriteEndpoint, UriKind.Absolute, out var address) || !(address.Scheme == "https" || address.Scheme == "http" && address.IsLoopback)))
            return (TextStyle, "Use HTTPS or a loopback HTTP address.");
        if (Differs(nameof(Settings.RewriteModel)) && string.IsNullOrWhiteSpace(shown.RewriteModel))
            return (TextStyle, "Enter a model name.");
        if (Differs(nameof(Settings.RewriteKeyVariable)) && !System.Text.RegularExpressions.Regex.IsMatch(shown.RewriteKeyVariable, @"^[A-Za-z_][A-Za-z0-9_]*$"))
            return (TextStyle, "Enter an environment variable name.");
        if (Differs(nameof(Settings.MeetingRetentionDays)) && shown.MeetingRetentionDays is < 1 or > 3650)
            return (MeetingDefaults, "Keep completed meetings for: choose 1 to 3650 days.");
        if (Differs(nameof(Settings.WriteNotesToFolder), nameof(Settings.NotesFolder)) && shown.WriteNotesToFolder && NotesFolder.Refusal(shown.NotesFolder, Settings.Root) is { } folderRefusal)
            return (MeetingDefaults, "Notes folder: " + folderRefusal);
        // A profile's own rules concern a change of the profiles; that a profile and one of the five shortcuts differ concerns a change
        // of either.
        var profilesChanged = Differs(nameof(Settings.Profiles));
        bool dictationChanged = Differs(nameof(Settings.ShortcutModifiers), nameof(Settings.ShortcutKey)), meetingChanged = Differs(nameof(Settings.MeetingShortcutModifiers), nameof(Settings.MeetingShortcutKey)),
            markChanged = Differs(nameof(Settings.MarkShortcutModifiers), nameof(Settings.MarkShortcutKey)), memoChanged = Differs(nameof(Settings.MemoShortcutModifiers), nameof(Settings.MemoShortcutKey));
        var outputChanged = Differs(nameof(Settings.SwitchOutputShortcutModifiers), nameof(Settings.SwitchOutputShortcutKey));
        if (!outputChanged && !profilesChanged && !dictationChanged && !meetingChanged && !markChanged && !memoChanged) return null;
        var profiles = shown.Profiles;
        if (profilesChanged && (profiles.Any(profile => string.IsNullOrWhiteSpace(profile.Name) || !SpeechLanguages.IsChoice(profile.Language))
            || profiles.GroupBy(profile => profile.Name.Trim(), StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1)))
            return (Profiles, "Profile names must be unique, and every profile needs a language.");
        var withShortcuts = profiles.Where(profile => profile.ShortcutKey != 0).Select(profile => (profile.Name, Shortcut: new ActivationShortcut(profile.ShortcutModifiers, profile.ShortcutKey))).ToList();
        foreach (var (name, shortcut) in withShortcuts)
        {
            if (profilesChanged && shortcut.Problem is { } problem) return (Profiles, $"The shortcut of the profile “{name}” cannot be used: {problem}");
            if ((profilesChanged || dictationChanged) && shortcut == new ActivationShortcut(shown.ShortcutModifiers, shown.ShortcutKey)) return (Profiles, $"The profile “{name}” has the dictation shortcut. Choose another one for it.");
            if ((profilesChanged || meetingChanged) && shortcut == new ActivationShortcut(shown.MeetingShortcutModifiers, shown.MeetingShortcutKey)) return (Profiles, $"The profile “{name}” has the meeting shortcut. Choose another one for it.");
            if ((profilesChanged || markChanged) && shortcut == new ActivationShortcut(shown.MarkShortcutModifiers, shown.MarkShortcutKey)) return (Profiles, $"The profile “{name}” has the mark shortcut. Choose another one for it.");
            if ((profilesChanged || outputChanged) && shortcut == new ActivationShortcut(shown.SwitchOutputShortcutModifiers, shown.SwitchOutputShortcutKey))
                return (Profiles, $"The profile “{name}” has the output switch shortcut. Choose another one for it.");
            if ((profilesChanged || memoChanged) && shortcut == new ActivationShortcut(shown.MemoShortcutModifiers, shown.MemoShortcutKey)) return (Profiles, $"The profile “{name}” has the memo shortcut. Choose another one for it.");
            if (profilesChanged && withShortcuts.FirstOrDefault(other => other.Shortcut == shortcut && other.Name != name) is { Name: { } other })
                return (Profiles, $"The profiles “{name}” and “{other}” have the same shortcut. Choose another one for one of them.");
        }
        return null;
    }
    // A change is stored as it is made, each control's settings (a group) on their own, so one value that cannot be stored does not
    // hold back the others. A group refused at first is tried again once others were taken, as a switch that needs the folder changed
    // with it; what still cannot be stored is refused with the reason and stays as stored.
    public static StoreOutcome Storable(Settings shown, Settings stored, IEnumerable<IReadOnlyList<string>> groups)
    {
        var next = stored.Snapshot();
        var waiting = groups.Where(group => Settings.Differences(shown, stored, group.ToHashSet()).Count > 0).ToList();
        var taken = new List<string>();
        Settings With(IReadOnlyList<string> group) { var candidate = next.Snapshot(); candidate.Take(shown, group); return candidate; }
        for (var accepted = true; accepted && waiting.Count > 0;)
        {
            accepted = false;
            foreach (var group in waiting.ToList())
            {
                var candidate = With(group);
                if (Problem(candidate, stored) is not null) continue;
                next = candidate; taken.AddRange(group); waiting.Remove(group); accepted = true;
            }
        }
        return new(next, taken, [.. waiting.Select(group => { var (section, message) = Problem(With(group), stored)!.Value; return new StoreRefusal(section, message, group); })]);
    }
}
