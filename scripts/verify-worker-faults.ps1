param([string]$Checkout = '', [string]$App = '')
# Resolved here, as Windows PowerShell 5.1 can leave $PSScriptRoot empty in parameter defaults.
if (-not $Checkout) { $Checkout = Split-Path $PSScriptRoot -Parent }
# Runs --verify-worker-faults of a checkout's verification host, built beside its package, with an isolated data folder under
# artifacts\worker-faults: a speech worker that ends, hangs, refuses for want of GPU memory or answers with an error on cue, and a working one after each. About two
# minutes, most of it the 60 s a hung worker is given while loading. Then the worker's priorities and the package's own worker, which must
# load the installed model without WPF; its start time and memory are printed.
$ErrorActionPreference = 'Stop'
. (Join-Path $Checkout 'scripts\eval-common.ps1')
$output = Join-Path $EvalOutput 'worker-faults'
$data = Join-Path $output 'data'; $report = Join-Path $output 'report.json'
if (Test-Path -LiteralPath $output) { Remove-Item -LiteralPath $output -Recurse -Force }
Write-EvalSettings $data (Get-InstalledEngine) 'auto' $true
# Given the package (as verify.ps1 passes it), the verification host built beside it.
$package = $(if ($App) { $App } else { Join-Path $Checkout 'artifacts\app\PrivateFlow.exe' })
$app = $(if ($App) { Get-VerificationHost $App } else { Join-Path $Checkout 'artifacts\verification\PrivateFlow.Verification.exe' })
$previous = $env:PRIVATE_FLOW_DATA_DIR
try { $env:PRIVATE_FLOW_DATA_DIR = $data; $process = Start-Process -FilePath $app -ArgumentList @('--verify-worker-faults', "`"$report`"", "`"$package`"") -WindowStyle Hidden -PassThru } finally { $env:PRIVATE_FLOW_DATA_DIR = $previous }
if (-not $process.WaitForExit(600000)) { $process.Kill(); throw 'The worker fault check timed out.' }
$result = Get-Content -LiteralPath $report -Raw -Encoding UTF8 | ConvertFrom-Json
foreach ($fault in $result.Faults | Where-Object fault -eq 'idle-unload') { Write-Host ('{0} idle-unload: warm after 299 s {1}, unloaded after 301 s {2}' -f $(if ($fault.passed) { 'PASS' } else { 'FAIL' }), $fault.warmAfter299Seconds, (-not $fault.warmAfter301Seconds)) }
foreach ($fault in $result.Faults | Where-Object fault -eq 'priority') { Write-Host ('{0} priority: final pass {1}, dictation {2}, final pass while a dictation waits {3}, that dictation {4}, final pass after {5} {6}' -f $(if ($fault.passed) { 'PASS' } else { 'FAIL' }), $fault.finalPass, $fault.dictation, $fault.finalPassWhileADictationWaits, $fault.dictationAfterItsWait, $fault.finalPassAfter, $fault.message) }
foreach ($fault in $result.Faults | Where-Object fault -eq 'app-worker') { Write-Host ('{0} app-worker: connected after {1} ms, model loaded after {2} ms, working set {3} MB, private {4} MB, {5} modules, interface modules "{6}", exit code {7} {8} {9} {10}' -f $(if ($fault.passed) { 'PASS' } else { 'FAIL' }), $fault.connectedMilliseconds, $fault.loadedMilliseconds, $fault.workingSetMegabytes, $fault.privateMegabytes, $fault.modules, (@($fault.interfaceModules) -join ', '), $fault.exitCode, $fault.readyError, $fault.answerError, $fault.message) }
foreach ($fault in $result.Faults | Where-Object fault -notin 'idle-unload', 'priority', 'app-worker') { Write-Host ('{0} {1}: {2} "{3}", next worker {4} ({5} s)' -f $(if ($fault.passed) { 'PASS' } else { 'FAIL' }), $fault.fault, $fault.error, $fault.message, $(if ($fault.recovered) { 'works' } else { 'failed' }), $fault.seconds) }
if (-not $result.Passed) { exit 1 }
