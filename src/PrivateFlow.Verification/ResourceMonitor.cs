using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using PrivateFlow.Windows;

namespace PrivateFlow.Verification;

// --monitor-resources <process-id> <output-folder> [<interval-milliseconds>]: samples a process and every process started under it until
// they have ended (at most ten seconds after the first one) or a file named "stop" appears in the output folder, then writes resources.json
// (ResourceReport and what was sampled) and resources.csv (every sample). Per process: processor time, working set, private memory and the
// operating system's peaks of both, dedicated GPU memory and GPU engine utilization from Windows' counters; for the machine: processor
// use, available memory and, where nvidia-smi exists, the whole GPU. Only numbers and process names are read; nothing of what the
// processes hold.
internal static class ResourceMonitor
{
    public const int DefaultIntervalMilliseconds = 500;
    private static readonly TimeSpan AfterRoot = TimeSpan.FromSeconds(10);

    private sealed class Member(nint handle, string label)
    {
        public nint Handle { get; } = handle;
        public string Label { get; } = label;
        public bool Ended { get; set; }
        public long PeakWorkingSet { get; set; }
        public long PeakPrivate { get; set; }
    }

    public static int Run(int rootProcessId, string outputFolder, int intervalMilliseconds)
    {
        Directory.CreateDirectory(outputFolder);
        var options = new JsonSerializerOptions { WriteIndented = true };
        var reportFile = Path.Combine(outputFolder, "resources.json");
        try
        {
            var root = Native.OpenProcess(Native.QueryLimitedInformation | Native.Synchronize, false, rootProcessId);
            if (root == 0) throw new InvalidOperationException($"Process {rootProcessId} is not running or cannot be read.");
            var rootCreation = Native.Creation(root);
            var members = new Dictionary<(int ProcessId, long CreationTicks), Member> { [(rootProcessId, rootCreation)] = new(root, Label(root, rootProcessId)) };
            using var counters = GpuCounters.Open();
            using var gpu = NvidiaSmiLoop.Start(intervalMilliseconds);
            var ticks = new List<ResourceTick>();
            var clock = Stopwatch.StartNew();
            var system = new SystemProcessor();
            TimeSpan? rootEnded = null;
            using var csv = new StreamWriter(Path.Combine(outputFolder, "resources.csv"), false, new UTF8Encoding(false));
            csv.WriteLine("seconds,scope,process_id,label,cpu_seconds,working_set_mib,private_mib,gpu_memory_mib,gpu_utilization_percent,system_cpu_percent,available_memory_mib,gpu_used_mib,gpu_power_watts,gpu_temperature_celsius,gpu_clock_mhz");
            while (true)
            {
                AddChildren(members);
                var seconds = clock.Elapsed.TotalSeconds;
                var engines = counters.Engines(); var memory = counters.DedicatedMemory();
                var utilization = GpuUsage.UtilizationByProcess(engines); var dedicated = GpuUsage.DedicatedBytesByProcess(memory);
                var readings = new List<ProcessReading>();
                foreach (var ((processId, _), member) in members.Where(pair => !pair.Value.Ended).ToList())
                {
                    var ended = Native.WaitForSingleObject(member.Handle, 0) == 0;
                    var cpu = Native.ProcessorSeconds(member.Handle);
                    var (workingSet, peakWorkingSet, privateBytes, peakPrivate) = ended ? (0, member.PeakWorkingSet, 0, member.PeakPrivate) : Native.Memory(member.Handle);
                    member.PeakWorkingSet = Math.Max(member.PeakWorkingSet, peakWorkingSet); member.PeakPrivate = Math.Max(member.PeakPrivate, peakPrivate);
                    readings.Add(new(processId, member.Label, cpu, workingSet, member.PeakWorkingSet, privateBytes, member.PeakPrivate,
                        ended ? 0 : dedicated.GetValueOrDefault(processId), ended ? 0 : utilization.GetValueOrDefault(processId)));
                    // An ended process gives its final processor time once, then leaves the samples.
                    if (ended) { member.Ended = true; Native.CloseHandle(member.Handle); }
                }
                var alive = members.Where(pair => !pair.Value.Ended).Select(pair => pair.Key.ProcessId).ToHashSet();
                var tick = new ResourceTick(seconds, readings, GpuUsage.Utilization(engines, alive), new(system.Percent(), Native.AvailableMemory(), gpu.Latest));
                ticks.Add(tick);
                Write(csv, tick);
                if (members[(rootProcessId, rootCreation)].Ended) rootEnded ??= clock.Elapsed;
                var allEnded = members.Values.All(member => member.Ended);
                if (allEnded || rootEnded is { } at && clock.Elapsed - at > AfterRoot || File.Exists(Path.Combine(outputFolder, "stop"))) break;
                Thread.Sleep(intervalMilliseconds);
            }
            foreach (var member in members.Values.Where(member => !member.Ended)) Native.CloseHandle(member.Handle);
            var report = ResourceSummary.Summarize(ticks, Environment.ProcessorCount);
            File.WriteAllText(reportFile, JsonSerializer.Serialize(new
            {
                Passed = true, RootProcessId = rootProcessId, IntervalMilliseconds = intervalMilliseconds, MemoryMiB = Math.Round(Native.TotalMemory() / 1048576.0, 1),
                GpuCounters = counters.Available, NvidiaSmi = gpu.Available, report.Seconds, report.Samples, report.LogicalProcessors, report.Tree, report.Processes, report.System
            }, options));
            return 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            File.WriteAllText(reportFile, JsonSerializer.Serialize(new { Passed = false, Error = ex.Message }, options));
            return 1;
        }
    }

