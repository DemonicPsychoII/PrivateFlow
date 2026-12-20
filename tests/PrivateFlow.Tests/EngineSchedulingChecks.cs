using static Harness;
using static PrivateFlow.Windows.PowerShellChild;

// What lets verify.ps1 run engine jobs side by side without changing what they measure, in Windows PowerShell 5.1 and PowerShell 7:
// a job whose final pass fell back, in a meeting or in a dictation job's file transcription, is found (Get-GpuFallback) and runs again
// alone, the setup that equals the installed engine has its label (Get-SetupLabel), and the engine cache of eval-common.ps1 links
// verified files into a setup root without writing to the installed data folder or into the cache through a link.
static class EngineSchedulingChecks
{
    public static void VerifyEngineScheduling()
    {
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "scripts", "verify.ps1"))) repository = repository.Parent;
        if (repository is null) throw new Exception("The checkout was not found.");
        var scripts = Path.Combine(repository.FullName, "scripts");
        if (!OperatingSystem.IsWindows()) { Check(true, "the engine scheduling helpers run in Windows PowerShell and PowerShell 7 only on Windows; not run here"); return; }
        var shells = new[] { Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe") }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Select(folder => Path.Combine(folder.Trim(), "pwsh.exe")).Where(File.Exists).Take(1))
            .Where(File.Exists).ToList();
        var root = Path.Combine(Path.GetTempPath(), "PrivateFlow-engine-scheduling-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var runner = Path.Combine(root, "scheduling.ps1");
            File.WriteAllText(runner, """
                param([string]$Scripts, [string]$Work)
                $ErrorActionPreference = 'Stop'
                if ($PSVersionTable.PSVersion.Major -ge 7) { $PSStyle.OutputRendering = 'PlainText' }
                $tokens = $null; $errors = $null
                $tree = [Management.Automation.Language.Parser]::ParseFile((Join-Path $Scripts 'verify.ps1'), [ref]$tokens, [ref]$errors)
                if ($errors) { throw 'verify.ps1 does not parse.' }
                foreach ($name in 'Get-GpuFallback', 'Get-SetupLabel', 'Get-LabelModels') {
                    $definition = $tree.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name }, $true)
                    if (-not $definition) { throw "verify.ps1 has no $name." }
                    . ([scriptblock]::Create($definition.Extent.Text))
                }
                function Write-Report([string]$Folder, $Scenarios) {
                    New-Item -ItemType Directory -Force -Path (Join-Path $Folder 'meeting-eval\reports') | Out-Null
                    ConvertTo-Json -InputObject @{ Passed = $true; Scenarios = @($Scenarios) } -Depth 4 | Set-Content -LiteralPath (Join-Path $Folder 'meeting-eval\reports\x-piper-auto.json') -Encoding UTF8
                }
                Write-Report (Join-Path $Work 'clean') @(@{ Name = 'a'; FinalPassModel = 'large-v3'; FinalPassFallback = ''; FinalPassBeams = 8 }, @{ Name = 'b'; FinalPassModel = 'large-v3'; FinalPassFallback = ''; FinalPassBeams = 0 })
                Write-Report (Join-Path $Work 'fallback') @(@{ Name = 'a'; FinalPassModel = 'large-v3'; FinalPassFallback = ''; FinalPassBeams = 8 }, @{ Name = 'b'; FinalPassModel = 'large-v3-turbo-q8_0'; FinalPassFallback = 'large-v3'; FinalPassBeams = 8 })
                Write-Report (Join-Path $Work 'beams') @(@{ Name = 'c'; FinalPassModel = 'large-v3'; FinalPassFallback = ''; FinalPassBeams = 5 })
                function Write-DictationReport([string]$Folder, $FileTranscription) {
                    New-Item -ItemType Directory -Force -Path (Join-Path $Folder 'dictation-eval\reports') | Out-Null
                    ConvertTo-Json -InputObject @{ Passed = $true; FileTranscription = $FileTranscription; Cases = @() } -Depth 4 | Set-Content -LiteralPath (Join-Path $Folder 'dictation-eval\reports\x-piper-auto.json') -Encoding UTF8
                }
                Write-DictationReport (Join-Path $Work 'file-clean') @{ FinalPassModel = 'large-v3'; FinalPassFallback = ''; FinalPassBeams = 8 }
                Write-DictationReport (Join-Path $Work 'file-fallback') @{ FinalPassModel = 'large-v3-turbo-q8_0'; FinalPassFallback = 'large-v3'; FinalPassBeams = 8 }
                Write-DictationReport (Join-Path $Work 'file-beams') @{ FinalPassModel = 'large-v3'; FinalPassFallback = ''; FinalPassBeams = 5 }
                Write-DictationReport (Join-Path $Work 'file-none') $null
                "clean: [$(Get-GpuFallback (Join-Path $Work 'clean'))]"
                "fallback: [$(Get-GpuFallback (Join-Path $Work 'fallback'))]"
                "beams: [$(Get-GpuFallback (Join-Path $Work 'beams'))]"
                "none: [$(Get-GpuFallback (Join-Path $Work 'no-such-job'))]"
                "file: [$(Get-GpuFallback (Join-Path $Work 'file-clean'))]|[$(Get-GpuFallback (Join-Path $Work 'file-fallback'))]|[$(Get-GpuFallback (Join-Path $Work 'file-beams'))]|[$(Get-GpuFallback (Join-Path $Work 'file-none'))]"
                "labels: $(Get-SetupLabel 'cuda12' 'auto')|$(Get-SetupLabel 'cpu' 'auto')|$(Get-SetupLabel 'cuda12' 'medium')"
                "models: $((Get-LabelModels 'cuda12-large-v3-turbo-q8_0+large-v3') -join ',')|$((Get-LabelModels 'cpu-base') -join ',')"

                # The engine cache, with stand-ins for the installed data folder and the cache: a GPU runtime in place for the pinned archive
                # (its marker as runtime-archives.ps1 writes it) and a processor runtime unpacked from another archive.
                . (Join-Path $Scripts 'eval-common.ps1')
                $owner = Join-Path $Work 'owner'; $env:LOCALAPPDATA = $owner
                function Write-Runtime([string]$Folder, [string]$Hash) {
                    New-Item -ItemType Directory -Force -Path (Join-Path $Folder 'Release') | Out-Null
                    Set-Content -LiteralPath (Join-Path $Folder 'Release\whisper-cli.exe') -Value 'engine' -NoNewline
                    Set-Content -LiteralPath (Join-Path $Folder '.archive-sha256') -Value @($Hash, '6 Release\whisper-cli.exe') -Encoding UTF8
                }
                Write-Runtime (Join-Path $owner 'PrivateFlow\runtime\cuda12') (Get-PinnedRuntimeHash 'cuda12')
                Write-Runtime (Join-Path $owner 'PrivateFlow\runtime\cpu') ('0' * 64)
                New-Item -ItemType Directory -Force -Path (Join-Path $owner 'PrivateFlow\models') | Out-Null
                Set-Content -LiteralPath (Join-Path $owner 'PrivateFlow\models\ggml-base.bin') -Value 'base' -NoNewline
                $EvalEngineCache = Join-Path $Work 'cache'; $EvalArtifacts = Join-Path $Work 'artifacts'
                $first = Join-Path $Work 'first'; $second = Join-Path $Work 'second'
                Initialize-EngineRoot $first 'cuda12' @('ggml-base.bin', 'ggml-medium.bin')
                Initialize-EngineRoot $second 'cuda12' @('ggml-base.bin')
                "linked: $(Get-Content -LiteralPath (Join-Path $first 'runtime\cuda12\Release\whisper-cli.exe') -Raw)|$(Test-RuntimeInPlace (Join-Path $first 'runtime\cuda12') @(Get-PinnedRuntimeHash 'cuda12'))|$(Get-Content -LiteralPath (Join-Path $second 'models\ggml-base.bin') -Raw)|$(Test-Path -LiteralPath (Join-Path $first 'models\ggml-medium.bin'))"
                "runtime link: $((Get-Item -LiteralPath (Join-Path $second 'runtime\cuda12\Release\whisper-cli.exe')).LinkType)"
                # A runtime that is not in place for the pinned archive would be unpacked over: it is neither cached nor linked. The one the
                # setup then unpacks into its root is kept, and the next setup links it.
                $third = Join-Path $Work 'third'; $fourth = Join-Path $Work 'fourth'
                Initialize-EngineRoot $third 'cpu' @()
                "stale: $(Test-Path -LiteralPath (Join-Path $third 'runtime\cpu'))|$(@(Get-ChildItem -LiteralPath (Join-Path $EvalEngineCache 'runtime') -Filter 'cpu*').Count)"
                Write-Runtime (Join-Path $third 'runtime\cpu') (Get-PinnedRuntimeHash 'cpu')
                Save-EngineRoot $third 'cpu'
                Initialize-EngineRoot $fourth 'cpu' @()
                "unpacked kept: $(Test-RuntimeInPlace (Join-Path $fourth 'runtime\cpu') @(Get-PinnedRuntimeHash 'cpu'))|$((Get-Item -LiteralPath (Join-Path $fourth 'runtime\cpu\Release\whisper-cli.exe')).LinkType)"
                "hard link: $((Get-Item -LiteralPath (Join-Path $first 'models\ggml-base.bin')).LinkType)"
                # A setup replaces a model as setup-engine.ps1 does: a new download moved over its name.
                Set-Content -LiteralPath (Join-Path $first 'models\ggml-base.bin.partial') -Value 'downloaded again' -NoNewline
                Move-Item -LiteralPath (Join-Path $first 'models\ggml-base.bin.partial') -Destination (Join-Path $first 'models\ggml-base.bin') -Force
                Set-Content -LiteralPath (Join-Path $first 'models\ggml-medium.bin') -Value 'medium' -NoNewline
                Save-EngineRoot $first 'cuda12'
                "kept: $(Get-Content -LiteralPath (Join-Path $owner 'PrivateFlow\models\ggml-base.bin') -Raw)|$(Get-Content -LiteralPath (Join-Path $EvalEngineCache 'models\ggml-base.bin') -Raw)|$(Get-Content -LiteralPath (Join-Path $second 'models\ggml-base.bin') -Raw)|$(Get-Content -LiteralPath (Join-Path $EvalEngineCache 'models\ggml-medium.bin') -Raw)"
                "owner files: $(@(Get-ChildItem -LiteralPath (Join-Path $owner 'PrivateFlow') -Recurse -File).Count)"
                """);
            foreach (var shell in shells)
            {
                var shellName = Path.GetFileNameWithoutExtension(shell);
                var work = Directory.CreateDirectory(Path.Combine(root, shellName)).FullName;
                var start = new System.Diagnostics.ProcessStartInfo(shell) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }.WithoutInheritedModulePath();
                foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", runner, "-Scripts", scripts, "-Work", work }) start.ArgumentList.Add(argument);
                using var process = System.Diagnostics.Process.Start(start)!;
                var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(120000)) { process.Kill(true); throw new Exception($"{shellName}: the engine scheduling helpers did not finish in time."); }
                var lines = output.Result.Split('\n').Select(line => line.Trim()).ToList();
                string Line(string prefix) => lines.LastOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal)) is { } found ? found[prefix.Length..] : "(not printed)";
                var failure = process.ExitCode == 0 ? "" : $" (exit code {process.ExitCode}: {errors.Result.Trim()})";
                Same(Line("clean: "), "[]", $"{shellName}: a meeting job whose final passes kept the meeting model with 8 beams, or an oracle with none, did not fall back{failure}");
                Same(Line("fallback: "), "[fell back from large-v3 to large-v3-turbo-q8_0 in b]", $"{shellName}: a final pass that fell back to another model is found with its scenario");
                Same(Line("beams: "), "[decoded with 5 beams in c]", $"{shellName}: a final pass that decoded with fewer beams is found with its scenario");
                Same(Line("none: "), "[]", $"{shellName}: a job without meeting reports did not fall back");
                Same(Line("file: "), "[]|[fell back from large-v3 to large-v3-turbo-q8_0 in the file transcription]|[decoded with 5 beams in the file transcription]|[]",
                    $"{shellName}: a dictation job's file transcription that fell back to another model or to fewer beams is found, one that kept large-v3 with 8 beams or ran none is not");
                Same(Line("labels: "), "cuda12-large-v3-turbo-q8_0+large-v3|cpu-base|cuda12-medium",
                    $"{shellName}: Automatic is labelled with the models setup-engine.ps1 chooses for it, as the installed engine is, so the two are measured once");
                Same(Line("models: "), "large-v3-turbo-q8_0,large-v3|base", $"{shellName}: a label names the dictation model and the final pass's model");
                Same(Line("linked: "), "engine|True|base|False",
                    $"{shellName}: a setup root gets the installed engine build in place with its marker and the models the installed data folder has, and none it lacks");
                Same(Line("runtime link: "), "HardLink", $"{shellName}: the engine build reaches a setup root as hard links");
                Same(Line("stale: "), "False|0", $"{shellName}: an engine build unpacked from another archive than the pinned one is neither cached nor linked, so setup-engine.ps1 never unpacks over a linked file");
                Same(Line("unpacked kept: "), "True|HardLink", $"{shellName}: the engine build a setup unpacked is kept in the cache and linked into the next setup root");
                Same(Line("hard link: "), "HardLink", $"{shellName}: a model reaches a setup root as a hard link, not a copy");
                Same(Line("kept: "), "base|base|base|medium",
                    $"{shellName}: a model downloaded again into one setup root changes neither the installed data folder, the cache nor another root, and a new model is kept in the cache");
                Same(Line("owner files: "), "5", $"{shellName}: the engine cache writes nothing into the installed data folder");
            }
            Check(shells.Count >= 1, $"the engine scheduling helpers ran in {string.Join(" and ", shells.Select(Path.GetFileNameWithoutExtension))}");
        }
        finally
        {
            for (var attempt = 0; attempt < 10 && Directory.Exists(root); attempt++) { try { Directory.Delete(root, true); } catch (IOException) { Thread.Sleep(200); } }
        }
    }
}
