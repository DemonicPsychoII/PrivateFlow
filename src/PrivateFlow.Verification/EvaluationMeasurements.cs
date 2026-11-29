using System.Diagnostics;
using System.Globalization;
using PrivateFlow.Core;
using PrivateFlow.Windows;

namespace PrivateFlow.Verification;

// What the evaluations measure beside accuracy, without WPF, so the pure checks compile this file too.

internal static class Timing
{
    // The middle value, or the mean of the two middle ones; null without values.
    public static double? Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0) return null;
        var sorted = values.Order().ToArray();
        return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }
}

internal sealed record ChannelSteps(string Channel, double SpeechDetectionSeconds, double LanguageDetectionSeconds, double DecodingSeconds);
internal sealed record FinalPassSteps(double ModelLoadSeconds, IReadOnlyList<ChannelSteps> Channels);

// Times the steps of one final pass from the outside. The pass reports each step it enters: "Loading the model …", then per channel
// "Detecting speech · microphone" before and after each block, "Detecting languages · …" before each stretch of speech and
// "Transcribing · …" after each decoded run. Decoding begins once the last stretch has its language, which no step reports; the speech
// worker reads its clock once after every answer, so the answer just before the first "Transcribing" is that run's decode, and
// language detection ends with the event before it.
internal sealed class FinalPassTimeline
{
    public const string LoadStep = "Loading the model", SpeechStep = "Detecting speech", LanguageStep = "Detecting languages", DecodeStep = "Transcribing";
    private static readonly Dictionary<string, string> ChannelNames = new() { ["microphone"] = "mic", ["system audio"] = "system" };
    private readonly List<(double Seconds, string? Step)> events = [];

    public void Step(double seconds, string step) { lock (events) events.Add((seconds, step)); }
    public void Answer(double seconds) { lock (events) events.Add((seconds, null)); }

    // Null when the pass loaded no model, as for a meeting without audio.
    public FinalPassSteps? Steps()
    {
        List<(double Seconds, string? Step)> all;
        lock (events) all = [.. events];
        // A retry or the fallback to the speech model starts the pass again with its own load; the last attempt made the transcript.
        var load = all.FindLastIndex(entry => entry.Step?.StartsWith(LoadStep, StringComparison.Ordinal) == true);
        if (load < 0) return null;
        var pass = all[load..];
        double At(int index) => pass[index].Seconds;
        var channels = new List<ChannelSteps>();
        foreach (var channel in pass.Select(entry => ChannelOf(entry.Step)).OfType<string>().Distinct())
        {
            var speech = pass.FindIndex(entry => entry.Step == $"{SpeechStep} · {channel}");
            var language = pass.FindIndex(entry => entry.Step == $"{LanguageStep} · {channel}");
            var firstDecode = pass.FindIndex(entry => entry.Step == $"{DecodeStep} · {channel}");
            var lastDecode = pass.FindLastIndex(entry => entry.Step == $"{DecodeStep} · {channel}");
            if (speech < 0 || firstDecode < 0) continue;
            var name = ChannelNames.GetValueOrDefault(channel, channel);
            // No stretch of speech: no language to detect and no run to decode.
            if (language < 0) { channels.Add(new(name, Round(At(firstDecode) - At(speech)), 0, 0)); continue; }
            var firstRunAnswer = Enumerable.Range(language + 1, Math.Max(0, firstDecode - language - 1)).LastOrDefault(index => pass[index].Step is null, -1);
            var decodeStart = firstRunAnswer > language ? firstRunAnswer - 1 : firstDecode;
            channels.Add(new(name, Round(At(language) - At(speech)), Round(At(decodeStart) - At(language)), Round(At(lastDecode) - At(decodeStart))));
        }
        var firstSpeech = pass.FindIndex(entry => entry.Step?.StartsWith(SpeechStep + " · ", StringComparison.Ordinal) == true);
        return new(firstSpeech < 0 ? 0 : Round(At(firstSpeech) - At(0)), channels);
    }
    // Each step's median over repeated passes, per channel; null without a timed pass.
    public static FinalPassSteps? Median(IReadOnlyList<FinalPassSteps> passes)
    {
        if (passes.Count == 0) return null;
        static double Middle(IEnumerable<double> values) => Round(Timing.Median(values.ToArray()) ?? 0);
        return new(Middle(passes.Select(pass => pass.ModelLoadSeconds)), passes.SelectMany(pass => pass.Channels).GroupBy(channel => channel.Channel)
            .Select(group => new ChannelSteps(group.Key, Middle(group.Select(channel => channel.SpeechDetectionSeconds)), Middle(group.Select(channel => channel.LanguageDetectionSeconds)),
                Middle(group.Select(channel => channel.DecodingSeconds)))).ToArray());
    }
    private static string? ChannelOf(string? step) =>
        step is not null && step.IndexOf(" · ", StringComparison.Ordinal) is var separator and > 0 && step[..separator] is SpeechStep or LanguageStep or DecodeStep ? step[(separator + 3)..] : null;
    private static double Round(double seconds) => Math.Round(Math.Max(0, seconds), 2);
}

