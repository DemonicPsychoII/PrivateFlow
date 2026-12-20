# Runs every automated check of Private Flow and prints one pass/fail line with the accuracy metrics the next
# improvement round is judged on. Local only: real engines, synthetic and real speech, isolated data folders.
# Default (installed engine): build with pure checks, smoke test, workspace check, worker faults, imports, dictation and meeting
# accuracy. -Full adds every speech backend and model setup-engine.ps1 offers, each in an isolated data root. The pure checks, engine
# checks and evaluations run as the jobs of scripts/verify.ps1 -Tier engine -WithPure, side by side as GPU memory and processor cores
# allow, each engine job with the resources it used; the summary reads their reports.
[CmdletBinding()]
param(
    [switch]$Full,
    [switch]$SkipBuild,
    # Checks that take the foreground and the clipboard (overlay, paste fixture, UI automation); run them when the PC is not in use.
    [switch]$DesktopChecks,
    # The backends -Full sets up; cpu runs take several hours on a laptop.
    [string[]]$Backends = @('cuda12', 'cpu'),
    [string]$App = '',
    # Your own recordings, finished with the recommended setup and scored with counts only.
    [string]$Recordings = $env:PRIVATE_FLOW_EVALUATION_RECORDINGS,
    # A model to try for the final pass: every engine with a meeting model runs its meeting steps again with this one in its place
    # (downloaded once into artifacts\test-assets, pinned in eval-common.ps1).
    [ValidateSet('', 'large-v3-q5_0')][string]$TrialFinalPassModel = '',
    # GPU jobs at once, as verify.ps1 -GpuSlots: 0 runs them side by side while the GPU memory they need fits, 1 one at a time.
    [ValidateRange(0, 16)][int]$GpuSlots = 0
)
. (Join-Path $PSScriptRoot 'eval-common.ps1')
$taskRoot = Join-Path $EvalOutput 'full-eval'
$taskStarted = Get-Date
if (Test-Path -LiteralPath $taskRoot) { Remove-Item -LiteralPath $taskRoot -Recurse -Force }
New-Item -ItemType Directory -Force -Path $taskRoot | Out-Null
$taskSteps = New-Object System.Collections.Generic.List[object]
function Invoke-Step([string]$name, [scriptblock]$action) {
    Write-Host "== $name" -ForegroundColor Cyan
    $watch = [Diagnostics.Stopwatch]::StartNew()
    try { $detail = & $action; $taskSteps.Add([pscustomobject]@{ Name = $name; Passed = $true; Detail = "$detail"; Minutes = [math]::Round($watch.Elapsed.TotalMinutes, 1) }) }
    catch { Write-Host "FAIL $name : $_" -ForegroundColor Red; $taskSteps.Add([pscustomobject]@{ Name = $name; Passed = $false; Detail = "$_"; Minutes = [math]::Round($watch.Elapsed.TotalMinutes, 1) }) }
}
function Invoke-Script([string]$script, [string[]]$arguments) {
    $log = Join-Path $taskRoot ([IO.Path]::GetFileNameWithoutExtension($script) + "-$([guid]::NewGuid().ToString('N').Substring(0, 6)).log")
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot $script) @arguments *>&1 | Tee-Object -FilePath $log | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "$script failed; see $log" }
    Get-Content -LiteralPath $log -Raw
}

if (-not $SkipBuild) {
    # The pure checks run as verify.ps1's jobs beside the engine jobs instead of one after the other before them.
    Invoke-Step 'Build and portable package' {
        $output = Invoke-Script 'build.ps1' @('-Portable', '-SkipSafetyChecks')
        if ($output -notmatch 'Verification host: ') { throw 'The build did not report the verification host.' }
        'package and verification host built'
    }
}
Invoke-Step 'Uninstall script (fake installations in TEMP)' {
    $output = Invoke-Script 'uninstall-test.ps1' @()
    if ($output -notmatch '(\d+) uninstall checks passed') { throw 'The uninstall checks did not report.' }
    "$($Matches[1]) checks passed"
}
$App = Get-EvalApp $App
$Verification = Get-VerificationHost $App
$taskInstalled = Get-InstalledEngine

