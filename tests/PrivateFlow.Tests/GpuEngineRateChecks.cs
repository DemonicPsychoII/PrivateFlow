using PrivateFlow.Verification;
using static Harness;

// The GPU engine utilization the resource monitor computes from two raw readings of each engine's running time
// (src/PrivateFlow.Verification/ResourceMeasurements.cs), as Windows' own rate counter left whole runs at 0 %.
static class GpuEngineRateChecks
{
    public static void VerifyGpuEngineRates()
    {
        const string Busy = "pid_10_luid_0x00000001_0xE6BF082E_phys_0_eng_0_engtype_3D", Idle = "pid_10_luid_0x00000001_0xE6BF082E_phys_0_eng_9_engtype_Copy";
        const string Reused = "pid_20_luid_0x00000001_0xE6BF082E_phys_0_eng_0_engtype_3D", Stalled = "pid_30_luid_0x00000001_0xE6BF082E_phys_0_eng_0_engtype_3D";
        var previous = new Dictionary<string, EngineTime>
        {
            [Busy] = new(Busy, 1_000_000, 50_000_000), [Idle] = new(Idle, 400, 50_000_000), [Reused] = new(Reused, 9_000_000, 50_000_000), [Stalled] = new(Stalled, 10, 50_000_000),
        };
        // Half a second later in 100 ns units: the 3D engine ran 3,750,000 of 5,000,000 ticks.
        var rates = GpuEngineRates.Rates(previous,
        [
            new(Busy, 4_750_000, 55_000_000), new(Idle, 400, 55_000_000), new(Reused, 20, 55_000_000), new(Stalled, 10, 50_000_000),
            new("pid_40_luid_0x00000001_0xE6BF082E_phys_0_eng_0_engtype_3D", 2_000_000, 55_000_000),
        ]).ToDictionary(rate => rate.Instance, rate => rate.Percent);
        Check(rates.TryGetValue(Busy, out var busy) && Math.Abs(busy - 75) < 1e-9, $"an engine that ran 0.375 of 0.5 s was 75 % busy ({busy})");
        Check(rates.TryGetValue(Idle, out var idle) && idle == 0, "an engine whose running time did not move was idle");
        Check(!rates.ContainsKey(Reused), "an engine whose running time went back, a new process under a reused name, has no rate");
        Check(!rates.ContainsKey(Stalled), "an engine whose timestamp did not advance has no rate");
        Check(rates.Count == 2, $"an engine without an earlier reading has no rate yet ({rates.Count} rates)");
        // Fed into the per-process figure, as the monitor does.
        var perProcess = GpuUsage.UtilizationByProcess(rates.Select(rate => (rate.Key, rate.Value)));
        Check(perProcess.TryGetValue(10, out var process) && Math.Abs(process - 75) < 1e-9, $"the process is as busy as its busiest engine ({process})");
        VerifyRateWindow(Busy);
    }

    // Readings every half second of an engine that ran half the time, which Windows credited as 2.5 s every 5 s.
    private static void VerifyRateWindow(string instance)
    {
        const long Second = 10_000_000;
        var window = new EngineRateWindow(5 * Second);
        var percents = new List<double>();
        for (var tick = 0; tick <= 40; tick++)
        {
            var credited = tick / 10 * 25 * Second / 10;
            var rates = window.Rates([new(instance, credited, tick * Second / 2)]);
            if (tick == 0) Check(rates.Count == 0, "the first reading only starts the window");
            else percents.Add(rates.Single().Percent);
        }
        Check(percents.Skip(9).All(percent => Math.Abs(percent - 50) < 1e-9), $"once the window is full, every rate spans whole steps and reads 50 % ({string.Join(" ", percents.Skip(9))})");
        Check(percents.All(percent => percent <= 100 + 1e-9), "no rate in the window exceeds 100 %");
        var reused = new EngineRateWindow(5 * Second);
        reused.Rates([new(instance, 9 * Second, 0)]);
        Check(reused.Rates([new(instance, Second, Second)]).Count == 0, "a running time below the window's start, a new process under a reused name, has no rate");
        Check(new EngineRateWindow(5 * Second).Rates([]).Count == 0, "no readings, no rates");
    }
}
