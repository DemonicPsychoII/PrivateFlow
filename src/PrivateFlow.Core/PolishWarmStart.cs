namespace PrivateFlow.Core;

// How long an idle Local polish server stays loaded: five minutes, as before this setting, thirty minutes or until Quit.
public enum KeepPolishWarm { FiveMinutes, ThirtyMinutes, UntilQuit }

// What is known about a recording dictation at a tick of the window's timer. HoldToTalk: started by a shortcut in hold to talk.
// Recorded: the audio captured so far. PolishOnGpu: its Local polish server would run on the GPU. SpeechModelLoaded: its speech model
// has loaded. LocalModelBusy: another task, such as meeting notes, holds the shared lock of the local models.
public readonly record struct PolishWarmStartFacts(OutputStyle Style, bool LiteralMode, bool HoldToTalk, TimeSpan Recorded, bool PolishOnGpu, bool SpeechModelLoaded, bool LocalModelBusy);

// The Local polish server starts while the user speaks, so the first polish after a start or an unload need not wait for its model.
public static class PolishWarmStart
{
    // Only for a dictation that will use Local polish: none in Literal mode, which keeps the words as spoken, and none for another style.
    // A hold-to-talk press starts it only once it is longer than a tap, which is discarded. On the GPU it waits for the speech model, so
    // the two loads do not compete for GPU memory. While another task holds the lock nothing starts, and the polish waits as before.
    public static bool Starts(PolishWarmStartFacts facts) =>
        facts.Style == OutputStyle.LocalPolish && !facts.LiteralMode
        && (!facts.HoldToTalk || facts.Recorded >= HeldShortcut.MinimumHold)
        && (!facts.PolishOnGpu || facts.SpeechModelLoaded)
        && !facts.LocalModelBusy;

    // Whether a server idle for this long is unloaded.
    public static bool Unloads(KeepPolishWarm keepWarm, TimeSpan idle) => keepWarm switch
    {
        KeepPolishWarm.UntilQuit => false,
        KeepPolishWarm.ThirtyMinutes => idle >= TimeSpan.FromMinutes(30),
        _ => idle >= TimeSpan.FromMinutes(5),
    };
}