# The smoke test, the workspace verification, the worker faults, the imports, every setup and every evaluation, and after a build the
# pure checks: verify.ps1's jobs, each in its own folder. Its report gives each engine job as a step of this run, the pure checks as one.
$taskEngineOutput = Join-Path $taskRoot 'engine'
$taskEngineArguments = @('-Tier', 'engine', '-SkipBuild', '-App', $App, '-Output', $taskEngineOutput, '-GpuSlots', "$GpuSlots") + @($(if (-not $SkipBuild) { '-WithPure' })) +
    @($(if ($Full) { '-Full'; '-Backends'; (@($Backends | ForEach-Object { $_ -split ',' } | Where-Object { $_ }) -join ',') })) + @($(if ($TrialFinalPassModel) { '-TrialFinalPassModel'; $TrialFinalPassModel }))
$taskPreviousRecordings = $env:PRIVATE_FLOW_EVALUATION_RECORDINGS
Write-Host '== Engine checks and evaluations (scripts/verify.ps1 -Tier engine)' -ForegroundColor Cyan
try {
    $env:PRIVATE_FLOW_EVALUATION_RECORDINGS = $(if ($Recordings -and (Test-Path -LiteralPath $Recordings -PathType Container)) { (Resolve-Path -LiteralPath $Recordings).Path } else { $null })
    $null = Invoke-Script 'verify.ps1' $taskEngineArguments
} catch { Write-Host "FAIL engine checks: $_" -ForegroundColor Red }
finally { $env:PRIVATE_FLOW_EVALUATION_RECORDINGS = $taskPreviousRecordings }
$taskEngineReport = $(if (Test-Path -LiteralPath (Join-Path $taskEngineOutput 'report.json')) { Get-Content -LiteralPath (Join-Path $taskEngineOutput 'report.json') -Raw -Encoding UTF8 | ConvertFrom-Json })
if (-not $taskEngineReport) { $taskSteps.Add([pscustomobject]@{ Name = 'Engine checks and evaluations'; Passed = $false; Detail = 'verify.ps1 wrote no report'; Minutes = 0 }) }
$taskPureJobs = @($(if ($taskEngineReport) { $taskEngineReport.steps | Where-Object { $_.step -like 'pure/*' } }))
if ($taskPureJobs.Count) {
    $taskPureFailed = @($taskPureJobs | Where-Object result -ne 'pass')
    $taskPureChecks = ($taskPureJobs | Where-Object resultFile | ForEach-Object { (Get-Content -LiteralPath $_.resultFile -Raw -Encoding UTF8 | ConvertFrom-Json).checks } | Measure-Object -Sum).Sum
    $taskPureStarts = @($taskPureJobs | Where-Object started | ForEach-Object { [DateTimeOffset]$_.started })
    $taskPureEnd = @($taskPureJobs | Where-Object started | ForEach-Object { ([DateTimeOffset]$_.started).AddSeconds($_.durationSeconds) } | Sort-Object)[-1]
    $taskSteps.Add([pscustomobject]@{ Name = "Pure checks ($($taskPureJobs.Count) groups beside the engine jobs)"; Passed = $taskPureFailed.Count -eq 0
        Detail = $(if ($taskPureFailed.Count) { "failed: $(@($taskPureFailed | ForEach-Object { "$($_.step): $($_.detail)" }) -join '; ')" } else { "$taskPureChecks pure checks passed" })
        Minutes = $(if ($taskPureStarts.Count) { [math]::Round(($taskPureEnd - ($taskPureStarts | Sort-Object)[0]).TotalMinutes, 1) } else { 0 }) })
}
foreach ($taskJob in @($(if ($taskEngineReport) { $taskEngineReport.steps | Where-Object { $_.step -notlike 'pure/*' } }))) {
    $taskDetail = $(if ($taskJob.detail) { $taskJob.detail } elseif ($taskJob.step -eq 'engine/workspace-verification' -and $taskJob.resultFile) { "$(@((Get-Content -LiteralPath $taskJob.resultFile -Raw -Encoding UTF8 | ConvertFrom-Json).Checks).Count) checks passed" } else { '' })
    if ($taskJob.ranAgain) { $taskDetail = "ran again alone: $($taskJob.ranAgain)" }
    $taskSteps.Add([pscustomobject]@{ Name = $taskJob.step; Passed = $taskJob.result -eq 'pass'; Detail = $taskDetail; Minutes = [math]::Round($taskJob.durationSeconds / 60, 1); Resources = $taskJob.resources })
}