// A reference utterance and a transcript row as the meeting evaluation places them; Show marks the show's narration.
internal sealed record ReferenceTurn(string Channel, string Speaker, bool Show, double Start, double End, string MarkedText);
internal sealed record TranscriptRow(string Channel, double Start, double End, string Text);
// OtherChannelRecall is null for an utterance on the microphone, which no other channel carries.
internal sealed record TurnAttribution(double OwnChannelRecall, double? OtherChannelRecall, string Attribution);
// Utterances by where their words were heard. RemotePeople counts the people, not the show, on the system channel; SystemRows are the
// system channel's rows that carry words of a reference utterance, and a row mixes speakers when it carries the words of two or more
// people (RowsMixingPeople), or of two or more voices with the show as one of them (RowsMixingVoices).
internal sealed record AttributionSummary(int Utterances, int RightChannel, int BothChannels, int OtherChannel, int NotHeard, int RemotePeople, int SystemRows, int RowsMixingPeople,
    int RowsMixingVoices);

// Which channel the rows that carry an utterance's words are on, and how many system rows mix remote speakers, who all share the label
// "Remote speaker". The baseline for telling remote speakers apart.
internal static class SpeakerAttribution
{
    public const string RightChannel = "right channel", BothChannels = "both channels", OtherChannel = "other channel", NotHeard = "not heard";
    // At least half of an utterance's words, as the echo removal asks of the system channel.
    private const double HeardShare = 0.5;
    // Row times come from Whisper and may be off by about a second at the edges.
    private const double RowSlack = 1.0;