    // Every process whose parent is a member, found from one snapshot, as ProcessTree decides.
    private static void AddChildren(Dictionary<(int ProcessId, long CreationTicks), Member> members)
    {
        var snapshot = Native.Processes();
        var known = members.Keys.Select(key => key.ProcessId).ToHashSet();
        var candidates = new List<(ProcessEntry Entry, nint Handle)>();
        bool found;
        do
        {
            found = false;
            foreach (var (processId, parentId) in snapshot.Where(process => known.Contains(process.ParentProcessId) && !known.Contains(process.ProcessId)))
            {
                var handle = Native.OpenProcess(Native.QueryLimitedInformation | Native.Synchronize, false, processId);
                if (handle == 0) { known.Add(processId); continue; }
                candidates.Add((new(processId, parentId, Native.Creation(handle)), handle));
                known.Add(processId); found = true;
            }
        } while (found);
        if (candidates.Count == 0) return;
        var grown = ProcessTree.Grow(members.Keys.ToHashSet(), candidates.Select(candidate => candidate.Entry).ToList());
        foreach (var (entry, handle) in candidates)
        {
            if (grown.Contains((entry.ProcessId, entry.CreationTicks)) && !members.ContainsKey((entry.ProcessId, entry.CreationTicks)))
                members[(entry.ProcessId, entry.CreationTicks)] = new(handle, Label(handle, entry.ProcessId));
            else Native.CloseHandle(handle);
        }
    }

    private static string Label(nint handle, int processId)
    {
        var image = Native.ImageName(handle) ?? $"process {processId}";
        return ProcessLabels.Label(image[(image.LastIndexOf('\\') + 1)..], Native.CommandLine(handle));
    }

