using System.Diagnostics;
using System.Globalization;
using PrivateFlow.Verification;
using static Harness;
using static PrivateFlow.Windows.PowerShellChild;

static class ResourceMeasurementChecks
{
    const long MiB = 1_048_576;

    public static void VerifyResourceMeasurements()
    {
        VerifyProcessTree();
        VerifyProcessLabels();
        VerifyGpuCounters();
        VerifyNvidiaSamples();
        VerifyResourceSummary();
    }

    static void VerifyProcessTree()
    {
        var members = new HashSet<(int ProcessId, long CreationTicks)> { (420, 1000), (305, 1100) };
        ProcessEntry[] snapshot =
        [
            new(19, 51, 1250),
            new(51, 420, 1000),
            new(88, 305, 1200),
            new(72, 420, 999),
            new(420, 9, 1300),
            new(305, 420, 1400),
        ];
        var grown = ProcessTree.Grow(members, snapshot);
        Check(grown.Contains((420, 1000)) && grown.Contains((305, 1100)),
            "existing tree members remain after their original processes leave the snapshot");
        Check(grown.Contains((51, 1000)) && grown.Contains((19, 1250)),
            "a child created at the parent's timestamp and a grandchild listed before its parent are both found");
        Check(grown.Contains((88, 1200)), "a child created before its parent ID was reused still belongs to the retained original parent");
        Check(!grown.Contains((72, 999)), "a process created before the tracked parent with that ID is excluded");
        Check(!grown.Contains((420, 1300)), "an unrelated process that reuses a member's ID is excluded");
        Check(grown.Contains((305, 1400)) && grown.Count == 6, "a process that reuses an ID can join through its own parent");
        Check(members.SetEquals([(420, 1000), (305, 1100)]), "growing the process tree leaves the input set untouched");
        Check(ProcessTree.Grow(grown, []).SetEquals(grown), "an empty snapshot keeps the current tree");
        Check(ProcessTree.Grow(new HashSet<(int, long)>(), snapshot).Count == 0, "a tree without members has no descendants");
        CheckNullArgument(() => ProcessTree.Grow(null!, snapshot), "growing a tree rejects a null member set");
        CheckNullArgument(() => ProcessTree.Grow(members, null!), "growing a tree rejects a null process snapshot");
    }

