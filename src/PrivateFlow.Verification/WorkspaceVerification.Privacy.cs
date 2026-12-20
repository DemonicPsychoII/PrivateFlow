using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using PrivateFlow.Core;
using PrivateFlow.Windows;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Path = System.IO.Path;
using RadioButton = System.Windows.Controls.RadioButton;

namespace PrivateFlow.Verification;

internal static partial class WorkspaceVerification
{
    // The badge at the top of the window and of Settings, the mark on the text style chip and the marks beside the choices in Settings:
    // "On this PC" with the shield while nothing is set up to send text, "API in use" with the API symbol the moment a choice that
    // sends is made, which is stored at once. Choices are made on the controls; the stored preferences end as they began.
    private static async Task VerifyContentPrivacyAsync(MainWindow main, string output, Action<bool, string> check)
    {
        T Element<T>(string name) where T : class => (T)main.FindName(name);
        var panel = Descendants(main).OfType<MeetingsPanel>().Single();
        var before = main.SharedSettings.Snapshot();
        var pageBefore = Element<TextBlock>("PageTitle").Text;
        var local = before.Snapshot(); local.OutputStyle = OutputStyle.Clean; local.LiteralMode = false; local.MeetingNotesStyle = MeetingNotesStyle.Extractive;
        main.RestorePreferences(local); await Task.Delay(100);
        main.ShowPage("Dictate"); await Task.Delay(150);

        (string Label, bool Red, bool ApiSymbol, string Explanation, string Name) Badge(string name)
        {
            var badge = Element<Button>(name);
            return (Element<TextBlock>(name + "Text").Text, badge.Tag as string == "Api", Element<System.Windows.Shapes.Path>(name + "Icon").Data == main.FindResource("IconApi"), (string)badge.ToolTip, AutomationProperties.GetName(badge));
        }
        bool BothShow(string label, bool sends, string explanation) =>
            new[] { "PrivacyBadge", "SettingsPrivacyBadge" }.All(name => Badge(name) == (label, sends, sends, explanation, label));
        bool ChipShowsApi() => Element<System.Windows.Shapes.Path>("OutputChipIcon").Data == main.FindResource("IconApi");
        var concise = Element<RadioButton>("OutputConcise"); var literal = Element<CheckBox>("Literal");
        var stays = new ContentPrivacy(false, [], false).Explanation(local.RewriteEndpoint);

        var onThisPc = BothShow("On this PC", false, stays) && !ChipShowsApi();
        Capture(main, Path.Combine(output, "privacy-on-this-pc.png"));
        // The badge counts the choice in the same pass of the interface thread, before the window has stored it; the chip shows what the
        // next dictation uses, which is the stored style.
        concise.IsChecked = true;
        var conciseAtOnce = BothShow("API in use", true, new ContentPrivacy(true, [], false).Explanation(local.RewriteEndpoint)) && !ChipShowsApi() && main.SharedSettings.OutputStyle == OutputStyle.Clean;
        await StoredAsync(main);
        var conciseStored = BothShow("API in use", true, new ContentPrivacy(true, [], false).Explanation(local.RewriteEndpoint)) && ChipShowsApi()
            && Settings.Load().OutputStyle == OutputStyle.Concise && main.UnsavedPreferenceSections.Count == 0;
        Capture(main, Path.Combine(output, "privacy-api-in-use.png"));
        literal.IsChecked = true; await StoredAsync(main);
        var literalKeepsLocal = BothShow("On this PC", false, stays) && !ChipShowsApi() && Settings.Load() is { OutputStyle: OutputStyle.Concise, LiteralMode: true };
        main.RestorePreferences(local); await Task.Delay(100);
        var localAgain = BothShow("On this PC", false, stays) && !ChipShowsApi() && main.UnsavedPreferenceSections.Count == 0 && Settings.Load() is { OutputStyle: OutputStyle.Clean, LiteralMode: false };
        check(onThisPc && conciseAtOnce && conciseStored && literalKeepsLocal && localAgain,
            $"the top of the window and of Settings and the text style chip show the shield with “On this PC” while nothing is set up to send text, the API symbol with “API in use” in red on the badges the moment Concise is chosen and on the chip, which shows what the next dictation uses, once it is stored, the shield again once Literal mode, which sends nothing, is stored with it, and with the choices from before stored again (local {onThisPc}; Concise at once {conciseAtOnce}, stored {conciseStored}; literal {literalKeepsLocal}; as before {localAgain})");

        panel.ChooseNotesStyle(MeetingNotesStyle.Api);
        var notesAtOnce = BothShow("API in use", true, new ContentPrivacy(false, [], true).Explanation(local.RewriteEndpoint)) && !ChipShowsApi();
        await StoredAsync(main);
        var notesShown = notesAtOnce && BothShow("API in use", true, new ContentPrivacy(false, [], true).Explanation(local.RewriteEndpoint)) && !ChipShowsApi()
            && Settings.Load().MeetingNotesStyle == MeetingNotesStyle.Api && main.UnsavedPreferenceSections.Count == 0;
        Element<Button>("PrivacyBadge").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); await Task.Delay(150);
        var opensModels = main.SettingsOpen && main.SettingsSection == MainWindow.ModelsTitle;
        Capture(main, Path.Combine(output, "privacy-api-notes-in-settings.png"));
        main.CloseSettings(); await Task.Delay(150);
        var withProfile = local.Snapshot(); withProfile.Profiles.Single(profile => profile.Name == "Mails").OutputStyle = OutputStyle.Concise;
        main.RestorePreferences(withProfile); await Task.Delay(100);
        var profileShown = BothShow("API in use", true, new ContentPrivacy(false, ["Mails"], false).Explanation(local.RewriteEndpoint)) && !ChipShowsApi();
        Element<Button>("PrivacyBadge").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); await Task.Delay(150);
        var opensProfiles = main.SettingsOpen && main.SettingsSection == MainWindow.ProfilesTitle;
        main.CloseSettings(); await Task.Delay(150);
        check(notesShown && opensModels && profileShown && opensProfiles,
            $"meeting notes through the API, from the moment they are chosen and once stored, and a stored profile with the Concise style each turn the badge to “API in use” and are named in its explanation, while the chip of the next dictation keeps the shield; the badge opens the section that holds the choice, Models for the notes and Profiles per app for the profile (notes {notesShown}; Models {opensModels}; profile {profileShown}; Profiles {opensProfiles})");

        bool Marked(RadioButton option, bool sends) =>
            Descendants(option).OfType<System.Windows.Shapes.Path>().Select(mark => mark.Style).SequenceEqual([(Style)main.FindResource(sends ? "GoesToApiMark" : "StaysOnThisPcMark")])
            && AutomationProperties.GetHelpText(option) == (sends ? "Sends text to your API, never audio" : "Stays on this PC");
        var textStyles = new[] { ("OutputExact", false), ("OutputClean", false), ("OutputConcise", true), ("OutputLocal", false) }.All(option => Marked(Element<RadioButton>(option.Item1), option.Item2));
        var notesStyles = Descendants(panel.NotesStyleChoice).OfType<RadioButton>().ToArray();
        var notesMarked = notesStyles.Length == 3 && notesStyles.All(option => Marked(option, AutomationProperties.GetName(option) == "Meeting notes: API"));
        check(textStyles && notesMarked,
            $"in Settings each text style and each way to write meeting notes carries one mark and its words for a screen reader: the API symbol for Concise and for API notes, the shield for the others (text styles {textStyles}; notes {notesMarked})");

        main.RestorePreferences(before); await Task.Delay(100);
        main.ShowPage(pageBefore); await Task.Delay(150);
        check(!Settings.Differences(before, Settings.Load()).Any() && main.UnsavedPreferenceSections.Count == 0 && !main.SettingsOpen,
            "the content privacy checks leave the stored preferences as they were, no value shown that is not stored and Settings closed");
    }
}
