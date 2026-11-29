using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace PrivateFlow.Windows;

// The conversion of any audio to the 16 kHz mono the engine hears, apart from the engine so the pure checks run it as the app does.
public static partial class WhisperEngine
{
    // Read it from the start of a buffer: NAudio's resampler, used for any rate but 16 kHz, filters the start of the buffer it fills
    // whatever offset it is given, which spoils audio below 16 kHz read at an offset.
    internal static ISampleProvider Mono16Khz(ISampleProvider source)
    {
        if (source.WaveFormat.Channels != 1) source = new DownmixProvider(source);
        return source.WaveFormat.SampleRate == 16000 ? source : new WdlResamplingSampleProvider(source, 16000);
    }
}

internal sealed class DownmixProvider(ISampleProvider source) : ISampleProvider
{
    private float[] buffer = [];
    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
    public int Read(float[] output, int offset, int count)
    {
        var channels = source.WaveFormat.Channels;
        if (buffer.Length < count * channels) buffer = new float[count * channels];
        var read = source.Read(buffer, 0, count * channels) / channels;
        for (var i = 0; i < read; i++)
        {
            float sum = 0;
            for (var channel = 0; channel < channels; channel++) sum += buffer[i * channels + channel];
            output[offset + i] = sum / channels;
        }
        return read;
    }
}
