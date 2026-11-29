using PrivateFlow.Core;
using static Harness;
using static PrivateFlow.Windows.PowerShellChild;

static class ScriptChecks
{
    public static void VerifyEvaluationEncoding()
    {
        if (!OperatingSystem.IsWindows()) { Check(true, "Windows PowerShell evaluation encoding checks run on Windows"); return; }
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "scripts", "eval-common.ps1"))) repository = repository.Parent;
        if (repository is null) throw new Exception("The checkout was not found.");
        var runner = Path.Combine(Path.GetTempPath(), "PrivateFlow-evaluation-encoding-" + Guid.NewGuid().ToString("N") + ".ps1");
        try
        {
            File.WriteAllText(runner, """
                param([string]$Scripts)
                $ErrorActionPreference = 'Stop'
                $tokens = $null; $errors = $null
                $common = [Management.Automation.Language.Parser]::ParseFile((Join-Path $Scripts 'eval-common.ps1'), [ref]$tokens, [ref]$errors)
                if ($errors) { throw 'Evaluation script syntax errors.' }
                $definition = $common.Find({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Get-MarkedReference'}, $true)
                . ([scriptblock]::Create($definition.Extent.Text))
                $ningun = 'ning' + [char]0xfa + 'n'; $jamas = 'jam' + [char]0xe1 + 's'
                $marked = Get-MarkedReference "No hay $ningun error; $jamas." 'es'
                if (-not $marked.Contains("[$ningun]") -or -not $marked.Contains("[$jamas]")) { throw 'Accented Spanish negations were not marked.' }
                $joaquin = 'Joaqu' + [char]0xed + 'n'
                foreach ($script in 'meeting-eval.ps1','full-eval.ps1') {
                    $tree = [Management.Automation.Language.Parser]::ParseFile((Join-Path $Scripts $script), [ref]$tokens, [ref]$errors)
                    if ($errors) { throw "Syntax errors in $script" }
                    $literals = @($tree.FindAll({param($node) $node -is [Management.Automation.Language.StringConstantExpressionAst]}, $true) | ForEach-Object Value)
                    if (-not ($literals | Where-Object { $_.Contains($joaquin) })) { throw "Accented literal corrupted in $script" }
                }
                Write-Host 'PASS Spanish negations and meeting/correction literals decode correctly'
                """);
            foreach (var shell in new[] { Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"), "pwsh.exe" })
            {
                var start = new System.Diagnostics.ProcessStartInfo(shell) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }.WithoutInheritedModulePath();
                foreach (var argument in new[] { "-NoProfile", "-File", runner, "-Scripts", Path.Combine(repository.FullName, "scripts") }) start.ArgumentList.Add(argument);
                using var process = System.Diagnostics.Process.Start(start)!;
                var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(30000)) { process.Kill(true); throw new Exception("Evaluation encoding check timed out."); }
                Check(process.ExitCode == 0 && output.Result.Contains("PASS Spanish negations"), $"{Path.GetFileName(shell)} decodes accented Spanish negations and both evaluation scripts' accented literals ({errors.Result.Trim()})");
            }
        }
        finally { File.Delete(runner); }
    }

    public static void VerifyMeetingScenarioJobs()
    {
        // The engine tier of verify.ps1 makes one meeting job per name Get-MeetingScenarioNames reads from meeting-eval.ps1. Those names must be
        // the scenarios meeting-eval.ps1 itself writes for the evaluation host, which it does here with eval-common.ps1's downloads, the engine
        // and the synthesis replaced and no configuration to evaluate: nothing is downloaded, synthesized or transcribed.
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "scripts", "meeting-eval.ps1"))) repository = repository.Parent;
        if (repository is null) throw new Exception("The checkout was not found.");
        var scripts = Path.Combine(repository.FullName, "scripts");
        Check(File.ReadAllText(Path.Combine(scripts, "verify.ps1")).Contains("$meetingScenarios = @(Get-MeetingScenarioNames (Join-Path $PSScriptRoot 'meeting-eval.ps1'))"),
            "the engine tier of verify.ps1 takes its meeting scenarios from Get-MeetingScenarioNames");
        if (!OperatingSystem.IsWindows()) { Check(true, "the meeting scenarios are compared in Windows PowerShell and PowerShell 7 only on Windows; not run here"); return; }
        var shells = new[] { Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe") }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Select(folder => Path.Combine(folder.Trim(), "pwsh.exe")).Where(File.Exists).Take(1))
            .Where(File.Exists).ToList();
        var root = Path.Combine(Path.GetTempPath(), "PrivateFlow-meeting-scenarios-" + Guid.NewGuid().ToString("N"));
        try
        {
            var stage = Directory.CreateDirectory(Path.Combine(root, "scripts")).FullName;
            File.Copy(Path.Combine(scripts, "meeting-eval.ps1"), Path.Combine(stage, "meeting-eval.ps1"));
            File.WriteAllText(Path.Combine(stage, "eval-common.ps1"), $$"""
                . '{{Path.Combine(scripts, "eval-common.ps1").Replace("'", "''")}}'
                function Get-Piper { 'piper.exe' }
                function Get-RealSpeech([int]$Count) {
                    foreach ($language in $EvalFleurs.Keys) { foreach ($index in 1..$Count) {
                        [pscustomobject]@{ Language = $language; Clip = "fleurs-$language-$index.wav"; Text = 'A stand-in sentence.'; Gender = 'female'; Name = "fleurs-$language-$index" } } }
                }
                function Invoke-Synthesis { }
                function Get-VerificationHost([string]$App) { $App }
                """);
            var runner = Path.Combine(root, "scenarios.ps1");
            File.WriteAllText(runner, """
                param([string]$Scripts, [string]$Stage, [string]$Output)
                $ErrorActionPreference = 'Stop'
                if ($PSVersionTable.PSVersion.Major -ge 7) { $PSStyle.OutputRendering = 'PlainText' }
                $tokens = $null; $errors = $null
                $tree = [Management.Automation.Language.Parser]::ParseFile((Join-Path $Scripts 'verify.ps1'), [ref]$tokens, [ref]$errors)
                if ($errors) { throw 'verify.ps1 does not parse.' }
                $definition = $tree.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Get-MeetingScenarioNames' }, $true)
                if (-not $definition) { throw 'verify.ps1 has no Get-MeetingScenarioNames.' }
                . ([scriptblock]::Create($definition.Extent.Text))
                $listed = @(Get-MeetingScenarioNames (Join-Path $Scripts 'meeting-eval.ps1'))
                $env:PRIVATE_FLOW_EVAL_OUTPUT = $Output
                $env:PRIVATE_FLOW_EVALUATION_RECORDINGS = $null
                $null = & (Join-Path $Stage 'meeting-eval.ps1') -Configuration @() -Scenario '*' -RealSpeech 12 -Recordings '' -EnginePath 'stand-in' -ModelPath 'stand-in' -VadModelPath 'stand-in' -EngineLabel 'stand-in'
                $declared = @(Get-ChildItem -LiteralPath (Join-Path $Output 'meeting-eval\scenarios') -Directory | ForEach-Object Name)
                "listed: $($listed -join ',')"
                "declared: $($declared -join ',')"
                """);
            foreach (var shell in shells)
            {
                var shellName = Path.GetFileNameWithoutExtension(shell);
                var start = new System.Diagnostics.ProcessStartInfo(shell) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }.WithoutInheritedModulePath();
                foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", runner, "-Scripts", scripts, "-Stage", stage, "-Output", Path.Combine(root, "output-" + shellName) })
                    start.ArgumentList.Add(argument);
                using var process = System.Diagnostics.Process.Start(start)!;
                var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(120000)) { process.Kill(true); throw new Exception($"{shellName}: the meeting scenario comparison did not finish in time."); }
                var lines = output.Result.Split('\n').Select(line => line.Trim()).ToList();
                List<string> Names(string prefix) => [.. (lines.LastOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal)) ?? prefix)[prefix.Length..].Split(',', StringSplitOptions.RemoveEmptyEntries)];
                var listed = Names("listed: "); var declared = Names("declared: ");
                var missing = declared.Except(listed).ToList(); var undeclared = listed.Except(declared).ToList();
                Check(process.ExitCode == 0 && declared.Count > 0 && missing.Count == 0 && undeclared.Count == 0 && listed.Distinct().Count() == listed.Count,
                    $"{shellName}: verify.ps1 makes meeting jobs for exactly the {declared.Count} scenarios meeting-eval.ps1 writes, each once ({listed.Count} listed; missing: {string.Join(", ", missing.DefaultIfEmpty("none"))}; not declared: {string.Join(", ", undeclared.DefaultIfEmpty("none"))}{(process.ExitCode == 0 ? "" : "; " + errors.Result.Trim())})");
            }
            Check(shells.Count >= 1, $"the meeting scenarios were compared in {string.Join(" and ", shells.Select(Path.GetFileNameWithoutExtension))}");
        }
        finally
        {
            for (var attempt = 0; attempt < 10 && Directory.Exists(root); attempt++) { try { Directory.Delete(root, true); } catch (IOException) { Thread.Sleep(200); } }
        }
    }

    public static void VerifySettingsFileScript()
    {
        // The settings step setup-engine.ps1, setup-rewrite.ps1 and install.ps1 share when no Private Flow started them (scripts/settings-file.ps1),
        // against the app's own lock files, in Windows PowerShell and, where installed, PowerShell 7. No download runs: the downloads the hand-run
        // scripts would start are replaced by functions that fail the test.
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository is not null && !Directory.Exists(Path.Combine(repository.FullName, "src", "PrivateFlow.Windows"))) repository = repository.Parent;
        if (repository is null) throw new Exception("The checkout with src and scripts was not found above " + AppContext.BaseDirectory);
        string ScriptPath(string name) => Path.Combine(repository.FullName, "scripts", name);
        string Script(string name) => File.ReadAllText(ScriptPath(name));
        var install = Script("install.ps1");
        Check(new[] { "setup-engine.ps1", "setup-rewrite.ps1", "install.ps1" }.All(helper => Script(helper) is var text && text.Contains("settings-file.ps1") && text.Contains("Save-InstalledSettings ") && !text.Contains("ConvertTo-Json -Depth 20"))
            && install.Contains(@"Join-Path $Source 'scripts\settings-file.ps1'") && install.IndexOf("-ResultFile $taskResult", StringComparison.Ordinal) < install.IndexOf("Get-Process PrivateFlow", StringComparison.Ordinal)
            && install.IndexOf("Get-Process PrivateFlow", StringComparison.Ordinal) < install.IndexOf("Save-InstalledSettings $taskDataRoot", StringComparison.Ordinal)
            && install.IndexOf("Save-InstalledSettings $taskDataRoot", StringComparison.Ordinal) < install.IndexOf("if (-not $NoLaunch)", StringComparison.Ordinal)
            && Script("build.ps1").Contains("scripts/settings-file.ps1") && Script("build.sh").Contains("'settings-file.ps1'"),
            "the three helpers write settings only through the shared step; install.ps1 downloads into a result file before it stops the app, stores the paths after stopping it and before starting the new one, and loads the step from the package it installs; both package builds ship it");
        var settingNames = PrivateFlow.Windows.PreferenceSections.Table.Select(setting => setting.Name).ToHashSet();
        var scriptInstalled = new[] { ("setup-engine.ps1", @"(?:\$taskInstalled\.|[{;]\s*|^\s+)(\w+) = "), ("setup-rewrite.ps1", @"'(\w+)'"), ("install.ps1", @"\$taskInstalled = \[ordered\]@\{ (\w+) = ") }
            .SelectMany(each => System.Text.RegularExpressions.Regex.Matches(Script(each.Item1), each.Item2, System.Text.RegularExpressions.RegexOptions.Multiline).Select(match => match.Groups[1].Value))
            .Where(settingNames.Contains).ToHashSet();
        Check(scriptInstalled.SetEquals(PrivateFlow.Windows.PreferenceSections.Installed),
            $"the settings setup-engine.ps1, setup-rewrite.ps1 and install.ps1 install are exactly those the table of stored settings marks as installed, the only ones a setup result may name ({string.Join(", ", scriptInstalled.Order())})");
        if (!OperatingSystem.IsWindows()) { Check(true, "the shared settings step runs in Windows PowerShell and PowerShell 7 only on Windows; not run here"); return; }
        var shells = new[] { Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe") }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Select(folder => Path.Combine(folder.Trim(), "pwsh.exe")).Where(File.Exists).Take(1))
            .Where(File.Exists).ToList();
        var oldRoot = Environment.GetEnvironmentVariable("PRIVATE_FLOW_DATA_DIR");
        foreach (var shell in shells)
        {
            var shellName = Path.GetFileNameWithoutExtension(shell);
            var root = Path.Combine(Path.GetTempPath(), "PrivateFlow-settings-script-" + Guid.NewGuid().ToString("N"));
            var alias = root + "-alias";
            Directory.CreateDirectory(root);
            Environment.SetEnvironmentVariable("PRIVATE_FLOW_DATA_DIR", root);
            try
            {
                // Modes: save, the helpers' last step with stand-in paths (-Pause holds it after its read, at its ConvertTo-Json, until released);
                // hold, a stand-in Private Flow holding instance.lock, or settings.lock with -Lock settings; engine and rewrite, the hand-run
                // setup-engine.ps1 and setup-rewrite.ps1, whose downloads fail the test if reached.
                var runner = Path.Combine(root, "runner.ps1");
                File.WriteAllText(runner, """
                    param([string]$Scripts, [string]$DataRoot, [string]$Mode, [string]$Backend = 'cpu', [string]$Pause, [string]$Lock = 'instance')
                    $ErrorActionPreference = 'Stop'
                    function Invoke-WebRequest { throw 'A download was attempted.' }
                    function curl.exe { throw 'A download was attempted.' }
                    switch ($Mode) {
                        'save' {
                            . (Join-Path $Scripts 'settings-file.ps1')
                            if ($Pause) { function ConvertTo-Json { Set-Content -LiteralPath "$Pause.paused" -Value 'x'; while (-not (Test-Path -LiteralPath "$Pause.resume")) { Start-Sleep -Milliseconds 20 }; $input | Microsoft.PowerShell.Utility\ConvertTo-Json @args } }
                            Save-InstalledSettings $DataRoot ([ordered]@{ EnginePath = (Join-Path $DataRoot "runtime\$Backend\whisper-cli.exe"); ModelPath = (Join-Path $DataRoot 'models\ggml-base.bin') })
                        }
                        'hold' { $held = [IO.File]::Open((Join-Path $DataRoot "$Lock.lock"), 'OpenOrCreate', 'ReadWrite', 'None'); Set-Content -LiteralPath "$Pause.paused" -Value 'x'; Start-Sleep -Seconds 120 }
                        'engine' { & (Join-Path $Scripts 'setup-engine.ps1') -Backend cpu -Model base -DataRoot $DataRoot }
                        'rewrite' { & (Join-Path $Scripts 'setup-rewrite.ps1') -DataRoot $DataRoot }
                    }
                    """);
                System.Diagnostics.Process Run(string mode, string backend = "cpu", string pause = "", string dataRoot = "", string lockName = "instance")
                {
                    var start = new System.Diagnostics.ProcessStartInfo(shell) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }.WithoutInheritedModulePath();
                    foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", runner, "-Scripts", Path.Combine(repository.FullName, "scripts"), "-DataRoot", dataRoot.Length > 0 ? dataRoot : root,
                        "-Mode", mode, "-Backend", backend, "-Lock", lockName }.Concat(pause.Length > 0 ? ["-Pause", pause] : Array.Empty<string>())) start.ArgumentList.Add(argument);
                    return System.Diagnostics.Process.Start(start)!;
                }
                (bool Done, int Exit, string Errors) Finish(System.Diagnostics.Process process)
                {
                    var errors = process.StandardError.ReadToEndAsync(); var output = process.StandardOutput.ReadToEndAsync();
                    var done = process.WaitForExit(60000);
                    // PowerShell 7 colours its error view and wraps it behind "     | ".
                    var text = System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(errors.Result + output.Result, @"\x1b\[[0-9;]*m", ""), @"\s*\r?\n\s*\|?\s*", " ");
                    return (done, done ? process.ExitCode : -1, text);
                }
                bool WaitFor(string marker) { for (var wait = 0; wait < 500 && !File.Exists(marker); wait++) Thread.Sleep(20); return File.Exists(marker); }
                string Engine(string backend) => Path.Combine(root, "runtime", backend, "whisper-cli.exe");
                var settingsFile = Path.Combine(root, "settings.json");
                PrivateFlow.Windows.Settings Saved(bool autoInsert, int days, MeetingNotesStyle notes)
                {
                    var app = PrivateFlow.Windows.Settings.Load();
                    var next = app.Snapshot(); next.AutoInsert = autoInsert; next.MeetingRetentionDays = days; next.MeetingNotesStyle = notes; app.SaveAs(next); return app;
                }
                bool Holds(PrivateFlow.Windows.Settings settings, bool autoInsert, int days, MeetingNotesStyle notes, string backend) =>
                    settings.AutoInsert == autoInsert && settings.MeetingRetentionDays == days && settings.MeetingNotesStyle == notes && settings.EnginePath == Engine(backend);
                // No Private Flow on this folder: the step writes its paths into settings.json inside the lock and keeps the saved preferences.
                Saved(false, 71, MeetingNotesStyle.LocalModel);
                var alone = Finish(Run("save", "cpu"));
                Check(alone.Exit == 0 && Holds(PrivateFlow.Windows.Settings.Load(), false, 71, MeetingNotesStyle.LocalModel, "cpu"),
                    $"[{shellName}] without a running Private Flow the settings step writes its paths into settings.json and keeps the saved preferences ({alone.Errors.Trim()})");
                // Private Flow running on the folder: the step and the hand-run setup scripts change nothing; the scripts stop before any download.
                using (var running = PrivateFlow.Windows.Settings.ClaimRunningInstance())
                {
                    var app = Saved(true, 72, MeetingNotesStyle.Api);
                    var before = File.ReadAllText(settingsFile);
                    var refusedStep = Finish(Run("save", "cuda12-a"));
                    var refusedEngine = Finish(Run("engine")); var refusedRewrite = Finish(Run("rewrite"));
                    var unchanged = File.ReadAllText(settingsFile) == before && !Directory.Exists(Path.Combine(root, "downloads")) && !Directory.Exists(Path.Combine(root, "models"));
                    var later = app.Snapshot(); later.MeetingRetentionDays = 73; app.SaveAs(later);
                    Check(new[] { refusedStep, refusedEngine, refusedRewrite }.All(run => run.Exit != 0 && run.Errors.Contains("Private Flow is running on this data folder") && !run.Errors.Contains("download was attempted"))
                        && refusedEngine.Errors.Contains("Nothing was downloaded or changed") && unchanged && Holds(PrivateFlow.Windows.Settings.Load(), true, 73, MeetingNotesStyle.Api, "cpu"),
                        $"[{shellName}] while Private Flow runs on the folder, the settings step and the hand-run setup-engine.ps1 and setup-rewrite.ps1 are refused before any download and change nothing; the app's own saves go on ({refusedEngine.Errors.Trim()})");
                }
                var notRunning = Finish(Run("engine"));
                Check(notRunning.Errors.Contains("download was attempted"), $"[{shellName}] with no Private Flow running, the hand-run setup-engine.ps1 is not refused and goes on to its download (stopped here by the test)");
                // The step waits while the app holds the settings lock, and finishes once it is released.
                System.Diagnostics.Process waiting; bool waited;
                using (PrivateFlow.Windows.Settings.Lock()) { waiting = Run("save", "cuda12-b"); waited = !waiting.WaitForExit(1500); }
                var afterWait = Finish(waiting);
                Check(waited && afterWait.Exit == 0 && PrivateFlow.Windows.Settings.Load().EnginePath == Engine("cuda12-b"), $"[{shellName}] the settings step waits while the app holds the settings lock, and finishes once it is released");
                // An instance started while the step holds the lock, after it found none: the instance claims instance.lock, its first load waits
                // for the lock, and it then loads what the step wrote together with the saved preferences.
                var pause = Path.Combine(root, "pause");
                var paused = Run("save", "cuda12-c", pause);
                var heldAtRead = WaitFor(pause + ".paused");
                PrivateFlow.Windows.Settings? loaded = null;
                using (var started = PrivateFlow.Windows.Settings.ClaimRunningInstance())
                {
                    var loading = Task.Run(() => loaded = PrivateFlow.Windows.Settings.Load());
                    var loadWaited = !loading.Wait(700);
                    File.WriteAllText(pause + ".resume", "x");
                    var stepDone = Finish(paused).Exit == 0;
                    loading.Wait(30000);
                    Check(heldAtRead && loadWaited && stepDone && loaded is not null && Holds(loaded, true, 73, MeetingNotesStyle.Api, "cuda12-c"),
                        $"[{shellName}] a Private Flow started while the step holds the lock waits for it and then loads the step's paths with the saved preferences");
                }
                File.Delete(pause + ".paused"); File.Delete(pause + ".resume");
                // A killed script or app releases its lock: a stand-in holding settings.lock, then one holding instance.lock, each killed.
                var lockHolder = Run("hold", pause: pause, lockName: "settings");
                var lockHeld = WaitFor(pause + ".paused");
                var attemptsBefore = PrivateFlow.Windows.Settings.LockAttempts; PrivateFlow.Windows.Settings.LockAttempts = 3;
                bool lockedWhileHeld;
                try { try { PrivateFlow.Windows.Settings.Load(); lockedWhileHeld = false; } catch (PrivateFlow.Windows.SettingsUnavailableException) { lockedWhileHeld = true; } }
                finally { PrivateFlow.Windows.Settings.LockAttempts = attemptsBefore; }
                lockHolder.Kill(); lockHolder.WaitForExit();
                var loadsAfterKill = PrivateFlow.Windows.Settings.Load().EnginePath == Engine("cuda12-c");
                File.Delete(pause + ".paused");
                var instanceHolder = Run("hold", pause: pause, lockName: "instance");
                var instanceHeld = WaitFor(pause + ".paused");
                var refusedWhileHeld = Finish(Run("save", "cuda12-d")).Exit != 0;
                instanceHolder.Kill(); instanceHolder.WaitForExit();
                var storedAfterKill = Finish(Run("save", "cuda12-d")).Exit == 0 && PrivateFlow.Windows.Settings.Load().EnginePath == Engine("cuda12-d");
                File.Delete(pause + ".paused");
                Check(lockHeld && lockedWhileHeld && loadsAfterKill && instanceHeld && refusedWhileHeld && storedAfterKill,
                    $"[{shellName}] a killed holder of settings.lock or instance.lock releases it: the app loads again, the step stores again");
                // Another spelling of the folder and a junction to it meet the same lock files.
                using var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "mklink", "/J", alias, root }, CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
                link.StandardOutput.ReadToEnd(); link.WaitForExit();
                using (PrivateFlow.Windows.Settings.ClaimRunningInstance())
                {
                    var throughJunction = Finish(Run("save", "cuda12-e", dataRoot: alias));
                    var otherSpelling = Finish(Run("save", "cuda12-e", dataRoot: root.ToUpperInvariant() + "\\.\\"));
                    Check(Directory.Exists(alias) && throughJunction.Exit != 0 && otherSpelling.Exit != 0 && throughJunction.Errors.Contains("Private Flow is running on this data folder")
                        && PrivateFlow.Windows.Settings.Load().EnginePath == Engine("cuda12-d"),
                        $"[{shellName}] through a junction to the data folder and through another spelling of its path, the step meets the running Private Flow's lock and changes nothing");
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("PRIVATE_FLOW_DATA_DIR", oldRoot);
                if (Directory.Exists(alias)) Directory.Delete(alias);
                for (var attempt = 0; attempt < 10 && Directory.Exists(root); attempt++) { try { Directory.Delete(root, true); } catch (IOException) { Thread.Sleep(200); } }
            }
        }
        Check(shells.Count >= 1, $"the settings step ran in {string.Join(" and ", shells.Select(Path.GetFileNameWithoutExtension))}");
    }

    public static void VerifyRuntimeArchives()
    {
        // The runtime archives of setup-engine.ps1 and setup-rewrite.ps1 (scripts/runtime-archives.ps1), in Windows PowerShell and, where
        // installed, PowerShell 7: copies of the scripts beside a stand-in models.json that pins stand-in archives and models by their hashes.
        // Downloads are replaced by logged copies of the stand-ins, so nothing is downloaded; nothing outside a temporary folder is touched.
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "scripts", "runtime-archives.ps1"))) repository = repository.Parent;
        if (repository is null) throw new Exception("The checkout was not found above " + AppContext.BaseDirectory);
        string ScriptPath(string name) => Path.Combine(repository.FullName, "scripts", name);
        string Script(string name) => File.ReadAllText(ScriptPath(name));
        var install = Script("install.ps1");
        int At(string text) => install.IndexOf(text, StringComparison.Ordinal);
        Check(new[] { "setup-engine.ps1", "setup-rewrite.ps1" }.All(name => Script(name) is var text && text.Contains("'runtime-archives.ps1'") && text.Contains("Test-RuntimeInPlace ")
                && text.Contains("Install-RuntimeArchives ") && text.Contains("Remove-RuntimeArchives $DataRoot $taskCatalogue.Runtimes") && !text.Contains("Expand-Archive"))
            && At(@". (Join-Path $Source 'scripts\runtime-archives.ps1')") > At("[IO.Directory]::Move($taskStage, $Destination)") && At("Remove-RuntimeArchives $taskDataRoot") > At("[IO.Directory]::Move($taskStage, $Destination)")
            && At("Remove-RuntimeArchives $taskDataRoot") < At("if (-not $NoLaunch)")
            && Script("build.ps1").Contains("scripts/runtime-archives.ps1") && Script("build.sh").Contains("'runtime-archives.ps1'")
            && File.ReadAllText(Path.Combine(repository.FullName, "src", "PrivateFlow.Verification", "PrivateFlow.Verification.csproj")).Contains("../../scripts/runtime-archives.ps1"),
            "both setup scripts unpack, check and delete their archives only through runtime-archives.ps1 and remove archives left by earlier versions; install.ps1 removes them from the package it installs once the previous app is replaced, before it starts the new one; both package builds and the verification host ship the script");
        if (!OperatingSystem.IsWindows()) { Check(true, "the setup scripts run with stand-in archives only on Windows; not run here"); return; }
        var shells = new[] { Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe") }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Select(folder => Path.Combine(folder.Trim(), "pwsh.exe")).Where(File.Exists).Take(1))
            .Where(File.Exists).ToList();
        foreach (var shell in shells)
        {
            var shellName = Path.GetFileNameWithoutExtension(shell);
            var root = Path.Combine(Path.GetTempPath(), "PrivateFlow-runtime-archives-" + Guid.NewGuid().ToString("N"));
            var junction = Path.Combine(root, "linked", "downloads");
            try
            {
                var scripts = Path.Combine(root, "scripts"); var sources = Path.Combine(root, "sources");
                Directory.CreateDirectory(scripts); Directory.CreateDirectory(sources);
                foreach (var name in new[] { "setup-engine.ps1", "setup-rewrite.ps1", "settings-file.ps1", "runtime-archives.ps1" }) File.Copy(ScriptPath(name), Path.Combine(scripts, name));
                static string Hash(string file) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();
                // Stand-ins under the pinned names, stored without compression so their sizes are known; a key's entries name its files.
                string Archive(string file, params (string Entry, int Bytes)[] entries)
                {
                    var path = Path.Combine(sources, file);
                    using var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
                    foreach (var (entry, bytes) in entries) { using var stream = zip.CreateEntry(entry, System.IO.Compression.CompressionLevel.NoCompression).Open(); stream.Write(new byte[bytes]); }
                    return path;
                }
                var stands = new Dictionary<string, string>
                {
                    ["whisper-cpu"] = Archive(ModelCatalogue.Runtime("whisper-cpu").File, ("Release/whisper-cli.exe", 3_000_000), ("Release/ggml.dll", 1000)),
                    ["whisper-cuda12"] = Archive(ModelCatalogue.Runtime("whisper-cuda12").File, ("Release/whisper-cli.exe", 2000), ("Release/ggml-cuda.dll", 3000)),
                    // The CUDA build and the CUDA runtime both carry a README.md of their own; the one unpacked last stays.
                    ["llama-cuda12"] = Archive(ModelCatalogue.Runtime("llama-cuda12").File, ("llama-server.exe", 4000), ("ggml-cuda.dll", 5000), ("README.md", 100)),
                    ["llama-cudart12"] = Archive(ModelCatalogue.Runtime("llama-cudart12").File, ("cudart64_12.dll", 6000), ("README.md", 200)),
                    ["llama-cpu"] = Archive(ModelCatalogue.Runtime("llama-cpu").File, ("llama-server.exe", 7000), ("ggml-cpu.dll", 8000)),
                };
                foreach (var model in ModelCatalogue.Models) { var path = Path.Combine(sources, model.File); File.WriteAllText(path, "stand-in " + model.Key); stands[model.Key] = path; }
                object Entry(PinnedFile pinned) => new { pinned.Key, pinned.Name, File = Path.GetFileName(stands[pinned.Key]), Bytes = new FileInfo(stands[pinned.Key]).Length, Sha256 = Hash(stands[pinned.Key]), Url = stands[pinned.Key] };
                File.WriteAllText(Path.Combine(scripts, "models.json"), System.Text.Json.JsonSerializer.Serialize(new { Models = ModelCatalogue.Models.Select(Entry), Runtimes = ModelCatalogue.Runtimes.Select(Entry) }));
                var runner = Path.Combine(root, "runner.ps1");
                File.WriteAllText(runner, """
                    param([string]$Scripts, [string]$DataRoot, [string]$Mode, [string]$Log)
                    $ErrorActionPreference = 'Stop'
                    function Invoke-WebRequest { param([string]$Uri, [string]$OutFile) Add-Content -LiteralPath $Log -Value ([IO.Path]::GetFileName($Uri)); Copy-Item -LiteralPath $Uri -Destination $OutFile }
                    function curl.exe { $uri = $args[-1]; Add-Content -LiteralPath $Log -Value ([IO.Path]::GetFileName($uri)); Copy-Item -LiteralPath $uri -Destination $args[[array]::IndexOf($args, '--output') + 1]; $global:LASTEXITCODE = 0 }
                    # The notes setup takes the CUDA build where nvidia-smi is found.
                    function nvidia-smi { }
                    switch ($Mode) {
                        'engine' { & (Join-Path $Scripts 'setup-engine.ps1') -Backend cpu -Model base -DataRoot $DataRoot }
                        'recommend' { & (Join-Path $Scripts 'setup-engine.ps1') -Recommend -Backend cpu -Model base -DataRoot $DataRoot }
                        'polish' { & (Join-Path $Scripts 'setup-rewrite.ps1') -DataRoot $DataRoot }
                        'notes' { & (Join-Path $Scripts 'setup-rewrite.ps1') -Part notes -DataRoot $DataRoot }
                        'cleanup' { . (Join-Path $Scripts 'runtime-archives.ps1'); Remove-RuntimeArchives $DataRoot (Get-Content -LiteralPath (Join-Path $Scripts 'models.json') -Raw | ConvertFrom-Json).Runtimes }
                    }
                    """);
                // One run of the runner: its exit code, what it printed and the files it "downloaded"; held files stay open for reading only
                // meanwhile, so the run fails if it writes or deletes one.
                (int Exit, string Output, List<string> Downloaded) Run(string mode, string dataRoot, params string[] held)
                {
                    var log = Path.Combine(root, "downloads-" + Guid.NewGuid().ToString("N") + ".log");
                    var handles = held.Select(file => new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read)).ToList();
                    try
                    {
                        var start = new System.Diagnostics.ProcessStartInfo(shell) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }.WithoutInheritedModulePath();
                        foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", runner, "-Scripts", scripts, "-DataRoot", dataRoot, "-Mode", mode, "-Log", log }) start.ArgumentList.Add(argument);
                        using var process = System.Diagnostics.Process.Start(start)!;
                        var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
                        if (!process.WaitForExit(120000)) { process.Kill(true); throw new Exception($"The {mode} setup did not finish in time."); }
                        var text = System.Text.RegularExpressions.Regex.Replace(output.Result + errors.Result, @"\x1b\[[0-9;]*m", "").Replace(root, "<temporary folder>");
                        return (process.ExitCode, text, File.Exists(log) ? [.. File.ReadAllLines(log)] : []);
                    }
                    finally { foreach (var handle in handles) handle.Dispose(); }
                }
                string Pinned(string key) => Path.GetFileName(stands[key]);
                string[] Marker(string runtime) => File.ReadAllLines(Path.Combine(runtime, ".archive-sha256")).Select(line => line.Trim()).Where(line => line.Length > 0).ToArray();

                // The speech engine, processor build.
                var engineRoot = Path.Combine(root, "engine");
                var engineRuntime = Path.Combine(engineRoot, "runtime", "cpu");
                var engineArchive = Path.Combine(engineRoot, "downloads", Pinned("whisper-cpu"));
                var engineFiles = new[] { Path.Combine(engineRuntime, "Release", "whisper-cli.exe"), Path.Combine(engineRuntime, "Release", "ggml.dll") };
                var fresh = Run("engine", engineRoot);
                var freshMarker = Marker(engineRuntime);
                Check(fresh.Exit == 0 && fresh.Downloaded.SequenceEqual([Pinned("whisper-cpu"), Pinned("base"), Pinned("silero-v6.2.0")]) && fresh.Output.Contains("Download size: 3 MB")
                    && engineFiles.All(File.Exists) && !File.Exists(engineArchive)
                    && freshMarker.SequenceEqual([Hash(stands["whisper-cpu"]), @"3000000 Release\whisper-cli.exe", @"1000 Release\ggml.dll"]),
                    $"[{shellName}] a first engine setup downloads the archive with the models, counts it in the download size, unpacks it, writes the marker with the archive's hash and every file it unpacked, and deletes the archive ({fresh.Output.Trim()})");
                var intact = Run("engine", engineRoot, engineFiles);
                var intactAnswer = Run("recommend", engineRoot);
                Check(intact.Exit == 0 && intact.Downloaded.Count == 0 && !intact.Output.Contains("Download size") && intactAnswer.Output.Contains("\"EngineInstalled\":true"),
                    $"[{shellName}] a repeat engine setup with the runtime intact downloads nothing, counts no download size and writes none of the runtime's files, which a running speech worker holds; -Recommend counts the engine as installed ({intact.Output.Trim()})");
                File.Delete(engineFiles[1]);
                var brokenAnswer = Run("recommend", engineRoot);
                var repaired = Run("engine", engineRoot, engineFiles[0]);
                Check(brokenAnswer.Output.Contains("\"EngineInstalled\":false") && repaired.Exit == 0 && repaired.Downloaded.SequenceEqual([Pinned("whisper-cpu")]) && repaired.Output.Contains("Download size: 3 MB")
                    && new FileInfo(engineFiles[1]).Length == 1000 && !File.Exists(engineArchive) && Marker(engineRuntime).SequenceEqual(freshMarker),
                    $"[{shellName}] a marked runtime with a pinned file missing is not counted as installed: the setup downloads the archive again, writes only the missing file and deletes the archive ({repaired.Output.Trim()})");
                // An install from before this marker: the marker of the archive's hash alone and the archive kept in downloads.
                File.WriteAllText(Path.Combine(engineRuntime, ".archive-sha256"), Hash(stands["whisper-cpu"]) + "\r\n");
                File.Copy(stands["whisper-cpu"], engineArchive);
                var updateCleanup = Run("cleanup", engineRoot);
                Check(updateCleanup.Exit == 0 && File.Exists(engineArchive),
                    $"[{shellName}] the cleanup of an update keeps the archive an earlier version's marker names, so the engine's next setup checks the runtime against it instead of downloading it ({updateCleanup.Output.Trim()})");
                var legacy = Run("engine", engineRoot, engineFiles);
                Check(legacy.Exit == 0 && legacy.Downloaded.Count == 0 && !legacy.Output.Contains("Download size") && Marker(engineRuntime).SequenceEqual(freshMarker) && !File.Exists(engineArchive),
                    $"[{shellName}] an install of an earlier version, its runtime intact and its archive kept, downloads nothing and writes none of the runtime's files; it gets the full marker and its archive is deleted ({legacy.Output.Trim()})");
                // The same with a file of the archive's size but other bytes: setup replaces it before it marks the runtime.
                File.WriteAllText(Path.Combine(engineRuntime, ".archive-sha256"), Hash(stands["whisper-cpu"]) + "\r\n");
                File.Copy(stands["whisper-cpu"], engineArchive);
                File.WriteAllBytes(engineFiles[1], Enumerable.Repeat((byte)1, 1000).ToArray());
                var stale = Run("engine", engineRoot, engineFiles[0]);
                Check(stale.Exit == 0 && stale.Downloaded.Count == 0 && File.ReadAllBytes(engineFiles[1]).All(value => value == 0) && Marker(engineRuntime).SequenceEqual(freshMarker) && !File.Exists(engineArchive),
                    $"[{shellName}] an earlier version's runtime with a file of the archive's size but other content gets the archive's file before it is marked, and keeps the matching file a running worker holds ({stale.Output.Trim()})");
                // Archives earlier versions left: only a pinned name with its pinned hash goes.
                var downloads = Path.Combine(engineRoot, "downloads");
                var leftover = Path.Combine(downloads, Pinned("llama-cpu")); File.Copy(stands["llama-cpu"], leftover);
                var otherContent = Path.Combine(downloads, Pinned("llama-cuda12")); File.WriteAllText(otherContent, "not the pinned archive");
                var unrelated = new[] { Path.Combine(downloads, "notes.txt"), Path.Combine(downloads, Pinned("whisper-cpu") + ".partial"), Path.Combine(downloads, Pinned("llama-cudart12") + ".copy") };
                foreach (var file in unrelated) File.WriteAllText(file, "kept");
                File.Copy(stands["llama-cudart12"], unrelated[2], true);
                (int Exit, string Output, List<string> Downloaded) locked;
                using (File.Open(leftover, FileMode.Open, FileAccess.Read, FileShare.None)) locked = Run("engine", engineRoot);
                var cleaned = Run("engine", engineRoot);
                Check(locked.Exit == 0 && cleaned.Exit == 0 && cleaned.Downloaded.Count == 0 && !File.Exists(leftover) && File.Exists(otherContent) && unrelated.All(File.Exists),
                    $"[{shellName}] the engine setup deletes a runtime archive an earlier version left in downloads by its pinned name and hash, and keeps a file of that name with other content, partial downloads and every other file; one another program holds open stays without failing the setup ({locked.Output.Trim()})");

                // The local language models: the processor build for Local polish, the CUDA build with its CUDA runtime for the notes model.
                var localRoot = Path.Combine(root, "local");
                Directory.CreateDirectory(Path.Combine(localRoot, "models"));
                foreach (var key in new[] { ModelCatalogue.PolishModel, ModelCatalogue.NotesModel }) File.Copy(stands[key], Path.Combine(localRoot, "models", Pinned(key)));
                var polishRuntime = Path.Combine(localRoot, "runtime", "rewrite");
                var polish = Run("polish", localRoot);
                var polishAgain = Run("polish", localRoot, Path.Combine(polishRuntime, "llama-server.exe"), Path.Combine(polishRuntime, "ggml-cpu.dll"));
                Check(polish.Exit == 0 && polish.Downloaded.SequenceEqual([Pinned("llama-cpu")]) && polish.Output.Contains("Local model runtime is in place.") && File.Exists(Path.Combine(polishRuntime, "llama-server.exe"))
                    && Marker(polishRuntime).SequenceEqual([Hash(stands["llama-cpu"]), "7000 llama-server.exe", "8000 ggml-cpu.dll"]) && !File.Exists(Path.Combine(localRoot, "downloads", Pinned("llama-cpu")))
                    && polishAgain.Exit == 0 && polishAgain.Downloaded.Count == 0 && polishAgain.Output.Contains("Local model runtime is in place."),
                    $"[{shellName}] the Local polish setup unpacks its llama.cpp once, marks it and deletes the archive; run again, it downloads and writes nothing ({polish.Output.Trim()} | {polishAgain.Output.Trim()})");
                var notesRuntime = Path.Combine(localRoot, "runtime", "notes");
                var notesHashes = new[] { Hash(stands["llama-cuda12"]), Hash(stands["llama-cudart12"]) };
                var notes = Run("notes", localRoot);
                var notesMarker = Marker(notesRuntime);
                var notesAgain = Run("notes", localRoot, Path.Combine(notesRuntime, "llama-server.exe"), Path.Combine(notesRuntime, "cudart64_12.dll"));
                Check(notes.Exit == 0 && notes.Downloaded.SequenceEqual([Pinned("llama-cuda12"), Pinned("llama-cudart12")]) && notesMarker.Take(2).SequenceEqual(notesHashes)
                    && notesMarker.Skip(2).Order(StringComparer.Ordinal).SequenceEqual(["200 README.md", "4000 llama-server.exe", "5000 ggml-cuda.dll", "6000 cudart64_12.dll"]) && new FileInfo(Path.Combine(notesRuntime, "README.md")).Length == 200
                    && new[] { "llama-cuda12", "llama-cudart12" }.All(key => !File.Exists(Path.Combine(localRoot, "downloads", Pinned(key))))
                    && notesAgain.Exit == 0 && notesAgain.Downloaded.Count == 0,
                    $"[{shellName}] the notes setup unpacks the CUDA build and the CUDA runtime into one folder, the later archive's file over the earlier's, marks both hashes and every file and deletes both archives; run again, it downloads and writes nothing ({notes.Output.Trim()})");
                // A marker that names only the CUDA build does not cover the notes runtime, nor does one with a file of it missing.
                File.WriteAllLines(Path.Combine(notesRuntime, ".archive-sha256"), notesMarker.Where(line => line != notesHashes[1]));
                var halfMarked = Run("notes", localRoot);
                File.Delete(Path.Combine(notesRuntime, "cudart64_12.dll"));
                var notesRepaired = Run("notes", localRoot, Path.Combine(notesRuntime, "llama-server.exe"));
                Check(halfMarked.Exit == 0 && halfMarked.Downloaded.SequenceEqual([Pinned("llama-cuda12"), Pinned("llama-cudart12")]) && notesRepaired.Exit == 0
                    && notesRepaired.Downloaded.SequenceEqual([Pinned("llama-cuda12"), Pinned("llama-cudart12")]) && new FileInfo(Path.Combine(notesRuntime, "cudart64_12.dll")).Length == 6000
                    && Marker(notesRuntime).SequenceEqual(notesMarker) && !Directory.EnumerateFiles(Path.Combine(localRoot, "downloads")).Any(),
                    $"[{shellName}] a notes runtime whose marker names one of its two archives, or one with a file missing, downloads both again, writes only what is missing and deletes them ({notesRepaired.Output.Trim()})");

                // Never through a link: a downloads folder that is a junction keeps the archives it leads to, also the one setup unpacked.
                var linkedRoot = Path.GetDirectoryName(junction)!; var target = Path.Combine(root, "elsewhere");
                Directory.CreateDirectory(linkedRoot); Directory.CreateDirectory(target);
                File.Copy(stands["llama-cpu"], Path.Combine(target, Pinned("llama-cpu")));
                using (var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "mklink", "/J", junction, target }, CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!)
                { link.StandardOutput.ReadToEnd(); link.WaitForExit(); }
                var throughLink = Run("engine", linkedRoot);
                Check(Directory.Exists(junction) && throughLink.Exit == 0 && File.Exists(Path.Combine(linkedRoot, "runtime", "cpu", "Release", "ggml.dll"))
                    && File.Exists(Path.Combine(target, Pinned("llama-cpu"))) && File.Exists(Path.Combine(target, Pinned("whisper-cpu"))),
                    $"[{shellName}] an engine setup whose downloads folder is a junction to another place unpacks the archive it downloaded there and keeps it, and keeps the archive an earlier version left there ({throughLink.Output.Trim()})");
            }
            finally
            {
                if (Directory.Exists(junction)) Directory.Delete(junction);
                for (var attempt = 0; attempt < 10 && Directory.Exists(root); attempt++) { try { Directory.Delete(root, true); } catch (IOException) { Thread.Sleep(200); } }
            }
        }
        Check(shells.Count >= 1, $"the runtime archive steps ran in {string.Join(" and ", shells.Select(Path.GetFileNameWithoutExtension))}");
    }

    public static async Task VerifyPowerShellModulePath()
    {
        // Private Flow started from a PowerShell 7 session inherits a module path that leads with PowerShell 7's modules. The stand-in for
        // its Microsoft.PowerShell.Utility is a manifest like that module's, which names Get-FileHash among its cmdlets: Windows PowerShell
        // loads it for Get-FileHash in place of its own, finds no such cmdlet in its own Microsoft.PowerShell.Commands.Utility.dll and,
        // as with the real one, fails. This process takes such a module path for the check, as the app would.
        if (!OperatingSystem.IsWindows()) { Check(true, "Windows PowerShell starts with PowerShell 7's module path only on Windows; not run here"); return; }
        var root = Path.Combine(Path.GetTempPath(), "PrivateFlow-module-path-" + Guid.NewGuid().ToString("N"));
        var inherited = Environment.GetEnvironmentVariable("PSModulePath");
        try
        {
            var modules = Path.Combine(root, "PowerShell 7 modules");
            var utility = Directory.CreateDirectory(Path.Combine(modules, "Microsoft.PowerShell.Utility")).FullName;
            File.WriteAllText(Path.Combine(utility, "Microsoft.PowerShell.Utility.psd1"),
                "@{ GUID = '1DA87E53-152B-403E-98DC-74D7B4D63D59'; ModuleVersion = '7.0.0.0'; CompatiblePSEditions = @('Core'); CmdletsToExport = @('Get-FileHash'); NestedModules = @('Microsoft.PowerShell.Commands.Utility.dll') }");
            var download = Path.Combine(root, "download.bin");
            File.WriteAllText(download, "a pinned download");
            var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(download)));
            var script = Path.Combine(root, "hash.ps1");
            File.WriteAllText(script, """
                param([string]$DataRoot, [string]$Path, [string]$Output)
                $ErrorActionPreference = 'Stop'
                Set-Content -LiteralPath $Output -Value (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
                """);
            string? Written(string output) => File.Exists(output) ? File.ReadAllText(output).Trim() : null;
            Environment.SetEnvironmentVariable("PSModulePath", modules + Path.PathSeparator + inherited);

            var keptOutput = Path.Combine(root, "kept.txt");
            var kept = new System.Diagnostics.ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, "-Path", download, "-Output", keptOutput }) kept.ArgumentList.Add(argument);
            using (var process = System.Diagnostics.Process.Start(kept)!)
            {
                var errors = process.StandardError.ReadToEndAsync(); process.StandardOutput.ReadToEnd();
                if (!process.WaitForExit(60000)) { process.Kill(true); throw new Exception("Windows PowerShell with the inherited module path did not finish in time."); }
                Check(process.ExitCode != 0 && Written(keptOutput) is null && errors.Result.Contains("'Get-FileHash' is not recognized"),
                    $"the stand-in module path fails as PowerShell 7's does: Windows PowerShell that keeps it has no Get-FileHash ({errors.Result.Split('\n')[0].Trim()})");
            }

            // An absolute script path replaces the app's scripts folder in Path.Combine, so the app's own setup start runs the script.
            var setupOutput = Path.Combine(root, "setup.txt");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var failure = await PrivateFlow.Windows.SpeechSetup.RunAsync(script, ["-Path", download, "-Output", setupOutput], timeout.Token);
            Check(failure is null && Written(setupOutput) == expected,
                $"a setup script that Private Flow starts while it has PowerShell 7's module path hashes its download with Get-FileHash in Windows PowerShell ({failure ?? Written(setupOutput)})");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PSModulePath", inherited);
            for (var attempt = 0; attempt < 10 && Directory.Exists(root); attempt++) { try { Directory.Delete(root, true); } catch (IOException) { Thread.Sleep(200); } }
        }
    }
}
