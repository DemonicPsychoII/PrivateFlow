using System.Globalization;
using System.Text.RegularExpressions;

namespace PrivateFlow.Verification;

// What the resource monitor (ResourceMonitor.cs) makes of its samples, without WPF or the Windows API, so the pure checks compile this
// file too. MiB is bytes / 1,048,576.

internal sealed record ProcessEntry(int ProcessId, int ParentProcessId, long CreationTicks);

internal static class ProcessTree
{
    // The members of a tree after one snapshot: every member stays, and a process joins when its parent is a member created no later
    // than itself. Windows reuses process IDs, so a process older than the member with its parent's ID is not that member's child.
    public static IReadOnlySet<(int ProcessId, long CreationTicks)> Grow(IReadOnlySet<(int ProcessId, long CreationTicks)> members, IReadOnlyList<ProcessEntry> snapshot)
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(snapshot);
        var grown = new HashSet<(int ProcessId, long CreationTicks)>(members);
        bool added;
        do
        {
            added = false;
            foreach (var entry in snapshot)
            {
                if (grown.Contains((entry.ProcessId, entry.CreationTicks))) continue;
                if (grown.Any(member => member.ProcessId == entry.ParentProcessId && member.CreationTicks <= entry.CreationTicks))
                    added |= grown.Add((entry.ProcessId, entry.CreationTicks));
            }
        } while (added);
        return grown;
    }
}

internal static class ProcessLabels
{
    // The image name without .exe, then the first --mode argument, or the script a PowerShell host runs with -File.
    public static string Label(string imageName, string? commandLine)
    {
        var name = imageName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? imageName[..^4] : imageName;
        var arguments = Arguments(commandLine ?? "").Skip(1).ToList();
        if (arguments.FirstOrDefault(argument => argument.StartsWith("--", StringComparison.Ordinal)) is { } mode) return $"{name} {mode}";
        if (name.Equals("powershell", StringComparison.OrdinalIgnoreCase) || name.Equals("pwsh", StringComparison.OrdinalIgnoreCase))
        {
            var file = arguments.FindIndex(argument => argument.Equals("-File", StringComparison.OrdinalIgnoreCase));
            if (file >= 0 && file + 1 < arguments.Count)
            {
                var path = arguments[file + 1];
                return $"{name} {path[(path.LastIndexOfAny(['\\', '/']) + 1)..]}";
            }
        }
        return name;
    }

    // Whitespace separates arguments; a double-quoted part may hold spaces.
    private static IEnumerable<string> Arguments(string commandLine)
    {
        var current = new System.Text.StringBuilder();
        var quoted = false; var any = false;
        foreach (var character in commandLine)
        {
            if (character == '"') { quoted = !quoted; any = true; continue; }
            if (char.IsWhiteSpace(character) && !quoted)
            {
                if (any) { yield return current.ToString(); current.Clear(); any = false; }
                continue;
            }
            current.Append(character); any = true;
        }
        if (any) yield return current.ToString();
    }
}

// Windows' GPU counters per process: "GPU Engine" instances pid_<pid>_luid_<hex>_<hex>_phys_<n>_eng_<n>_engtype_<type> and "GPU Process
// Memory" instances pid_<pid>_luid_<hex>_<hex>_phys_<n>. A process's GPU utilization is its busiest engine's, as Task Manager shows it.
internal static partial class GpuUsage
{
    [GeneratedRegex(@"^pid_(\d+)_(luid_(?:0x)?[0-9A-Fa-f]+_(?:0x)?[0-9A-Fa-f]+_phys_\d+_eng_\d+)_engtype_.*$")]
    private static partial Regex EngineInstance();
    [GeneratedRegex(@"^pid_(\d+)_luid_(?:0x)?[0-9A-Fa-f]+_(?:0x)?[0-9A-Fa-f]+_phys_\d+$")]
    private static partial Regex MemoryInstance();

    public static IReadOnlyDictionary<int, double> UtilizationByProcess(IEnumerable<(string Instance, double Percent)> engines) =>
        Engines(engines).GroupBy(engine => engine.ProcessId)
            .ToDictionary(process => process.Key, process => Busiest(process.GroupBy(engine => engine.Engine, engine => engine.Percent)));

    public static double Utilization(IEnumerable<(string Instance, double Percent)> engines, IReadOnlySet<int> processIds) =>
        Busiest(Engines(engines).Where(engine => processIds.Contains(engine.ProcessId)).GroupBy(engine => engine.Engine, engine => engine.Percent));

