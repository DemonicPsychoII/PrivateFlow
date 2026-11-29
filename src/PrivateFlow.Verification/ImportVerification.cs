using System.IO;
using System.Text.Json;
using NAudio.MediaFoundation;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using PrivateFlow.Core;
using PrivateFlow.Windows;

namespace PrivateFlow.Verification;

// --verify-imports <speech.wav> <report.json> (isolated data folder only): the speech encoded by Windows' Media Foundation into the
// compressed formats Transcribe file and Import recording offer, and resampled to the 8 kHz of a phone call and the 11.025 kHz of a
// voice memo, which reach the engine through the resampler's upsampling. Each is transcribed as a picked file would be and imported as
// Import recording imports it, with all of its length and its final transcript. FLAC goes through the FLAC encoder of Media
// Foundation; .mp4 holds the AAC sound a video recording has; raw .aac (ADTS) has no Media Foundation writer and is not checked.
internal static class ImportVerification
{
    private static readonly Guid FlacSubtype = new("0000f1ac-0000-0010-8000-00aa00389b71");

    public static async Task RunAsync(string speech, string report)
    {
        var results = new List<object>();
        var passed = true;
        var folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(report))!, "imports");
        try
        {
            Directory.CreateDirectory(folder);
            MediaFoundationApi.Startup();
            var settings = Settings.Load();
            var archive = new MeetingArchive(Path.Combine(Settings.Root, "meetings"));
            double speechSeconds;
            using (var reader = new WaveFileReader(speech)) speechSeconds = reader.TotalTime.TotalSeconds;
            // The speech at another rate, as 16-bit PCM.
            IWaveProvider At(WaveFileReader reader, int rate) => new SampleToWaveProvider16(new WdlResamplingSampleProvider(reader.ToSampleProvider(), rate));
            foreach (var (format, encode) in new (string, Action<string>)[]
            {
                (".mp3", file => { using var reader = new WaveFileReader(speech); MediaFoundationEncoder.EncodeToMp3(reader, file, 128000); }),
                (".m4a", file => { using var reader = new WaveFileReader(speech); MediaFoundationEncoder.EncodeToAac(reader, file, 128000); }),
                (".mp4", file => { using var reader = new WaveFileReader(speech); MediaFoundationEncoder.EncodeToAac(reader, file, 128000); }),
                (".wma", file => { using var reader = new WaveFileReader(speech); MediaFoundationEncoder.EncodeToWma(reader, file, 128000); }),
                (".flac", file => { using var reader = new WaveFileReader(speech); using var encoder = new MediaFoundationEncoder(Flac(reader.WaveFormat)); encoder.Encode(file, reader); }),
                ("-8kHz.wav", file => { using var reader = new WaveFileReader(speech); WaveFileWriter.CreateWaveFile(file, At(reader, 8000)); }),
                ("-11kHz.mp3", file => { using var reader = new WaveFileReader(speech); MediaFoundationEncoder.EncodeToMp3(At(reader, 11025), file, 64000); }),
            })
            {
                var file = Path.Combine(folder, "speech" + format);
                string? text = null, importedText = null, error = null; double? importedSeconds = null;
                try
                {
                    encode(file); text = await WhisperEngine.TranscribeFileAsync(file, settings, CancellationToken.None);
                    var imported = await MeetingCapture.ImportAsync(archive, file, settings, "en", false, null, CancellationToken.None);
                    importedSeconds = Math.Round(imported.Chunks.Sum(chunk => chunk.Duration), 3); importedText = string.Join(" ", imported.Segments.Select(segment => segment.Text.Trim()));
                    archive.Delete(imported.Id);
                }
                catch (Exception caught) { error = $"{caught.GetType().Name}: {caught.Message}"; }
                // The generated sentence says "private" and "forty two"; either survives any of these encodings. An encoder adds at most a
                // few frames of padding at the ends.
                static bool Heard(string? said) => said is not null && (said.Contains("private", StringComparison.OrdinalIgnoreCase) || said.Contains("42"));
                var ok = Heard(text) && Heard(importedText) && importedSeconds is { } seconds && Math.Abs(seconds - speechSeconds) < 0.5;
                passed &= ok;
                results.Add(new { format, passed = ok, bytes = File.Exists(file) ? new FileInfo(file).Length : 0, text, importedText, importedSeconds, speechSeconds, error });
            }
        }
        catch (Exception error) { passed = false; results.Add(new { format = "setup", passed = false, error = error.Message }); }
        finally { foreach (var file in Directory.Exists(folder) ? Directory.GetFiles(folder) : []) File.Delete(file); }
        await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { Passed = passed, Formats = results }, new JsonSerializerOptions { WriteIndented = true }));
        WhisperEngine.Shutdown();
        System.Windows.Application.Current.Shutdown(passed ? 0 : 1);
    }

    private static MediaType Flac(WaveFormat format)
    {
        var type = new MediaType();
        type.MajorType = MediaTypes.MFMediaType_Audio;
        type.SubType = FlacSubtype;
        type.SampleRate = format.SampleRate;
        type.ChannelCount = format.Channels;
        type.BitsPerSample = format.BitsPerSample;
        return type;
    }
}