if ($DesktopChecks) {
    foreach ($taskMode in '--verify-overlay', '--verify-insert') {
        Invoke-Step "Desktop check $taskMode" {
            $output = Join-Path $taskRoot $taskMode.TrimStart('-')
            # The verification host runs these modes only with an isolated data folder; the insertion fixture it starts inherits it.
            $previous = $env:PRIVATE_FLOW_DATA_DIR
            try { $env:PRIVATE_FLOW_DATA_DIR = Join-Path $taskRoot 'desktop-data'; $process = Start-Process -FilePath $Verification -ArgumentList @($taskMode, "`"$output`"") -PassThru } finally { $env:PRIVATE_FLOW_DATA_DIR = $previous }
            if (-not $process.WaitForExit(120000)) { $process.Kill(); throw "$taskMode timed out." }
            $file = Get-ChildItem -LiteralPath $output -Filter '*result.txt' | Select-Object -First 1
            $text = Get-Content -LiteralPath $file.FullName -Raw
            if ($process.ExitCode -ne 0 -or $text -match 'FAIL') { throw $text.Trim() }
            ($text -split "`n" | Where-Object { $_ -match 'PASS' }).Count.ToString() + ' passed'
        }
    }
    Invoke-Step 'UI smoke test (UI Automation, isolated data)' { $null = Invoke-Script 'ui-smoke-test.ps1' @('-App', $Verification); 'passed' }
}

# Every report of the engine jobs by its name; the reports of a configuration split into jobs per scenario or language (processor
# setups) are joined into one.
function Read-EngineReports([string]$Kind) {
    $merged = [ordered]@{}
    foreach ($file in @(Get-ChildItem -LiteralPath (Join-Path $taskEngineOutput 'jobs') -Recurse -Filter '*.json' -ErrorAction SilentlyContinue |
        Where-Object { $_.Directory.Name -eq 'reports' -and $_.Directory.Parent.Name -eq "$Kind-eval" } | Sort-Object FullName)) {
        $report = Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
        if (-not $merged.Contains($file.Name)) { $merged[$file.Name] = $report; continue }
        foreach ($list in 'Scenarios', 'Cases', 'Groups', 'Functional', 'Recordings') {
            if ($report.PSObject.Properties[$list]) { $merged[$file.Name].$list = @($merged[$file.Name].$list) + @($report.$list) }
        }
    }
    $merged
}
$taskMeetingReports = Read-EngineReports 'meeting'
$taskDictationReports = Read-EngineReports 'dictation'

# Headline numbers per configuration: word recall and critical-item recall, strict, with formatting-only differences apart.
function New-Tally { [pscustomobject]@{ Words = 0; Matched = 0; Formatting = 0; Insertions = 0; Items = 0; Recalled = 0; ItemFormatting = 0 } }
function Add-Tally($tally, $words, [int]$items, [int]$recalled, [int]$itemFormatting) {
    $tally.Words += $words.ReferenceWords; $tally.Matched += $words.ReferenceWords - $words.Substitutions - $words.Deletions; $tally.Formatting += $words.FormattingOnly; $tally.Insertions += $words.Insertions
    $tally.Items += $items; $tally.Recalled += $recalled; $tally.ItemFormatting += $itemFormatting
}
# Lenient counts words and items that were heard but written differently ("1234" for "12:34") as recalled; Ins counts words the reference does not have.
function Format-Tally($tally) {
    if ($tally.Words -eq 0) { return '-' }
    '{0,6:0.0} % {1,10} {2,6:0.0} % {3,4} {4,5}   lenient {5,6:0.0} % {6,6:0.0} %' -f (100 * $tally.Matched / $tally.Words), "$($tally.Recalled)/$($tally.Items)", $(if ($tally.Items) { 100 * $tally.Recalled / $tally.Items } else { 100 }), $tally.ItemFormatting, $tally.Insertions,
        (100 * ($tally.Matched + $tally.Formatting) / $tally.Words), $(if ($tally.Items) { 100 * ($tally.Recalled + $tally.ItemFormatting) / $tally.Items } else { 100 })
}
$taskRows = New-Object System.Collections.Generic.List[object]
foreach ($taskName in @($taskMeetingReports.Keys | Where-Object { $_ -notlike '*-recordings*' })) {
    $report = $taskMeetingReports[$taskName]
    $sets = [ordered]@{ synthetic = (New-Tally); 'mixed-channel' = (New-Tally); real = (New-Tally) }
    $languages = @{}
    foreach ($scenario in $report.Scenarios) {
        $set = Get-MeetingSet $scenario
        # Each real recording counts once; the "-show" variant repeats the same speech.
        if ($scenario.Name -notlike 'real-*-show') { Add-Tally $sets[$set] $scenario.Words $scenario.CriticalItems $scenario.CriticalRecalled $scenario.CriticalFormattingOnly }
        if ($scenario.Name -like 'mixed-channel-*') { Add-Tally $sets['mixed-channel'] $scenario.Words $scenario.CriticalItems $scenario.CriticalRecalled $scenario.CriticalFormattingOnly }
        foreach ($group in @($scenario.Languages | Where-Object { $scenario.Name -notlike 'real-*-show' })) {
            $key = "$set $($group.Name)"; if (-not $languages[$key]) { $languages[$key] = New-Tally }
            Add-Tally $languages[$key] $group.Words $group.CriticalItems $group.CriticalRecalled $group.CriticalFormattingOnly
        }
    }
    $taskRows.Add([pscustomobject]@{ Kind = 'meeting'; Configuration = "$([IO.Path]::GetFileNameWithoutExtension($taskName)) ($(@($report.Scenarios).Count))"; Sets = $sets; Languages = $languages; Checks = $null })
}
foreach ($taskName in @($taskDictationReports.Keys)) {
    $report = $taskDictationReports[$taskName]
    $sets = [ordered]@{ synthetic = (New-Tally); 'synthetic Clean' = (New-Tally); real = (New-Tally) }
    $languages = @{}
    foreach ($group in $report.Groups | Where-Object { $_.Language }) {
        if ($group.Style -eq 'Exact') {
            Add-Tally $sets[$group.Source] $group.Words $group.CriticalItems $group.CriticalRecalled $group.CriticalFormattingOnly
            $key = "$($group.Source) $($group.Language)"; if (-not $languages[$key]) { $languages[$key] = New-Tally }
            Add-Tally $languages[$key] $group.Words $group.CriticalItems $group.CriticalRecalled $group.CriticalFormattingOnly
        }
        if ($group.Style -eq 'Clean' -and $group.Source -eq 'synthetic') { Add-Tally $sets['synthetic Clean'] $group.Words $group.CriticalItems $group.CriticalRecalled $group.CriticalFormattingOnly }
    }
    $endToEnd = @($report.Cases | ForEach-Object { $_.Checks })
    $taskRows.Add([pscustomobject]@{ Kind = 'dictation'; Configuration = "$([IO.Path]::GetFileNameWithoutExtension($taskName)) ($(@($report.Cases).Count))"; Sets = $sets; Languages = $languages
        Checks = "$(@($endToEnd | Where-Object Passed).Count)/$($endToEnd.Count)"; Functional = @($report.Functional) })
}

$taskSummary = New-Object System.Collections.Generic.List[string]
function Out-Summary([string]$text) { Write-Host $text; $taskSummary.Add($text) }
Out-Summary ''
Out-Summary "Private Flow full evaluation, $(Get-Date -Format 'yyyy-MM-dd HH:mm'), $(if ($Full) { 'full' } else { 'default' }) run, $([math]::Round(((Get-Date) - $taskStarted).TotalMinutes, 1)) min"
foreach ($taskStep in $taskSteps) { Out-Summary ('{0} {1,-58} {2,5} min  {3}' -f $(if ($taskStep.Passed) { 'PASS' } else { 'FAIL' }), $taskStep.Name, $taskStep.Minutes, $taskStep.Detail.Trim().Split("`n")[-1].Trim()) }
if ($taskEngineReport) {
    Out-Summary ''
    Out-Summary "Engine jobs: $($taskEngineReport.wallClockSeconds) s wall clock for $($taskEngineReport.jobSeconds) s of job time; resources per job (processor cores on average, memory and GPU memory at the peak, and how busy the whole GPU was on average while it ran, shared with the job beside it):"
    foreach ($taskStep in @($taskSteps | Where-Object { $_.PSObject.Properties['Resources'] -and $_.Resources -and -not $_.Resources.error })) {
        Out-Summary ('  {0,-66} {1,5:0.0} cores {2,7:0} MiB RAM {3,7:0} MiB GPU {4,4:0} %' -f $taskStep.Name, $taskStep.Resources.cpuCoresAverage, $taskStep.Resources.workingSetPeakMiB, $taskStep.Resources.gpuMemoryPeakMiB, $taskStep.Resources.wholeGpuUtilizationAverage)
    }
    $taskMachine = $taskEngineReport.machine
    if ($taskMachine -and $taskMachine.Gpu) {
        Out-Summary ('Machine during the engine jobs: processor {0:0} % on average; {1} busy {2:0} % on average, {3:0} MiB of {4:0} MiB at the peak, {5:0} W on average{6}' -f $taskMachine.CpuPercentAverage, $taskMachine.Gpu,
            $taskMachine.GpuUtilizationAverage, $taskMachine.GpuMemoryUsedPeakMiB, $taskMachine.GpuMemoryTotalMiB, $taskMachine.GpuPowerAverageWatts, $(if (@($taskMachine.ThrottleReasons).Count) { ', slowed by ' + (@($taskMachine.ThrottleReasons) -join ', ') }))
    }
}
$taskFunctional = @($taskRows | Where-Object Kind -eq 'dictation' | ForEach-Object { $_.Functional } | Where-Object { $_ })
Out-Summary "Functional checks inside the dictation runs: $(@($taskFunctional | Where-Object Passed).Count)/$($taskFunctional.Count) passed"
@($taskFunctional | Where-Object { -not $_.Passed } | Select-Object -ExpandProperty Description -Unique) | ForEach-Object { Out-Summary "  FAIL $_" }
Out-Summary ''
Out-Summary 'Headline: strict word recall and critical-item recall (formatting-only critical misses counted as misses, listed in Fmt); lenient counts them as recalled.'
Out-Summary ('{0,-10} {1,-50} {2,-16} {3,30}' -f 'Kind', 'Engine-voices-configuration', 'Set', 'Words      Critical  Crit%  Fmt   Ins   lenient words, critical')
foreach ($taskRow in $taskRows) {
    foreach ($taskSet in $taskRow.Sets.Keys) {
        if ($taskRow.Sets[$taskSet].Words -eq 0) { continue }
        Out-Summary ('{0,-10} {1,-50} {2,-16} {3}' -f $taskRow.Kind, $taskRow.Configuration, $taskSet, (Format-Tally $taskRow.Sets[$taskSet]))
    }
}
Out-Summary ''
Out-Summary 'Per language (dictation: Exact style, the recognized words):'
foreach ($taskRow in $taskRows) {
    foreach ($taskKey in $taskRow.Languages.Keys | Sort-Object) { Out-Summary ('{0,-10} {1,-50} {2,-16} {3}' -f $taskRow.Kind, $taskRow.Configuration, $taskKey, (Format-Tally $taskRow.Languages[$taskKey])) }
}
Out-Summary ''
foreach ($taskRow in $taskRows | Where-Object Kind -eq 'dictation') { Out-Summary "End-to-end feature checks $($taskRow.Configuration): $($taskRow.Checks) (depend on the recognized text; details in the dictation summary)" }
# The meeting goals of docs\VALIDATION.md for the installed engine and the recommended GPU setup.
function Read-Report([string]$name) { $taskMeetingReports[$name] }
$taskTargets = @(@('installed engine', $taskInstalled.Label), @('recommended GPU setup', 'cuda12-large-v3-turbo-q8_0+large-v3')) +
    @($(if ($TrialFinalPassModel) { @($taskMeetingReports.Keys | Where-Object { $_ -like "*+$TrialFinalPassModel-piper-auto.json" } | ForEach-Object { , @("trial final-pass model $TrialFinalPassModel", $_.Replace('-piper-auto.json', '')) }) }))
foreach ($taskTarget in $taskTargets) {
    $taskFinal = Read-Report "$($taskTarget[1])-piper-auto.json"
    if (-not $taskFinal) { continue }
    Out-Summary ''
    Out-Summary "Meeting goals, $($taskTarget[0]) $($taskTarget[1]), auto:"
    Get-MeetingGoalLines $taskFinal (Read-Report "$($taskTarget[1])-piper-auto-oracle.json") (Read-Report "$($taskTarget[1])-piper-auto-vocabulary.json") | ForEach-Object { Out-Summary $_ }
}
$taskRecordingReport = Read-Report 'cuda12-large-v3-turbo-q8_0+large-v3-recordings.json'
if ($taskRecordingReport) { Out-Summary ''; Get-RecordingLines $taskRecordingReport | ForEach-Object { Out-Summary $_ } }
$taskPassed = @($taskSteps | Where-Object { -not $_.Passed }).Count -eq 0 -and @($taskFunctional | Where-Object { -not $_.Passed }).Count -eq 0
Out-Summary "RESULT: $(if ($taskPassed) { 'PASS' } else { 'FAIL' }) ($(@($taskSteps | Where-Object Passed).Count)/$($taskSteps.Count) steps; accuracy targets are reported above, not part of pass/fail)"
$taskSummary | Set-Content -LiteralPath (Join-Path $taskRoot 'summary.txt') -Encoding UTF8
if (-not $taskPassed) { exit 1 }