    public static (IReadOnlyList<TurnAttribution> Turns, AttributionSummary Summary) Measure(IReadOnlyList<ReferenceTurn> references, IReadOnlyList<TranscriptRow> rows)
    {
        var ownRecall = new double[references.Count];
        foreach (var channel in references.Select(reference => reference.Channel).Distinct())
        {
            // In time order on each channel, as the meeting score aligns them.
            var indices = Enumerable.Range(0, references.Count).Where(index => references[index].Channel == channel).OrderBy(index => references[index].Start).ToArray();
            var score = TranscriptScoring.Score(indices.Select(index => references[index].MarkedText).ToArray(), Segments(rows.Where(row => row.Channel == channel)));
            for (var position = 0; position < indices.Length; position++) { var local = position; ownRecall[indices[position]] = score.Errors(utterance => utterance == local).Recall; }
        }
        var turns = new List<TurnAttribution>();
        for (var index = 0; index < references.Count; index++)
        {
            var reference = references[index];
            // Only the microphone hears another channel: the loudspeakers leak into it, and the echo removal keeps a row it cannot tell
            // from the person's own speech. The microphone rows at a remote utterance's time are checked when together they cover at least
            // half of it, so an echo split over several rows still counts.
            var atItsTime = rows.Where(row => row.Channel == "mic" && Overlap(row.Start, row.End, reference.Start, reference.End) > 0).ToArray();
            var covered = atItsTime.Sum(row => Overlap(row.Start, row.End, reference.Start, reference.End)) >= HeardShare * (reference.End - reference.Start);
            double? otherRecall = reference.Channel == "mic" ? null : TranscriptScoring.Score([reference.MarkedText], Segments(covered ? atItsTime : [])).Errors().Recall;
            bool own = ownRecall[index] >= HeardShare, other = otherRecall >= HeardShare;
            turns.Add(new(Math.Round(ownRecall[index], 3), otherRecall is { } recall ? Math.Round(recall, 3) : null,
                own && other ? BothChannels : own ? RightChannel : other ? OtherChannel : NotHeard));
        }
        var remote = references.Where(reference => reference.Channel == "system").ToArray();
        int systemRows = 0, mixingPeople = 0, mixingVoices = 0;
        foreach (var row in rows.Where(row => row.Channel == "system"))
        {
            var nearby = remote.Where(reference => reference.End >= row.Start - RowSlack && reference.Start <= row.End + RowSlack).OrderBy(reference => reference.Start).ToArray();
            if (nearby.Length == 0) continue;
            var score = TranscriptScoring.Score(nearby.Select(reference => reference.MarkedText).ToArray(), Segments([row]));
            // A speaker is in the row with two matched words, or every word of a shorter utterance, so one shared word does not count.
            var voices = nearby.Where((reference, position) => score.Errors(utterance => utterance == position) is var words
                && words.ReferenceWords - words.Substitutions - words.Deletions >= Math.Min(2, Math.Max(1, words.ReferenceWords))).ToArray();
            if (voices.Length == 0) continue;
            systemRows++;
            if (voices.Where(voice => !voice.Show).Select(voice => voice.Speaker).Distinct().Count() >= 2) mixingPeople++;
            if (voices.Select(voice => voice.Show ? "" : voice.Speaker).Distinct().Count() >= 2) mixingVoices++;
        }
        return (turns, new(turns.Count, turns.Count(turn => turn.Attribution == RightChannel), turns.Count(turn => turn.Attribution == BothChannels),
            turns.Count(turn => turn.Attribution == OtherChannel), turns.Count(turn => turn.Attribution == NotHeard),
            remote.Where(reference => !reference.Show).Select(reference => reference.Speaker).Distinct().Count(), systemRows, mixingPeople, mixingVoices));
    }
    private static TranscriptSegment[] Segments(IEnumerable<TranscriptRow> rows) => rows.OrderBy(row => row.Start).Select(row => new TranscriptSegment(row.Start, row.End, row.Text)).ToArray();
    private static double Overlap(double firstStart, double firstEnd, double secondStart, double secondEnd) => Math.Max(0, Math.Min(firstEnd, secondEnd) - Math.Max(firstStart, secondStart));
}

// AboveIdleMiB is the peak less the memory in use before the evaluation loaded a model; AboveStartMiB the peak less the memory in use
// when the phase began, which leaves out a model still loaded from before, such as the speech model beside Local polish.
internal sealed record GpuPeak(string Phase, string Model, string Mode, int PeakMiB, int AboveIdleMiB, int AboveStartMiB);
internal sealed record GpuMemoryReport(string Device, int IntervalMilliseconds, int IdleMiB, IReadOnlyList<GpuPeak> Peaks);

// The GPU memory in use, sampled by nvidia-smi's own loop as on 2026-11-17. Windows reports no GPU memory per process (WDDM), so the
// figures are the whole GPU's: anything else on the GPU counts too. Without nvidia-smi nothing is sampled.
internal sealed class GpuMemorySampler : IDisposable
{
    public const int IntervalMilliseconds = 200;
    public sealed class Window(GpuMemorySampler sampler, string phase, string mode, string model) : IDisposable
    {
        public string Phase { get; } = phase;
        public string Mode { get; } = mode;
        public string Model { get; set; } = model;
        public double Start { get; } = sampler.Now;
        public double? End { get; private set; }
        public void Dispose() => End ??= sampler.Now;
    }
    private readonly Process? process;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly List<(double Seconds, int MiB)> samples = [];
    private readonly List<Window> windows = [];
    private string device = "";
    private int? idle;
    private double Now => clock.Elapsed.TotalSeconds;