    public static IReadOnlyDictionary<int, long> DedicatedBytesByProcess(IEnumerable<(string Instance, double Bytes)> memory)
    {
        var sums = new Dictionary<int, double>();
        foreach (var (instance, bytes) in memory)
            if (MemoryInstance().Match(instance) is { Success: true } match && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var process))
                sums[process] = sums.GetValueOrDefault(process) + Math.Max(0, bytes);
        return sums.ToDictionary(pair => pair.Key, pair => (long)Math.Round(pair.Value, MidpointRounding.AwayFromZero));
    }

    private static IEnumerable<(int ProcessId, string Engine, double Percent)> Engines(IEnumerable<(string Instance, double Percent)> engines)
    {
        foreach (var (instance, percent) in engines)
            if (EngineInstance().Match(instance) is { Success: true } match && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var process))
                yield return (process, match.Groups[2].Value, Math.Max(0, percent));
    }
    private static double Busiest(IEnumerable<IGrouping<string, double>> engines) => Math.Min(100, engines.Select(engine => engine.Sum()).DefaultIfEmpty(0).Max());
}

// One reading of an engine's cumulative running time ("GPU Engine(*)\Running Time", 100 ns units) with the counter's timestamp.
internal sealed record EngineTime(string Instance, long RunningTicks, long TimestampTicks);

// Windows' own utilization counter needs two collections per instance and reads 0 % for instances that come and go between them, so the
// utilization is computed from two raw readings of the running time instead.
internal static class GpuEngineRates
{
    // Per instance, the share of the interval between its two readings it ran, in percent. An instance without an earlier reading, or
    // whose running time went back (a new process under a reused name), or whose timestamp did not advance, has none.
    public static IReadOnlyList<(string Instance, double Percent)> Rates(IReadOnlyDictionary<string, EngineTime> previous, IReadOnlyList<EngineTime> current)
    {
        var rates = new List<(string Instance, double Percent)>();
        foreach (var reading in current)
        {
            if (!previous.TryGetValue(reading.Instance, out var earlier)) continue;
            long ran = reading.RunningTicks - earlier.RunningTicks, elapsed = reading.TimestampTicks - earlier.TimestampTicks;
            if (ran < 0 || elapsed <= 0) continue;
            rates.Add((reading.Instance, 100.0 * ran / elapsed));
        }
        return rates;
    }
}

// Windows adds to an engine's running time in steps of several seconds, so over one sampling interval a busy engine reads 0 % in most
// samples and far above 100 % in the others, which the cap at 100 cuts off. Each rate spans the readings of the last window instead:
// from the oldest kept reading of the instance, the latest one at or before the window's start or, early on, the first one.
internal sealed class EngineRateWindow(long windowTicks)
{
    private readonly Queue<(long Timestamp, Dictionary<string, EngineTime> Readings)> kept = new();

    public IReadOnlyList<(string Instance, double Percent)> Rates(IReadOnlyList<EngineTime> current)
    {
        var latest = current.GroupBy(reading => reading.Instance).ToDictionary(group => group.Key, group => group.Last());
        if (latest.Count == 0) return [];
        var now = latest.Values.Max(reading => reading.TimestampTicks);
        while (kept.Count > 1 && kept.ElementAt(1).Timestamp <= now - windowTicks) kept.Dequeue();
        var start = new Dictionary<string, EngineTime>();
        foreach (var (_, readings) in kept)
            foreach (var (instance, reading) in readings)
                start.TryAdd(instance, reading);
        kept.Enqueue((now, latest));
        return GpuEngineRates.Rates(start, current);
    }
}

internal sealed record GpuSample(string Name, double? UtilizationPercent, double? MemoryUsedMiB, double? MemoryTotalMiB, double? PowerWatts, double? TemperatureCelsius,
    double? ClockMHz, ulong? ThrottleReasons);

// The whole GPU as nvidia-smi reports it. Windows gives GPU memory per process only through its counters (GpuUsage); power, temperature,
// clock and throttling come from here. The name is last because it may hold commas.
internal static class NvidiaSmi
{
    public const string Query = "utilization.gpu,memory.used,memory.total,power.draw,temperature.gpu,clocks.sm,clocks_throttle_reasons.active,name";
    private static readonly string[] ReasonNames = ["idle", "application clocks", "power cap", "hardware slowdown", "sync boost", "software thermal", "hardware thermal", "power brake", "display clocks"];

