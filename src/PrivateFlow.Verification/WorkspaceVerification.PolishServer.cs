using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PrivateFlow.Core;
using PrivateFlow.Windows;

namespace PrivateFlow.Verification;

// Stopping the Local polish server while a dictation awaits the polish on the interface thread. The stand-in llama-server is this
// host started with llama-server's arguments; this process debugs it and holds its exit for a few seconds, as a real server's exit
// can take while it frees the model's memory.
internal static partial class WorkspaceVerification
{
    private const double StandInExitSeconds = 3;
    // How long the "slow" stand-in loads, so a polish arrives while an early start still loads it.
    private const double SlowLoadSeconds = 2;

    // llama-server's arguments as LocalRewriter passes them, the model first.
    public static bool IsPolishServerStandIn(string[] arguments) => arguments is ["-m", _, "--host", "127.0.0.1", "--port", _, ..];

    // The model file's first line is what the stand-in does: "load-forever" never ends loading, "fail" fails every completion and
    // "answer" answers with the second line; "slow" answers too, after loading for SlowLoadSeconds. Until this host debugs it, so its
    // exit is held, it is loading too. It reports its start in the "servers" folder beside the model file, and adds the priority it runs
    // at to the model's StandInPriorities file at each completion.
    public static int RunPolishServerStandIn(string[] arguments)
    {
        string Argument(string name) => arguments[Array.IndexOf(arguments, name) + 1];
        var model = Argument("-m");
        var behaviour = File.ReadAllLines(model);
        var loaded = DateTime.UtcNow.AddSeconds(behaviour[0] == "slow" ? SlowLoadSeconds : 0);
        var listener = new TcpListener(IPAddress.Loopback, int.Parse(Argument("--port")));
        listener.Start();
        ReportStandInStart(Path.Combine(Path.GetDirectoryName(model)!, "servers"), model);
        while (true)
        {
            using var client = listener.AcceptTcpClient();
            try { AnswerAsStandIn(client, behaviour, loaded, model); } catch (IOException) { } catch (SocketException) { }
        }
    }
    private static string StandInPriorities(string model) => model + ".priorities";

