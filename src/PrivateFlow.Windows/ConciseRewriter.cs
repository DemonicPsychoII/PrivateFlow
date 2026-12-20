using PrivateFlow.Core;

namespace PrivateFlow.Windows;

// Optional, opt-in API rewrite for the Concise output style. The transcript leaves the device;
// audio never does. Callers fall back to the rule-based Clean style on any failure.
public static class ConciseRewriter
{
    public static TimeSpan TimeLimit(string text) => TimeSpan.FromSeconds(Math.Clamp(6 + text.Length / 100.0, 10, 45));

    public static async Task<string> RewriteAsync(string text, Settings settings, CancellationToken cancellation, TimeProvider? clock = null, Action<string>? sending = null)
    {
        var quotes = new List<string>();
        var sent = ConcisePrompt.Protect(text, quotes);
        // A fixed 8 s cut off long dictations: a 150-word transcript already takes ~4-5 s with
        // gpt-6-luna, so longer ones silently fell back to Clean. Allow time per character.
        var timeLimit = TimeLimit(text);
        var result = ConcisePrompt.Unwrap(await ChatEndpoint.CompleteAsync(settings, ConcisePrompt.System(settings.Vocabulary), ConcisePrompt.Wrap(sent), 2048, timeLimit, cancellation, clock, sending));
        if (string.IsNullOrWhiteSpace(result)) throw new InvalidOperationException("Rewrite API returned no text.");
        if (!ConcisePrompt.IsPlausible(sent, result)) throw new InvalidOperationException("Rewrite model replied instead of rewriting.");
        var restored = ConcisePrompt.Restore(result, quotes) ?? throw new InvalidOperationException("Rewrite model changed quoted text.");
        if (!RewriteIntegrity.PreservesMeaning(text, restored, settings.TechnicalMode))
            throw new InvalidOperationException("Rewrite changed protected facts or technical text.");
        return restored;
    }
}
