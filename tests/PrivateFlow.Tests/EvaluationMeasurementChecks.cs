using PrivateFlow.Verification;
using static Harness;

// What the meeting and dictation evaluations measure beside accuracy (src/PrivateFlow.Verification/EvaluationMeasurements.cs), on
// recorded events, rows and samples instead of a real engine.
static class EvaluationMeasurementChecks
{
    public static void VerifyEvaluationMeasurements()
    {
        // A final pass as the app reports it: a failed load and its retry, then the microphone with two stretches of speech (one too
        // short to detect) and two runs, then system audio without speech. null is the worker's clock read after an answer.
        var timeline = new FinalPassTimeline();
        foreach (var (seconds, step) in new (double, string?)[]
        {
            (0.0, "Loading the model large-v3"), (2.0, "Trying again with a fresh speech worker"),
            (3.0, "Loading the model large-v3"), (8.0, null), (8.4, "Detecting speech · microphone"), (8.5, null), (8.6, "Detecting speech · microphone"),
            (8.6, "Detecting languages · microphone"), (9.6, null), (9.6, "Detecting languages · microphone"),
            (11.0, null), (11.0, "Transcribing · microphone"), (12.5, null), (12.5, "Transcribing · microphone"), (12.5, "Transcribing · microphone"),
            (12.6, "Detecting speech · system audio"), (12.7, null), (12.8, "Detecting speech · system audio"), (12.8, "Transcribing · system audio"),
            (12.9, "Saving the transcript"), (14.0, null),
        })
            if (step is null) timeline.Answer(seconds); else timeline.Step(seconds, step);
        var steps = timeline.Steps();
        var microphone = steps?.Channels.FirstOrDefault(channel => channel.Channel == "mic");
        var system = steps?.Channels.FirstOrDefault(channel => channel.Channel == "system");
        Check(steps?.ModelLoadSeconds == 5.4, $"the model load is timed from the last attempt's load to its first speech detection ({steps?.ModelLoadSeconds})");
        Check(microphone == new ChannelSteps("mic", 0.2, 1.0, 2.9),
            $"language detection ends with the event before the first run's answer and decoding runs from there to the channel's last run ({microphone})");
        Check(system == new ChannelSteps("system", 0.2, 0, 0) && steps!.Channels.Count == 2, $"a channel without speech has only speech detection, and the channels keep their order ({system})");
        Check(new FinalPassTimeline().Steps() is null, "a pass that loaded no model has no steps");
        var median = FinalPassTimeline.Median([steps!, steps! with { ModelLoadSeconds = 9, Channels = [new("mic", 0.4, 3, 1)] }, steps! with { ModelLoadSeconds = 6 }]);
        Check(median?.ModelLoadSeconds == 6 && median.Channels[0] == new ChannelSteps("mic", 0.2, 1, 2.9) && median.Channels[1] == system,
            $"repeated passes give each step's median per channel ({median?.ModelLoadSeconds}, {median?.Channels[0]})");
        Check(Timing.Median([3, 1, 2]) == 2 && Timing.Median([4, 1, 3, 2]) == 2.5 && Timing.Median([]) is null, "the median of an odd and an even count, none without values");

        // Two people and the show on the system channel, one person on the microphone who repeats a time the system channel said.
        ReferenceTurn[] references =
        [
            new("system", "Bruno", false, 0, 3, "So we should meet tomorrow at [twelve thirty]."),
            new("mic", "Ana", false, 3.4, 5, "Tomorrow at [twelve thirty], okay."),
            new("system", "Carmen", false, 5.4, 8, "Can you send me the report by [Friday]?"),
            new("system", "Narrator", true, 8.5, 11, "Traffic is slow near exit [twenty-three] tonight."),
            new("system", "Bruno", false, 11.4, 13, "The film starts at [seven forty]."),
            new("system", "Carmen", false, 14, 16, "We need [forty-two] tickets."),
        ];
        TranscriptRow[] rows =
        [
            new("system", 0, 8, "So we should meet tomorrow at 12:30. Can you send me the report by Friday?"),
            new("mic", 3.4, 5, "Tomorrow at 12:30, okay."),
            new("mic", 5.4, 8, "Can you send me the report by Friday?"),
            new("system", 8.5, 13, "Traffic is slow near exit 23 tonight. The film starts at 7:40."),
            new("mic", 14, 16, "We need 42 tickets."),
        ];
        var (turns, summary) = SpeakerAttribution.Measure(references, rows);
        Check(turns.Select(turn => turn.Attribution).SequenceEqual(["right channel", "right channel", "both channels", "right channel", "right channel", "other channel"]),
            $"an utterance is on its own channel, also in a microphone row at its time (an echo kept), only there, or not heard ({string.Join(", ", turns.Select(turn => turn.Attribution))})");
        Check(turns[1].OtherChannelRecall is null && turns[0].OtherChannelRecall == 0,
            "a microphone utterance is checked on its own channel only, so a reply that repeats the system channel's words stays on the microphone");
        Check(summary == new AttributionSummary(6, 4, 1, 1, 0, 2, 2, 1, 2),
            $"the system rows mixing two people and those mixing two voices with the show counted as one ({summary})");
        var (_, apart) = SpeakerAttribution.Measure(references, [.. rows.Where(row => row.Channel == "mic"), new("system", 0, 3, "So we should meet tomorrow at 12:30."),
            new("system", 5.4, 8, "Can you send me the report by Friday?")]);
        Check(apart is { SystemRows: 2, RowsMixingPeople: 0, RowsMixingVoices: 0, NotHeard: 2 }, $"rows of one speaker each mix nobody, and utterances without a row are not heard ({apart})");
        ReferenceTurn[] longTurn = [new("system", "Bruno", false, 0, 10, "The film starts at [seven forty] and we need [forty-two] tickets for the class.")];
        TranscriptRow systemRow = new("system", 0, 10, "The film starts at 7:40 and we need 42 tickets for the class.");
        var (split, _) = SpeakerAttribution.Measure(longTurn, [systemRow, new("mic", 0, 4, "The film starts at 7:40"), new("mic", 5, 9, "and we need 42 tickets for the class.")]);
        var (edge, _) = SpeakerAttribution.Measure(longTurn, [systemRow, new("mic", 9.5, 14, "We need 42 tickets for the class.")]);
        Check(split[0] is { Attribution: "both channels", OtherChannelRecall: 1 } && edge[0] is { Attribution: "right channel", OtherChannelRecall: 0 },
            $"an echo split over microphone rows that each cover less than half of the utterance counts, a row at its edge does not ({split[0]}, {edge[0]})");

        Check(GpuMemorySampler.Parse("NVIDIA GeForce RTX 4060 Laptop GPU, 1228") == ("NVIDIA GeForce RTX 4060 Laptop GPU", 1228)
            && GpuMemorySampler.Parse("NVIDIA GeForce RTX 4060 Laptop GPU, [N/A]") is null && GpuMemorySampler.Parse("") is null && GpuMemorySampler.Parse(null) is null,
            "an nvidia-smi line gives the device and the MiB in use; anything else is skipped");
        var memory = GpuMemorySampler.Summarize("GPU", 1200, [(0.1, 1200), (1.0, 2350), (1.2, 2400), (2.0, 2390), (3.0, 1300), (3.4, 4800), (3.6, 5600), (4.3, 2400), (4.5, 2400), (5.0, 2500),
            (6.0, 5500), (7.0, 800), (7.5, 900)],
            [("dictation", "large-v3-turbo-q8_0", "greedy", 0.5, 2.5), ("final pass", "large-v3", "8 beams", 2.8, 4.0), ("final pass", "large-v3", "8 beams", 5.5, 6.5), ("Local polish", "notes", "polish", 4.4, 5.1),
             ("freed", "none", "greedy", 6.8, 8), ("empty", "none", "greedy", 9, 10)]);
        Check(memory.IdleMiB == 1200 && memory.Peaks.SequenceEqual([new GpuPeak("dictation", "large-v3-turbo-q8_0", "greedy", 2400, 1200, 1200), new GpuPeak("final pass", "large-v3", "8 beams", 5600, 4400, 3210),
            new GpuPeak("Local polish", "notes", "polish", 2500, 1300, 100), new GpuPeak("freed", "none", "greedy", 900, 0, 0)]),
            $"each phase, model and mode keeps its highest peak, above idle and the largest rise above a window's start, never below zero; a window without samples is left out ({string.Join("; ", memory.Peaks)})");
        var fellBack = GpuMemorySampler.Summarize("GPU", 1200, [(1.0, 3000), (2.0, 7000), (3.0, 3100)],
            [("final pass", GpuMemorySampler.PassModels("large-v3-turbo-q8_0", "", "large-v3-q5_0"), "8 beams", 0.5, 1.5),
             ("final pass", GpuMemorySampler.PassModels("large-v3-turbo-q8_0", "The meeting model large-v3-q5_0 failed twice.", "large-v3-q5_0"), "8 beams", 1.5, 3.5)]);
        Check(fellBack.Peaks.Select(peak => (peak.Model, peak.PeakMiB)).SequenceEqual([("large-v3-turbo-q8_0", 3000), ("large-v3-q5_0 then large-v3-turbo-q8_0", 7000)]),
            $"a pass that fell back is named for both models, so the meeting model's peak stays out of the finishing model's ({string.Join("; ", fellBack.Peaks)})");
    }
}