    private static void AnswerAsStandIn(TcpClient client, string[] behaviour, DateTime loaded, string model)
    {
        var stream = client.GetStream();
        var received = new MemoryStream();
        var buffer = new byte[4096];
        string Received() => Encoding.UTF8.GetString(received.GetBuffer(), 0, (int)received.Length);
        bool Read() { var count = stream.Read(buffer); received.Write(buffer, 0, count); return count > 0; }
        int headerEnd;
        while ((headerEnd = Received().IndexOf("\r\n\r\n", StringComparison.Ordinal)) < 0) if (!Read()) return;
        var head = Received()[..headerEnd];
        // The whole request is read before the answer, so closing the connection does not reset it: a JSON body comes chunked.
        var chunked = Regex.IsMatch(head, @"(?im)^transfer-encoding:\s*chunked");
        var length = Regex.Match(head, @"(?im)^content-length:\s*(\d+)") is { Success: true } header ? int.Parse(header.Groups[1].Value) : 0;
        while (chunked ? !Received().EndsWith("\r\n0\r\n\r\n", StringComparison.Ordinal) : received.Length < headerEnd + 4 + length) if (!Read()) return;
        if (head.Split(' ')[1] == "/v1/chat/completions")
            using (var self = System.Diagnostics.Process.GetCurrentProcess()) File.AppendAllText(StandInPriorities(model), self.PriorityClass + "\n");
        var (status, json) = head.Split(' ')[1] switch
        {
            "/health" => behaviour[0] == "load-forever" || !IsDebuggerPresent() || DateTime.UtcNow < loaded ? (503, """{"error":{"code":503,"message":"Loading model"}}""") : (200, """{"status":"ok"}"""),
            "/v1/chat/completions" when behaviour[0] == "fail" => (500, """{"error":{"code":500,"message":"Stand-in failure"}}"""),
            "/v1/chat/completions" => (200, JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = behaviour[1] } } } })),
            _ => (404, """{"error":{"code":404,"message":"Not found"}}"""),
        };
        var body = Encoding.UTF8.GetBytes(json);
        stream.Write(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} Stand-in\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
        stream.Write(body);
        client.Client.Shutdown(SocketShutdown.Send);
    }

    // A stand-in's report holds its model and is named after its process and a random part: Windows gives a new process the ID of an
    // ended one, whose report stays, so a name of the ID alone would make the later stand-in fail to report and go undebugged.
    private static string ReportStandInStart(string servers, string model)
    {
        var report = Path.Combine(servers, $"{Environment.ProcessId}-{Guid.NewGuid():N}");
        File.WriteAllText(report + ".writing", model);
        File.Move(report + ".writing", report);
        return report;
    }
    // The process of a stand-in's report; null for any other file, such as one still being written.
    private static uint? StandInOf(string report) =>
        Path.GetFileName(report).Split('-') is [var processId, { Length: 32 }] && uint.TryParse(processId, out var standIn) ? standIn : null;

    // Escape while the server starts, a failed completion and a dictation with another launch each stop a server while the dictation
    // awaits the polish here, on the interface thread: the window stays responsive while the stop waits for the exit, and at most one
    // server runs afterwards. A cancel that arrives with the lock leaves the warm server of another launch running and starts none; one
    // that arrives while that server stops starts none either.
    private static async Task VerifyPolishServerStopsAsync(string output, Action<bool, string> check)
    {
        var folder = Path.Combine(output, "polish-server-stand-in");
        var servers = Directory.CreateDirectory(Path.Combine(folder, "servers")).FullName;
        const string Spoken = "Please send the report today.";
        Settings Polishing(string name, string behaviour)
        {
            var model = Path.Combine(folder, name + ".gguf");
            File.WriteAllText(model, behaviour + "\n" + Spoken);
            return new() { OutputStyle = OutputStyle.LocalPolish, LocalPolishModel = LocalPolishModel.PolishModel, LocalRewriteEnginePath = Environment.ProcessPath!, LocalRewriteModelPath = model };
        }
        // As the controller calls it: Escape on a dictation that did not wait cancels the dictation, one that waited keeps its Clean text.
        Task<DictationResult> Dictate(Settings polishing, CancellationToken dictation = default, CancellationToken skipPolish = default) =>
            DictationPipeline.ProcessAsync(Spoken, polishing, dictation, skipPolish: skipPolish);
        // The watchdog runs from before the polish starts, as a stop at its start would block this thread before the first await, and
        // a while after it ends, so a block right before the end is counted. A cancelled or failed dictation has no result.
        static async Task<(DictationResult? Result, double Seconds, double LongestGap)> Timed(Func<Task<DictationResult>> polish)
        {
            using var watchdog = new DispatcherWatchdog();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            DictationResult? result = null;
            try { result = await polish(); } catch (Exception) { }
            var seconds = clock.Elapsed.TotalSeconds;
            await Task.Delay(100);
            return (result, seconds, watchdog.LongestGap);
        }
        // This host reports twice with its own process ID, as two stand-ins would that Windows gave the same one.
        var reusedProcessId = Directory.CreateDirectory(Path.Combine(folder, "reused-process-id")).FullName;
        string[] sameProcess = [ReportStandInStart(reusedProcessId, "earlier"), ReportStandInStart(reusedProcessId, "later")];
        check(sameProcess.Distinct().Count() == 2 && sameProcess.All(report => StandInOf(report) == (uint)Environment.ProcessId)
            && sameProcess.Select(File.ReadAllText).SequenceEqual(["earlier", "later"]) && Directory.GetFiles(reusedProcessId).Length == 2,
            "a stand-in llama-server that gets the process ID of an ended one, whose report stays, reports its start under a name of its own");
        using var exits = new HeldServerExits(servers);
        var onInterfaceThread = System.Windows.Application.Current.Dispatcher.CheckAccess();

        var loading = Polishing("loading", "load-forever");
        using var escape = new CancellationTokenSource();
        var starting = Dictate(loading, escape.Token);
        await WaitAsync(() => exits.Running.Contains(loading.LocalRewriteModelPath), 30);
        var debugged = exits.Running.Contains(loading.LocalRewriteModelPath);
        var cancelled = await Timed(() => { escape.Cancel(); return starting; });
        check(onInterfaceThread && debugged && cancelled.Result is null && starting.IsCanceled
            && cancelled.Seconds >= StandInExitSeconds * 0.9 && cancelled.LongestGap < ResponsiveBound && exits.Running.Length == 0,
            $"Escape while the Local polish server starts cancels the dictation and stops the server off the interface thread: the window stays responsive while the stand-in takes {cancelled.Seconds:0.0} s to exit (longest gap {cancelled.LongestGap:0.00} s, bound {ResponsiveBound} s) and no server runs afterwards (running {exits.Running.Length})");

        var failed = await Timed(() => Dictate(Polishing("failing", "fail")));
        check(failed.Result?.Notice == "Used Clean: Local polishing failed." && failed.Seconds >= StandInExitSeconds * 0.9 && failed.LongestGap < ResponsiveBound && exits.Running.Length == 0,
            $"a failed Local polish stops its server off the interface thread: the window stays responsive while the stand-in takes {failed.Seconds:0.0} s to exit (longest gap {failed.LongestGap:0.00} s), the Clean text is used and no server runs afterwards ({failed.Result?.Notice}; running {exits.Running.Length})");

        var first = Polishing("first", "answer");
        var warm = await Dictate(first);
        var warmRunning = exits.Running;
        var second = Polishing("second", "answer");
        var changed = await Timed(() => Dictate(second));
        check(warm.Notice is null && warmRunning.SequenceEqual([first.LocalRewriteModelPath]) && changed.Result is { Notice: null, Final: Spoken }
            && changed.Seconds >= StandInExitSeconds * 0.9 && changed.LongestGap < ResponsiveBound && exits.Running.SequenceEqual([second.LocalRewriteModelPath]),
            $"a dictation with another launch stops the warm server off the interface thread before it starts its own: the window stays responsive while the old stand-in takes {changed.Seconds:0.0} s to exit (longest gap {changed.LongestGap:0.00} s), the polish runs and only the new server runs afterwards ({changed.Result?.Notice ?? "polished"}; running {exits.Running.Length})");

        // Escape or Cancel on a dictation that waited, arriving as the wait ends.
        using var cancelledAtLock = new CancellationTokenSource();
        cancelledAtLock.Cancel();
        var atLock = await Timed(() => Dictate(Polishing("third", "answer"), skipPolish: cancelledAtLock.Token));
        var keptRunning = exits.Running;
        bool stopped;
        using (var localModels = await LocalRewriter.ReserveAsync(LocalRewriter.RemovalTask)) stopped = localModels is not null;
        check(atLock.Result?.Notice == "Used Clean: " + DictationPipeline.PolishCancelled && atLock.Seconds < StandInExitSeconds / 2 && atLock.LongestGap < ResponsiveBound
            && keptRunning.SequenceEqual([second.LocalRewriteModelPath]) && stopped && exits.Running.Length == 0,
            $"a polish cancelled when it gets the lock keeps the Clean text and leaves the warm server of another launch running without starting one ({atLock.Result?.Notice}; {atLock.Seconds:0.0} s; running {keptRunning.Length})");

        // The next launch's engine cannot start, so starting it after the cancel would fail the dictation instead of cancelling it.
        var rewarmed = await Dictate(first);
        var rewarmedRunning = exits.Running;
        var unstartable = Polishing("unstartable", "answer");
        unstartable.LocalRewriteEnginePath = unstartable.LocalRewriteModelPath;
        using var escapeWhileStopping = new CancellationTokenSource();
        Task<DictationResult>? stopping = null;
        var cancelledWhileHeld = false;
        var whileStopping = await Timed(async () =>
        {
            stopping = Dictate(unstartable, escapeWhileStopping.Token);
            await WaitAsync(() => exits.HoldingExit, 10);
            cancelledWhileHeld = exits.HoldingExit;
            escapeWhileStopping.Cancel();
            return await stopping;
        });
        check(rewarmed.Notice is null && rewarmedRunning.SequenceEqual([first.LocalRewriteModelPath]) && cancelledWhileHeld && stopping is { IsCanceled: true }
            && whileStopping.LongestGap < ResponsiveBound && exits.Running.Length == 0,
            $"Escape while the warm server of another launch stops cancels the dictation without starting the next server, and the window stays responsive meanwhile ({(stopping is { IsCanceled: true } ? "cancelled" : stopping?.Exception?.InnerException?.Message)}; {whileStopping.Seconds:0.0} s, longest gap {whileStopping.LongestGap:0.00} s; running {exits.Running.Length})");

        // The start while a dictation records (LocalRewriter.TryStartPolishEarly), here with the "slow" stand-in, so the polish arrives while
        // the server still loads: it awaits that start instead of waiting for the lock as behind another task, and uses its server.
        int Starts(Settings polishing) => Directory.GetFiles(servers).Count(report => StandInOf(report) is not null && File.ReadAllText(report) == polishing.LocalRewriteModelPath);
        var early = Polishing("early", "slow");
        var earlyWaits = new List<string>();
        var earlyAsked = false;
        var used = await Timed(() =>
        {
            earlyAsked = LocalRewriter.TryStartPolishEarly(early);
            return DictationPipeline.ProcessAsync(Spoken, early, CancellationToken.None, earlyWaits.Add);
        });
        check(earlyAsked && used.Result is { Notice: null, Final: Spoken } && earlyWaits.Count == 0 && Starts(early) == 1 && exits.Running.SequenceEqual([early.LocalRewriteModelPath])
            && used.Seconds >= SlowLoadSeconds * 0.9 && used.LongestGap < ResponsiveBound,
            $"a polish that arrives while the early start of its server still loads awaits that start, without waiting for the lock or saying so, and uses that server: polished in {used.Seconds:0.0} s for a {SlowLoadSeconds} s load (longest gap {used.LongestGap:0.00} s; waited for “{string.Join(", ", earlyWaits)}”; started {Starts(early)})");

        // Escape on a dictation whose polish awaits an early start of another launch, while that start stops the warm server and loads its
        // own: the dictation ends at once, and the new server goes on loading and stays for the idle unload.
        var later = Polishing("later", "slow");
        using var escapeEarly = new CancellationTokenSource();
        Task<DictationResult>? awaitingStart = null;
        var laterAsked = false; double escapeSeconds = -1;
        var escaped = await Timed(async () =>
        {
            laterAsked = LocalRewriter.TryStartPolishEarly(later);
            awaitingStart = Dictate(later, escapeEarly.Token);
            await Task.Delay(500);
            var pressed = System.Diagnostics.Stopwatch.StartNew();
            escapeEarly.Cancel();
            try { await awaitingStart; } catch (OperationCanceledException) { }
            escapeSeconds = pressed.Elapsed.TotalSeconds;
            await WaitAsync(() => exits.Running.SequenceEqual([later.LocalRewriteModelPath]) && LocalRewriter.Running is null, 20);
            return await awaitingStart;
        });
        check(laterAsked && awaitingStart is { IsCanceled: true } && escapeSeconds is >= 0 and < 0.5 && escaped.LongestGap < ResponsiveBound
            && exits.Running.SequenceEqual([later.LocalRewriteModelPath]) && LocalRewriter.Running is null && Starts(later) == 1,
            $"Escape while the polish awaits an early start ends the dictation at once ({escapeSeconds:0.00} s) and leaves the start going: the warm server of the other launch stops, the new one loads and keeps running, and the window stays responsive throughout ({escaped.Seconds:0.0} s, longest gap {escaped.LongestGap:0.00} s; running {exits.Running.Length})");

        // The server the cancelled dictation left stays for its keep-warm time and the idle unload ends it after, on a clock moved by hand.
        var idleClock = new StepClock();
        LocalRewriter.Clock = idleClock;
        try
        {
            var reused = await Dictate(later);
            async Task<bool> KeptAfterUnloadCheck(KeepPolishWarm keepWarm)
            {
                LocalRewriter.UnloadIfIdle(keepWarm);
                await Task.Delay(300);
                return !exits.HoldingExit && exits.Running.SequenceEqual([later.LocalRewriteModelPath]);
            }
            idleClock.Advance(TimeSpan.FromSeconds(299));
            var fiveMinutesAt299 = await KeptAfterUnloadCheck(KeepPolishWarm.FiveMinutes);
            idleClock.Advance(TimeSpan.FromSeconds(1));
            var thirtyMinutesAt300 = await KeptAfterUnloadCheck(KeepPolishWarm.ThirtyMinutes);
            idleClock.Advance(TimeSpan.FromDays(1));
            var untilQuitAfterADay = await KeptAfterUnloadCheck(KeepPolishWarm.UntilQuit);
            LocalRewriter.UnloadIfIdle(KeepPolishWarm.FiveMinutes);
            await WaitAsync(() => exits.Running.Length == 0, 15);
            check(reused.Notice is null && Starts(later) == 1 && fiveMinutesAt299 && thirtyMinutesAt300 && untilQuitAfterADay && exits.Running.Length == 0,
                $"the server stays loaded for its keep-warm time and the idle unload ends it after: kept for 5 minutes at 299 s idle ({fiveMinutesAt299}), for 30 minutes at 300 s ({thirtyMinutesAt300}), until Quit after a day ({untilQuitAfterADay}); for 5 minutes, unloaded past that (running {exits.Running.Length})");
        }
        finally { LocalRewriter.Clock = TimeProvider.System; }

        // While meeting notes hold the lock, the early start starts nothing and the dictation waits for the notes as before.
        var blocked = Polishing("blocked", "answer");
        var held = await LocalRewriter.EnterAsync(LocalRewriter.NotesTask, null, Timeout.InfiniteTimeSpan, CancellationToken.None);
        var failedCallback = LocalRewriter.EnterAsync(LocalRewriter.PolishTask, null, TimeSpan.FromSeconds(2), CancellationToken.None,
            entered => throw new InvalidOperationException("fixture callback failed"));
        held.Dispose();
        try { using var unexpected = await failedCallback; check(false, "waiting callback failure propagated"); }
        catch (InvalidOperationException failure) when (failure.Message == "fixture callback failed") { }
        using (await LocalRewriter.EnterAsync(LocalRewriter.NotesTask, null, TimeSpan.FromSeconds(2), CancellationToken.None))
            check(LocalRewriter.Running == LocalRewriter.NotesTask, "a failed waiting callback releases the local model for the next job");
        var notes = await LocalRewriter.EnterAsync(LocalRewriter.NotesTask, null, Timeout.InfiniteTimeSpan, CancellationToken.None);
        bool blockedAsked, waitingForNotes; int startedWhileNotes; string? waitedFor = null; Task<DictationResult> blockedPolish;
        try
        {
            blockedAsked = LocalRewriter.TryStartPolishEarly(blocked);
            await Task.Delay(500);
            startedWhileNotes = Starts(blocked);
            blockedPolish = DictationPipeline.ProcessAsync(Spoken, blocked, CancellationToken.None, busy => waitedFor = busy);
            await Task.Delay(300);
            waitingForNotes = !blockedPolish.IsCompleted;
        }
        finally { notes.Dispose(); }
        var afterNotes = await blockedPolish;
        bool stoppedBlocked;
        using (var localModels = await LocalRewriter.ReserveAsync(LocalRewriter.RemovalTask)) stoppedBlocked = localModels is not null;
        await WaitAsync(() => exits.Running.Length == 0, 15);
        check(!blockedAsked && startedWhileNotes == 0 && waitedFor == LocalRewriter.NotesTask && waitingForNotes && afterNotes is { Notice: null, Final: Spoken } && Starts(blocked) == 1
            && stoppedBlocked && exits.Running.Length == 0,
            $"while meeting notes hold the lock the early start starts no server and the dictation waits for the notes as before, then polishes (early start taken {blockedAsked}; servers started meanwhile {startedWhileNotes}; waited for {waitedFor}; {afterNotes.Notice ?? "polished"})");

        // The notes model runs at below-normal priority and Local polish at normal; a polish that waits for the notes raises them to normal
        // until its turn. The "slow" notes stand-in answers after the polish has begun to wait.
        string[] Priorities(string model) => File.Exists(StandInPriorities(model)) ? File.ReadAllLines(StandInPriorities(model)) : [];
        Settings Noting(string name, string behaviour)
        {
            var model = Path.Combine(folder, name + ".gguf");
            File.WriteAllText(model, behaviour + "\n{}");
            File.Delete(StandInPriorities(model));
            return new() { MeetingNotesEnginePath = Environment.ProcessPath!, MeetingNotesModelPath = model, MeetingNotesGpuLayers = 0 };
        }
        Task<string> WriteNotes(Settings noting) => LocalRewriter.WriteNotesAsync(noting, "", "", 16, TimeSpan.FromSeconds(30), "{}", CancellationToken.None);
        var quietNotes = Noting("notes-alone", "answer");
        await WriteNotes(quietNotes);
        var polishing = Polishing("polish-priority", "answer");
        File.Delete(StandInPriorities(polishing.LocalRewriteModelPath));
        var polishedAlone = await Dictate(polishing);
        var busyNotes = Noting("notes-waited-for", "slow");
        var waitedForPolish = Polishing("polish-after-notes", "answer");
        var writing = WriteNotes(busyNotes);
        await WaitAsync(() => exits.Running.Contains(busyNotes.MeetingNotesModelPath), 30);
        var polishWaiting = Dictate(waitedForPolish);
        await writing;
        var polishedAfterNotes = await polishWaiting;
        bool stoppedAfterPriorities;
        using (var localModels = await LocalRewriter.ReserveAsync(LocalRewriter.RemovalTask)) stoppedAfterPriorities = localModels is not null;
        await WaitAsync(() => exits.Running.Length == 0, 15);
        string Shown(string model) => string.Join(", ", Priorities(model));
        check(Priorities(quietNotes.MeetingNotesModelPath) is ["BelowNormal"] && Priorities(polishing.LocalRewriteModelPath) is ["Normal"] && polishedAlone.Notice is null
            && Priorities(busyNotes.MeetingNotesModelPath) is ["Normal"] && polishedAfterNotes is { Notice: null, Final: Spoken } && stoppedAfterPriorities && exits.Running.Length == 0,
            $"meeting notes run at below-normal priority ({Shown(quietNotes.MeetingNotesModelPath)}) and Local polish at normal ({Shown(polishing.LocalRewriteModelPath)}); a polish that waits for the notes raises them to normal ({Shown(busyNotes.MeetingNotesModelPath)}) and then polishes ({polishedAfterNotes.Notice ?? "polished"})");

        // An early start that a cancelled dictation left loading is stopped by a polish with another launch, which then waits for the lock
        // as behind any other task, said and within its limit, instead of until that load ends, and polishes with its own server.
        var orphaned = Polishing("orphaned", "load-forever");
        var next = Polishing("next", "answer");
        next.PolishWaitSeconds = Settings.MinimumPolishWaitSeconds;
        var orphanedAsked = LocalRewriter.TryStartPolishEarly(orphaned);
        await WaitAsync(() => exits.Running.Contains(orphaned.LocalRewriteModelPath), 30);
        var orphanedLoading = exits.Running.SequenceEqual([orphaned.LocalRewriteModelPath]);
        var nextWaits = new List<string>();
        var afterOrphaned = await Timed(() => DictationPipeline.ProcessAsync(Spoken, next, CancellationToken.None, nextWaits.Add));
        var runningAfterOrphaned = exits.Running;
        bool stoppedNext;
        using (var localModels = await LocalRewriter.ReserveAsync(LocalRewriter.RemovalTask)) stoppedNext = localModels is not null;
        await WaitAsync(() => exits.Running.Length == 0, 15);
        check(orphanedAsked && orphanedLoading && afterOrphaned.Result is { Notice: null, Final: Spoken } && afterOrphaned.Seconds < next.PolishWaitSeconds
            && nextWaits.SequenceEqual([LocalRewriter.PolishTask]) && afterOrphaned.LongestGap < ResponsiveBound && runningAfterOrphaned.SequenceEqual([next.LocalRewriteModelPath])
            && stoppedNext && exits.Running.Length == 0,
            $"a polish with another launch stops the early start a cancelled dictation left loading, waits for the lock as behind any other task, said and within its {next.PolishWaitSeconds} s limit, and polishes with its own server: {afterOrphaned.Result?.Notice ?? "polished"} in {afterOrphaned.Seconds:0.0} s (early start taken {orphanedAsked}, loading before {orphanedLoading}; waited for “{string.Join(", ", nextWaits)}”; longest gap {afterOrphaned.LongestGap:0.00} s; running {runningAfterOrphaned.Length})");

        // Before a meeting's final pass, the server an early start still loads on the GPU is stopped, as a loaded one is, so the final pass's
        // model does not compete with it for GPU memory. The stand-in counts as a CUDA build of llama.cpp: its folder has ggml-cuda.dll.
        // The published host carries its runtime, so its files are linked rather than copied where the volume allows it.
        var cudaBuild = Directory.CreateDirectory(Path.Combine(folder, "cuda-build")).FullName;
        foreach (var file in Directory.GetFiles(AppContext.BaseDirectory))
        {
            var linked = Path.Combine(cudaBuild, Path.GetFileName(file));
            if (!CreateHardLink(linked, file, 0)) File.Copy(file, linked);
        }
        File.WriteAllBytes(Path.Combine(cudaBuild, "ggml-cuda.dll"), []);
        var gpuModel = Path.Combine(folder, "gpu.gguf");
        File.WriteAllText(gpuModel, "load-forever\n" + Spoken);
        var onGpu = new Settings { OutputStyle = OutputStyle.LocalPolish, LocalPolishModel = LocalPolishModel.MeetingNotesModel, MeetingNotesGpuLayers = -1,
            MeetingNotesEnginePath = Path.Combine(cudaBuild, Path.GetFileName(Environment.ProcessPath!)), MeetingNotesModelPath = gpuModel };
        var gpuAsked = LocalRewriter.TryStartPolishEarly(onGpu);
        await WaitAsync(() => exits.Running.Contains(gpuModel), 30);
        var loadingOnGpu = exits.Running.SequenceEqual([gpuModel]) && LocalRewriter.Running == LocalRewriter.PolishTask;
        var freeing = System.Diagnostics.Stopwatch.StartNew();
        await LocalRewriter.FreeGpuAsync(CancellationToken.None);
        var freedSeconds = freeing.Elapsed.TotalSeconds;
        var runningAfterFree = exits.Running;
        await WaitAsync(() => exits.Running.Length == 0, 15);
        check(LocalRewriter.PolishRunsOnGpu(onGpu) && gpuAsked && loadingOnGpu && runningAfterFree.Length == 0 && LocalRewriter.Running is null && freedSeconds >= StandInExitSeconds * 0.9,
            $"before a meeting's final pass the GPU is freed of a Local polish server an early start still loads there: it stops before the final pass goes on ({freedSeconds:0.0} s for a {StandInExitSeconds} s exit; loading before {loadingOnGpu}; running after {runningAfterFree.Length})");
    }

    // The early start as the window's timer runs it (DictationController.StartPolishEarly), with the stored Local polish paths on a stand-in
    // that loads until it is stopped, as no debugger answers it here: a toggle dictation with Local polish starts the server while it
    // records and Escape leaves it loading, the window responsive; Literal mode and a hold-to-talk tap start none.
    private static async Task VerifyPolishStartsWhileRecordingAsync(MainWindow main, string output, Action<bool, string> check)
    {
        var folder = Path.Combine(output, "polish-server-stand-in");
        var servers = Directory.CreateDirectory(Path.Combine(folder, "servers")).FullName;
        var model = Path.Combine(folder, "window.gguf");
        File.WriteAllText(model, "load-forever\nPlease send the report today.");
        string[] Reports() => [.. Directory.GetFiles(servers).Where(report => StandInOf(report) is not null && File.ReadAllText(report) == model)];
        bool StandInRuns() => Reports().Any(report =>
        {
            try { using var process = System.Diagnostics.Process.GetProcessById((int)StandInOf(report)!.Value); return !process.HasExited; }
            catch (ArgumentException) { return false; }
        });
        T Element<T>(string name) where T : class => (T)main.FindName(name);
        var stored = main.SharedSettings.Snapshot();
        var withStandIn = stored.Snapshot();
        withStandIn.LocalRewriteEnginePath = Environment.ProcessPath!; withStandIn.LocalRewriteModelPath = model; withStandIn.LocalPolishModel = LocalPolishModel.PolishModel;
        var styleBefore = stored.OutputStyle;
        var literal = Element<System.Windows.Controls.CheckBox>("Literal");
        // A dictation records until end, given the timer the time to start the server; how many servers started meanwhile.
        async Task<int> Recording(Func<Task> end, ActivationShortcut? held = null, double seconds = 1)
        {
            var before = Reports().Length;
            await main.Dictation.StartAsync(false, held, _ => new HeldBackSource());
            await WaitAsync(() => Reports().Length > before || !main.Dictation.IsRecording, seconds);
            await end();
            await Task.Delay(150);
            return Reports().Length - before;
        }
        try
        {
            main.SharedSettings.SaveAs(withStandIn); main.Workspace.RefreshSpeechEngine();
            Element<System.Windows.Controls.RadioButton>("OutputLocal").IsChecked = true; await Task.Delay(150);
            literal.IsChecked = true; await Task.Delay(100);
            var inLiteralMode = await Recording(main.Dictation.CancelAsync);
            literal.IsChecked = false;
            Element<System.Windows.Controls.RadioButton>("HoldToTalkOption").IsChecked = true;
            var onTap = await Recording(main.Dictation.CancelAsync, new ActivationShortcut(0, 0x77));
            Element<System.Windows.Controls.RadioButton>("ToggleOption").IsChecked = true;
            double escapeGap = -1; var loadingAfterEscape = false;
            var inToggle = await Recording(async () =>
            {
                using var watchdog = new DispatcherWatchdog();
                await main.Dictation.CancelAsync();
                await Task.Delay(300);
                escapeGap = watchdog.LongestGap;
                loadingAfterEscape = StandInRuns() && LocalRewriter.Running == LocalRewriter.PolishTask && !main.Dictation.IsRecording && !main.Dictation.IsBusy;
            }, seconds: 5);
            check(!LocalRewriter.PolishRunsOnGpu(withStandIn) && inLiteralMode == 0 && onTap == 0 && inToggle == 1 && loadingAfterEscape && escapeGap is >= 0 and < ResponsiveBound,
                $"the window's timer starts the Local polish server while a toggle dictation records, and Escape cancels the dictation and leaves the server loading with the window responsive (longest gap {escapeGap:0.00} s); Literal mode and a hold-to-talk tap start none (started: toggle {inToggle}, Literal {inLiteralMode}, tap {onTap})");
        }
        finally
        {
            // Quit's stop, without the lock: the start then fails and releases it.
            LocalRewriter.Shutdown();
            await WaitAsync(() => LocalRewriter.Running is null && !StandInRuns(), 15);
            literal.IsChecked = stored.LiteralMode;
            Element<System.Windows.Controls.RadioButton>(stored.ShortcutBehavior == ShortcutBehavior.HoldToTalk ? "HoldToTalkOption" : "ToggleOption").IsChecked = true;
            Element<System.Windows.Controls.RadioButton>(styleBefore switch { OutputStyle.Exact => "OutputExact", OutputStyle.Concise => "OutputConcise", OutputStyle.LocalPolish => "OutputLocal", _ => "OutputClean" }).IsChecked = true;
            main.SharedSettings.SaveAs(stored); main.Workspace.RefreshSpeechEngine(); await Task.Delay(150);
        }
        await StoredAsync(main);
        check(LocalRewriter.Running is null && !StandInRuns() && main.UnsavedPreferenceSections.Count == 0 && Settings.Differences(stored, Settings.Load()).Count == 0,
            $"after the check no stand-in runs, the local models are free, the preferences stored are those from before and the window shows them (not stored: {string.Join(", ", main.UnsavedPreferenceSections)}; changed: {string.Join(", ", Settings.Differences(stored, Settings.Load()))})");
    }

    // Debugs every stand-in that reports its start and answers its exit report only after StandInExitSeconds: Windows ends a debugged
    // process only then, so the app's wait for the exit after Kill takes that long. Running names the model of each stand-in that has
    // not ended.
    private sealed class HeldServerExits : IDisposable
    {
        private const uint ExceptionEvent = 1, CreateProcessEvent = 3, ExitProcessEvent = 5, LoadDllEvent = 6;
        private const uint Continue = 0x00010002, ExceptionNotHandled = 0x80010001, Breakpoint = 0x80000003, Wow64Breakpoint = 0x4000001F;
        private readonly string servers;
        private readonly HashSet<string> seen = [];
        private readonly ConcurrentDictionary<uint, string> running = new();
        private readonly Thread debugger;
        private volatile bool disposed, holdingExit;
        public HeldServerExits(string servers)
        {
            this.servers = servers;
            debugger = new Thread(DebugStandIns) { IsBackground = true, Name = "Stand-in llama-server debugger" };
            debugger.Start();
        }
        public string[] Running => [.. running.Values.Order(StringComparer.Ordinal)];
        public bool HoldingExit => holdingExit;
        public void Dispose() { disposed = true; debugger.Join(); }
        // Debugging belongs to the thread that attached: it waits for the events and answers them. When it ends, the stand-ins are
        // detached and run on.
        private void DebugStandIns()
        {
            // DEBUG_EVENT on x64: the event code, process and thread at 0, 4 and 8, the event's own fields from 16.
            var debugEvent = new byte[176];
            while (!disposed)
            {
                foreach (var report in Directory.GetFiles(servers))
                    if (seen.Add(report) && StandInOf(report) is { } standIn && DebugActiveProcess(standIn))
                    {
                        DebugSetProcessKillOnExit(false);
                        running[standIn] = File.ReadAllText(report);
                    }
                if (!WaitForDebugEvent(debugEvent, 50)) continue;
                var code = BitConverter.ToUInt32(debugEvent, 0);
                var processId = BitConverter.ToUInt32(debugEvent, 4);
                var threadId = BitConverter.ToUInt32(debugEvent, 8);
                var status = Continue;
                if (code == ExceptionEvent && BitConverter.ToUInt32(debugEvent, 16) is not (Breakpoint or Wow64Breakpoint)) status = ExceptionNotHandled;
                if (code is CreateProcessEvent or LoadDllEvent && BitConverter.ToInt64(debugEvent, 16) is var file and not 0) CloseHandle((nint)file);
                if (code == ExitProcessEvent)
                {
                    holdingExit = true;
                    Thread.Sleep(TimeSpan.FromSeconds(StandInExitSeconds));
                    running.TryRemove(processId, out _);
                    holdingExit = false;
                }
                ContinueDebugEvent(processId, threadId, status);
            }
        }
    }

    [DllImport("kernel32.dll")] private static extern bool IsDebuggerPresent();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DebugActiveProcess(uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DebugSetProcessKillOnExit(bool killOnExit);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool WaitForDebugEvent(byte[] debugEvent, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ContinueDebugEvent(uint processId, uint threadId, uint status);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CreateHardLink(string fileName, string existingFileName, nint securityAttributes);
}
