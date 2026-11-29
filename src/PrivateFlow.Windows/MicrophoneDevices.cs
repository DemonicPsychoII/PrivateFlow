using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using PrivateFlow.Core;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace PrivateFlow.Windows;

internal sealed record MicrophoneDevice(string Id, string Name)
{
    public override string ToString() => Name;
}
// The active microphones and output devices as the pickers list them. The microphones start with the Windows default while one is
// connected; the outputs, whose sound a meeting can record, always do.
internal sealed record AudioEndpoints(IReadOnlyList<MicrophoneDevice> Microphones, IReadOnlyList<MicrophoneDevice> Outputs)
{
    public bool SameAs(AudioEndpoints other) => Microphones.SequenceEqual(other.Microphones) && Outputs.SequenceEqual(other.Outputs);
}
// The app's one listener for Windows' audio endpoint notifications. It merges them (DeviceRefreshSchedule), reads the devices off the
// interface thread and hands the finished lists to it.
internal sealed class MicrophoneDevices : IMMNotificationClient, IDisposable
{
    private readonly MMDeviceEnumerator enumerator = new();
    private readonly Dispatcher dispatcher;
    private readonly DeviceRefreshSchedule schedule;
    private volatile bool disposed;
    // On the interface thread, after notifications; null while Windows offers no audio devices.
    public event Action<AudioEndpoints?>? Changed;
    // Reads the lists for a refresh, off the interface thread; the verification puts a stand-in here.
    internal Func<AudioEndpoints> ReadEndpoints { get; set; } = ReadWithOwnEnumerator;
    public MicrophoneDevices(Dispatcher dispatcher)
    {
        this.dispatcher = dispatcher;
        schedule = new(RefreshAsync, TimeProvider.System);
        enumerator.RegisterEndpointNotificationCallback(this);
    }
    // The lists now, read on the calling thread.
    public AudioEndpoints Read() => Read(enumerator);
    private static AudioEndpoints Read(MMDeviceEnumerator source)
    {
        var microphones = Active(source, DataFlow.Capture);
        if (microphones.Count > 0) microphones.Insert(0, new("", "Follow Windows default microphone"));
        var outputs = Active(source, DataFlow.Render);
        outputs.Insert(0, new("", "Follow Windows default output"));
        return new(microphones, outputs);
    }
    // COM objects made on the interface thread belong to its apartment, so a refresh reads with an enumerator of its own thread.
    private static AudioEndpoints ReadWithOwnEnumerator()
    {
        using var own = new MMDeviceEnumerator();
        return Read(own);
    }
    private static List<MicrophoneDevice> Active(MMDeviceEnumerator source, DataFlow flow)
    {
        var result = new List<MicrophoneDevice>();
        foreach (var device in source.EnumerateAudioEndPoints(flow, DeviceState.Active)) { using (device) result.Add(new(device.ID, device.FriendlyName)); }
        return result;
    }
    public MMDevice Open(string id) => id.Length == 0 ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia) : enumerator.GetDevice(id);
    // The chosen output device while it is connected, otherwise the Windows default; opened here so its name can be kept with the meeting.
    public MMDevice OpenPlayback(string id)
    {
        if (id.Length > 0)
        {
            try
            {
                var chosen = enumerator.GetDevice(id);
                if (chosen.State == DeviceState.Active) return chosen;
                chosen.Dispose();
            }
            catch (COMException) { }
        }
        return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
    }
    // On the schedule's timer thread. The lists go to the interface thread at Background priority, behind a press, its pill and drawing;
    // the next refresh waits until they are shown.
    private Task RefreshAsync()
    {
        AudioEndpoints? endpoints;
        try { endpoints = ReadEndpoints(); }
        catch (COMException) { endpoints = null; }
        var shown = new TaskCompletionSource();
        dispatcher.BeginInvoke(() => { try { if (!disposed) Changed?.Invoke(endpoints); } finally { shown.TrySetResult(); } }, DispatcherPriority.Background);
        return shown.Task;
    }
    private void Notify(DeviceNotification notification) { if (!disposed) schedule.Notify(notification); }
    public void OnDeviceStateChanged(string id, DeviceState state) => Notify(DeviceNotification.Endpoint);
    public void OnDeviceAdded(string id) => Notify(DeviceNotification.Endpoint);
    public void OnDeviceRemoved(string id) => Notify(DeviceNotification.Endpoint);
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string id) { if (flow == DataFlow.Capture) Notify(DeviceNotification.Endpoint); }
    public void OnPropertyValueChanged(string id, PropertyKey key) => Notify(DeviceNotification.Property);
    public void Dispose() { disposed = true; schedule.Dispose(); enumerator.UnregisterEndpointNotificationCallback(this); enumerator.Dispose(); }
}