    private GpuMemorySampler(Process? process) => this.process = process;
    public static GpuMemorySampler Start()
    {
        var start = new ProcessStartInfo("nvidia-smi") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "--query-gpu=name,memory.used", "--format=csv,noheader,nounits", "--id=0", $"--loop-ms={IntervalMilliseconds}" }) start.ArgumentList.Add(argument);
        Process? process;
        try { process = Process.Start(start); }
        catch (System.ComponentModel.Win32Exception) { return new(null); }
        if (process is null) return new(null);
        // The loop runs until it is stopped; tied to this process, it cannot outlive an evaluation that crashes.
        HelperProcessJob.Attach(process);
        var sampler = new GpuMemorySampler(process);
        process.OutputDataReceived += (_, line) => sampler.Add(line.Data);
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine(); process.BeginErrorReadLine();
        return sampler;
    }
    private void Add(string? line)
    {
        if (Parse(line) is not { } sample) return;
        lock (samples) { samples.Add((Now, sample.MiB)); device = sample.Device; }
    }
    // "NVIDIA GeForce RTX 4060 Laptop GPU, 1228"; null for anything else, such as "[N/A]".
    public static (string Device, int MiB)? Parse(string? line) =>
        line is not null && line.LastIndexOf(',') is var comma and > 0 && int.TryParse(line[(comma + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var used) ? (line[..comma].Trim(), used) : null;

    // Takes the memory in use now, before the evaluation loads a model, as the idle level; waits up to two seconds for samples.
    public async Task IdleAsync()
    {
        if (process is null) return;
        for (var wait = 0; wait < 20 && Count < 3; wait++) await Task.Delay(100);
        lock (samples) if (Timing.Median(samples.Select(sample => (double)sample.MiB).ToArray()) is { } middle) idle = (int)Math.Round(middle);
    }
    private int Count { get { lock (samples) return samples.Count; } }
    public Window Measure(string phase, string mode, string model = "")
    {
        var window = new Window(this, phase, mode, model);
        lock (windows) windows.Add(window);
        return window;
    }
    // A final pass that fell back ran the meeting model before the model that finished it, in one window; naming the window for both
    // keeps the meeting model's memory out of the finishing model's own peak.
    public static string PassModels(string finished, string fallback, string meetingModel) => fallback.Length == 0 ? finished : $"{meetingModel} then {finished}";

    public GpuMemoryReport? Report()
    {
        if (process is null || idle is not { } idleMiB) return null;
        List<(double Seconds, int MiB)> taken; List<Window> measured;
        lock (samples) taken = [.. samples];
        lock (windows) measured = [.. windows];
        return Summarize(device, idleMiB, taken, measured.Select(window => (window.Phase, window.Model, window.Mode, window.Start, window.End ?? double.MaxValue)).ToArray());
    }
    // Per phase, model and mode, the highest peak of its windows; a window without a sample is left out.
    public static GpuMemoryReport Summarize(string device, int idleMiB, IReadOnlyList<(double Seconds, int MiB)> samples,
        IReadOnlyList<(string Phase, string Model, string Mode, double Start, double End)> windows)
    {
        var peaks = new List<GpuPeak>();
        foreach (var window in windows)
        {
            var inside = samples.Where(sample => sample.Seconds >= window.Start && sample.Seconds <= window.End).Select(sample => sample.MiB).ToArray();
            if (inside.Length == 0) continue;
            var before = samples.Where(sample => sample.Seconds < window.Start).Select(sample => (int?)sample.MiB).LastOrDefault() ?? inside[0];
            // Memory freed by other work can leave a peak below the idle level or the window's start.
            peaks.Add(new(window.Phase, window.Model, window.Mode, inside.Max(), Math.Max(0, inside.Max() - idleMiB), Math.Max(0, inside.Max() - before)));
        }
        return new(device, IntervalMilliseconds, idleMiB, peaks.GroupBy(peak => (peak.Phase, peak.Model, peak.Mode))
            .Select(group => group.MaxBy(peak => peak.PeakMiB)! with { AboveStartMiB = group.Max(peak => peak.AboveStartMiB) }).ToArray());
    }
    public void Dispose()
    {
        if (process is null) return;
        try { if (!process.HasExited) { process.Kill(); process.WaitForExit(2000); } } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
        process.Dispose();
    }
}