    private static void Write(StreamWriter csv, ResourceTick tick)
    {
        static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
        static string Optional(double? value) => value is { } known ? Number(known) : "";
        static string MiB(long bytes) => Number(bytes / 1048576.0);
        var seconds = Number(tick.Seconds);
        foreach (var reading in tick.Processes)
            csv.WriteLine($"{seconds},process,{reading.ProcessId},\"{reading.Label.Replace("\"", "'")}\",{Number(reading.CpuSeconds)},{MiB(reading.WorkingSetBytes)},{MiB(reading.PrivateBytes)},{MiB(reading.GpuDedicatedBytes)},{Number(reading.GpuUtilizationPercent)},,,,,,");
        var gpu = tick.System.Gpu;
        csv.WriteLine($"{seconds},tree,,,{Number(tick.Processes.Sum(reading => reading.CpuSeconds))},{MiB(tick.Processes.Sum(reading => reading.WorkingSetBytes))},{MiB(tick.Processes.Sum(reading => reading.PrivateBytes))}," +
            $"{MiB(tick.Processes.Sum(reading => reading.GpuDedicatedBytes))},{Number(tick.TreeGpuUtilizationPercent)},{Number(tick.System.CpuPercent)},{MiB(tick.System.AvailableMemoryBytes)}," +
            $"{Optional(gpu?.MemoryUsedMiB)},{Optional(gpu?.PowerWatts)},{Optional(gpu?.TemperatureCelsius)},{Optional(gpu?.ClockMHz)}");
        csv.Flush();
    }

    // The whole machine's processor use between two calls, from GetSystemTimes (kernel time includes idle time).
    private sealed class SystemProcessor
    {
        private (long Idle, long Kernel, long User)? previous;
        public double Percent()
        {
            if (!Native.GetSystemTimes(out var idle, out var kernel, out var user)) return 0;
            var last = previous; previous = (idle, kernel, user);
            if (last is not { } before) return 0;
            var total = kernel - before.Kernel + (user - before.User);
            return total <= 0 ? 0 : Math.Clamp(100.0 * (total - (idle - before.Idle)) / total, 0, 100);
        }
    }

    // Windows' GPU counters through PDH, with their English names so a German Windows reads the same counters. Empty when the counters
    // are missing, as on Windows without a WDDM 2 driver. Engine utilization comes from the raw running time (GpuEngineRates).
    private sealed class GpuCounters : IDisposable
    {
        private const uint FormatDouble = 0x200, NoCap = 0x8000, MoreData = 0x800007D2;
        private nint query, engine, memory;
        private readonly EngineRateWindow window = new(10 * TimeSpan.TicksPerSecond);
        public bool Available { get; private set; }

        public static GpuCounters Open()
        {
            var counters = new GpuCounters();
            if (Pdh.PdhOpenQueryW(null, 0, out counters.query) != 0) return counters;
            counters.Available = Pdh.PdhAddEnglishCounterW(counters.query, @"\GPU Engine(*)\Running Time", 0, out counters.engine) == 0
                & Pdh.PdhAddEnglishCounterW(counters.query, @"\GPU Process Memory(*)\Dedicated Usage", 0, out counters.memory) == 0;
            // A rate needs two readings; the first one only sets the start.
            if (counters.Available) _ = counters.Engines();
            return counters;
        }
        // Collects once for both counters, so call it before DedicatedMemory.
        public IReadOnlyList<(string Instance, double Percent)> Engines()
        {
            if (!Available || Pdh.PdhCollectQueryData(query) != 0) return [];
            return window.Rates(ReadRaw(engine));
        }
        public IReadOnlyList<(string Instance, double Bytes)> DedicatedMemory() => Available ? Read(memory) : [];

        private static List<EngineTime> ReadRaw(nint counter)
        {
            uint size = 0;
            if (Pdh.PdhGetRawCounterArrayW(counter, ref size, out _, 0) != MoreData || size == 0) return [];
            var buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (Pdh.PdhGetRawCounterArrayW(counter, ref size, out var count, buffer) != 0) return [];
                var readings = new List<EngineTime>((int)count);
                var itemSize = Marshal.SizeOf<Pdh.RawItem>();
                for (var index = 0; index < count; index++)
                {
                    var item = Marshal.PtrToStructure<Pdh.RawItem>(buffer + index * itemSize);
                    if (item.Status is 0 or 1 && Marshal.PtrToStringUni(item.Name) is { } name)
                        readings.Add(new(name, item.FirstValue, (long)((ulong)item.TimestampHigh << 32 | item.TimestampLow)));
                }
                return readings;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        private static List<(string Instance, double Value)> Read(nint counter)
        {
            uint size = 0;
            var status = Pdh.PdhGetFormattedCounterArrayW(counter, FormatDouble | NoCap, ref size, out _, 0);
            if (status != MoreData || size == 0) return [];
            var buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (Pdh.PdhGetFormattedCounterArrayW(counter, FormatDouble | NoCap, ref size, out var count, buffer) != 0) return [];
                var values = new List<(string, double)>((int)count);
                var itemSize = Marshal.SizeOf<Pdh.Item>();
                for (var index = 0; index < count; index++)
                {
                    var item = Marshal.PtrToStructure<Pdh.Item>(buffer + index * itemSize);
                    // A status other than valid or new data is a value Windows could not compute this time.
                    if (item.Status is 0 or 1 && Marshal.PtrToStringUni(item.Name) is { } name) values.Add((name, item.Value));
                }
                return values;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        public void Dispose() { if (query != 0) { Pdh.PdhCloseQuery(query); query = 0; } }
    }

    // nvidia-smi's own loop, read as it prints; the latest sample is the GPU's state. Tied to this process so it cannot outlive it.
    private sealed class NvidiaSmiLoop : IDisposable
    {
        private readonly Process? process;
        private GpuSample? latest;
        private NvidiaSmiLoop(Process? process) => this.process = process;
        public bool Available => process is not null;
        public GpuSample? Latest { get { lock (this) return latest; } }

        public static NvidiaSmiLoop Start(int intervalMilliseconds)
        {
            var start = new ProcessStartInfo("nvidia-smi") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { $"--query-gpu={NvidiaSmi.Query}", "--format=csv,noheader,nounits", "--id=0", $"--loop-ms={intervalMilliseconds}" }) start.ArgumentList.Add(argument);
            Process? process;
            try { process = Process.Start(start); }
            catch (System.ComponentModel.Win32Exception) { return new(null); }
            if (process is null) return new(null);
            HelperProcessJob.Attach(process);
            var loop = new NvidiaSmiLoop(process);
            process.OutputDataReceived += (_, line) => { if (NvidiaSmi.Parse(line.Data) is { } sample) lock (loop) loop.latest = sample; };
            process.ErrorDataReceived += (_, _) => { };
            process.BeginOutputReadLine(); process.BeginErrorReadLine();
            return loop;
        }
        public void Dispose()
        {
            if (process is null) return;
            try { if (!process.HasExited) { process.Kill(); process.WaitForExit(2000); } } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
            process.Dispose();
        }
    }

    private static class Pdh
    {
        [StructLayout(LayoutKind.Sequential)] public struct Item { public nint Name; public uint Status; public double Value; }
        // PDH_RAW_COUNTER_ITEM_W: the name, then PDH_RAW_COUNTER with its FILETIME timestamp in two halves.
        [StructLayout(LayoutKind.Sequential)] public struct RawItem
        {
            public nint Name; public uint Status, TimestampLow, TimestampHigh; public long FirstValue, SecondValue; public uint MultiCount;
        }
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] public static extern uint PdhGetRawCounterArrayW(nint counter, ref uint bufferSize, out uint itemCount, nint buffer);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] public static extern uint PdhOpenQueryW(string? source, nint userData, out nint query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] public static extern uint PdhAddEnglishCounterW(nint query, string path, nint userData, out nint counter);
        [DllImport("pdh.dll")] public static extern uint PdhCollectQueryData(nint query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] public static extern uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint bufferSize, out uint itemCount, nint buffer);
        [DllImport("pdh.dll")] public static extern uint PdhCloseQuery(nint query);
    }

    private static class Native
    {
        public const uint QueryLimitedInformation = 0x1000, Synchronize = 0x100000;
        private const uint SnapshotProcesses = 2, CommandLineInformation = 60;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct ProcessEntry32
        {
            public uint Size, Usage, ProcessId; public nint DefaultHeapId; public uint ModuleId, Threads, ParentProcessId; public int PriorityClassBase; public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
        }
        [StructLayout(LayoutKind.Sequential)] private struct MemoryCounters
        {
            public uint Size, PageFaultCount; public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage,
                QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
        }
        [StructLayout(LayoutKind.Sequential)] private struct MemoryStatus
        {
            public uint Length, MemoryLoad; public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)] public static extern nint OpenProcess(uint access, bool inherit, int processId);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(nint handle);
        [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(nint handle, uint milliseconds);
        [DllImport("kernel32.dll")] public static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);
        [DllImport("kernel32.dll")] private static extern bool K32GetProcessMemoryInfo(nint process, ref MemoryCounters counters, uint size);
        [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern nint CreateToolhelp32Snapshot(uint flags, uint processId);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(nint snapshot, ref ProcessEntry32 entry);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(nint snapshot, ref ProcessEntry32 entry);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageNameW(nint process, uint flags, StringBuilder name, ref uint size);
        [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(nint process, uint informationClass, nint information, uint length, out uint returned);

        public static List<(int ProcessId, int ParentProcessId)> Processes()
        {
            var processes = new List<(int, int)>();
            var snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
            if (snapshot == -1) return processes;
            try
            {
                var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
                for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry)) processes.Add(((int)entry.ProcessId, (int)entry.ParentProcessId));
            }
            finally { CloseHandle(snapshot); }
            return processes;
        }
        public static long Creation(nint process) => GetProcessTimes(process, out var creation, out _, out _, out _) ? creation : 0;
        public static double ProcessorSeconds(nint process) => GetProcessTimes(process, out _, out _, out var kernel, out var user) ? (kernel + user) / 1e7 : 0;
        public static (long WorkingSet, long PeakWorkingSet, long Private, long PeakPrivate) Memory(nint process)
        {
            var counters = new MemoryCounters { Size = (uint)Marshal.SizeOf<MemoryCounters>() };
            return K32GetProcessMemoryInfo(process, ref counters, counters.Size)
                ? ((long)counters.WorkingSetSize, (long)counters.PeakWorkingSetSize, (long)counters.PrivateUsage, (long)counters.PeakPagefileUsage) : (0, 0, 0, 0);
        }
        public static long AvailableMemory() => Status() is { } status ? (long)status.AvailablePhysical : 0;
        public static long TotalMemory() => Status() is { } status ? (long)status.TotalPhysical : 0;
        private static MemoryStatus? Status()
        {
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            return GlobalMemoryStatusEx(ref status) ? status : null;
        }
        public static string? ImageName(nint process)
        {
            var size = 32768u; var name = new StringBuilder((int)size);
            return QueryFullProcessImageNameW(process, 0, name, ref size) ? name.ToString() : null;
        }
        // The command line as Windows keeps it for the process (a UNICODE_STRING at the start of the buffer, its text after it).
        public static string? CommandLine(nint process)
        {
            NtQueryInformationProcess(process, CommandLineInformation, 0, 0, out var needed);
            if (needed == 0) return null;
            var buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (NtQueryInformationProcess(process, CommandLineInformation, buffer, needed, out _) != 0) return null;
                var length = (ushort)Marshal.ReadInt16(buffer);
                var text = Marshal.ReadIntPtr(buffer, nint.Size);
                return text == 0 ? null : Marshal.PtrToStringUni(text, length / 2);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }
}

// --busy-processors <threads> <seconds>: keeps that many logical processors busy at normal priority, as a build beside the app does, for at
// most the given time. The benchmark's processor-busy condition ends it as soon as its workload has run.
internal static class ProcessorLoad
{
    public static int Run(int threads, int seconds)
    {
        var until = Stopwatch.StartNew();
        var workers = Enumerable.Range(0, Math.Max(1, threads)).Select(_ => new Thread(() =>
        {
            var value = 1.0;
            while (until.Elapsed.TotalSeconds < seconds) for (var step = 0; step < 100_000; step++) value = value * 1.000001 + 1e-9;
            GC.KeepAlive(value);
        }) { IsBackground = true, Priority = ThreadPriority.Normal }).ToList();
        workers.ForEach(worker => worker.Start());
        workers.ForEach(worker => worker.Join());
        return 0;
    }
}