    static void VerifyProcessLabels()
    {
        Same(ProcessLabels.Label("PrivateFlow.Verification.ExE", null), "PrivateFlow.Verification",
            "a null command line leaves the image name with its final executable suffix removed");
        Same(ProcessLabels.Label("private-flow.exe.worker.exe", ""), "private-flow.exe.worker",
            "an empty command line leaves an executable suffix in the middle of the name intact");
        Same(ProcessLabels.Label("worker.com", @"C:\tools\worker.com config--fast"), "worker.com",
            "a non-executable suffix stays and two dashes inside an argument do not label it");
        Same(ProcessLabels.Label("PrivateFlow.Verification.exe",
                "\"C:\\a b\\PrivateFlow.Verification.exe\"\tpipe1 \"--speech-worker fast\" --verbose"),
            "PrivateFlow.Verification --speech-worker fast", "the first double-dash argument after a quoted program keeps its quoted spaces");
        Same(ProcessLabels.Label("worker.exe", @"""--worker host.exe"" pipe1"), "worker",
            "a double-dash prefix in the program name is ignored");
        Same(ProcessLabels.Label("PoWeRsHeLl.EXE", """powershell.exe -NoProfile -fIlE "C:\repo with spaces\scripts\meeting-eval.ps1" -App x"""),
            "PoWeRsHeLl meeting-eval.ps1", "Windows PowerShell and its file flag match in any case and report the script's file name");
        Same(ProcessLabels.Label("pwsh.exe", @"pwsh -File C:\repo\verify.ps1"), "pwsh verify.ps1",
            "PowerShell 7 reports the file name of a script path without spaces");
        Same(ProcessLabels.Label("pwsh.exe", "pwsh -File verify.ps1 --resources"), "pwsh --resources",
            "a double-dash argument takes precedence over a PowerShell script name");
        Same(ProcessLabels.Label("pwsh.exe", "pwsh -NoProfile -File"), "pwsh",
            "a PowerShell file flag without a path leaves the image label alone");
        Same(ProcessLabels.Label("worker.exe", "worker -File run.ps1"), "worker",
            "the PowerShell file flag is ignored for other images");
    }

    static void VerifyGpuCounters()
    {
        const string firstAdapter = "luid_0x00000001_0xE6BF082E_phys_0";
        const string secondAdapter = "luid_0x00000002_0xA1234567_phys_0";
        (string Instance, double Percent)[] engines =
        [
            ($"pid_420_{firstAdapter}_eng_0_engtype_3D", 33.5),
            ($"pid_420_{firstAdapter}_eng_0_engtype_", 22.5),
            ($"pid_420_{firstAdapter}_eng_0_engtype_3D", -10),
            ($"pid_420_{firstAdapter}_eng_1_engtype_Video Decode 1", 50),
            ($"pid_420_{secondAdapter}_eng_1_engtype_Video Decode 1", 24),
            ("pid_420_luid_0x00000001_0xE6BF082E_phys_1_eng_1_engtype_Copy", 30),
            ($"pid_420_{firstAdapter}_eng_1_engtype_Video Decode 1", -10),
            ($"pid_305_{firstAdapter}_eng_0_engtype_3D", 40),
            ($"pid_305_{firstAdapter}_eng_1_engtype_Video Decode 1", 45),
            ($"pid_19_{firstAdapter}_eng_0_engtype_3D", 120),
            ($"pid_51_{secondAdapter}_eng_0_engtype_Copy", -20),
            ($"pid_72_{firstAdapter}", 99),
            ($"pid_72_{firstAdapter}_eng_0", 99),
            ($"pid_72_luid_0xZZZZZZZZ_0xE6BF082E_phys_0_eng_0_engtype_3D", 99),
            ($"junk_pid_72_{firstAdapter}_eng_0_engtype_3D", 99),
        ];
        var utilization = GpuUsage.UtilizationByProcess(engines);
        Check(utilization.GetValueOrDefault(420, -1) == 56,
            "process utilization sums positive instances of its busiest engine and separates engine numbers and adapter IDs");
        Check(utilization.GetValueOrDefault(305, -1) == 45, "each process has its own busiest engine");
        Check(utilization.GetValueOrDefault(19, -1) == 100, "process utilization is capped at 100 percent");
        Check(utilization.GetValueOrDefault(51, -1) == 0, "a readable engine with negative utilization contributes zero");
        Check(utilization.Count == 4 && !utilization.ContainsKey(72), "malformed engine names leave the process out of the results");
        Check(GpuUsage.Utilization(engines, new HashSet<int> { 420, 305 }) == 96,
            "tree utilization sums instances sharing an engine across its processes, even when their engine types differ");
        Check(GpuUsage.Utilization(engines, new HashSet<int> { 420, 305, 19 }) == 100,
            "tree utilization is capped at 100 percent");
        Check(GpuUsage.Utilization(engines, new HashSet<int> { 72, 88 }) == 0,
            "tree utilization is zero when no readable engine belongs to a selected process");
        Check(GpuUsage.Utilization(engines, new HashSet<int>()) == 0, "an empty process selection has no GPU utilization");

        var memory = GpuUsage.DedicatedBytesByProcess(
        [
            ($"pid_420_{firstAdapter}", 1_048_576.375),
            ($"pid_420_{secondAdapter}", 524_288.375),
            ($"pid_305_{firstAdapter}", 200),
            ($"pid_305_{secondAdapter}", -50),
            ($"pid_19_{secondAdapter}", -1),
            ($"pid_72_{firstAdapter}_eng_0_engtype_3D", 99),
            ("pid_72_luid_0x00000001_0xE6BF082E_phys_bad", 99),
            ($"junk_pid_72_{firstAdapter}", 99),
        ]);
        Check(memory.GetValueOrDefault(420, -1) == 1_572_865, "dedicated memory is rounded to whole bytes after adding a process's adapters");
        Check(memory.GetValueOrDefault(305, -1) == 200 && memory.GetValueOrDefault(19, -1) == 0,
            "negative dedicated memory contributes zero without affecting other adapters or processes");
        Check(memory.Count == 3 && !memory.ContainsKey(72), "engine names and malformed names do not contribute dedicated memory");
    }

    static void VerifyNvidiaSamples()
    {
        Same(NvidiaSmi.Query, "utilization.gpu,memory.used,memory.total,power.draw,temperature.gpu,clocks.sm,clocks_throttle_reasons.active,name",
            "the nvidia-smi query requests the fields in parser order");
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var sample = NvidiaSmi.Parse(" 45, 4434, 8188, 35.21, 61.5, 2100, 0x8000000000000004, NVIDIA GeForce RTX 4060, Laptop GPU  ");
            Check(sample == new GpuSample("NVIDIA GeForce RTX 4060, Laptop GPU", 45, 4434, 8188, 35.21, 61.5, 2100, 0x8000_0000_0000_0004),
                $"nvidia-smi parses decimal points regardless of culture, reads all throttle bits and keeps commas inside the trimmed GPU name ({sample})");
        }
        finally { CultureInfo.CurrentCulture = originalCulture; }

        var unavailable = NvidiaSmi.Parse("[N/A],[Not Supported], [Unavailable], [Disabled], [No sensor], [Unknown], [N/A], NVIDIA GPU");
        Check(unavailable == new GpuSample("NVIDIA GPU", null, null, null, null, null, null, null),
            "bracketed values become null independently of the text inside the brackets");
        var partial = NvidiaSmi.Parse("[N/A], 0, 8188, 0, [No sensor], 2100, 0x0, NVIDIA GPU");
        Check(partial == new GpuSample("NVIDIA GPU", null, 0, 8188, 0, null, 2100, 0),
            "a line with unavailable fields still keeps reported values including zero");
        Check(NvidiaSmi.Parse(null) is null && NvidiaSmi.Parse("") is null, "null and empty nvidia-smi lines have no sample");
        Check(NvidiaSmi.Parse("45,4434,8188,35,61,2100,NVIDIA GPU") is null, "a line with too few fields has no sample");
        Check(NvidiaSmi.Parse("45,4434,8188,35,61,2100,0x4,  ") is null, "a line without a GPU name has no sample");
        Check(NvidiaSmi.Parse("45,4434,8188,unknown,61,2100,0x4,NVIDIA GPU") is null, "an unbracketed invalid number rejects the sample");
        Check(NvidiaSmi.Parse("45,4434,8188,35,61,2100,0xZZ,NVIDIA GPU") is null, "an invalid hexadecimal throttle field rejects the sample");
        Check(NvidiaSmi.Parse("45,4434,8188,35,61,2100,4,NVIDIA GPU") is null, "a throttle value without the hexadecimal prefix rejects the sample");
        Check(NvidiaSmi.ThrottleReasonNames(0).Count == 0, "a zero throttle mask has no reasons");
        Check(NvidiaSmi.ThrottleReasonNames(0x8000_0000_0000_0BFF).SequenceEqual(
            ["idle", "application clocks", "power cap", "hardware slowdown", "sync boost", "software thermal",
             "hardware thermal", "power brake", "display clocks", "0x200", "0x800", "0x8000000000000000"]),
            "throttle reasons follow ascending bit order and unknown bits use unpadded lowercase hexadecimal");
    }

    static void VerifyResourceSummary()
    {
        ProcessReading root = new(420, "PrivateFlow.Verification", 10, 120 * MiB, 200 * MiB, 150 * MiB, 215 * MiB, 64 * MiB, 99);
        ProcessReading launcher = new(51, "powershell verify.ps1", 6, 30 * MiB, 40 * MiB, 35 * MiB, 45 * MiB, 16 * MiB, 90);
        ProcessReading worker = new(305, "PrivateFlow.Verification --speech-worker", 1, 100 * MiB, 130 * MiB, 144 * MiB, 145 * MiB, 64 * MiB, 30);
        ProcessReading helper = new(19, "helper", 0.5, 8 * MiB, 10 * MiB, 12 * MiB, 10 * MiB, 32 * MiB, 60);
        ResourceTick[] ticks =
        [
            new(1.125, [root, launcher], 99, new(99, 1024 * MiB + MiB / 4,
                new("Initial GPU label", 90.5, 2048.25, 8192.25, 50.25, 63.25, 2100, 0x205))),
            new(3.125,
                [root with { CpuSeconds = 11.25, WorkingSetBytes = 128 * MiB, PrivateBytes = 154 * MiB, PeakPrivateBytes = 225 * MiB,
                    GpuDedicatedBytes = 80 * MiB, GpuUtilizationPercent = 10 }, worker, helper],
                20, new(10.25, 1792 * MiB, new("Earlier GPU label", 30, 4096.25, 8188, null, null, 1000.25, 0x108))),
            new(4.125,
                [root with { CpuSeconds = 10.75, WorkingSetBytes = 112 * MiB, PeakWorkingSetBytes = 205 * MiB, PrivateBytes = 160 * MiB,
                    PeakPrivateBytes = 225 * MiB, GpuDedicatedBytes = 96 * MiB, GpuUtilizationPercent = 35 },
                 worker with { CpuSeconds = 2.5, WorkingSetBytes = 144 * MiB, PeakWorkingSetBytes = 140 * MiB,
                    PrivateBytes = 128 * MiB, PeakPrivateBytes = 155 * MiB, GpuDedicatedBytes = 32 * MiB, GpuUtilizationPercent = 70 }],
                80, new(31.5, 1536 * MiB, new("Latest GPU label", null, null, null, 60.25, 70.25, 1800, 0x5))),
            new(6.125,
                [root with { CpuSeconds = 12.5, WorkingSetBytes = 140 * MiB, PeakWorkingSetBytes = 205 * MiB, PrivateBytes = 165 * MiB,
                    PeakPrivateBytes = 228 * MiB, GpuDedicatedBytes = 128 * MiB, GpuUtilizationPercent = 30 }],
                40, new(18.5, 2048 * MiB, null)),
        ];
        var report = ResourceSummary.Summarize(ticks, 4);
        Check(report is { Seconds: 5, Samples: 4, LogicalProcessors: 4 },
            "the report includes the elapsed time between the first and last ticks, sample count and logical processor count");
        Check(report.Processes.Select(process => process.ProcessId).SequenceEqual([420, 51, 305, 19]),
            "processes keep their first appearance order, including ties within a tick");

        var rootSummary = report.Processes.FirstOrDefault(process => process.ProcessId == 420);
        var workerSummary = report.Processes.FirstOrDefault(process => process.ProcessId == 305);
        var launcherSummary = report.Processes.FirstOrDefault(process => process.ProcessId == 51);
        var helperSummary = report.Processes.FirstOrDefault(process => process.ProcessId == 19);
        Check(rootSummary is { Label: "PrivateFlow.Verification", FirstSeconds: 1.13, LastSeconds: 6.13, CpuSeconds: 12.5 },
            $"the root's label, rounded observation times and final cumulative CPU time appear in its summary ({rootSummary})");
        Check(workerSummary is { Label: "PrivateFlow.Verification --speech-worker", FirstSeconds: 3.13, LastSeconds: 4.13, CpuSeconds: 2.5 },
            $"a process that appears and later leaves reports the times and CPU value of its own observations ({workerSummary})");
        Check(rootSummary?.Usage is { CpuCoresAverage: 0.5, CpuCoresPeak: 0.88, CpuPercentAverage: 12.5 },
            "the root's average uses the change in cumulative CPU time and its peak uses the fastest interval");
        Check(workerSummary?.Usage is { CpuCoresAverage: 1.5, CpuCoresPeak: 1.5, CpuPercentAverage: 37.5 },
            "the worker's average and CPU percentage use its own observation span");
        Check(rootSummary?.Usage is { WorkingSetPeakMiB: 205, PrivatePeakMiB: 228, GpuMemoryPeakMiB: 128 },
            "a process retains its highest operating system memory peaks and dedicated GPU memory");
        Check(workerSummary?.Usage is { WorkingSetPeakMiB: 144, PrivatePeakMiB: 155, GpuMemoryPeakMiB: 64 },
            "a process's current working set can exceed its reported operating system peak");
        Check(rootSummary?.Usage is { GpuUtilizationAverage: 25, GpuUtilizationPeak: 35 }
              && workerSummary?.Usage is { GpuUtilizationAverage: 50, GpuUtilizationPeak: 70 },
            "per-process GPU rates skip the monitor's first tick and average only that process's readings");
        Check(launcherSummary?.Usage == new UsageSummary(0, 0, 0, 40, 45, 16, 0, 0),
            "a process seen only at the first tick retains memory readings and has no measured rates");
        Check(helperSummary?.Usage == new UsageSummary(0, 0.25, 0, 10, 12, 32, 60, 60),
            "a process first seen later contributes its whole CPU time to that interval's peak and its GPU rate is measured");

        Check(report.Tree is { CpuCoresAverage: 1.2, CpuCoresPeak: 1.5, CpuPercentAverage: 30 },
            $"tree CPU uses each interval's total, counting newly seen processes, zero for negative differences and nothing for departures ({report.Tree})");
        Check(report.Tree is { WorkingSetPeakMiB: 256, PrivatePeakMiB: 310, GpuMemoryPeakMiB: 176 },
            "tree memory peaks use the largest simultaneous sum for each current memory reading");
        Check(report.Tree is { GpuUtilizationAverage: 46.7, GpuUtilizationPeak: 80 },
            "tree GPU rates use the supplied tree readings after the first tick");

        Check(report.System is { CpuPercentAverage: 20.1, CpuPercentPeak: 31.5, AvailableMemoryMinimumMiB: 1024.3 },
            $"machine CPU skips the first tick and the available memory minimum includes it ({report.System})");
        Check(report.System is { Gpu: "Latest GPU label", GpuUtilizationAverage: 60.3, GpuUtilizationPeak: 90.5,
                GpuMemoryUsedPeakMiB: 4096.3, GpuMemoryTotalMiB: 8192.3 },
            "machine GPU uses the last available name and includes first-tick values and field-specific nulls in the memory and utilization summaries");
        Check(report.System is { GpuPowerAverageWatts: 55.3, GpuPowerPeakWatts: 60.3,
                GpuTemperaturePeakCelsius: 70.3, GpuClockMinimumMHz: 1000.3 },
            "machine GPU averages and extrema use the available sensor readings and round to one decimal");
        Check(report.System.ThrottleReasons.SequenceEqual(["power cap", "hardware slowdown", "display clocks", "0x200"]),
            "machine throttle reasons combine the masks in bit order, omit idle and include each other reason once");

        UsageSummary zeroUsage = new(0, 0, 0, 0, 0, 0, 0, 0);
        var empty = ResourceSummary.Summarize([], 8);
        Check(empty is { Seconds: 0, Samples: 0, LogicalProcessors: 8 } && empty.Tree == zeroUsage && empty.Processes.Count == 0,
            "a report without ticks has zero duration and usage and no processes");
        Check(empty.System is { CpuPercentAverage: 0, CpuPercentPeak: 0, AvailableMemoryMinimumMiB: 0, Gpu: null },
            "a report without ticks has zero machine CPU and memory and no GPU name");
        CheckNoGpuMetrics(empty.System, "a report without ticks has no machine GPU measurements or throttle reasons");

        var initial = ResourceSummary.Summarize(
            [new(0.125, [root with { CpuSeconds = 10.125 }], 99,
                new(99, 384 * MiB, new("GPU without sensors", null, null, null, null, null, null, null)))], 4);
        Check(initial is { Seconds: 0, Samples: 1 } && initial.Tree == new UsageSummary(0, 0, 0, 120, 150, 64, 0, 0),
            "a single tick retains tree memory and has no CPU or tree GPU rate");
        Check(initial.System is { CpuPercentAverage: 0, CpuPercentPeak: 0, AvailableMemoryMinimumMiB: 384, Gpu: "GPU without sensors" },
            "a single tick retains available memory and the GPU name and has no machine CPU rate");
        CheckNoGpuMetrics(initial.System, "a GPU sample with all sensor fields missing has no measurements or throttle reasons");
        Check(initial.Processes.Count == 1 && initial.Processes[0] is { FirstSeconds: 0.13, LastSeconds: 0.13, CpuSeconds: 10.13 },
            "process timestamps and cumulative CPU time round to two decimals away from zero at a half");

        var rounded = ResourceSummary.Summarize(
            [new(0, [root], 0, new(0, 0, null)),
             new(1.125, [root with { Label = "PrivateFlow.Verification --speech-worker", CpuSeconds = 10.140625 }], 0, new(0, 0, null))], 4);
        Check(rounded.Seconds == 1.13, "the report rounds elapsed seconds to two decimals away from zero at a half");
        Check(rounded.Processes.Count == 1 && rounded.Processes[0].ProcessId == 420,
            "two readings with the same process ID belong to one process even when their labels differ");
        Check(rounded.Tree is { CpuCoresAverage: 0.13, CpuCoresPeak: 0.13, CpuPercentAverage: 3.1 }
              && rounded.Processes.FirstOrDefault()?.Usage is { CpuCoresAverage: 0.13, CpuCoresPeak: 0.13, CpuPercentAverage: 3.1 },
            "CPU percentage is calculated before rounding the average core count");
        Check(rounded.System.Gpu is null, "ticks without GPU samples produce no machine GPU name");
        CheckNoGpuMetrics(rounded.System, "ticks without GPU samples produce no machine GPU measurements or throttle reasons");
        CheckNullArgument(() => ResourceSummary.Summarize(null!, 4), "summarizing resource usage rejects a null tick list");
    }

    static void CheckNoGpuMetrics(SystemSummary system, string description)
    {
        Check(system is { GpuUtilizationAverage: null, GpuUtilizationPeak: null, GpuMemoryUsedPeakMiB: null, GpuMemoryTotalMiB: null,
                GpuPowerAverageWatts: null, GpuPowerPeakWatts: null, GpuTemperaturePeakCelsius: null, GpuClockMinimumMHz: null }
              && system.ThrottleReasons.Count == 0, description);
    }

    public static void VerifyResourceScripts()
    {
        if (!OperatingSystem.IsWindows())
        {
            Check(true, "disk usage and GPU admission script checks run only on Windows and were skipped here");
            return;
        }

        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "scripts", "eval-common.ps1")))
            repository = repository.Parent;
        if (repository is null) throw new InvalidOperationException("The checkout was not found.");
        var scripts = Path.Combine(repository.FullName, "scripts");
        var windowsPowerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var shells = new[] { windowsPowerShell }.Concat(
            (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(folder => Path.Combine(folder.Trim().Trim('"'), "pwsh.exe")).Where(File.Exists).Take(1));
        var root = Directory.CreateTempSubdirectory("PrivateFlow-resource-scripts-");
        try
        {
            var runner = Path.Combine(root.FullName, "resource-checks.ps1");
            File.WriteAllText(runner, """
                param([string]$Scripts, [string]$Fixture)
                $ErrorActionPreference = 'Stop'
                $env:PRIVATE_FLOW_EVAL_OUTPUT = $Fixture

                function Write-ResourceCheck([bool]$Passed, [string]$Description) {
                    if ($Passed) { "PASS $Description" } else { "FAIL $Description" }
                }

                try {
                    $commonOutput = @(. (Join-Path $Scripts 'eval-common.ps1'))
                    Write-ResourceCheck ($commonOutput.Count -eq 0) 'dot-sourcing evaluation helpers produces no output'
                    if (-not (Get-Command Get-DiskUsage -CommandType Function -ErrorAction SilentlyContinue)) {
                        throw 'eval-common.ps1 has no Get-DiskUsage.'
                    }

                    $folder = Join-Path $Fixture 'sample files'
                    $nested = Join-Path $folder 'nested'
                    $null = [IO.Directory]::CreateDirectory($nested)
                    $small = Join-Path $folder 'small.bin'
                    $hidden = Join-Path $nested 'sample [hidden].bin'
                    $empty = Join-Path $nested 'empty.bin'
                    $aligned = Join-Path $nested 'aligned.bin'
                    [IO.File]::WriteAllBytes($small, [byte[]]::new(1))
                    [IO.File]::WriteAllBytes($hidden, [byte[]]::new(4097))
                    [IO.File]::SetAttributes($hidden, [IO.FileAttributes]::Hidden)
                    [IO.File]::WriteAllBytes($empty, [byte[]]::new(0))
                    [IO.File]::WriteAllBytes($aligned, [byte[]]::new(4096))
                    $missingFirst = Join-Path $Fixture 'missing-z'
                    $missingSecond = Join-Path $Fixture 'missing-a'

                    $result = @(Get-DiskUsage -Path @($small, $missingFirst, $folder, $hidden, $null, '', $nested, $small, $missingSecond) -ClusterBytes 4096)
                    Write-ResourceCheck ($result.Count -eq 1) 'disk usage returns one result object'
                    $usage = $result[0]
                    Write-ResourceCheck ($usage.Files -eq 4 -and $usage.Bytes -eq 8194) 'disk usage recurses into folders, includes hidden files and counts each file once'
                    Write-ResourceCheck ($usage.OnDiskBytes -eq 16384) 'size on disk rounds each nonempty file up individually and leaves empty files at zero'
                    Write-ResourceCheck ($usage.Missing -is [array] -and $usage.Missing.Count -eq 2 -and
                        $usage.Missing[0] -ceq $missingFirst -and $usage.Missing[1] -ceq $missingSecond) 'missing paths retain input order and null and empty path entries are ignored'

                    $custom = Get-DiskUsage -Path $folder -ClusterBytes 3000
                    Write-ResourceCheck ($custom.OnDiskBytes -eq 15000) 'an explicit allocation unit determines each file size on disk'
                    Write-ResourceCheck ($custom.Missing -is [array] -and $custom.Missing.Count -eq 0) 'existing paths return an empty missing-path array'
                    $noPaths = Get-DiskUsage -Path @() -ClusterBytes 4096
                    $nullPaths = Get-DiskUsage -Path $null -ClusterBytes 4096
                    foreach ($usage in $noPaths, $nullPaths) {
                        Write-ResourceCheck ($usage.Files -eq 0 -and $usage.Bytes -eq 0 -and $usage.OnDiskBytes -eq 0 -and
                            $usage.Missing -is [array] -and $usage.Missing.Count -eq 0) 'an empty or null path list has zero files and sizes and an empty missing-path array'
                    }
                    $onlyMissing = Get-DiskUsage -Path $missingFirst
                    Write-ResourceCheck ($onlyMissing.Files -eq 0 -and $onlyMissing.Bytes -eq 0 -and $onlyMissing.OnDiskBytes -eq 0 -and
                        $onlyMissing.Missing -is [array] -and $onlyMissing.Missing.Count -eq 1 -and $onlyMissing.Missing[0] -ceq $missingFirst) 'a missing path alone is returned in a one-element array and contributes no size'

                    $driveLetter = [IO.Path]::GetPathRoot($hidden).TrimEnd('\')
                    $volume = Get-CimInstance -ClassName Win32_Volume -Filter "DriveLetter = '$driveLetter'" -ErrorAction SilentlyContinue
                    $clusterBytes = if ($volume.BlockSize -gt 0) { $volume.BlockSize } else { 4096 }
                    $expected = [long][Math]::Ceiling(4097 / $clusterBytes) * $clusterBytes
                    $automatic = Get-DiskUsage -Path @($missingFirst, $hidden)
                    $explicitZero = Get-DiskUsage -Path $hidden -ClusterBytes 0
                    Write-ResourceCheck ($automatic.Files -eq 1 -and $automatic.Bytes -eq 4097 -and
                        $automatic.OnDiskBytes -eq $expected -and $explicitZero.OnDiskBytes -eq $expected) 'an omitted or zero allocation unit uses the volume of the first existing path'

                    $unreadable = [IO.Directory]::CreateDirectory((Join-Path $Fixture 'unreadable')).FullName
                    [IO.File]::WriteAllBytes((Join-Path $unreadable 'inside.bin'), [byte[]]::new(1))
                    $originalAcl = Get-Acl -LiteralPath $unreadable
                    $restrictedAcl = Get-Acl -LiteralPath $unreadable
                    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
                    try {
                        $rule = [Security.AccessControl.FileSystemAccessRule]::new($identity.User, 'ListDirectory', 'Deny')
                        $restrictedAcl.AddAccessRule($rule)
                        Set-Acl -LiteralPath $unreadable -AclObject $restrictedAcl
                        $denied = $false
                        try { $null = Get-ChildItem -LiteralPath $unreadable -Force }
                        catch [UnauthorizedAccessException] { $denied = $true }
                        Write-ResourceCheck $denied 'the unreadable folder fixture denies directory enumeration'
                        $threw = $false
                        try { $null = Get-DiskUsage -Path $unreadable -ClusterBytes 4096 }
                        catch { $threw = $true }
                        Write-ResourceCheck ($denied -and $threw) 'disk usage throws for an unreadable folder'
                    } finally {
                        Set-Acl -LiteralPath $unreadable -AclObject $originalAcl
                        $identity.Dispose()
                    }
                } catch {
                    Write-ResourceCheck $false "disk usage checks ran successfully ($_)"
                }

                try {
                    $tokens = $null
                    $errors = $null
                    $tree = [Management.Automation.Language.Parser]::ParseFile((Join-Path $Scripts 'verify.ps1'), [ref]$tokens, [ref]$errors)
                    if ($errors) { throw "verify.ps1 does not parse: $($errors -join ', ')" }
                    $definition = $tree.EndBlock.Statements | Where-Object {
                        $_ -is [Management.Automation.Language.FunctionDefinitionAst] -and $_.Name -eq 'Test-GpuAdmission'
                    }
                    if (-not $definition) { throw 'verify.ps1 has no top-level Test-GpuAdmission.' }
                    . ([scriptblock]::Create($definition.Extent.Text))

                    $cases = @(
                        @{ Running = @(); Job = 10000; Budget = 8000; Slots = 0; Expected = $true; Description = 'an idle GPU admits a job above its memory budget' }
                        @{ Running = $null; Job = 10000; Budget = 0; Slots = 0; Expected = $true; Description = 'a null running list also means the GPU is idle' }
                        @{ Running = @(2000, 1000); Job = 5000; Budget = 8000; Slots = 0; Expected = $true; Description = 'a busy GPU admits a job when all declarations exactly match its budget' }
                        @{ Running = @(2000, 1000); Job = 5001; Budget = 8000; Slots = 0; Expected = $false; Description = 'a busy GPU rejects a job when the declarations total one MiB over budget' }
                        @{ Running = @(0); Job = 8001; Budget = 8000; Slots = 0; Expected = $false; Description = 'a running job with zero declared memory still makes the GPU busy' }
                        @{ Running = $null; Job = 10000; Budget = 0; Slots = 1; Expected = $true; Description = 'slots mode admits a job when no slot is occupied' }
                        @{ Running = @(7000, 1000); Job = 4000; Budget = 8000; Slots = 3; Expected = $true; Description = 'slots mode admits a job while a slot is free even when the memory budget would be exceeded' }
                        @{ Running = @(2000, 0); Job = 1000; Budget = 8000; Slots = 2; Expected = $false; Description = 'slots mode rejects a job when all slots are occupied even when memory is available' }
                        @{ Running = @(2000, 1000); Job = 1000; Budget = 8000; Slots = 1; Expected = $false; Description = 'slots mode rejects a job when running jobs already exceed the slot count' }
                    )
                    foreach ($case in $cases) {
                        $admitted = Test-GpuAdmission -RunningMiB $case.Running -JobMiB $case.Job -BudgetMiB $case.Budget -Slots $case.Slots
                        Write-ResourceCheck ($admitted -is [bool] -and $admitted -eq $case.Expected) $case.Description
                    }
                } catch {
                    Write-ResourceCheck $false "GPU admission checks ran successfully ($_)"
                }
                'CHECKS COMPLETE'
                """);

            foreach (var shell in shells)
            {
                var name = Path.GetFileName(shell);
                var start = new ProcessStartInfo(shell)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                }.WithoutInheritedModulePath();
                foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", runner, "-Scripts", scripts,
                    "-Fixture", Path.Combine(root.FullName, Path.GetFileNameWithoutExtension(shell)) })
                    start.ArgumentList.Add(argument);
                using var process = Process.Start(start)!;
                var output = process.StandardOutput.ReadToEndAsync();
                var errors = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(30000))
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit();
                    Check(false, $"{name}: the resource script checks timed out");
                    continue;
                }
                var lines = output.Result.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                foreach (var line in lines.Where(line => line.StartsWith("PASS ", StringComparison.Ordinal) || line.StartsWith("FAIL ", StringComparison.Ordinal)))
                    Check(line.StartsWith("PASS ", StringComparison.Ordinal), $"{name}: {line[5..]}");
                Check(process.ExitCode == 0 && lines.Contains("CHECKS COMPLETE"), $"{name}: the resource script checks finished ({errors.Result.Trim()})");
            }
        }
        finally { root.Delete(recursive: true); }
    }

    static void CheckNullArgument(Action action, string description)
    {
        try { action(); Check(false, description); }
        catch (ArgumentNullException) { Check(true, description); }
    }
}
