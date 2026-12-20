# Benchmarks Private Flow with the installed engine: the speed and resources of a dictation and a meeting workload alone, beside a
# busy processor, beside other GPU work and beside a program holding GPU memory, and the size on disk of the package and of each
# setup. scripts/verify.ps1 -Tier benchmark
# runs every part as its own job and -Summarize prints the table. Only synthetic and public test speech in isolated data folders;
# nothing of the owner's data is read, and the size on disk reads only the program and model folders.
[CmdletBinding()]
param(
    [string]$App = '',
    # dictation: English dictations, each transcribed three times; meeting: two short meetings, each finished three times;
    # long-meeting: the 10-minute meeting once.
    # dictation-short: numbers, names with vocabulary and a technical sentence, each transcribed three times.
    [ValidateSet('', 'dictation', 'dictation-short', 'meeting', 'long-meeting')][string]$Workload = '',
    # idle: nothing else runs. processor-busy: all logical processors but two busy at normal priority, as a build beside the app.
    # gpu-busy: the engine's own whisper-bench running its dictation model in a loop, as another program using the GPU.
    # gpu-memory-held: the engine's whisper-server idle on loopback with the largest model of the engine loaded, as another program
    # holding GPU memory without using it, so a final pass meets less free memory than it needs.
    [ValidateSet('idle', 'processor-busy', 'gpu-busy', 'gpu-memory-held')][string]$Condition = 'idle',
    # Milliseconds between the resource monitor's samples.
    [ValidateRange(100, 60000)][int]$Interval = 500,
    # Synthesizes the clips of every workload once, then stops.
    [switch]$PrepareOnly,
    [switch]$DiskUsage,
    # An isolated experiment. Above 80% system CPU use, use at most two threads for language detection and decoding.
    [switch]$AdaptiveThreads,
    # A verify.ps1 benchmark run's folder: prints the table of its jobs, writes benchmark.json there and compares with the previous run.
    [string]$Summarize = ''
)
. (Join-Path $PSScriptRoot 'eval-common.ps1')
$BenchmarkHistory = Join-Path $EvalArtifacts 'verify\benchmark-history.jsonl'
$BenchmarkWorkloads = @{
    dictation = @{ Script = 'dictation-eval.ps1'; Arguments = @('-Configuration', 'auto', '-Language', 'en', '-RealSpeech', '10', '-Repeat', '3') }
    'dictation-short' = @{ Script = 'dictation-eval.ps1'; Arguments = @('-Configuration', 'auto', '-Language', 'en', '-RealSpeech', '0', '-Repeat', '3', '-ShortBenchmark') }
    meeting = @{ Script = 'meeting-eval.ps1'; Arguments = @('-Configuration', 'auto', '-Scenario', 'three-speakers,quiet-interjections', '-RealSpeech', '0', '-Repeat', '3') }
    'long-meeting' = @{ Script = 'meeting-eval.ps1'; Arguments = @('-Configuration', 'auto', '-Scenario', 'endurance-10-minutes', '-RealSpeech', '0', '-Repeat', '1') }
}
function Format-SetupNote($Row) {
    $(if ($Row.WithPackage) { ' with the program' }) + $(if (@($Row.NotInstalled).Count) { ", estimated: $(@($Row.NotInstalled) -join ', ') not installed here, counted at its download size" })
}
function Get-Median([double[]]$Values) {
    $sorted = @($Values | Sort-Object)
    if ($sorted.Count -eq 0) { return $null }
    $middle = [math]::Floor($sorted.Count / 2)
    $(if ($sorted.Count % 2) { $sorted[$middle] } else { ($sorted[$middle - 1] + $sorted[$middle]) / 2 })
}
function Get-Percentile([double[]]$Values, [double]$Share) {
    $sorted = @($Values | Sort-Object)
    if ($sorted.Count -eq 0) { return $null }
    $sorted[[math]::Min($sorted.Count - 1, [math]::Ceiling($Share * $sorted.Count) - 1)]
}
function Format-Bytes([long]$Bytes) { if ($Bytes -ge 1e9) { '{0:0.00} GB' -f ($Bytes / 1e9) } else { '{0:0} MB' -f ($Bytes / 1e6) } }
# taskkill names a process of the tree that ended while it ended the tree on its error output, which Windows PowerShell turns into a
# terminating error under ErrorActionPreference Stop; cmd takes that output instead, and the load counts as stopped once its first
# process has ended.
function Stop-Load($Process) {
    & cmd.exe /c "taskkill /T /F /PID $($Process.Id) >nul 2>&1"
    if (-not $Process.WaitForExit(15000)) { throw "The load beside the workload (process $($Process.Id)) did not end." }
}
function Get-GpuMemoryUsedMiB { [int]("$(@(& nvidia-smi --query-gpu=memory.used --format=csv,noheader,nounits) | Select-Object -First 1)".Trim()) }
function Test-Listening([int]$Port) {
    $client = New-Object Net.Sockets.TcpClient
    try { $client.Connect([Net.IPAddress]::Loopback, $Port); $true } catch [Net.Sockets.SocketException] { $false } finally { $client.Dispose() }
}
function Invoke-Script([string]$Script, [string[]]$Arguments) {
    & (Get-Process -Id $PID).Path -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot $Script) @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Script exited with $LASTEXITCODE." }
}

