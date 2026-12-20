# One entry point for every automated check. Each check runs as a job in its own process with its own temporary and output
# folders, so jobs never read each other's output and run in parallel. Jobs declare what they occupy: processor jobs run as
# wide as -Parallel allows, GPU jobs side by side while the GPU memory they declare fits, desktop jobs (foreground and clipboard)
# one per Windows session, benchmark jobs alone. The resource monitor samples each engine job's processes (processor, memory, GPU
# memory and utilization). Writes report.json and prints one RESULT line. Tiers, cheapest first:
#   pure       the grouped checks of tests/PrivateFlow.Tests, one process per group (also on Linux with pwsh)
#   engine     real speech engine in isolated data folders: smoke test, workspace check, dictation and meeting accuracy per
#              configuration, language and scenario; -Full adds every backend and model in isolated setups
#   desktop    checks that take the foreground and the clipboard: overlay, paste fixture, UI Automation
#   benchmark  speed and resources of dictation and meetings with the installed engine, alone, beside a busy processor, beside
#              other GPU work and beside a program holding GPU memory, and the size on disk of each setup (scripts/benchmark.ps1)
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][ValidateSet('pure', 'engine', 'desktop', 'benchmark')][string]$Tier,
    [ValidateRange(1, 256)][int]$Parallel = [Environment]::ProcessorCount,
    # GPU jobs at once; 0 starts a GPU job while the memory the running GPU jobs declare, with its own, fits into -GpuBudgetMiB.
    [ValidateRange(0, 16)][int]$GpuSlots = 0,
    # The GPU memory GPU jobs may declare together; 0 is the memory free at the start less 512 MiB for the display and the driver.
    [ValidateRange(0, 1048576)][int]$GpuBudgetMiB = 0,
    # Without slots, at most this many GPU jobs side by side however much memory is free: on an 8 GB laptop GPU two jobs side by side
    # finished 1.4 times sooner than one after the other, and five side by side each took 3.3 times as long as alone (docs/VALIDATION.md).
    [ValidateRange(1, 16)][int]$GpuJobs = 2,
    # auto runs a GPU setup's evaluations one job per configuration, so its model loads once for all scenarios and languages, and a
    # processor setup's one job per scenario and language, as wide as the cores allow; scenario or configuration chooses one for both.
    [ValidateSet('auto', 'scenario', 'configuration')][string]$Granularity = 'auto',
    # The backends -Full sets up (cuda12, cpu); none named: cuda12 where nvidia-smi exists, and cpu.
    [string[]]$Backends = @(),
    # A model to try for the final pass: with -Full, every setup with a meeting model runs its meeting jobs again with this one in its place.
    [ValidateSet('', 'large-v3-q5_0')][string]$TrialFinalPassModel = '',
    # Milliseconds between the resource monitor's samples of each job; 0 turns it off. -1: 500 for the engine tier, off for the others
    # (the benchmark tier monitors its own workloads, without the load beside them).
    [ValidateRange(-1, 60000)][int]$ResourceInterval = -1,
    # Desktop jobs at once. All of them run in this Windows session, which takes one at a time, so a value above one is treated as one:
    # a second job would only wait for the session lock while its time limit runs.
    [ValidateRange(1, 16)][int]$DesktopSlots = 1,
    # Job name patterns (* as a wildcard); a pattern that matches no job fails the run.
    [string[]]$Filter = @(),
    [string]$Output = '',
    [string]$App = '',
    # Seeds every job that draws at random; printed so a failure replays exactly. -1 picks one.
    [int]$Seed = -1,
    [switch]$Full,
    # With the engine tier, the pure checks as well, as processor jobs beside the engine jobs: full-eval.ps1 builds without running them.
    [switch]$WithPure,
    [switch]$SkipBuild,
    [switch]$List,
    # Runs the jobs one at a time and then in parallel with the same seed and fails unless both give the same results.
    [switch]$CheckDeterminism,
    # Runs only the jobs the files changed since the merge base with -Base affect, committed or not (tests/PrivateFlow.Tests/JobSelection.cs).
    [switch]$Changed,
    [string]$Base = 'origin/main',
    # Internal: runs one job in this process (the scheduler starts every job this way).
    [string]$RunJob = '',
    [string]$JobFolder = ''
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if ($PSVersionTable.PSVersion.Major -ge 7) { $PSStyle.OutputRendering = 'PlainText' }
$VerifyRepository = Split-Path $PSScriptRoot -Parent
$VerifyOnWindows = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
$VerifyHost = (Get-Process -Id $PID).Path
$VerifyStarted = Get-Date
foreach ($pattern in $Filter) { if (-not $pattern) { throw 'An empty -Filter pattern matches nothing.' } }
$Filter = @($Filter | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$Backends = @($Backends | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
foreach ($backend in $Backends) { if ($backend -notin 'cuda12', 'cpu') { throw "Unknown backend $backend; -Backends takes cuda12 and cpu." } }
if ($ResourceInterval -lt 0) { $ResourceInterval = $(if ($Tier -eq 'engine') { 500 } else { 0 }) }
if ($Seed -lt 0) { $Seed = (New-Object Random).Next(0, [int]::MaxValue) }
$VerifyArtifacts = Join-Path (Join-Path $VerifyRepository 'artifacts') 'verify'
if (-not $Output) { $Output = Join-Path $VerifyArtifacts ("$Tier-" + $VerifyStarted.ToString('yyyyMMdd-HHmmss')) }
$Output = [IO.Path]::GetFullPath($Output)
$VerifyTests = Join-Path $VerifyRepository 'tests/PrivateFlow.Tests/bin/Release/net10.0/PrivateFlow.Tests.dll'

# GpuMiB is the GPU memory a GPU job needs at its peak; Exclusive runs a job with no other job beside it.
function New-Job([string]$Name, [scriptblock]$Action, [string]$Resource = 'processor', [int]$Cores = 1, [string[]]$DependsOn = @(), [int]$TimeoutMinutes = 60, [hashtable]$Data = @{},
    [int]$GpuMiB = 0, [switch]$Exclusive) {
    [pscustomobject]@{ Name = $Name; Action = $Action; Resource = $Resource; Cores = $Cores; DependsOn = $DependsOn; TimeoutMinutes = $TimeoutMinutes; Data = $Data; GpuMiB = $GpuMiB
        Exclusive = [bool]$Exclusive }
}
# Whether a GPU job may start beside the running ones: with slots, while fewer run; without, on an idle GPU always and otherwise while
# the memory the running jobs declare, with its own, fits into the budget.
function Test-GpuAdmission([int[]]$RunningMiB, [int]$JobMiB, [int]$BudgetMiB, [int]$Slots) {
    $running = @($RunningMiB | Where-Object { $null -ne $_ })
    if ($Slots -gt 0) { return $running.Count -lt $Slots }
    if ($running.Count -eq 0) { return $true }
    ($running | Measure-Object -Sum).Sum + $JobMiB -le $BudgetMiB
}
# The GPU memory a speech job needs at its peak: the models it loads together. A speech worker holds one model, but after a final pass
# with a model of its own the app starts the worker that loads the dictation model again while the one that ran the final pass still
# ends, so a setup with both needs the two (5,434 MiB measured for Automatic beside a busy processor, docs/VALIDATION.md "Benchmarks").
# Per model, measured on an 8 GB NVIDIA GPU with the pinned runtime, nvidia-smi above idle (docs/VALIDATION.md, "Transcription speed and
# GPU memory"): base 478 MiB, large-v3-turbo-q8_0 1,275, medium 2,390, large-v3 with 8 beams 4,320; each with about 170 MiB of room.
# A model not measured counts as 4,700 MiB, more than any measured one.
$VerifyGpuNeedMiB = @{ 'base' = 650; 'large-v3-turbo-q8_0' = 1450; 'medium' = 2550; 'large-v3' = 4500 }
function Get-GpuNeedMiB([string[]]$Models) {
    [int](@($Models | Where-Object { $_ } | Select-Object -Unique | ForEach-Object { $need = $VerifyGpuNeedMiB[$_]; if ($need) { $need } else { 4700 } }) | Measure-Object -Sum).Sum
}
function Get-SafeName([string]$Name) { [regex]::Replace($Name, '[^A-Za-z0-9.+-]', '-') }
function Test-Selected([string]$Name) { $Filter.Count -eq 0 -or @($Filter | Where-Object { $Name -like $_ }).Count -gt 0 }
function Invoke-Native([string]$File, [string[]]$Arguments) {
    & $File @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$([IO.Path]::GetFileName($File)) exited with $LASTEXITCODE." }
}
# A PowerShell script of this repository in a child host, with the job's environment.
function Invoke-RepositoryScript([string]$Script, [string[]]$Arguments) {
    $hostArguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $PSScriptRoot $Script)) + $Arguments
    & $VerifyHost @hostArguments
    if ($LASTEXITCODE -ne 0) { throw "$Script exited with $LASTEXITCODE." }
}

