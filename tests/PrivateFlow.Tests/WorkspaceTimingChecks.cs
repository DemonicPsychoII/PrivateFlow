using System.Globalization;
using System.Text.Json;
using PrivateFlow.Verification;
using static Harness;
using static PrivateFlow.Windows.PowerShellChild;

// The rule of the workspace verification's timing checks (src/PrivateFlow.Verification/WorkspaceVerification.Timing.cs, which the test
// project links), on synthetic tries instead of a measured interface thread.
static class WorkspaceTimingChecks
{
    public static async Task VerifyTimingTriesAsync()
    {
        const double Bound = 0.25;
        var secondTries = 0;
        Func<Task<double>> Again(double seconds) => () => { secondTries++; return Task.FromResult(seconds); };
        var quiet = await TimingTries.MeasureAsync(0.08, Bound, Again(0.5));
        Check(quiet == new TimingTries(0.08, null) && quiet.Within(Bound) && secondTries == 0, "a first try within the bound passes without a second try");
        var spike = await TimingTries.MeasureAsync(0.42, Bound, Again(0.09));
        Check(spike == new TimingTries(0.42, 0.09) && spike.Better == 0.09 && spike.Within(Bound) && secondTries == 1,
            "a single spike that misses the bound on the first try passes on the second");
        var slower = await TimingTries.MeasureAsync(0.40, Bound, Again(0.38));
        Check(slower.Better == 0.38 && !slower.Within(Bound) && secondTries == 2, "a slow interface misses both tries and still fails");
        var atBound = await TimingTries.MeasureAsync(Bound, Bound, Again(Bound));
        Check(!atBound.Within(Bound) && secondTries == 3, "a try at the bound misses it, as the single try did before");
        static string Seconds(double seconds) => seconds.ToString("0.00 s", CultureInfo.InvariantCulture);
        Same(spike.Describe(Seconds), "0.42 s, again 0.09 s", "both tries are named in the check");
        Same(quiet.Describe(Seconds), "0.08 s", "a single try is named alone");
        var rescue = spike.Rescue("the interface thread stays responsive", Bound, Seconds);
        Check(rescue == "the interface thread stays responsive (0.42 s, again 0.09 s, bound 0.25 s)" && new[] { quiet, slower, atBound }.All(tries => tries.Rescue("a check", Bound, Seconds) is null),
            "a check that holds only through its second try is reported with both tries and the bound; one that holds at once or fails is not");
        if (!OperatingSystem.IsWindows()) { Check(true, "the job's log of rescued timings is checked on Windows only; not run here"); return; }
        // The job's log: Invoke-WorkspaceVerification of eval-common.ps1 with a stand-in host that writes the result.json the verification
        // host would, once with a rescue and once without.
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "scripts", "eval-common.ps1"))) repository = repository.Parent;
        if (repository is null) throw new Exception("The checkout was not found.");
        var root = Directory.CreateTempSubdirectory("PrivateFlow-timing-rescues-").FullName;
        try
        {
            foreach (var (name, rescued) in new[] { ("rescued", new[] { rescue }), ("quiet", Array.Empty<string?>()) })
            {
                File.WriteAllText(Path.Combine(root, name + ".json"), JsonSerializer.Serialize(new { Passed = true, Checks = new[] { "a check" }, RescuedTimings = rescued }));
                Directory.CreateDirectory(Path.Combine(root, name));
            }
            File.WriteAllText(Path.Combine(root, "host.cmd"), "@copy /y \"%~dp0%~nx2.json\" \"%~2\\result.json\" >nul\r\n");
            var runner = Path.Combine(root, "run.ps1");
            File.WriteAllText(runner, """
                param([string]$Scripts, [string]$Root)
                . (Join-Path $Scripts 'eval-common.ps1')
                foreach ($name in 'rescued', 'quiet') {
                    $result = Invoke-WorkspaceVerification (Join-Path $Root 'host.cmd') (Join-Path $Root 'data') (Join-Path $Root $name)
                    "$name returned $(@($result).Count) result with $(@($result.RescuedTimings).Count) rescued"
                }
                """);
            var shells = new[] { Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe") }
                .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Select(folder => Path.Combine(folder.Trim(), "pwsh.exe")).Where(File.Exists).Take(1));
            foreach (var shell in shells)
            {
                var start = new System.Diagnostics.ProcessStartInfo(shell) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }.WithoutInheritedModulePath();
                foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", runner, "-Scripts", Path.Combine(repository.FullName, "scripts"), "-Root", root }) start.ArgumentList.Add(argument);
                using var process = System.Diagnostics.Process.Start(start)!;
                var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(60000)) { process.Kill(true); throw new Exception("The check of the rescued timings' log timed out."); }
                Same(string.Join(" | ", (await output).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) + (await errors).Trim(),
                    $"Timing rescued by its second try: {rescue} | rescued returned 1 result with 1 rescued | quiet returned 1 result with 0 rescued",
                    $"in {Path.GetFileName(shell)}, the workspace verification's helper writes one line per rescued timing to the job's log, none without, and returns the result unchanged");
            }
        }
        finally { Directory.Delete(root, true); }
    }
}