# ---- Clips ------------------------------------------------------------------------------------------------------------
if ($PrepareOnly) {
    $App = Get-EvalApp $App
    Invoke-Script 'dictation-eval.ps1' @('-App', $App, '-Language', 'en', '-RealSpeech', '10', '-PrepareOnly')
    Invoke-Script 'meeting-eval.ps1' @('-App', $App, '-Scenario', 'three-speakers,quiet-interjections,endurance-10-minutes', '-RealSpeech', '0', '-PrepareOnly')
    return
}

# ---- Size on disk -----------------------------------------------------------------------------------------------------
# What each setup takes: measured where its files are on this PC (the package, the installed data folder, the engine cache of the full
# evaluation's setups and its earlier engine matrix), otherwise the pinned file sizes of scripts/models.json. A model file is stored as
# downloaded, so its pinned size is its length; a runtime archive is unpacked and then deleted, so where a runtime is not installed
# only its download size is known, and a setup that counts one is marked as estimated. Each file counts its length rounded up to the
# allocation unit, as for a file Windows neither compresses nor stores sparse.
if ($DiskUsage) {
    $App = Get-EvalApp $App
    $catalogue = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'models.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    # The data folder's volume, where setups install; the package is measured on its own volume.
    $unit = Get-AllocationUnit $env:LOCALAPPDATA
    function Get-Rounded([long]$Bytes) { [long]([math]::Ceiling($Bytes / [double]$unit) * $unit) }
    $roots = @((Join-Path $env:LOCALAPPDATA 'PrivateFlow'), (Join-Path $EvalArtifacts 'engine-matrix')) | Where-Object { Test-Path -LiteralPath $_ }
    function Get-Part([string]$Name, [string]$Kind, [string]$RelativePath, [string]$CatalogueKey) {
        $cached = $(if ($Kind -eq 'runtime' -and $CatalogueKey -like 'whisper-*') { Join-Path $EvalEngineCache "$RelativePath-$(Get-PinnedRuntimeHash $CatalogueKey.Substring(8))" })
        foreach ($path in @($roots | ForEach-Object { Join-Path $_ $RelativePath }) + @($cached | Where-Object { $_ })) {
            if (Test-Path -LiteralPath $path) { $usage = Get-DiskUsage @($path) $unit; return [pscustomobject]@{ Name = $Name; Kind = $Kind; Files = $usage.Files; Bytes = $usage.Bytes; OnDiskBytes = $usage.OnDiskBytes; Source = 'measured' } }
        }
        $entry = @(@($catalogue.Models) + @($catalogue.Runtimes) | Where-Object { $_.Key -eq $CatalogueKey }) | Select-Object -First 1
        [pscustomobject]@{ Name = $Name; Kind = $Kind; Files = 1; Bytes = [long]$entry.Bytes; OnDiskBytes = (Get-Rounded $entry.Bytes)
            Source = $(if ($Kind -eq 'runtime') { 'download size, not installed here' } else { 'pinned size' }) }
    }
    $package = Get-DiskUsage @((Split-Path $App -Parent))
    $zip = Join-Path (Split-Path (Split-Path $App -Parent) -Parent) 'PrivateFlow-win-x64.zip'
    $parts = @{
        package = [pscustomobject]@{ Name = 'Private Flow program folder'; Kind = 'package'; Files = $package.Files; Bytes = $package.Bytes; OnDiskBytes = $package.OnDiskBytes; Source = 'measured' }
        'runtime-cuda12' = Get-Part 'whisper.cpp CUDA runtime' 'runtime' 'runtime\cuda12' 'whisper-cuda12'
        'runtime-cpu' = Get-Part 'whisper.cpp processor runtime' 'runtime' 'runtime\cpu' 'whisper-cpu'
        'runtime-rewrite' = Get-Part 'llama.cpp processor runtime (Local polish)' 'runtime' 'runtime\rewrite' 'llama-cpu'
        'runtime-notes' = Get-Part 'llama.cpp CUDA runtime (meeting notes)' 'runtime' 'runtime\notes' 'llama-cuda12'
    }
    foreach ($model in @($catalogue.Models)) { $parts["model-$($model.Key)"] = Get-Part $model.Name 'model' "models\$($model.File)" $model.Key }
    # The CUDA build of llama.cpp needs its CUDA runtime archive beside it; where neither is installed, both download sizes count.
    if ($parts['runtime-notes'].Source -ne 'measured') {
        $cudart = @($catalogue.Runtimes | Where-Object Key -eq 'llama-cudart12')[0]
        $parts['runtime-notes'].Bytes += [long]$cudart.Bytes; $parts['runtime-notes'].OnDiskBytes += Get-Rounded $cudart.Bytes
    }
    $silero = 'model-silero-v6.2.0'
    $setups = [ordered]@{
        'GPU, Automatic (large-v3-turbo-q8_0, large-v3 for meetings)' = @('runtime-cuda12', 'model-large-v3-turbo-q8_0', 'model-large-v3', $silero)
        'GPU, large-v3-turbo-q8_0' = @('runtime-cuda12', 'model-large-v3-turbo-q8_0', $silero)
        'GPU, medium' = @('runtime-cuda12', 'model-medium', $silero)
        'GPU, base' = @('runtime-cuda12', 'model-base', $silero)
        'Processor, Automatic (base)' = @('runtime-cpu', 'model-base', $silero)
        'Processor, large-v3-turbo-q8_0' = @('runtime-cpu', 'model-large-v3-turbo-q8_0', $silero)
        'Processor, medium' = @('runtime-cpu', 'model-medium', $silero)
        '+ Local polish (Qwen3-4B on the processor)' = @('runtime-rewrite', 'model-qwen3-4b')
        '+ Meeting notes model (Qwen3.5-4B on the GPU)' = @('runtime-notes', 'model-qwen3.5-4b')
    }
    $rows = foreach ($setup in $setups.Keys) {
        $members = @($setups[$setup] | ForEach-Object { $parts[$_] })
        $addOn = $setup.StartsWith('+')
        $bytes = ($members | Measure-Object OnDiskBytes -Sum).Sum + $(if ($addOn) { 0 } else { $parts.package.OnDiskBytes })
        [pscustomobject]@{ Setup = $setup; OnDiskBytes = [long]$bytes; WithPackage = -not $addOn; Parts = @($members | ForEach-Object Name)
            NotInstalled = @($members | Where-Object { $_.Kind -eq 'runtime' -and $_.Source -ne 'measured' } | ForEach-Object Name) }
    }
    $result = [ordered]@{ Passed = $true; Download = $(if (Test-Path -LiteralPath $zip) { (Get-Item -LiteralPath $zip).Length }); Parts = @($parts.Values | Sort-Object Kind, Name); Setups = @($rows) }
    New-Item -ItemType Directory -Force -Path $EvalOutput | Out-Null
    ConvertTo-Json -InputObject $result -Depth 6 | Set-Content -LiteralPath (Join-Path $EvalOutput 'disk-usage.json') -Encoding UTF8
    Write-Host "Size on disk (each file's length rounded up to the volume's allocation unit; 1 GB = 1,000 MB):"
    if ($result.Download) { Write-Host ('  {0,-62} {1,10}' -f 'Download (PrivateFlow-win-x64.zip)', (Format-Bytes $result.Download)) }
    foreach ($part in $result.Parts) { Write-Host ('  {0,-62} {1,10}  {2}' -f $part.Name, (Format-Bytes $part.OnDiskBytes), $part.Source) }
    foreach ($row in $rows) { Write-Host ('  {0,-62} {1,10}{2}' -f $row.Setup, (Format-Bytes $row.OnDiskBytes), (Format-SetupNote $row)) }
    return
}

