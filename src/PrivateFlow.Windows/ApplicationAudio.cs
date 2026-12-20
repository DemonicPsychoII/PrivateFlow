using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wasapi.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace PrivateFlow.Windows;

internal sealed record AudioApplication(int ProcessId, long Started, string Name)
{
    internal static IEnumerable<AudioApplication> Choices()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348)) yield break;
        foreach (var process in Process.GetProcesses())
        {
            AudioApplication? item = null;
            using (process)
            {
                try
                {
                    if (process.Id != Environment.ProcessId && process.MainWindowHandle != IntPtr.Zero)
                        item = new(process.Id, process.StartTime.ToFileTimeUtc(), process.ProcessName);
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
            }
            if (item != null) yield return item;
        }
    }

    internal Process Open()
    {
        Process process;
        try { process = Process.GetProcessById(ProcessId); }
        catch (ArgumentException) { throw Unavailable(); }
        try
        {
            // Keep the process handle open throughout activation so the id cannot silently select a replacement.
            _ = process.Handle;
            if (process.HasExited || process.StartTime.ToFileTimeUtc() != Started) throw Unavailable();
            return process;
        }
        catch { process.Dispose(); throw; }
    }

    internal InvalidOperationException Unavailable() =>
        new($"{Name} is no longer available. Choose the application again or select an output device.");
}

internal sealed class ApplicationExitedException(string name) : Exception($"{name} exited.");

// Windows process loopback includes the selected process and its descendants across output devices.
internal sealed class ApplicationAudio(AudioApplication application) : IWaveIn
{
    private readonly CancellationTokenSource stop = new();
    public WaveFormat WaveFormat { get; set; } = new(44100, 16, 2);
    public event EventHandler<WaveInEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    [StructLayout(LayoutKind.Sequential)]
    private struct ActivationParameters { public int Type, ProcessId, Mode; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlobVariant { public long Type; public int Size; public IntPtr Data; }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("Mmdevapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void ActivateAudioInterfaceAsync(string path, ref Guid iid, ref BlobVariant parameters,
        IActivateAudioInterfaceCompletionHandler callback, out IActivateAudioInterfaceAsyncOperation operation);

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class Completion : IActivateAudioInterfaceCompletionHandler
    {
        internal readonly TaskCompletionSource<AudioClient> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            try
            {
                operation.GetActivateResult(out var error, out var service);
                Marshal.ThrowExceptionForHR(error);
                var client = new AudioClient((IAudioClient)service);
                if (!Result.TrySetResult(client)) client.Dispose();
            }
            catch (Exception ex) { Result.TrySetException(ex); }
        }
    }

    private async Task<AudioClient> ActivateAsync(CancellationToken token)
    {
        var completion = new Completion();
        var iid = typeof(IAudioClient).GUID;
        var parameters = new ActivationParameters { Type = 1, ProcessId = application.ProcessId, Mode = 0 };
        var size = Marshal.SizeOf<ActivationParameters>();
        var variant = new BlobVariant { Type = 65, Size = size, Data = Marshal.AllocHGlobal(size) };
        try
        {
            Marshal.StructureToPtr(parameters, variant.Data, false);
            ActivateAudioInterfaceAsync(@"VAD\Process_Loopback", ref iid, ref variant, completion, out var operation);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var registration = timeout.Token.Register(() => completion.Result.TrySetCanceled());
            try { return await completion.Result.Task.ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { throw new TimeoutException("Windows could not start application audio. Choose the source again."); }
            finally { GC.KeepAlive(operation); }
        }
        finally { Marshal.FreeHGlobal(variant.Data); }
    }

    private Task captureTask = Task.CompletedTask;
    private int disposed;
    public void StartRecording() => captureTask = Task.Run(() => CaptureAsync(stop.Token));
    private async Task CaptureAsync(CancellationToken token)
    {
        Exception? failure = null;
        try
        {
            using var process = application.Open();
            using var client = await ActivateAsync(token);
            if (process.HasExited) throw application.Unavailable();
            token.ThrowIfCancellationRequested();
            client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.Loopback | AudioClientStreamFlags.AutoConvertPcm,
                2_000_000, 0, WaveFormat, Guid.Empty);
            using var capture = client.AudioCaptureClient;
            client.Start();
            try
            {
                while (!token.IsCancellationRequested)
                {
                    while (!token.IsCancellationRequested && capture.GetNextPacketSize() > 0)
                    {
                        var pointer = capture.GetBuffer(out var frames, out var flags);
                        var bytes = new byte[frames * WaveFormat.BlockAlign];
                        try
                        {
                            if (!flags.HasFlag(AudioClientBufferFlags.Silent)) Marshal.Copy(pointer, bytes, 0, bytes.Length);
                        }
                        finally { capture.ReleaseBuffer(frames); }
                        DataAvailable?.Invoke(this, new WaveInEventArgs(bytes, bytes.Length));
                    }
                    if (process.HasExited) { failure = new ApplicationExitedException(application.Name); break; }
                    await Task.Delay(10, token);
                }
            }
            finally { client.Stop(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { failure = new InvalidOperationException($"Could not record {application.Name}. No other application was selected. {ex.Message}", ex); }
        finally { RecordingStopped?.Invoke(this, new StoppedEventArgs(failure)); }
    }
    public void StopRecording() => stop.Cancel();
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        StopRecording();
        _ = captureTask.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
    }
}