    public static GpuSample? Parse(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        var fields = line.Split(',');
        if (fields.Length < 8) return null;
        var name = string.Join(',', fields[7..]).Trim();
        if (name.Length == 0) return null;
        var values = new double?[6];
        for (var index = 0; index < 6; index++)
        {
            var field = fields[index].Trim();
            if (IsUnavailable(field)) continue;
            if (!double.TryParse(field, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return null;
            values[index] = value;
        }
        var throttle = fields[6].Trim();
        ulong? reasons = null;
        if (!IsUnavailable(throttle))
        {
            if (!throttle.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || !ulong.TryParse(throttle[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var mask)) return null;
            reasons = mask;
        }
        return new(name, values[0], values[1], values[2], values[3], values[4], values[5], reasons);
    }
    private static bool IsUnavailable(string field) => field.StartsWith('[') && field.EndsWith(']');

    public static IReadOnlyList<string> ThrottleReasonNames(ulong mask)
    {
        var names = new List<string>();
        for (var bit = 0; bit < 64; bit++)
        {
            var value = 1UL << bit;
            if ((mask & value) == 0) continue;
            names.Add(bit < ReasonNames.Length ? ReasonNames[bit] : "0x" + value.ToString("x", CultureInfo.InvariantCulture));
        }
        return names;
    }
}

internal sealed record ProcessReading(int ProcessId, string Label, double CpuSeconds, long WorkingSetBytes, long PeakWorkingSetBytes, long PrivateBytes, long PeakPrivateBytes,
    long GpuDedicatedBytes, double GpuUtilizationPercent);
internal sealed record SystemReading(double CpuPercent, long AvailableMemoryBytes, GpuSample? Gpu);
internal sealed record ResourceTick(double Seconds, IReadOnlyList<ProcessReading> Processes, double TreeGpuUtilizationPercent, SystemReading System);

internal sealed record UsageSummary(double CpuCoresAverage, double CpuCoresPeak, double CpuPercentAverage, double WorkingSetPeakMiB, double PrivatePeakMiB, double GpuMemoryPeakMiB,
    double GpuUtilizationAverage, double GpuUtilizationPeak);
internal sealed record ProcessSummary(int ProcessId, string Label, double FirstSeconds, double LastSeconds, double CpuSeconds, UsageSummary Usage);
internal sealed record SystemSummary(double CpuPercentAverage, double CpuPercentPeak, double AvailableMemoryMinimumMiB, string? Gpu, double? GpuUtilizationAverage,
    double? GpuUtilizationPeak, double? GpuMemoryUsedPeakMiB, double? GpuMemoryTotalMiB, double? GpuPowerAverageWatts, double? GpuPowerPeakWatts, double? GpuTemperaturePeakCelsius,
    double? GpuClockMinimumMHz, IReadOnlyList<string> ThrottleReasons);
internal sealed record ResourceReport(double Seconds, int Samples, int LogicalProcessors, UsageSummary Tree, IReadOnlyList<ProcessSummary> Processes, SystemSummary System);

// A job's resources from the monitor's ticks: per process, for the whole process tree and for the machine. Memory peaks of the tree are
// sums at one moment; the operating system's own per-process peaks would add up moments that never met. Rates (processor and GPU
// utilization) start with the second tick, as the first has nothing to measure from.
internal static class ResourceSummary
{
    private const double Mebibyte = 1024 * 1024;

    public static ResourceReport Summarize(IReadOnlyList<ResourceTick> ticks, int logicalProcessors)
    {
        ArgumentNullException.ThrowIfNull(ticks);
        if (ticks.Count == 0)
            return new(0, 0, logicalProcessors, new(0, 0, 0, 0, 0, 0, 0, 0), [], new(0, 0, 0, null, null, null, null, null, null, null, null, null, []));
        var seconds = ticks[^1].Seconds - ticks[0].Seconds;
        var later = ticks.Skip(1).ToList();
        // Processor time of each process in each interval, keyed by the interval's later tick.
        var intervalTime = new Dictionary<int, double>[ticks.Count];
        for (var index = 1; index < ticks.Count; index++)
        {
            var before = ticks[index - 1].Processes.GroupBy(reading => reading.ProcessId).ToDictionary(group => group.Key, group => group.Last().CpuSeconds);
            intervalTime[index] = ticks[index].Processes.GroupBy(reading => reading.ProcessId)
                .ToDictionary(group => group.Key, group => Math.Max(0, group.Last().CpuSeconds - (before.TryGetValue(group.Key, out var earlier) ? earlier : 0)));
        }
        double Length(int index) => ticks[index].Seconds - ticks[index - 1].Seconds;

        var processes = new List<ProcessSummary>();
        foreach (var processId in ticks.SelectMany(tick => tick.Processes).Select(reading => reading.ProcessId).Distinct())
        {
            var held = Enumerable.Range(0, ticks.Count).Where(index => ticks[index].Processes.Any(reading => reading.ProcessId == processId)).ToList();
            var readings = held.Select(index => ticks[index].Processes.Last(reading => reading.ProcessId == processId)).ToList();
            var (first, last) = (ticks[held[0]].Seconds, ticks[held[^1]].Seconds);
            var average = held.Count > 1 && last > first ? (readings[^1].CpuSeconds - readings[0].CpuSeconds) / (last - first) : 0;
            var peak = held.Where(index => index > 0 && Length(index) > 0).Select(index => intervalTime[index][processId] / Length(index)).DefaultIfEmpty(0).Max();
            var rates = held.Where(index => index > 0).Select(index => ticks[index].Processes.Last(reading => reading.ProcessId == processId).GpuUtilizationPercent).ToList();
            processes.Add(new(processId, readings[^1].Label, RoundSeconds(first), RoundSeconds(last), RoundSeconds(readings[^1].CpuSeconds),
                new(Round(average, 2), Round(peak, 2), Round(average / logicalProcessors * 100, 1),
                    MiB(readings.Max(reading => Math.Max(reading.PeakWorkingSetBytes, reading.WorkingSetBytes))), MiB(readings.Max(reading => Math.Max(reading.PeakPrivateBytes, reading.PrivateBytes))),
                    MiB(readings.Max(reading => reading.GpuDedicatedBytes)), Round(Mean(rates) ?? 0, 1), Round(rates.DefaultIfEmpty(0).Max(), 1))));
        }

        var treeTime = Enumerable.Range(1, ticks.Count - 1).Sum(index => intervalTime[index].Values.Sum());
        var treeAverage = seconds > 0 ? treeTime / seconds : 0;
        var treePeak = Enumerable.Range(1, ticks.Count - 1).Where(index => Length(index) > 0).Select(index => intervalTime[index].Values.Sum() / Length(index)).DefaultIfEmpty(0).Max();
        var treeRates = later.Select(tick => tick.TreeGpuUtilizationPercent).ToList();
        var tree = new UsageSummary(Round(treeAverage, 2), Round(treePeak, 2), Round(treeAverage / logicalProcessors * 100, 1),
            MiB(ticks.Max(tick => tick.Processes.Sum(reading => reading.WorkingSetBytes))), MiB(ticks.Max(tick => tick.Processes.Sum(reading => reading.PrivateBytes))),
            MiB(ticks.Max(tick => tick.Processes.Sum(reading => reading.GpuDedicatedBytes))), Round(Mean(treeRates) ?? 0, 1), Round(treeRates.DefaultIfEmpty(0).Max(), 1));

        var processor = later.Select(tick => tick.System.CpuPercent).ToList();
        var gpu = ticks.Select(tick => tick.System.Gpu).OfType<GpuSample>().ToList();
        static IReadOnlyList<double> Values(IEnumerable<double?> values) => values.OfType<double>().ToList();
        var utilization = Values(gpu.Select(sample => sample.UtilizationPercent)); var used = Values(gpu.Select(sample => sample.MemoryUsedMiB));
        var total = Values(gpu.Select(sample => sample.MemoryTotalMiB)); var power = Values(gpu.Select(sample => sample.PowerWatts));
        var temperature = Values(gpu.Select(sample => sample.TemperatureCelsius)); var clock = Values(gpu.Select(sample => sample.ClockMHz));
        var mask = gpu.Aggregate(0UL, (combined, sample) => combined | (sample.ThrottleReasons ?? 0));
        var system = new SystemSummary(Round(Mean(processor) ?? 0, 1), Round(processor.DefaultIfEmpty(0).Max(), 1), MiB(ticks.Min(tick => tick.System.AvailableMemoryBytes)),
            gpu.Count > 0 ? gpu[^1].Name : null, Round(Mean(utilization), 1), Round(Highest(utilization), 1), Round(Highest(used), 1), Round(Highest(total), 1),
            Round(Mean(power), 1), Round(Highest(power), 1), Round(Highest(temperature), 1), Round(clock.Count > 0 ? clock.Min() : null, 1),
            [.. NvidiaSmi.ThrottleReasonNames(mask).Where(name => name != "idle")]);
        return new(RoundSeconds(seconds), ticks.Count, logicalProcessors, tree, processes, system);
    }

    private static double? Mean(IReadOnlyList<double> values) => values.Count > 0 ? values.Average() : null;
    private static double? Highest(IReadOnlyList<double> values) => values.Count > 0 ? values.Max() : null;
    private static double MiB(long bytes) => Round(bytes / Mebibyte, 1);
    private static double RoundSeconds(double seconds) => Round(seconds, 2);
    private static double Round(double value, int digits) => Math.Round(value, digits, MidpointRounding.AwayFromZero);
    private static double? Round(double? value, int digits) => value is { } known ? Round(known, digits) : null;
}