# ---- One workload under one condition -----------------------------------------------------------------------------------
if ($Workload) {
    $App = Get-EvalApp $App
    $verification = Get-VerificationHost $App
    $engine = Get-InstalledEngine
    $definition = $BenchmarkWorkloads[$Workload]
    $temporary = Join-Path ([IO.Path]::GetTempPath()) ('pfb-' + [Guid]::NewGuid().ToString('N').Substring(0, 10))
    New-Item -ItemType Directory -Force -Path $temporary | Out-Null
    $load = $null
    $previousAdaptive = $env:PRIVATE_FLOW_BENCH_ADAPTIVE
    $env:PRIVATE_FLOW_BENCH_ADAPTIVE = if ($AdaptiveThreads) { '1' } else { '0' }
    $previous = $env:PRIVATE_FLOW_DATA_DIR; $previousOutput = $env:PRIVATE_FLOW_EVAL_OUTPUT
    try {
        $env:PRIVATE_FLOW_DATA_DIR = Join-Path $temporary 'data'
        switch ($Condition) {
            'processor-busy' {
                $threads = [math]::Max(1, [Environment]::ProcessorCount - 2)
                $load = Start-Process -FilePath $verification -ArgumentList @('--busy-processors', "$threads", '3600') -WindowStyle Hidden -PassThru
                $loadNote = "$threads of $([Environment]::ProcessorCount) logical processors busy"
            }
            'gpu-busy' {
                $bench = Join-Path (Split-Path $engine.EnginePath -Parent) 'whisper-bench.exe'
                if (-not (Test-Path -LiteralPath $bench) -or $engine.EnginePath -notmatch 'cuda') { throw 'gpu-busy needs the CUDA engine with its whisper-bench.exe.' }
                $benchLog = Join-Path $temporary 'bench.txt'
                $loop = "while (`$true) { & '$($bench.Replace("'", "''"))' -m '$($engine.ModelPath.Replace("'", "''"))' -t 2 *>> '$($benchLog.Replace("'", "''"))' }"
                $load = Start-Process -FilePath (Get-Process -Id $PID).Path -ArgumentList @('-NoProfile', '-Command', $loop) -WindowStyle Hidden -PassThru
                $loadNote = "whisper-bench with $([IO.Path]::GetFileName($engine.ModelPath)) in a loop"
                # The workload starts once the loop has finished a first run on the GPU.
                $working = $false
                for ($wait = 0; $wait -lt 60 -and -not $load.HasExited -and -not $working; $wait++) {
                    Start-Sleep -Seconds 1
                    $text = "$(Get-Content -LiteralPath $benchLog -Raw -ErrorAction SilentlyContinue)"
                    $working = $text -match 'using CUDA\d* backend' -and $text -match 'total time'
                }
                if (-not $working) { throw "whisper-bench finished no run on the GPU within a minute: $(Get-Content -LiteralPath $benchLog -Raw -ErrorAction SilentlyContinue)" }
            }
            'gpu-memory-held' {
                $server = Join-Path (Split-Path $engine.EnginePath -Parent) 'whisper-server.exe'
                if (-not (Test-Path -LiteralPath $server) -or $engine.EnginePath -notmatch 'cuda') { throw 'gpu-memory-held needs the CUDA engine with its whisper-server.exe.' }
                if (-not (Get-Command nvidia-smi -ErrorAction SilentlyContinue)) { throw 'gpu-memory-held needs nvidia-smi to confirm the GPU memory held.' }
                $held = $(if ($engine.MeetingModelPath) { $engine.MeetingModelPath } else { $engine.ModelPath })
                # A port of its own on loopback, which nothing else listens on.
                $listener = New-Object Net.Sockets.TcpListener([Net.IPAddress]::Loopback, 0); $listener.Start(); $port = $listener.LocalEndpoint.Port; $listener.Stop()
                $idle = Get-GpuMemoryUsedMiB
                $load = Start-Process -FilePath $server -ArgumentList @('-m', "`"$held`"", '--host', '127.0.0.1', '--port', "$port") -WindowStyle Hidden -PassThru `
                    -RedirectStandardOutput (Join-Path $temporary 'server.txt') -RedirectStandardError (Join-Path $temporary 'server-error.txt')
                # The workload starts once the server takes connections and the GPU memory in use has risen by at least half the model's
                # size and stopped rising, within two minutes.
                $least = [int]((Get-Item -LiteralPath $held).Length / 2 / 1MB)
                $before = -1; $holding = $false
                for ($wait = 0; $wait -lt 120 -and -not $load.HasExited -and -not $holding; $wait++) {
                    Start-Sleep -Seconds 1
                    $used = Get-GpuMemoryUsedMiB
                    $holding = $used - $idle -ge $least -and $used -eq $before -and (Test-Listening $port)
                    $before = $used
                }
                if (-not $holding) { throw "whisper-server did not hold $([IO.Path]::GetFileName($held)) in GPU memory within two minutes ($before MiB in use, $idle before it started): $(Get-Content -LiteralPath (Join-Path $temporary 'server-error.txt') -Raw -ErrorAction SilentlyContinue)" }
                $loadNote = "whisper-server holding $([IO.Path]::GetFileName($held)), $before MiB of the GPU's memory in use before the workload"
            }
            default { $loadNote = 'nothing else running' }
        }
        $output = Join-Path $EvalOutput 'workload'
        $env:PRIVATE_FLOW_EVAL_OUTPUT = $output
        $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$(Join-Path $PSScriptRoot $definition.Script)`"", '-App', "`"$App`"") + $definition.Arguments
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $process = Start-Process -FilePath (Get-Process -Id $PID).Path -ArgumentList $arguments -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $temporary 'workload.txt') -RedirectStandardError (Join-Path $temporary 'workload-error.txt')
        $null = $process.Handle
        $monitorFolder = Join-Path $EvalOutput 'resources'
        $monitor = Start-Process -FilePath $verification -ArgumentList @('--monitor-resources', "$($process.Id)", "`"$monitorFolder`"", "$Interval") -WindowStyle Hidden -PassThru
        $process.WaitForExit()
        $seconds = [math]::Round($watch.Elapsed.TotalSeconds, 1)
        New-Item -ItemType File -Force -Path (Join-Path $monitorFolder 'stop') | Out-Null
        if (-not $monitor.WaitForExit(15000)) { $monitor.Kill() }
    } finally {
        $env:PRIVATE_FLOW_BENCH_ADAPTIVE = $previousAdaptive
        $env:PRIVATE_FLOW_DATA_DIR = $previous; $env:PRIVATE_FLOW_EVAL_OUTPUT = $previousOutput
        if ($load) { Stop-Load $load }
    }
    Get-Content -LiteralPath (Join-Path $temporary 'workload.txt') -ErrorAction SilentlyContinue | Write-Host
    $errors = Get-Content -LiteralPath (Join-Path $temporary 'workload-error.txt') -Raw -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $temporary -Recurse -Force -ErrorAction SilentlyContinue
    if ($process.ExitCode -ne 0) { throw "The $Workload workload failed (exit code $($process.ExitCode)): $errors" }
    $resources = Get-Content -LiteralPath (Join-Path $monitorFolder 'resources.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    if (-not $resources.Passed) { throw "The resource monitor failed: $($resources.Error)" }
    # The speech worker on its own, beside the workload's whole tree.
    $worker = @($resources.Processes | Where-Object Label -like '*--speech-worker*')
    $metrics = [ordered]@{}
    if ($Workload -like 'dictation*') {
        $report = Get-Content -LiteralPath (Get-ChildItem -LiteralPath (Join-Path $output 'dictation-eval\reports') -Filter '*.json' | Select-Object -First 1).FullName -Raw -Encoding UTF8 | ConvertFrom-Json
        $cases = @($report.Cases | Where-Object { $_.Seconds -gt 0 })
        # Every transcription of every recording: a recording's ProcessingSeconds is the median of its ProcessingRepetitions.
        $timings = @(foreach ($case in $cases) { foreach ($time in @($(if ($case.ProcessingRepetitions) { $case.ProcessingRepetitions } else { $case.ProcessingSeconds }))) { [pscustomobject]@{ Seconds = [double]$time; Audio = [double]$case.Seconds } } })
        $metrics.Recordings = $cases.Count
        $metrics.RealSpeechRecordings = @($cases | Where-Object Source -eq 'real').Count
        $metrics.Transcriptions = $timings.Count
        $metrics.AdaptiveThreads = [bool]$AdaptiveThreads
        $metrics.WrongLanguage = @($cases | Where-Object WrongLanguage).Count
        $metrics.CriticalRecalled = ($cases.Styles | Where-Object Style -eq 'Exact' | Measure-Object CriticalRecalled -Sum).Sum
        $metrics.CriticalItems = ($cases.Styles | Where-Object Style -eq 'Exact' | Measure-Object CriticalItems -Sum).Sum
        $stages = @($cases | ForEach-Object { $_.SpeechStages } | Where-Object { $_ })
        if ($stages.Count) {
            $metrics.ReducedThreadCalls = @($stages | Where-Object { $_.Threads -gt 0 -and $_.Threads -lt [math]::Min(8, [Environment]::ProcessorCount) }).Count
            foreach ($stage in 'QueueMilliseconds','StartupMilliseconds','PreprocessingMilliseconds','DecodeMilliseconds','Threads') {
                $metrics["Median$stage"] = Get-Median @($stages | ForEach-Object { $_.$stage })
            }
        }
        $metrics.AudioSeconds = [math]::Round(($cases | Measure-Object Seconds -Sum).Sum, 1)
        $metrics.ModelLoadSeconds = $report.ModelLoadSeconds
        $metrics.StopToTextMedianSeconds = [math]::Round((Get-Median @($timings | ForEach-Object Seconds)), 3)
        $metrics.StopToTextP90Seconds = [math]::Round((Get-Percentile @($timings | ForEach-Object Seconds) 0.9), 3)
        $metrics.SecondsPerAudioSecond = [math]::Round((Get-Median @($timings | ForEach-Object { $_.Seconds / $_.Audio })), 4)
    } else {
        $report = Get-Content -LiteralPath (Get-ChildItem -LiteralPath (Join-Path $output 'meeting-eval\reports') -Filter '*.json' | Select-Object -First 1).FullName -Raw -Encoding UTF8 | ConvertFrom-Json
        $scenarios = @($report.Scenarios)
        $audio = ($scenarios | Measure-Object Seconds -Sum).Sum
        $metrics.Scenarios = $scenarios.Count
        $metrics.AudioSeconds = [math]::Round($audio, 1)
        $metrics.PreviewSecondsPerAudioSecond = [math]::Round(($scenarios | ForEach-Object { $_.Preview.ProcessingSeconds } | Measure-Object -Sum).Sum / $audio, 4)
        $metrics.SlowestPreviewWindowSeconds = ($scenarios | ForEach-Object { $_.Preview.LongestWindowSeconds } | Measure-Object -Maximum).Maximum
        $metrics.FinishAfterStopSeconds = [math]::Round(($scenarios | Measure-Object StopToSavedSeconds -Sum).Sum, 2)
        $metrics.FinishSecondsPerAudioMinute = [math]::Round(60 * ($scenarios | Measure-Object StopToSavedSeconds -Sum).Sum / $audio, 2)
        $metrics.FinalPassModelLoadSeconds = [math]::Round(($scenarios | ForEach-Object { $_.FinalPassSteps.ModelLoadSeconds } | Measure-Object -Sum).Sum, 2)
        $metrics.FinalPassModels = @($scenarios | ForEach-Object { "$($_.FinalPassModel) $($_.FinalPassBeams) beams$(if ($_.FinalPassFallback) { " after $($_.FinalPassFallback)" })" } | Select-Object -Unique)
        $metrics.AudioMegabytesPerHour = [math]::Round(($scenarios | Measure-Object AudioBytes -Sum).Sum / 1e6 / ($audio / 3600), 1)
        $metrics.TranscriptKilobytesPerHour = [math]::Round((($scenarios | Measure-Object ArchiveBytes -Sum).Sum - ($scenarios | Measure-Object AudioBytes -Sum).Sum) / 1e3 / ($audio / 3600), 1)
    }
    $result = [ordered]@{ Passed = $true; Workload = $Workload; Condition = $Condition; Load = $loadNote; Engine = $engine.Label; Computer = $env:COMPUTERNAME; Created = (Get-Date).ToString('o'); Seconds = $seconds
        Metrics = $metrics; App = $resources.Tree; SpeechWorker = $(if ($worker.Count) { $worker[0].Usage }); Machine = $resources.System; Processes = $resources.Processes }
    ConvertTo-Json -InputObject $result -Depth 8 | Set-Content -LiteralPath (Join-Path $EvalOutput 'benchmark.json') -Encoding UTF8
    Write-Host ("Benchmark $Workload, $Condition ($loadNote): $seconds s; " + (($metrics.GetEnumerator() | ForEach-Object { "$($_.Key) $($_.Value -join ', ')" }) -join '; '))
    return
}

# ---- Table of a run ---------------------------------------------------------------------------------------------------
if ($Summarize) {
    $runs = @(Get-ChildItem -LiteralPath (Join-Path $Summarize 'jobs') -Recurse -Filter 'benchmark.json' | ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw -Encoding UTF8 | ConvertFrom-Json } | Sort-Object Workload, Condition)
    $disk = @(Get-ChildItem -LiteralPath (Join-Path $Summarize 'jobs') -Recurse -Filter 'disk-usage.json' | ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw -Encoding UTF8 | ConvertFrom-Json }) | Select-Object -First 1
    $history = @(if (Test-Path -LiteralPath $BenchmarkHistory) { Get-Content -LiteralPath $BenchmarkHistory -Encoding UTF8 | Where-Object { $_ } | ForEach-Object { $_ | ConvertFrom-Json } })
    function Get-Headline($run) {
        if ($run.Workload -like 'dictation*') { [double]$run.Metrics.StopToTextMedianSeconds } else { [double]$run.Metrics.FinishSecondsPerAudioMinute }
    }
    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add('Benchmark: dictation is the median stop to text of a recording; meetings the finish after Stop per minute of audio. Cores, RAM and GPU memory are the')
    $lines.Add('workload''s own processes (its evaluation script, the host that runs the app''s code and the speech worker), without the load beside them: cores on')
    $lines.Add('average, memory at the peak, GPU memory dedicated to them (Windows counters). GPU %, W and Throttle are the whole GPU (nvidia-smi), the load included;')
    $lines.Add('Windows'' per-process counters miss CUDA work. Final pass is the model and beams that finished the meetings.')
    $lines.Add(('{0,-14} {1,-15} {2,9} {3,10} {4,8} {5,7} {6,9} {7,9} {8,7} {9,6} {10,9}  {11}' -f 'Workload', 'Condition', 'Seconds', 'Headline', 'Change', 'Cores', 'RAM MiB', 'GPU MiB', 'GPU %', 'W', 'Throttle', 'Final pass'))
    foreach ($run in $runs) {
        $earlier = @($history | Where-Object { $_.Computer -eq $run.Computer -and $_.Engine -eq $run.Engine -and $_.Workload -eq $run.Workload -and $_.Condition -eq $run.Condition }) | Select-Object -Last 1
        $headline = Get-Headline $run
        $change = $(if ($earlier) { $before = Get-Headline $earlier; if ($before -gt 0) { '{0:+0;-0} %' -f (100 * ($headline - $before) / $before) } else { '-' } } else { 'first' })
        $lines.Add(('{0,-14} {1,-15} {2,9:0.0} {3,10:0.000} {4,8} {5,7:0.00} {6,9:0} {7,9:0} {8,7:0} {9,6:0} {10,9}  {11}' -f $run.Workload, $run.Condition, $run.Seconds, $headline, $change, $run.App.CpuCoresAverage,
            $run.App.WorkingSetPeakMiB, $run.App.GpuMemoryPeakMiB, $run.Machine.GpuUtilizationAverage, $run.Machine.GpuPowerAverageWatts, $(if (@($run.Machine.ThrottleReasons).Count) { @($run.Machine.ThrottleReasons) -join '+' } else { '-' }),
            $(if ($run.Metrics.FinalPassModels) { @($run.Metrics.FinalPassModels) -join ', ' } else { '-' })))
    }
    $meeting = @($runs | Where-Object { $_.Workload -notlike 'dictation*' -and $_.Condition -eq 'idle' }) | Select-Object -First 1
    if ($meeting) { $lines.Add("Meetings on disk: $($meeting.Metrics.AudioMegabytesPerHour) MB of audio per hour with Keep audio on (both channels), $($meeting.Metrics.TranscriptKilobytesPerHour) KB of transcript per hour") }
    if ($disk) {
        $lines.Add('Size on disk:')
        if ($disk.Download) { $lines.Add(('  {0,-62} {1,10}' -f 'Download (PrivateFlow-win-x64.zip)', (Format-Bytes $disk.Download))) }
        foreach ($row in @($disk.Setups)) { $lines.Add(('  {0,-62} {1,10}{2}' -f $row.Setup, (Format-Bytes $row.OnDiskBytes), (Format-SetupNote $row))) }
    }
    $lines | ForEach-Object { Write-Host $_ }
    $lines | Set-Content -LiteralPath (Join-Path $Summarize 'benchmark.txt') -Encoding UTF8
    ConvertTo-Json -InputObject ([ordered]@{ Runs = $runs; Disk = $disk }) -Depth 10 | Set-Content -LiteralPath (Join-Path $Summarize 'benchmark.json') -Encoding UTF8
    New-Item -ItemType Directory -Force -Path (Split-Path $BenchmarkHistory -Parent) | Out-Null
    foreach ($run in $runs) {
        $entry = [ordered]@{ Computer = $run.Computer; Engine = $run.Engine; Workload = $run.Workload; Condition = $run.Condition; Created = $run.Created; Seconds = $run.Seconds; Metrics = $run.Metrics
            App = $run.App; Machine = $run.Machine }
        Add-Content -LiteralPath $BenchmarkHistory -Value (ConvertTo-Json -InputObject $entry -Depth 6 -Compress) -Encoding UTF8
    }
    return
}
throw 'Give -Workload, -DiskUsage, -PrepareOnly or -Summarize.'