# ---- Jobs per tier -------------------------------------------------------------------------------------------------
function Get-PureJobs {
    if (-not (Test-Path -LiteralPath $VerifyTests)) { throw "No test build at $VerifyTests; run without -SkipBuild." }
    $groups = @(& dotnet $VerifyTests --list)
    if ($LASTEXITCODE -ne 0 -or $groups.Count -eq 0) { throw 'The pure checks did not list their groups.' }
    foreach ($group in $groups) {
        New-Job "pure/$group" {
            param($job, $folder)
            Invoke-Native 'dotnet' @($VerifyTests, '--filter', $job.Data.Group, '--result', (Join-Path $folder 'result.json'))
        } -Data @{ Group = $group } -TimeoutMinutes 10
    }
}

# The engines to measure: the installed one and, with -Full, every pinned backend and model in its own isolated root. A setup's label
# names its models as the installed one's does ("cuda12-large-v3-turbo-q8_0+large-v3" for Automatic on the GPU, as setup-engine.ps1
# resolves it), so the setup that equals the installed one is not measured twice. Models lists the dictation model and the final pass's
# model; Trial names a model tried for the final pass in place of the setup's meeting model, and such a setup measures meetings only
# (Dictation false).
function Get-SetupLabel([string]$Backend, [string]$Model) {
    if ($Model -ne 'auto') { return "$Backend-$Model" }
    $(if ($Backend -eq 'cuda12') { 'cuda12-large-v3-turbo-q8_0+large-v3' } else { "$Backend-base" })
}
function Get-LabelModels([string]$Label) {
    if ($Label -notmatch '^[^-]+-([^+]+)(?:\+(.+))?$') { return @() }
    @($Matches[1]) + @($(if ($Matches[2]) { $Matches[2] }))
}
function Get-EngineSetups {
    . (Join-Path $PSScriptRoot 'eval-common.ps1')
    # Selection is independent of the app profile. A listing represents the default pinned configuration.
    $installed = if ($List) {
        $backend = if ($Backends.Count) { $Backends[0] } elseif (Get-Command nvidia-smi -ErrorAction SilentlyContinue) { 'cuda12' } else { 'cpu' }
        [pscustomobject]@{ Label = Get-SetupLabel $backend 'auto'; EnginePath = $backend; MeetingModelPath = $backend -eq 'cuda12' }
    } else { Get-InstalledEngine }
    $setups = @([pscustomobject]@{ Label = $installed.Label; Setup = $null; Gpu = $installed.EnginePath -match 'cuda'; MeetingModel = [bool]$installed.MeetingModelPath
        Models = @(Get-LabelModels $installed.Label); Dictation = $true; Trial = '' })
    if ($Full) {
        $gpu = [bool](Get-Command nvidia-smi -ErrorAction SilentlyContinue)
        $chosen = $(if ($Backends.Count) { $Backends } else { @($(if ($gpu) { 'cuda12' }), 'cpu') })
        foreach ($backend in @('cuda12', 'cpu') | Where-Object { $chosen -contains $_ -and ($_ -ne 'cuda12' -or $gpu) }) {
            foreach ($model in @($(if ($backend -eq 'cuda12') { 'auto' }), 'large-v3-turbo-q8_0', 'medium', 'base') | Where-Object { $_ }) {
                $label = Get-SetupLabel $backend $model
                if (@($setups | Where-Object Label -eq $label).Count) { continue }
                $models = @(Get-LabelModels $label)
                # Automatic on the GPU is the only setup that adds a meeting model (large-v3), as setup-engine.ps1 does.
                $setups += [pscustomobject]@{ Label = $label; Setup = @{ Backend = $backend; Model = $model }; Gpu = $backend -eq 'cuda12'; MeetingModel = $models.Count -gt 1
                    Models = $models; Dictation = $true; Trial = '' }
            }
        }
        if ($TrialFinalPassModel) {
            foreach ($setup in @($setups | Where-Object MeetingModel)) {
                $setups += [pscustomobject]@{ Label = ($setup.Label -replace '\+.*$', '') + "+$TrialFinalPassModel"; Setup = $setup.Setup; Gpu = $setup.Gpu; MeetingModel = $true
                    Models = @($setup.Models[0], $TrialFinalPassModel); Dictation = $false; Trial = $TrialFinalPassModel; SetupLabel = $setup.Label }
            }
        }
    }
    $setups
}
# The engine a job measures, read when the job runs: the installed one, or what its setup job wrote into its isolated root, with the
# trial model for the final pass when the job tries one.
function Get-JobEngine($job) {
    . (Join-Path $PSScriptRoot 'eval-common.ps1')
    $engine = $(if (-not $job.Data.SetupRoot) { Get-InstalledEngine } else {
        $written = Get-Content -LiteralPath (Join-Path $job.Data.SetupRoot 'settings.json') -Raw | ConvertFrom-Json
        [pscustomobject]@{ Label = "$($job.Data.Label)"; EnginePath = $written.EnginePath; ModelPath = $written.ModelPath; MeetingModelPath = "$($written.MeetingModelPath)"; VadModelPath = $written.VadModelPath } })
    if ($job.Data.Trial) { $engine = Use-TrialFinalPassModel $engine $job.Data.Trial }
    $engine
}
# The names of the scenarios meeting-eval.ps1 declares, read from its syntax tree without running it (running it would download its assets):
# each Add-Scenario call's name, a literal or a double-quoted string of the variables of the foreach loops around it over constant lists,
# once per value. Any other form of name ends the run, so that no scenario is left out unnoticed.
function Get-MeetingScenarioNames([string]$Script) {
    $tokens = $null; $errors = $null
    $tree = [Management.Automation.Language.Parser]::ParseFile($Script, [ref]$tokens, [ref]$errors)
    if ($errors) { throw "$Script does not parse: $($errors[0].Message)" }
    foreach ($call in $tree.FindAll({ param($node) $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Add-Scenario' }, $true)) {
        $name = $call.CommandElements[1]
        if ($name -is [Management.Automation.Language.StringConstantExpressionAst]) { $name.Value; continue }
        $unreadable = "verify.ps1 cannot list the scenario $($name.Extent.Text) on line $($call.Extent.StartLineNumber) of ${Script}: its name is neither a literal nor built from the variables of the foreach loops around it."
        if ($name -isnot [Management.Automation.Language.ExpandableStringExpressionAst] -or $name.StringConstantType -ne 'DoubleQuoted') { throw $unreadable }
        $loops = @{}
        for ($parent = $call.Parent; $parent; $parent = $parent.Parent) {
            if ($parent -is [Management.Automation.Language.ForEachStatementAst] -and -not $loops.ContainsKey($parent.Variable.VariablePath.UserPath)) { $loops[$parent.Variable.VariablePath.UserPath] = $parent.Condition }
        }
        $combinations = @(@{})
        foreach ($variable in @($name.NestedExpressions | ForEach-Object { if ($_ -is [Management.Automation.Language.VariableExpressionAst]) { $_.VariablePath.UserPath } else { '' } } | Select-Object -Unique)) {
            if (-not $loops.ContainsKey($variable)) { throw $unreadable }
            try { $values = @($loops[$variable].SafeGetValue()) } catch { throw $unreadable }
            $combinations = @(foreach ($combination in $combinations) { foreach ($value in $values) { $next = $combination.Clone(); $next[$variable] = $value; $next } })
        }
        $template = [scriptblock]::Create($name.Extent.Text)
        foreach ($combination in $combinations) {
            $variables = New-Object 'Collections.Generic.List[psvariable]'
            foreach ($entry in $combination.GetEnumerator()) { $variables.Add((New-Object psvariable $entry.Key, $entry.Value)) }
            $template.InvokeWithContext($null, $variables)
        }
    }
}
function Get-EngineArguments($engine) {
    @('-App', $App, '-EnginePath', $engine.EnginePath, '-ModelPath', $engine.ModelPath, '-VadModelPath', $engine.VadModelPath, '-EngineLabel', $engine.Label) +
        $(if ($engine.MeetingModelPath) { @('-MeetingModelPath', $engine.MeetingModelPath) } else { @() })
}
function Invoke-SyntheticCheck([string]$Mode, [string]$Folder) {
    . (Join-Path $PSScriptRoot 'eval-common.ps1')
    $env:PRIVATE_FLOW_DATA_DIR = Join-Path $Folder 'data'
    if ($Mode -eq '--verify-queued-dictation') { Write-EvalSettings $env:PRIVATE_FLOW_DATA_DIR (Get-InstalledEngine) 'en' $true }
    $process = Start-Process -FilePath (Get-VerificationHost $App) -ArgumentList $Mode -WindowStyle Hidden -PassThru -Wait -RedirectStandardOutput (Join-Path $Folder 'checks.txt') -RedirectStandardError (Join-Path $Folder 'errors.txt')
    Get-Content -LiteralPath (Join-Path $Folder 'checks.txt')
    if ($process.ExitCode -ne 0) {
        Get-Content -LiteralPath (Join-Path $Folder 'errors.txt')
        throw "$Mode failed ($($process.ExitCode))."
    }
}
function Get-EngineJobs {
    . (Join-Path $PSScriptRoot 'eval-common.ps1')
    $jobs = @()
    $setups = @(Get-EngineSetups)
    $installed = $setups[0]
    $jobs += New-Job 'engine/prepare-clips' {
        param($job, $folder)
        # Downloads and verifies the test assets and synthesizes every clip once, so the jobs after it only read them.
        Invoke-RepositoryScript 'dictation-eval.ps1' @('-App', $App, '-RealSpeech', '40', '-PrepareOnly')
        Invoke-RepositoryScript 'dictation-eval.ps1' @('-App', $App, '-RealSpeech', '3', '-TermPacksOnly', '-PrepareOnly')
        Invoke-RepositoryScript 'meeting-eval.ps1' @('-App', $App, '-RealSpeech', '12', '-PrepareOnly')
        if ($TrialFinalPassModel) { . (Join-Path $PSScriptRoot 'eval-common.ps1'); $null = Get-TrialModel $TrialFinalPassModel }
    } -TimeoutMinutes 120
    # These load the installed engine's models, on the GPU where it runs there: the smoke test and the worker faults its dictation
    # model, the imports the final pass's model too.
    $installedResource = $(if ($installed.Gpu) { 'gpu' } else { 'processor' }); $installedMiB = $(if ($installed.Gpu) { Get-GpuNeedMiB $installed.Models } else { 0 })
    $dictationModelMiB = $(if ($installed.Gpu) { Get-GpuNeedMiB @($installed.Models[0]) } else { 0 })
    $jobs += New-Job 'engine/smoke-test' { param($job, $folder) Invoke-RepositoryScript 'smoke-test.ps1' @('-App', $App) } -Resource $installedResource -GpuMiB $dictationModelMiB -TimeoutMinutes 10
    $jobs += New-Job 'engine/history' { param($job, $folder) Invoke-SyntheticCheck '--verify-history' $folder } -Exclusive -TimeoutMinutes 4
    $jobs += New-Job 'engine/queued-dictation' { param($job, $folder) Invoke-SyntheticCheck '--verify-queued-dictation' $folder } -Resource $installedResource -GpuMiB $dictationModelMiB -TimeoutMinutes 5
    $jobs += New-Job 'engine/recording' { param($job, $folder) Invoke-SyntheticCheck '--verify-recording' $folder } -TimeoutMinutes 3
    $jobs += New-Job 'engine/term-packs' {
        param($job, $folder)
        Invoke-RepositoryScript 'dictation-eval.ps1' @('-App', $App, '-TermPacksOnly', '-Configuration', 'auto', '-RealSpeech', '3')
    } -Resource $installedResource -GpuMiB $dictationModelMiB -DependsOn @('engine/prepare-clips') -TimeoutMinutes 120
    # A speech worker that fails on cue, and the idle unload; then compressed files made by Windows' encoders.
    $jobs += New-Job 'engine/worker-faults' { param($job, $folder) Invoke-RepositoryScript 'verify-worker-faults.ps1' @('-App', $App) } -Resource $installedResource -GpuMiB $dictationModelMiB -TimeoutMinutes 15
    $jobs += New-Job 'engine/imports' { param($job, $folder) Invoke-RepositoryScript 'verify-imports.ps1' @('-App', $App) } -Resource $installedResource -GpuMiB $installedMiB -TimeoutMinutes 15
    $jobs += New-Job 'engine/workspace-verification' {
        param($job, $folder)
        . (Join-Path $PSScriptRoot 'eval-common.ps1')
        $data = Join-Path $folder 'data'; $result = Join-Path $folder 'workspace'
        Write-EvalSettings $data (Get-InstalledEngine) 'auto' $true
        # The verification host built beside the package runs the workspace verification; the package does not have it.
        $report = Invoke-WorkspaceVerification (Get-VerificationHost $App) $data $result
        Copy-Item -LiteralPath (Join-Path $result 'result.json') -Destination (Join-Path $folder 'result.json')
        if (-not $report.Passed) { throw "Workspace verification failed after $(@($report.Checks).Count) checks: $($report.Error)" }
    # It times the interface thread (never busy over 0.25 s), so it runs alone. The job's limit is above the host's, so a host that runs
    # too long is reported as such.
    } -Exclusive -TimeoutMinutes ($EvalWorkspaceMinutes + 5)
    $meetingScenarios = @(Get-MeetingScenarioNames (Join-Path $PSScriptRoot 'meeting-eval.ps1'))
    foreach ($setup in $setups) {
        $setupRoot = ''
        $dependencies = @('engine/prepare-clips')
        if ($setup.Setup) {
            $setupLabel = $(if ($setup.Trial) { $setup.SetupLabel } else { $setup.Label })
            $setupRoot = Join-Path $Output "engines\$setupLabel"
            if (-not $setup.Trial) {
                $jobs += New-Job "engine/setup/$($setup.Label)" {
                    param($job, $folder)
                    # Files an earlier setup on this PC verified are linked, not downloaded again; setup-engine.ps1 checks their hashes.
                    . (Join-Path $PSScriptRoot 'eval-common.ps1')
                    Initialize-EngineRoot $job.Data.SetupRoot $job.Data.Backend (@($job.Data.Models | ForEach-Object { "ggml-$_.bin" }) + @('ggml-silero-v6.2.0.bin'))
                    Invoke-RepositoryScript 'setup-engine.ps1' @('-Backend', $job.Data.Backend, '-Model', $job.Data.Model, '-DataRoot', $job.Data.SetupRoot)
                    Save-EngineRoot $job.Data.SetupRoot $job.Data.Backend
                } -Data @{ Backend = $setup.Setup.Backend; Model = $setup.Setup.Model; SetupRoot = $setupRoot; Models = $setup.Models } -TimeoutMinutes 120
            }
            $dependencies += "engine/setup/$setupLabel"
        }
        $resource = $(if ($setup.Gpu) { 'gpu' } else { 'processor' })
        # Every evaluation loads the final pass's model at some point: a meeting job for each finish, a dictation job for its file
        # transcription.
        $gpuMiB = $(if ($setup.Gpu) { Get-GpuNeedMiB $setup.Models } else { 0 })
        # Whisper uses up to 8 threads on the processor; four leaves room for a second job on eight cores. A GPU job's processes keep
        # one to three cores busy, two on average (the resources of each job).
        $cores = $(if ($setup.Gpu) { [math]::Min(2, $Parallel) } else { [math]::Min(4, $Parallel) })
        # One job per configuration loads the model once for all its scenarios and languages, where a short scenario's GPU job would spend
        # a fifth of its time starting; processor jobs gain more from running scenarios and languages side by side.
        $whole = $Granularity -eq 'configuration' -or ($Granularity -eq 'auto' -and $setup.Gpu)
        # On the processor, medium and large-v3-turbo take about 1.8 s per second of audio; they get the shipped configuration only.
        $slow = $setup.Label -match '^cpu-(medium|large)'
        $dictation = $(if (-not $setup.Dictation) { @() } elseif ($slow) { @('auto') } elseif ($Full) { @('auto', 'auto-no-detection', 'fixed', 'fixed-no-detection') } else { @('auto', 'auto-no-detection', 'fixed') })
        $realSpeech = $(if ($slow) { 10 } elseif ($Full) { 40 } else { 25 })
        foreach ($configuration in $dictation) {
            foreach ($language in $(if ($whole) { @('') } else { @('en', 'de', 'es') })) {
                $languagePart = $(if ($language) { "/$language" } else { '' })
                $jobs += New-Job "engine/$($setup.Label)/dictation/$configuration$languagePart" {
                    param($job, $folder)
                    $engine = Get-JobEngine $job
                    $arguments = (Get-EngineArguments $engine) + @('-Configuration', $job.Data.Configuration, '-RealSpeech', "$($job.Data.RealSpeech)")
                    if ($job.Data.Language) { $arguments += @('-Language', $job.Data.Language) }
                    Invoke-RepositoryScript 'dictation-eval.ps1' $arguments
                } -Resource $resource -Cores $cores -GpuMiB $gpuMiB -DependsOn $dependencies -TimeoutMinutes 180 -Data @{ Label = $setup.Label; SetupRoot = $setupRoot; Configuration = $configuration
                    Language = $language; RealSpeech = $realSpeech; Kind = 'dictation' }
            }
        }
        $meetingConfigurations = $(if ($slow) { @('auto') } elseif (-not $setup.Setup -and -not $setup.Trial -and $Full) { @('auto', 'auto-no-detection', 'en', 'es') } else { @('auto', 'auto-no-detection') })
        # The scenarios full-eval.ps1 keeps for slow processor models, those meeting-eval.ps1 still has.
        $scenarios = $(if ($slow) { @('three-speakers', 'mixed-channel-en-es', 'code-switching-en-es', 'real-speech-en-es') | Where-Object { $meetingScenarios -contains $_ } } else { $meetingScenarios })
        $variants = @(foreach ($configuration in $meetingConfigurations) { @{ Configuration = $configuration; Mode = 'final'; Tag = ''; Extra = @() } })
        if ($Full -and $setup.MeetingModel) {
            $variants += @{ Configuration = 'auto'; Mode = 'oracle'; Tag = ''; Extra = @() }
            # A user who never types a meeting vocabulary: some names in the dictation vocabulary, two taught as corrections, a title.
            $variants += @{ Configuration = 'auto'; Mode = 'final'; Tag = 'vocabulary'; Extra = @('-Title', 'Design review', '-DictationVocabulary', 'Claude Code, Codex, GPT, Zephyr, Priya, Okafor, Lindqvist', '-Corrections', 'Mariano=Mariana;Joaquin=Joaquín;Tobi=Tobias') }
        }
        if (-not $List -and $Full -and $setup.MeetingModel -and -not $setup.Trial -and $env:PRIVATE_FLOW_EVALUATION_RECORDINGS -and (Test-Path -LiteralPath $env:PRIVATE_FLOW_EVALUATION_RECORDINGS -PathType Container)) {
            $jobs += New-Job "engine/$($setup.Label)/own-recordings" {
                param($job, $folder)
                Invoke-RepositoryScript 'meeting-eval.ps1' ((Get-EngineArguments (Get-JobEngine $job)) + @('-Scenario', 'none', '-Recordings', $job.Data.Recordings))
            } -Resource $resource -Cores $cores -GpuMiB $gpuMiB -DependsOn $dependencies -TimeoutMinutes 240 -Data @{ Label = $setup.Label; SetupRoot = $setupRoot; Recordings = $env:PRIVATE_FLOW_EVALUATION_RECORDINGS; Kind = 'recordings' }
        }
        foreach ($variant in $variants) {
            $variantName = $variant.Configuration + $(if ($variant.Mode -ne 'final') { "-$($variant.Mode)" }) + $(if ($variant.Tag) { "-$($variant.Tag)" })
            foreach ($scenario in $(if ($whole) { @($scenarios -join ',') } else { $scenarios })) {
                $scenarioPart = $(if ($whole) { '' } else { "/$scenario" })
                $jobs += New-Job "engine/$($setup.Label)/meeting/$variantName$scenarioPart" {
                    param($job, $folder)
                    $engine = Get-JobEngine $job
                    $arguments = (Get-EngineArguments $engine) + @('-Configuration', $job.Data.Configuration, '-Scenario', $job.Data.Scenario, '-Mode', $job.Data.Mode, '-RealSpeech', "$($job.Data.RealSpeech)")
                    if ($job.Data.Tag) { $arguments += @('-Tag', $job.Data.Tag) }
                    # The owner's own recordings run only as their own job.
                    $env:PRIVATE_FLOW_EVALUATION_RECORDINGS = $null
                    Invoke-RepositoryScript 'meeting-eval.ps1' ($arguments + $job.Data.Extra)
                } -Resource $resource -Cores $cores -GpuMiB $gpuMiB -DependsOn $dependencies -TimeoutMinutes 180 -Data @{ Label = $setup.Label; SetupRoot = $setupRoot; Configuration = $variant.Configuration
                    Mode = $variant.Mode; Tag = $variant.Tag; Extra = $variant.Extra; Scenario = $scenario; RealSpeech = $(if ($slow) { 6 } else { 12 }); Kind = 'meeting'; Variant = $variantName; Trial = $setup.Trial }
            }
        }
    }
    $jobs
}

# The disposable test machine, as DisposableTestVm in src/PrivateFlow.Core names it: simulated keys, pastes into real windows and writes
# to the system clipboard run only there (AGENTS.md).
$VerifyTestMachineMarker = "$env:ProgramData\PrivateFlow\disposable-test-machine.txt"
$VerifyInTestVm = [bool]$env:ProgramData -and [bool]$env:COMPUTERNAME -and [bool]$env:USERNAME -and (Test-Path -LiteralPath $VerifyTestMachineMarker -PathType Leaf) -and
    "$(Get-Content -LiteralPath $VerifyTestMachineMarker -Raw)".Trim() -ceq "$env:COMPUTERNAME\$env:USERNAME"
function Get-DesktopJobs {
    # --verify-insert writes the clipboard and sends Ctrl+V: only in the test VM, where the verification host also allows it.
    foreach ($mode in @('--verify-overlay') + @($(if ($VerifyInTestVm) { '--verify-insert' }))) {
        New-Job "desktop/$($mode.TrimStart('-'))" {
            param($job, $folder)
            $result = Join-Path $folder 'output'
            # Both checks and their fixture run only with an isolated data folder, in the verification host built beside the package.
            . (Join-Path $PSScriptRoot 'eval-common.ps1')
            $env:PRIVATE_FLOW_DATA_DIR = Join-Path $folder 'data'
            $process = Start-Process -FilePath (Get-VerificationHost $App) -ArgumentList @($job.Data.Mode, "`"$result`"") -PassThru
            if (-not $process.WaitForExit(120000)) { $process.Kill(); throw "$($job.Data.Mode) timed out." }
            $file = Get-ChildItem -LiteralPath $result -Filter '*result.txt' | Select-Object -First 1
            if (-not $file) { throw "$($job.Data.Mode) wrote no result (exit code $($process.ExitCode))." }
            $text = Get-Content -LiteralPath $file.FullName -Raw
            Write-Host $text
            if ($process.ExitCode -ne 0 -or $text -match 'FAIL') { throw "$($job.Data.Mode) failed." }
        } -Resource 'desktop' -Data @{ Mode = $mode } -TimeoutMinutes 5
    }
    New-Job 'desktop/ui-smoke-test' { param($job, $folder) Invoke-RepositoryScript 'ui-smoke-test.ps1' @('-App', $App) } -Resource 'desktop' -TimeoutMinutes 10
    # More desktop jobs of suites this checkout may hold: each scripts/*.desktop-jobs.ps1 runs here and adds its jobs.
    foreach ($suite in @(Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.desktop-jobs.ps1' -File | Sort-Object Name)) { . $suite.FullName }
}

# Each workload with the installed engine under each condition, alone, so no other job changes its figures; the disk usage beside them.
function Get-BenchmarkJobs {
    $installed = @(Get-EngineSetups)[0]
    New-Job 'benchmark/prepare-clips' {
        param($job, $folder)
        Invoke-RepositoryScript 'benchmark.ps1' @('-App', $App, '-PrepareOnly')
    } -TimeoutMinutes 120
    $conditions = @('idle', 'processor-busy') + @($(if ($installed.Gpu) { 'gpu-busy'; 'gpu-memory-held' }))
    foreach ($workload in 'dictation', 'meeting', 'long-meeting') {
        foreach ($condition in $(if ($workload -eq 'long-meeting') { @('idle') } else { $conditions })) {
            New-Job "benchmark/$workload/$condition" {
                param($job, $folder)
                Invoke-RepositoryScript 'benchmark.ps1' @('-App', $App, '-Workload', $job.Data.Workload, '-Condition', $job.Data.Condition, '-Interval', "$(if ($ResourceInterval -gt 0) { $ResourceInterval } else { 500 })")
            } -Exclusive -DependsOn @('benchmark/prepare-clips') -TimeoutMinutes 60 -Data @{ Workload = $workload; Condition = $condition }
        }
    }
    New-Job 'benchmark/disk-usage' { param($job, $folder) Invoke-RepositoryScript 'benchmark.ps1' @('-App', $App, '-DiskUsage') } -TimeoutMinutes 15
}

function Get-TierJobs {
    switch ($Tier) {
        'pure' { @(Get-PureJobs) }
        'engine' {
            # A job of a run with -WithPure lists only the jobs of its own kind.
            $pureJob = $RunJob -like 'pure/*'
            @($(if (-not $pureJob) { Get-EngineJobs })) + @($(if ($WithPure -and ($pureJob -or -not $RunJob)) { Get-PureJobs }))
        }
        'desktop' { @(Get-DesktopJobs) }
        'benchmark' { @(Get-BenchmarkJobs) }
    }
}

# ---- One job in this process -----------------------------------------------------------------------------------------
if ($RunJob) {
    if (-not $App -and $Tier -ne 'pure') { $App = Join-Path $VerifyRepository 'artifacts\app\PrivateFlow.exe' }
    $job = @(Get-TierJobs | Where-Object Name -eq $RunJob) | Select-Object -First 1
    if (-not $job) { throw "No job named $RunJob." }
    # One desktop run per Windows session, with a second verify run or another desktop suite beside it: the session lock of
    # eval-common.ps1, which every desktop suite takes as well, and under which a job's own children run.
    if ($job.Resource -eq 'desktop') {
        . (Join-Path $PSScriptRoot 'eval-common.ps1')
        Invoke-DesktopSession { & $job.Action $job $JobFolder } ([TimeSpan]::FromMinutes($job.TimeoutMinutes))
    } else { & $job.Action $job $JobFolder }
    exit 0
}

# ---- Prepare ----------------------------------------------------------------------------------------------------------
if (($Tier -ne 'pure') -and -not $VerifyOnWindows) { throw "The $Tier tier runs on Windows only (the app, its speech worker and its windows)." }
if ($WithPure -and ($Tier -ne 'engine' -or $Changed)) { throw '-WithPure adds the pure checks to a whole engine run; it takes neither another tier nor -Changed.' }
# The pure checks and a build need the .NET SDK; the other tiers only the built package.
if (($Tier -eq 'pure' -or $WithPure -or (-not $SkipBuild -and -not $App)) -and -not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'dotnet is not on PATH.' }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
if (-not $SkipBuild -and (-not $List -or $Changed -or $Tier -eq 'pure' -or $WithPure)) {
    Write-Host '== Build'
    if ($Tier -eq 'pure' -or $Changed -or $WithPure) { Invoke-Native 'dotnet' @('build', (Join-Path $VerifyRepository 'tests/PrivateFlow.Tests'), '-c', 'Release', '--nologo', '-v', 'quiet') }
}
$jobs = @(Get-TierJobs)
if ($Tier -eq 'desktop' -and -not $VerifyInTestVm) { Write-Host 'desktop/verify-insert sends keys and writes the clipboard, so it runs only in the disposable test machine (AGENTS.md); this run leaves it out.' }
$unmatched = @($Filter | Where-Object { $pattern = $_; @($jobs | Where-Object { $_.Name -like $pattern }).Count -eq 0 })
$selected = @($jobs | Where-Object { Test-Selected $_.Name })
$changeSelection = $null
if ($Changed) {
    if (-not (Test-Path -LiteralPath $VerifyTests)) { throw "-Changed reads the selection from the test build at $VerifyTests; build it first." }
    $mergeBase = "$(& git -C $VerifyRepository merge-base $Base HEAD)".Trim()
    if ($LASTEXITCODE -ne 0 -or -not $mergeBase) { throw "No merge base of $Base and HEAD; fetch $Base or give -Base." }
    # The working tree against the merge base: the branch's commits and what is not committed yet, plus new untracked files.
    # A Git command that fails would leave files out of the selection, so it ends the run.
    function Get-GitLines([string[]]$Arguments) {
        $lines = @(& git -C $VerifyRepository @Arguments)
        if ($LASTEXITCODE -ne 0) { throw "git $($Arguments -join ' ') exited with $LASTEXITCODE; -Changed cannot tell what changed." }
        $lines
    }
    $changedFiles = @(@(Get-GitLines @('diff', '--name-only', '--no-renames', $mergeBase)) + @(Get-GitLines @('ls-files', '--others', '--exclude-standard')) |
        Where-Object { $_ } | Select-Object -Unique)
    $changedLines = @{}; $diffFile = $null
    foreach ($line in @(Get-GitLines @('diff', '-U0', '--no-renames', '--no-color', $mergeBase))) {
        if ($line -match '^\+\+\+ (?:b/(.+)|/dev/null)$') { $diffFile = $Matches[1]; if ($diffFile) { $changedLines[$diffFile] = @() }; continue }
        if ($diffFile -and $line -match '^@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@') {
            $first = [int]$Matches[1]; $count = $(if ($null -ne $Matches[2]) { [int]$Matches[2] } else { 1 })
            # A deletion touches the lines on both sides of where it was.
            $changedLines[$diffFile] += , @($first, $(if ($count -eq 0) { $first + 1 } else { $first + $count - 1 }))
        }
    }
    $selectionFolder = Join-Path $Output 'selection'
    New-Item -ItemType Directory -Force -Path $selectionFolder | Out-Null
    $request = [ordered]@{ repository = $VerifyRepository; tier = $Tier; jobs = @($jobs | ForEach-Object Name); changed = $changedFiles; lines = $changedLines }
    ConvertTo-Json -InputObject $request -Depth 6 | Set-Content -LiteralPath (Join-Path $selectionFolder 'request.json') -Encoding UTF8
    Invoke-Native 'dotnet' @($VerifyTests, '--select-jobs', (Join-Path $selectionFolder 'request.json'), (Join-Path $selectionFolder 'selection.json'))
    $answer = Get-Content -LiteralPath (Join-Path $selectionFolder 'selection.json') -Raw | ConvertFrom-Json
    $chosen = @($answer.selected | ForEach-Object job)
    $selected = @($selected | Where-Object { $chosen -contains $_.Name })
}
# A selected job brings the jobs it depends on.
do {
    $names = @($selected | ForEach-Object Name)
    $missing = @($selected | ForEach-Object { $_.DependsOn } | Where-Object { $names -notcontains $_ } | Select-Object -Unique)
    $selected += @($jobs | Where-Object { $missing -contains $_.Name })
} while ($missing.Count -gt 0)
$selected = @($jobs | Where-Object { @($selected | ForEach-Object Name) -contains $_.Name })
if ($Changed) {
    # What runs after -Filter and the dependencies: a job the selection left out runs when a selected one needs it.
    $scheduled = @($selected | ForEach-Object Name)
    $reasonsOf = @{}; foreach ($choice in @($answer.selected)) { $reasonsOf[$choice.job] = @($choice.reasons) }
    $running = @(foreach ($job in $selected) {
        $reasons = $(if ($reasonsOf.ContainsKey($job.Name)) { $reasonsOf[$job.Name] } else {
            @("needed by $(@($selected | Where-Object { $_.DependsOn -contains $job.Name } | ForEach-Object Name) -join ', ')") })
        [pscustomobject]@{ job = $job.Name; reasons = @($reasons) } })
    $changeSelection = [ordered]@{ base = $Base; mergeBase = $mergeBase; files = $changedFiles; summary = $answer.summary; selected = $running
        omitted = @($jobs | ForEach-Object Name | Where-Object { $scheduled -notcontains $_ -and $chosen -notcontains $_ })
        filteredOut = @($chosen | Where-Object { $scheduled -notcontains $_ }) }
    Write-Host "Changed since $Base ($($mergeBase.Substring(0, 12))): $($changedFiles.Count) files; $($answer.summary)"
    # Every job for the same reasons is said once, in the summary above; report.json has the reasons of each job.
    if ($changeSelection.omitted.Count -gt 0 -or -not "$($answer.summary)".StartsWith('every job')) {
        foreach ($choice in $running) { Write-Host "  run  $($choice.job): $(@($choice.reasons | Select-Object -First 2) -join '; ')$(if (@($choice.reasons).Count -gt 2) { " (+$(@($choice.reasons).Count - 2) more)" })" }
    }
    if ($changeSelection.filteredOut.Count) { Write-Host "  selected but left out by -Filter ($($changeSelection.filteredOut.Count)): $($changeSelection.filteredOut -join ', ')" }
    if ($changeSelection.omitted.Count) { Write-Host "  left out ($($changeSelection.omitted.Count)): $($changeSelection.omitted -join ', ')" }
}
if ($List) {
    $selected | ForEach-Object { '{0,-70} {1,-9} cores {2}{3}{4}{5}' -f $_.Name, $_.Resource, $_.Cores, $(if ($_.GpuMiB) { ", $($_.GpuMiB) MiB GPU" }), $(if ($_.Exclusive) { ', alone' }),
        $(if ($_.DependsOn.Count) { '  after ' + ($_.DependsOn -join ', ') }) }
    exit 0
}

if ($Tier -ne 'pure' -and $selected.Count -gt 0) {
    if (-not $SkipBuild -and -not $App) { Invoke-RepositoryScript 'build.ps1' (@('-Portable') + @($(if ($WithPure) { '-SkipSafetyChecks' }))) }
    if (-not $App) { $App = Join-Path $VerifyRepository 'artifacts\app\PrivateFlow.exe' }
    if (-not (Test-Path -LiteralPath $App -PathType Leaf)) { throw "No Private Flow package at $App. Run without -SkipBuild or give -App." }
    $App = (Resolve-Path -LiteralPath $App).Path
}

# Without slots, GPU jobs start while the memory they declare fits into the budget; without nvidia-smi, one at a time.
if ($GpuSlots -eq 0 -and $GpuBudgetMiB -eq 0) {
    $free = $(if ($VerifyOnWindows -and (Get-Command nvidia-smi -ErrorAction SilentlyContinue)) { @(& nvidia-smi --query-gpu=memory.free --format=csv,noheader,nounits) | Select-Object -First 1 })
    if ("$free" -match '^\s*(\d+)') { $GpuBudgetMiB = [math]::Max(0, [int]$Matches[1] - 512) } else { $GpuSlots = 1 }
}
# The verification host beside the package samples each job's processes; on Linux and without a package there is none.
$VerifyMonitor = $(if ($ResourceInterval -gt 0 -and $VerifyOnWindows -and $App) { . (Join-Path $PSScriptRoot 'eval-common.ps1'); Get-VerificationHost $App })

# ---- Scheduler --------------------------------------------------------------------------------------------------------
# The order jobs are tried in: a job that runs alone first, then GPU jobs by the memory they need and then by how long they took the last
# time, longest first, so the longest chain of jobs that cannot share the GPU starts at once and smaller jobs fill in beside it.
$VerifyJobSecondsFile = Join-Path $VerifyArtifacts 'job-seconds.json'
function Get-JobOrder($jobList) {
    $seconds = @{}
    if (Test-Path -LiteralPath $VerifyJobSecondsFile) { (Get-Content -LiteralPath $VerifyJobSecondsFile -Raw | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $seconds[$_.Name] = [double]$_.Value } }
    $index = 0
    @($jobList | ForEach-Object { [pscustomobject]@{ Job = $_; Index = $index++ } } |
        Sort-Object @{ Expression = { -not $_.Job.Exclusive } }, @{ Expression = { $_.Job.GpuMiB }; Descending = $true }, @{ Expression = { $seconds[$_.Job.Name] }; Descending = $true }, Index |
        ForEach-Object Job)
}
function Save-JobSeconds($results) {
    $seconds = [ordered]@{}
    if (Test-Path -LiteralPath $VerifyJobSecondsFile) { (Get-Content -LiteralPath $VerifyJobSecondsFile -Raw | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $seconds[$_.Name] = $_.Value } }
    foreach ($result in @($results | Where-Object { $_.result -eq 'pass' })) { $seconds[$result.step] = $result.durationSeconds }
    New-Item -ItemType Directory -Force -Path $VerifyArtifacts | Out-Null
    ConvertTo-Json -InputObject $seconds | Set-Content -LiteralPath $VerifyJobSecondsFile -Encoding UTF8
}
function Invoke-Jobs($jobList, [int]$width, [string]$root) {
    $pending = New-Object System.Collections.Generic.List[object]; Get-JobOrder $jobList | ForEach-Object { $pending.Add($_) }
    $running = New-Object System.Collections.Generic.List[object]
    $results = @{}
    $limits = @{ processor = [int]::MaxValue; desktop = 1 }
    while ($pending.Count -gt 0 -or $running.Count -gt 0) {
        foreach ($entry in $running.ToArray()) {
            $timedOut = ((Get-Date) - $entry.Started).TotalMinutes -gt $entry.Job.TimeoutMinutes
            if (-not $entry.Process.HasExited -and -not $timedOut) { continue }
            if (-not $entry.Process.HasExited) { Stop-ProcessTree $entry.Process.Id }
            $entry.Process.WaitForExit()
            $resources = Stop-ResourceMonitor $entry
            Remove-Item -LiteralPath $entry.Temporary -Recurse -Force -ErrorAction SilentlyContinue
            $seconds = [math]::Round(((Get-Date) - $entry.Started).TotalSeconds, 1)
            $passed = -not $timedOut -and $entry.Process.ExitCode -eq 0
            $null = $running.Remove($entry)
            # Sharing the GPU must not change what a job measures: a job whose final pass fell back to another model or to fewer beams,
            # which the app does when GPU memory runs short, while other GPU jobs ran beside it, runs again alone.
            $fallback = $(if ($passed -and $entry.SharedGpu -and -not $entry.Job.Exclusive) { Get-GpuFallback $entry.Folder })
            if ($fallback) {
                Write-Host "AGAIN $($entry.Job.Name) ($seconds s): $fallback while other GPU jobs ran beside it; it runs again alone"
                $again = $entry.Job.PSObject.Copy(); $again.Exclusive = $true
                $again | Add-Member -NotePropertyName RanAgain -NotePropertyValue "the first try's final pass $fallback while other GPU jobs ran beside it ($seconds s)" -Force
                $pending.Insert(0, $again)
                continue
            }
            $detail = $(if ($timedOut) { "timed out after $($entry.Job.TimeoutMinutes) min" } elseif (-not $passed) { Get-FailureDetail $entry.Folder } else { '' })
            $results[$entry.Job.Name] = [pscustomobject]@{ step = $entry.Job.Name; result = $(if ($passed) { 'pass' } else { 'fail' }); started = $entry.Started.ToString('o'); durationSeconds = $seconds; resource = $entry.Job.Resource
                log = (Join-Path $entry.Folder 'log.txt'); errorLog = (Join-Path $entry.Folder 'error.txt'); resultFile = $(if (Test-Path -LiteralPath (Join-Path $entry.Folder 'result.json')) { Join-Path $entry.Folder 'result.json' })
                screenshots = @(Get-ChildItem -LiteralPath $entry.Folder -Recurse -Include '*.png' -ErrorAction SilentlyContinue | ForEach-Object FullName); detail = $detail
                gpuMiB = $entry.Job.GpuMiB; sharedGpu = [bool]$entry.SharedGpu; ranAgain = $entry.Job.PSObject.Properties['RanAgain'].Value; resources = $resources }
            Write-Host ('{0} {1} ({2} s{3}){4}' -f $(if ($passed) { 'PASS' } else { 'FAIL' }), $entry.Job.Name, $seconds, (Format-Resources $resources), $(if ($detail) { ": $detail" }))
        }
        $usedCores = ($running | ForEach-Object { [math]::Min($_.Job.Cores, $width) } | Measure-Object -Sum).Sum
        foreach ($job in $pending.ToArray()) {
            $failedDependency = @($job.DependsOn | Where-Object { $results[$_] -and $results[$_].result -ne 'pass' }) | Select-Object -First 1
            if ($failedDependency) {
                $results[$job.Name] = [pscustomobject]@{ step = $job.Name; result = 'skipped'; started = $null; durationSeconds = 0; resource = $job.Resource; log = $null; errorLog = $null; resultFile = $null; screenshots = @()
                    detail = "$failedDependency failed"; gpuMiB = $job.GpuMiB; sharedGpu = $false; ranAgain = $null; resources = $null }
                Write-Host "SKIP $($job.Name): $failedDependency failed"
                $null = $pending.Remove($job); continue
            }
            if (@($job.DependsOn | Where-Object { -not $results[$_] }).Count -gt 0) { continue }
            # Nothing starts beside a job that runs alone; once one is ready, nothing else starts until the running jobs have ended.
            if (@($running | Where-Object { $_.Job.Exclusive }).Count -gt 0) { break }
            if ($job.Exclusive -and $running.Count -gt 0) { break }
            $cores = [math]::Min($job.Cores, $width)
            if ($usedCores + $cores -gt $width) { continue }
            $runningGpu = @($running | Where-Object { $_.Job.Resource -eq 'gpu' })
            if ($job.Resource -eq 'gpu') {
                if (-not (Test-GpuAdmission @($runningGpu | ForEach-Object { $_.Job.GpuMiB }) $job.GpuMiB $GpuBudgetMiB $GpuSlots)) { continue }
                if ($GpuSlots -eq 0 -and $runningGpu.Count -ge $GpuJobs) { continue }
            }
            elseif (@($running | Where-Object { $_.Job.Resource -eq $job.Resource }).Count -ge $limits[$job.Resource]) { continue }
            $entry = Start-VerifyJob $job $root
            if ($job.Resource -eq 'gpu' -and $runningGpu.Count -gt 0) { $entry.SharedGpu = $true; $runningGpu | ForEach-Object { $_.SharedGpu = $true } }
            $running.Add($entry); $usedCores += $cores
            $null = $pending.Remove($job)
        }
        if ($running.Count -gt 0) { Start-Sleep -Milliseconds 200 }
    }
    $jobList | ForEach-Object { $results[$_.Name] }
}
# What a job's reports say a final pass fell back to, or nothing: another model than the meeting model, or fewer beams, in a meeting's
# finish or in a dictation job's file transcription.
function Get-GpuFallback([string]$Folder) {
    foreach ($kind in 'meeting-eval', 'dictation-eval') {
        $reports = Join-Path $Folder "$kind\reports"
        if (-not (Test-Path -LiteralPath $reports)) { continue }
        foreach ($file in Get-ChildItem -LiteralPath $reports -Filter '*.json') {
            $report = Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
            $transcription = $report.FileTranscription
            $passes = @(@($report.Scenarios) + @($(if ($transcription) { [pscustomobject]@{ Name = 'the file transcription'; FinalPassModel = $transcription.FinalPassModel
                FinalPassFallback = $transcription.FinalPassFallback; FinalPassBeams = $transcription.FinalPassBeams } })) | Where-Object { $_ })
            foreach ($pass in $passes) {
                if ("$($pass.FinalPassFallback)") { return "fell back from $($pass.FinalPassFallback) to $($pass.FinalPassModel) in $($pass.Name)" }
                if ($pass.FinalPassBeams -gt 0 -and $pass.FinalPassBeams -lt 8) { return "decoded with $($pass.FinalPassBeams) beams in $($pass.Name)" }
            }
        }
    }
    $null
}
function Start-VerifyJob($job, [string]$root) {
    $folder = Join-Path (Join-Path $root 'jobs') (Get-SafeName $job.Name)
    if (Test-Path -LiteralPath $folder) { Remove-Item -LiteralPath $folder -Recurse -Force }
    # The job's temporary folder sits under the system TEMP with a short name, not under the job folder: checks that nest temporary Git
    # clones there would otherwise pass Windows' 260-character path limit when the checkout path is long. It goes when the job ends.
    $temporary = Join-Path ([IO.Path]::GetTempPath()) ('pfv-' + [Guid]::NewGuid().ToString('N').Substring(0, 10))
    New-Item -ItemType Directory -Force -Path $folder, $temporary | Out-Null
    $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Tier', $Tier, '-RunJob', "`"$($job.Name)`"", '-JobFolder', "`"$folder`"",
        '-Seed', $Seed, '-Parallel', $Parallel, '-Output', "`"$($root.TrimEnd('\', '/'))`"", '-Granularity', $Granularity, '-ResourceInterval', $ResourceInterval)
    # The run's root, so a job rebuilds the same job list: -Full setup jobs and the evaluations after them agree on SetupRoot.
    if ($App) { $arguments += @('-App', "`"$App`"") }
    if ($Full) { $arguments += '-Full' }
    if ($WithPure) { $arguments += '-WithPure' }
    if ($Backends.Count) { $arguments += @('-Backends', ($Backends -join ',')) }
    if ($TrialFinalPassModel) { $arguments += @('-TrialFinalPassModel', $TrialFinalPassModel) }
    # Every job gets its own temporary folder and evaluation output; the app and the speech worker inherit them, and every
    # job gives the app its own data folder. A job after prepare-clips, which hashed every test asset, finds them verified.
    $saved = @{}
    $environment = @{ TEMP = $temporary; TMP = $temporary; TMPDIR = $temporary; PRIVATE_FLOW_EVAL_OUTPUT = $folder; PRIVATE_FLOW_TEST_SEED = "$Seed"
        PRIVATE_FLOW_ASSETS_VERIFIED = $(if (@($job.DependsOn | Where-Object { $_ -like '*/prepare-clips' }).Count) { '1' } else { $null }) }
    foreach ($name in $environment.Keys) { $saved[$name] = [Environment]::GetEnvironmentVariable($name); [Environment]::SetEnvironmentVariable($name, $environment[$name]) }
    try {
        $process = Start-Process -FilePath $VerifyHost -ArgumentList $arguments -NoNewWindow -PassThru -WorkingDirectory $VerifyRepository `
            -RedirectStandardOutput (Join-Path $folder 'log.txt') -RedirectStandardError (Join-Path $folder 'error.txt')
    } finally { foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) } }
    # Windows PowerShell reports no exit code unless the handle was taken while the process ran.
    $null = $process.Handle
    # The pure checks are not monitored, as in their own tier.
    $monitor = $(if ($job.Name -notlike 'pure/*') { Start-ResourceMonitor $process.Id (Join-Path $folder 'resources') $temporary })
    [pscustomobject]@{ Job = $job; Process = $process; Folder = $folder; Temporary = $temporary; Started = Get-Date; Monitor = $monitor; SharedGpu = $false }
}
# The verification host's --monitor-resources on a process and every process started under it, with a data folder of its own.
function Start-ResourceMonitor([int]$ProcessId, [string]$Folder, [string]$Temporary) {
    if (-not $VerifyMonitor) { return $null }
    $previous = $env:PRIVATE_FLOW_DATA_DIR
    try {
        $env:PRIVATE_FLOW_DATA_DIR = Join-Path $Temporary 'monitor-data'
        $process = Start-Process -FilePath $VerifyMonitor -ArgumentList @('--monitor-resources', "$ProcessId", "`"$Folder`"", "$ResourceInterval") -WindowStyle Hidden -PassThru
    } finally { $env:PRIVATE_FLOW_DATA_DIR = $previous }
    $null = $process.Handle
    [pscustomobject]@{ Process = $process; Folder = $Folder }
}
# Stops a job's monitor and returns what its processes used: nothing when no monitor ran, the reason when it gave no figures. The job's
# own result does not depend on it.
function Stop-ResourceMonitor($entry) {
    $monitor = $entry.Monitor
    if (-not $monitor) { return $null }
    New-Item -ItemType File -Force -Path (Join-Path $monitor.Folder 'stop') | Out-Null
    if (-not $monitor.Process.WaitForExit(15000)) { Stop-ProcessTree $monitor.Process.Id }
    $file = Join-Path $monitor.Folder 'resources.json'
    if (-not (Test-Path -LiteralPath $file)) { return [pscustomobject]@{ error = "the resource monitor wrote no figures (exit code $($monitor.Process.ExitCode))" } }
    try { $report = Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json } catch { return [pscustomobject]@{ error = "unreadable resources.json: $_" } }
    if (-not $report.Passed) { return [pscustomobject]@{ error = "$($report.Error)" } }
    # Windows' engine counters miss CUDA kernels (a CUDA benchmark read 0 % while nvidia-smi read 48 %), so how busy the GPU was is the
    # whole GPU's, from nvidia-smi, shared with any job beside this one.
    [pscustomobject]@{ samples = $report.Samples; cpuCoresAverage = $report.Tree.CpuCoresAverage; cpuCoresPeak = $report.Tree.CpuCoresPeak; workingSetPeakMiB = $report.Tree.WorkingSetPeakMiB
        privatePeakMiB = $report.Tree.PrivatePeakMiB; gpuMemoryPeakMiB = $report.Tree.GpuMemoryPeakMiB; wholeGpuUtilizationAverage = $report.System.GpuUtilizationAverage; file = $file }
}
function Format-Resources($resources) {
    if (-not $resources) { return '' }
    if ($resources.error) { return "; no resource figures: $($resources.error)" }
    '; {0:0.0} cores, {1:0.0} GiB RAM, {2:0.0} GiB GPU memory{3}' -f $resources.cpuCoresAverage, ($resources.workingSetPeakMiB / 1024), ($resources.gpuMemoryPeakMiB / 1024),
        $(if ($null -ne $resources.wholeGpuUtilizationAverage) { ', whole GPU {0:0} % busy' -f $resources.wholeGpuUtilizationAverage })
}
# taskkill names a process of the tree that ended while it ended the tree on its error output, which Windows PowerShell turns into a
# terminating error under ErrorActionPreference Stop; cmd takes that output instead.
function Stop-ProcessTree([int]$Id) {
    if ($VerifyOnWindows) { & cmd.exe /c "taskkill /T /F /PID $Id >nul 2>&1" } else { & pkill -KILL -P $Id 2>&1 | Out-Null; Stop-Process -Id $Id -Force -ErrorAction SilentlyContinue }
}
function Get-FailureDetail([string]$folder) {
    $read = { param($name) $file = Join-Path $folder $name; if (Test-Path -LiteralPath $file) { @(Get-Content -LiteralPath $file | ForEach-Object { ($_ -replace '\x1b\[[0-9;]*m', '').Trim() } | Where-Object { $_ }) } else { @() } }
    $log = @(& $read 'log.txt'); $errors = @(& $read 'error.txt')
    # The checks' own failure lines first, then what the job threw, then the last thing it printed.
    $failure = @($log | Where-Object { $_ -match '^FAILED\b' }) + @($errors) + @($log | Where-Object { $_ -match '^FAIL\b' }) + @($log | Select-Object -Last 1) | Select-Object -First 1
    # Git and .NET name the path limit obscurely; say what to change.
    $tooLong = @($log + $errors | Where-Object { $_ -match '(?i)filename too long|PathTooLongException|path is too long' }).Count -gt 0
    $(if ($failure) { "$failure" } else { 'no output' }) + $(if ($tooLong) { " (a path passed Windows' 260-character limit: choose a shorter -Output, or enable long paths in Windows and Git)" } else { '' })
}
# What a job's result says apart from timing and paths, for the comparison of a sequential and a parallel run.
function Get-Fingerprint($value) {
    if ($null -eq $value) { return $null }
    if ($value -is [string] -or $value -is [ValueType]) { return $value }
    if ($value -is [Collections.IEnumerable] -and $value -isnot [Collections.IDictionary]) { return @($value | ForEach-Object { Get-Fingerprint $_ }) }
    $copy = [ordered]@{}
    foreach ($property in $value.PSObject.Properties) {
        if ($property.Name -match '(?i)^(duration\w*|\w*seconds|\w*milliseconds|started|finished|date|\w*path|\w*folder|log|errorLog|resultFile|screenshots)$') { continue }
        $copy[$property.Name] = Get-Fingerprint $property.Value
    }
    $copy
}
function Get-ResultFingerprints($results) {
    $prints = @{}
    foreach ($result in $results) {
        $content = $(if ($result.resultFile) { Get-Fingerprint (Get-Content -LiteralPath $result.resultFile -Raw -Encoding UTF8 | ConvertFrom-Json) })
        $prints[$result.step] = ConvertTo-Json -Compress -Depth 30 -InputObject ([ordered]@{ result = $result.result; content = $content })
    }
    $prints
}

$gpuNote = $(if ($GpuSlots -gt 0) { "$GpuSlots GPU slot(s)" } else { "up to $GpuJobs GPU jobs within $GpuBudgetMiB MiB of GPU memory" })
Write-Host "Private Flow verify: tier $Tier, $($selected.Count) jobs, up to $Parallel cores, $gpuNote, $DesktopSlots desktop slot(s), seed $Seed"
# Every option that chose the jobs and their schedule, so the line runs the same jobs side by side in the same order.
$replay = New-Object Collections.Generic.List[string]
$replay.Add("-Tier $Tier"); $replay.Add("-Seed $Seed")
if ($Filter.Count) { $replay.Add("-Filter '$($Filter -join ',')'") }
if ($Full) { $replay.Add('-Full') }
if ($WithPure) { $replay.Add('-WithPure') }
if ($Backends.Count) { $replay.Add("-Backends $($Backends -join ',')") }
if ($TrialFinalPassModel) { $replay.Add("-TrialFinalPassModel $TrialFinalPassModel") }
if ($Granularity -ne 'auto') { $replay.Add("-Granularity $Granularity") }
if ($GpuSlots -gt 0) { $replay.Add("-GpuSlots $GpuSlots") } elseif ($Tier -eq 'engine') { $replay.Add("-GpuBudgetMiB $GpuBudgetMiB -GpuJobs $GpuJobs") }
if ($PSBoundParameters.ContainsKey('App')) { $replay.Add("-App '$App'") }
if ($SkipBuild) { $replay.Add('-SkipBuild') }
if ($Changed) { $replay.Add("-Changed -Base $Base") }
Write-Host "Replay: scripts/verify.ps1 $($replay -join ' ')"
New-Item -ItemType Directory -Force -Path $Output | Out-Null
$watch = [Diagnostics.Stopwatch]::StartNew()
# The whole run's processes and the machine, beside each job's own figures.
$runMonitor = Start-ResourceMonitor $PID (Join-Path $Output 'resources') ([IO.Path]::GetTempPath())
$results = @(Invoke-Jobs $selected $Parallel $(if ($CheckDeterminism) { Join-Path $Output 'parallel' } else { $Output }))
$wallSeconds = [math]::Round($watch.Elapsed.TotalSeconds, 1)
$runResources = $(if ($runMonitor) { Stop-ResourceMonitor ([pscustomobject]@{ Monitor = $runMonitor }) })
Save-JobSeconds $results
$runMachine = $(if ($runResources -and $runResources.file) { (Get-Content -LiteralPath $runResources.file -Raw -Encoding UTF8 | ConvertFrom-Json).System })
$determinism = $null
if ($CheckDeterminism) {
    Write-Host "== The same jobs one at a time, seed $Seed"
    $watch.Restart()
    $sequential = @(Invoke-Jobs $selected 1 (Join-Path $Output 'sequential'))
    $sequentialSeconds = [math]::Round($watch.Elapsed.TotalSeconds, 1)
    $parallelPrints = Get-ResultFingerprints $results; $sequentialPrints = Get-ResultFingerprints $sequential
    $different = @($selected | ForEach-Object Name | Where-Object { $parallelPrints[$_] -ne $sequentialPrints[$_] })
    $determinism = [ordered]@{ result = $(if ($different.Count -eq 0) { 'pass' } else { 'fail' }); sequentialSeconds = $sequentialSeconds; parallelSeconds = $wallSeconds; different = $different }
    foreach ($name in $different) { Write-Host "FAIL $name gave different results in sequence and in parallel" }
}

# ---- Report -----------------------------------------------------------------------------------------------------------
$timingsFile = Join-Path $VerifyArtifacts 'timings.json'
$timings = $(if (Test-Path -LiteralPath $timingsFile) { Get-Content -LiteralPath $timingsFile -Raw | ConvertFrom-Json } else { [pscustomobject]@{} })
$key = "$Tier$(if ($Full) { '-full' })$(if ($WithPure) { '+pure' })$(if ($Filter.Count) { ' ' + ($Filter -join ',') })$(if ($Changed) { ' changed' })"
$previous = $timings.PSObject.Properties[$key]
$jobSeconds = [math]::Round(($results | Measure-Object durationSeconds -Sum).Sum, 1)
$failed = @($results | Where-Object result -ne 'pass')
$passed = $failed.Count -eq 0 -and $unmatched.Count -eq 0 -and ($selected.Count -gt 0 -or $Changed) -and (-not $determinism -or $determinism.result -eq 'pass')
$report = [ordered]@{
    tier = $Tier; full = [bool]$Full; withPure = [bool]$WithPure; seed = $Seed; parallel = $Parallel; gpuSlots = $GpuSlots; desktopSlots = $DesktopSlots; filter = $Filter; unmatchedFilters = $unmatched; changed = $changeSelection
    started = $VerifyStarted.ToString('o'); wallClockSeconds = $wallSeconds; jobSeconds = $jobSeconds
    previousSequentialSeconds = $(if ($previous) { $previous.Value.seconds }); determinism = $determinism
    gpuBudgetMiB = $GpuBudgetMiB; gpuJobs = $GpuJobs; granularity = $Granularity; backends = $Backends; resourceInterval = $ResourceInterval; resources = $runResources; machine = $runMachine
    result = $(if ($passed) { 'pass' } else { 'fail' }); steps = $results
}
ConvertTo-Json -InputObject $report -Depth 8 | Set-Content -LiteralPath (Join-Path $Output 'report.json') -Encoding UTF8
# A complete sequential run is the baseline later parallel runs are compared with.
$measuredSequential = $(if ($determinism) { $determinism.sequentialSeconds } elseif ($Parallel -eq 1) { $wallSeconds })
if ($passed -and $measuredSequential) {
    $timings | Add-Member -NotePropertyName $key -NotePropertyValue ([pscustomobject]@{ seconds = $measuredSequential; date = $VerifyStarted.ToString('yyyy-MM-dd') }) -Force
    New-Item -ItemType Directory -Force -Path $VerifyArtifacts | Out-Null
    ConvertTo-Json -InputObject $timings | Set-Content -LiteralPath $timingsFile -Encoding UTF8
}
# The benchmark tier's table of every workload and condition, its size on disk and the change since the previous benchmark of this PC.
if ($Tier -eq 'benchmark') { Invoke-RepositoryScript 'benchmark.ps1' @('-Summarize', $Output) }
if ($runMachine) {
    Write-Host ('Machine over the run: processor {0:0} % on average, at least {1:0.0} GiB memory free{2}' -f $runMachine.CpuPercentAverage, ($runMachine.AvailableMemoryMinimumMiB / 1024),
        $(if ($runMachine.Gpu) { '; {0}: {1:0} % busy on average, {2:0.0} GiB of {3:0.0} GiB memory at the peak, {4:0} W on average{5}' -f $runMachine.Gpu, $runMachine.GpuUtilizationAverage,
            ($runMachine.GpuMemoryUsedPeakMiB / 1024), ($runMachine.GpuMemoryTotalMiB / 1024), $runMachine.GpuPowerAverageWatts, $(if (@($runMachine.ThrottleReasons).Count) { ', slowed by ' + (@($runMachine.ThrottleReasons) -join ', ') }) }))
}
foreach ($result in $failed) { Write-Host "FAILED $($result.step): $($result.detail)$(if ($result.log) { " (log $($result.log))" })" }
foreach ($pattern in $unmatched) { Write-Host "FAILED no job matches $pattern" }
$sequentialNote = $(if ($previous) { ", sequential $($previous.Value.seconds) s on $($previous.Value.date)" } elseif ($determinism) { ", sequential $($determinism.sequentialSeconds) s" } else { '' })
Write-Host ('RESULT: {0} ({1}/{2} jobs, {3} s wall clock, {4} s of job time{5}, seed {6}) report {7}' -f $(if ($passed) { 'PASS' } else { 'FAIL' }),
    @($results | Where-Object result -eq 'pass').Count, $selected.Count, $wallSeconds, $jobSeconds, $sequentialNote, $Seed, (Join-Path $Output 'report.json'))
if (-not $passed) { exit 1 }
