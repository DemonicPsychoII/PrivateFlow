namespace PrivateFlow.Verification;

// The rule of the workspace verification's timing checks of a meeting: a timing whose first try misses its bound is measured once
// more, and the check holds when the better of the two tries is within the bound. A spike of other work on the PC misses one try and a
// slowdown on every try misses both. A slowdown that shows on a try with probability p fails a run with probability p² instead of p, and
// one tied to what only the first try meets passes every run: the second meeting does not repeat the checks made while the first one
// records, and the second press is not the run's first start with the window hidden (VALIDATION.md). Every rescue is reported (Rescue).
internal sealed record TimingTries(double First, double? Again)
{
    public double Better => Math.Min(First, Again ?? First);
    public bool Within(double bound) => Better < bound;
    public static async Task<TimingTries> MeasureAsync(double first, double bound, Func<Task<double>> again) => new(first, first < bound ? null : await again());
    // "0.31 s, again 0.09 s" with the format of one try.
    public string Describe(Func<double, string> format) => format(First) + (Again is { } again ? ", again " + format(again) : "");
    // A check that holds only through its second try, named with both tries and the bound for result.json and the job's log; null otherwise.
    public string? Rescue(string check, double bound, Func<double, string> format) =>
        First >= bound && Within(bound) ? $"{check} ({Describe(format)}, bound {format(bound)})" : null;
}
