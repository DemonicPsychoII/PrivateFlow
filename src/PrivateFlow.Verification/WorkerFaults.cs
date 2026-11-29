using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using PrivateFlow.Core;
using PrivateFlow.Windows;

namespace PrivateFlow.Verification;

// A speech worker that fails on cue, for --verify-worker-faults only: with an isolated data folder, PRIVATE_FLOW_TEST_WORKER_FAULT
// makes the worker end, hang, refuse for want of GPU memory or answer with an error instead of loading the model, so the app's
// handling of each case is checked without a broken runtime or a full GPU. ReportPriority makes it answer with the priority it runs at.
internal static class WorkerFaults
{
    public const string Variable = "PRIVATE_FLOW_TEST_WORKER_FAULT";
    public static readonly string[] All = ["exit-while-loading", "hang-while-loading", "gpu-memory", "error-on-request", "exit-on-request"];
    public const string ReportPriority = "report-priority";

    public static string? Requested => Settings.IsolatedRoot && Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } fault && (All.Contains(fault) || fault == ReportPriority) ? fault : null;

    // The host's speech worker answers with the requested fault in place of loading the model; false when none is requested.
    public static async Task<bool> TryActAsync(NamedPipeClientStream connection)
    {
        if (Requested is not { } fault) return false;
        await ActAsync(fault, connection);
        return true;
    }

    public static async Task ActAsync(string fault, NamedPipeClientStream connection)
    {
        switch (fault)
        {
            case "exit-while-loading": Environment.Exit(7); break;
            case "hang-while-loading": await Task.Delay(Timeout.Infinite); break;
            case "gpu-memory":
                await PipeProtocol.WriteJsonAsync(connection, new WorkerReply(null, "Not enough free GPU memory for the test model.", Memory: new GpuMemory(500_000_000, 8_000_000_000, 4_600_000_000)), CancellationToken.None);
                break;
            // Each request takes as long as its audio lasts and is answered with the priority this worker runs at by then, until the
            // app closes the pipe.
            case ReportPriority:
                await PipeProtocol.WriteJsonAsync(connection, new WorkerReply(null, null), CancellationToken.None);
                while (true)
                {
                    await PipeProtocol.ReadJsonAsync<SpeechRequest>(connection, CancellationToken.None);
                    var audio = await PipeProtocol.ReadBytesAsync(connection, SpeechWorker.MaximumSamples * sizeof(float), CancellationToken.None);
                    await Task.Delay(TimeSpan.FromSeconds(audio.Length / sizeof(float) / (double)SpeechSegmentation.SampleRate));
                    using var self = Process.GetCurrentProcess();
                    await PipeProtocol.WriteJsonAsync(connection, new WorkerReply(new([new(0, 1, self.PriorityClass.ToString())], 1), null), CancellationToken.None);
                }
            default:
                await PipeProtocol.WriteJsonAsync(connection, new WorkerReply(null, null), CancellationToken.None);
                await PipeProtocol.ReadJsonAsync<SpeechRequest>(connection, CancellationToken.None);
                await PipeProtocol.ReadBytesAsync(connection, SpeechWorker.MaximumSamples * sizeof(float), CancellationToken.None);
                if (fault == "exit-on-request") Environment.Exit(9);
                await PipeProtocol.WriteJsonAsync(connection, new WorkerReply(null, "whisper_full failed (test)."), CancellationToken.None);
                break;
        }
    }

    // --verify-worker-faults <report.json> <the package's PrivateFlow.exe>: each fault once against the installed engine settings, then a
    // normal request that must work again with a new worker; the idle unload, the worker's priorities and the app's own worker. The
    // report lists the exception and message per fault.
    public static async Task RunAsync(string report, string app)
    {
        var results = new List<object>();
        var passed = true;
        try
        {
            var settings = Settings.Load();
            // A worker that ends right after it connects is seen either by the exit watch or by the pipe closing first; both messages
            // name the runtime and model pair, and which one comes first is a race.
            var expected = new Dictionary<string, (Type Type, string[] Messages)>
            {
                ["exit-while-loading"] = (typeof(InvalidOperationException), ["Local speech worker ended while loading the model (exit code 7)", "Local speech worker exited unexpectedly"]),
                ["hang-while-loading"] = (typeof(TimeoutException), ["Local speech worker stopped responding while loading the model"]),
                ["gpu-memory"] = (typeof(GpuMemoryException), ["Not enough free GPU memory for the test model."]),
                ["error-on-request"] = (typeof(InvalidOperationException), ["whisper_full failed (test)."]),
                ["exit-on-request"] = (typeof(InvalidOperationException), ["Local speech worker exited unexpectedly"]),
            };
            foreach (var fault in All)
            {
                // A warm worker from the request before would answer instead of a new one that has the fault.
                await WhisperEngine.UnloadAsync();
                Environment.SetEnvironmentVariable(Variable, fault);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                Exception? error = null;
                try { await WhisperEngine.TranscribeChunkAsync(new float[16000], settings, CancellationToken.None); }
                catch (Exception caught) { error = caught; }
                Environment.SetEnvironmentVariable(Variable, null);
                var (type, messages) = expected[fault];
                var ok = error is not null && type.IsInstanceOfType(error) && messages.Any(message => error.Message.StartsWith(message, StringComparison.Ordinal));
                // The next dictation starts a new, working worker.
                var recovered = false;
                try { await WhisperEngine.TranscribeChunkAsync(new float[16000], settings, CancellationToken.None); recovered = true; }
                catch (Exception) { }
                passed &= ok && recovered;
                results.Add(new { fault, passed = ok && recovered, error = error?.GetType().Name, message = error?.Message, recovered, seconds = Math.Round(clock.Elapsed.TotalSeconds, 1) });
            }
        }
        catch (Exception error) { passed = false; results.Add(new { fault = "setup", passed = false, error = error.GetType().Name, message = error.Message }); }
        // The idle unload: a warm worker stays up to five minutes without use and is unloaded after, on a clock moved by hand.
        try
        {
            var clock = new StepClock();
            WhisperEngine.Clock = clock;
            await WhisperEngine.TranscribeChunkAsync(new float[16000], Settings.Load(), CancellationToken.None);
            clock.Advance(TimeSpan.FromSeconds(299));
            WhisperEngine.UnloadIfIdle();
            var warmBefore = WhisperEngine.IsWarm;
            clock.Advance(TimeSpan.FromSeconds(2));
            WhisperEngine.UnloadIfIdle();
            for (var wait = 0; wait < 50 && WhisperEngine.IsWarm; wait++) await Task.Delay(100);
            var ok = warmBefore && !WhisperEngine.IsWarm;
            passed &= ok;
            results.Add(new { fault = "idle-unload", passed = ok, warmAfter299Seconds = warmBefore, warmAfter301Seconds = WhisperEngine.IsWarm });
        }
        catch (Exception error) { passed = false; results.Add(new { fault = "idle-unload", passed = false, error = error.GetType().Name, message = error.Message }); }
        finally { WhisperEngine.Clock = TimeProvider.System; }
        // A final pass's requests run at below-normal priority and a dictation's at normal; a dictation that waits for a final pass's
        // request raises it to normal until its own turn, and the final pass's next request is below normal again.
        try
        {
            await WhisperEngine.UnloadAsync();
            Environment.SetEnvironmentVariable(Variable, ReportPriority);
            var settings = Settings.Load();
            async Task<string> Request(bool finalPass, double seconds)
            {
                SpeechWorker.FinalPassLoads = finalPass;
                return (await WhisperEngine.TranscribeChunkAsync(new float[(int)(seconds * SpeechSegmentation.SampleRate)], settings, CancellationToken.None)).Text;
            }
            var finalPass = await Request(true, 0.1);
            var dictation = await Request(false, 0.1);
            var held = Request(true, 3);
            await Task.Delay(TimeSpan.FromSeconds(1));
            var waiting = Request(false, 0.1);
            var finalPassWhileADictationWaits = await held;
            var dictationAfterItsWait = await waiting;
            var finalPassAfter = await Request(true, 0.1);
            var ok = finalPass == "BelowNormal" && dictation == "Normal" && finalPassWhileADictationWaits == "Normal" && dictationAfterItsWait == "Normal" && finalPassAfter == "BelowNormal";
            passed &= ok;
            results.Add(new { fault = "priority", passed = ok, finalPass, dictation, finalPassWhileADictationWaits, dictationAfterItsWait, finalPassAfter });
        }
        catch (Exception error) { passed = false; results.Add(new { fault = "priority", passed = false, error = error.GetType().Name, message = error.Message }); }
        finally { Environment.SetEnvironmentVariable(Variable, null); await WhisperEngine.UnloadAsync(); }
        try
        {
            var (ok, result) = await AppWorkerAsync(app, Settings.Load());
            passed &= ok;
            results.Add(result);
        }
        catch (Exception error) { passed = false; results.Add(new { fault = "app-worker", passed = false, error = error.GetType().Name, message = error.Message }); }
        await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { Passed = passed, Faults = results }, new JsonSerializerOptions { WriteIndented = true }));
        WhisperEngine.Shutdown();
        System.Windows.Application.Current.Shutdown(passed ? 0 : 1);
    }

    // The package's PrivateFlow.exe started as the app starts its worker: it loads the installed model without WPF, Windows Forms or
    // NAudio, which only the interface and the microphone need, answers a request and ends when the pipe closes. Its start and memory
    // are reported.
    private static async Task<(bool Passed, object Result)> AppWorkerAsync(string app, Settings settings)
    {
        var name = "PrivateFlow-speech-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var start = new ProcessStartInfo(app) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(settings.EnginePath)! };
        foreach (var argument in new[] { "--speech-worker", name, settings.EnginePath, settings.ModelPath, SpeechWorker.WarnShort }) start.ArgumentList.Add(argument);
        var clock = Stopwatch.StartNew();
        using var worker = Process.Start(start) ?? throw new InvalidOperationException("PrivateFlow.exe did not start.");
        try
        {
            _ = worker.StandardOutput.BaseStream.CopyToAsync(Stream.Null); _ = worker.StandardError.BaseStream.CopyToAsync(Stream.Null);
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            await pipe.WaitForConnectionAsync(limit.Token);
            var connected = clock.Elapsed.TotalMilliseconds;
            var ready = await PipeProtocol.ReadJsonAsync<WorkerReply>(pipe, limit.Token);
            if (ready.Loading) ready = await PipeProtocol.ReadJsonAsync<WorkerReply>(pipe, limit.Token);
            var loaded = clock.Elapsed.TotalMilliseconds;
            worker.Refresh();
            var (workingSet, privateBytes) = (worker.WorkingSet64, worker.PrivateMemorySize64);
            await PipeProtocol.WriteJsonAsync(pipe, new SpeechRequest(settings.Language, settings.Vocabulary, settings.VadModelPath, settings.SpeechDetection), limit.Token);
            await PipeProtocol.WriteBytesAsync(pipe, new byte[SpeechSegmentation.SampleRate * sizeof(float)], limit.Token);
            var answer = await PipeProtocol.ReadJsonAsync<WorkerReply>(pipe, limit.Token);
            worker.Refresh();
            var modules = worker.Modules.Cast<ProcessModule>().Select(module => module.ModuleName).ToArray();
            var interfaceModules = modules.Where(module => InterfaceModule(Path.GetFileNameWithoutExtension(module))).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            pipe.Dispose();
            using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await worker.WaitForExitAsync(exit.Token);
            var ok = ready.Error is null && answer is { Error: null, Result: not null } && interfaceModules.Length == 0 && worker.ExitCode == 0;
            return (ok, new { fault = "app-worker", passed = ok, readyError = ready.Error, answerError = answer.Error, interfaceModules, modules = modules.Length, exitCode = worker.ExitCode,
                connectedMilliseconds = Math.Round(connected), loadedMilliseconds = Math.Round(loaded),
                workingSetMegabytes = Math.Round(workingSet / 1048576.0, 1), privateMegabytes = Math.Round(privateBytes / 1048576.0, 1) });
        }
        finally { if (!worker.HasExited) worker.Kill(true); }
    }
    private static readonly HashSet<string> InterfaceAssemblies = new(["WindowsBase", "System.Xaml", "DirectWriteForwarder", "ReachFramework", "wpfgfx_cor3", "System.Windows.Presentation"],
        StringComparer.OrdinalIgnoreCase);
    private static bool InterfaceModule(string name) => InterfaceAssemblies.Contains(name)
        || new[] { "Presentation", "System.Windows.Forms", "UIAutomation", "NAudio" }.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
}

// A clock for the idle-unload check that only moves when told to.
internal sealed class StepClock : TimeProvider
{
    private DateTimeOffset now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance(TimeSpan time) => now += time;
}
