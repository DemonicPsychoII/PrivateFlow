namespace PrivateFlow.Core;

// What Windows said about its audio endpoints: one was added, removed, changed its state or became the default; or a property of one
// changed, which audio programs send in bursts of a hundred and more.
public enum DeviceNotification { Endpoint, Property }

// Merges Windows' audio endpoint notifications into few device refreshes, one at a time. An endpoint notification refreshes after
// EndpointDelay, which merges the several notifications one device sends. Property notifications refresh once PropertyQuiet has passed
// without another one, or PropertyLongestWait after the first of them while they go on, and no sooner than PropertyInterval after the
// last refresh began. A notification that arrives while a refresh runs gets a refresh after it, as that one may have read the devices
// before the change.
public sealed class DeviceRefreshSchedule : IDisposable
{
    public static readonly TimeSpan EndpointDelay = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan PropertyQuiet = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan PropertyLongestWait = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan PropertyInterval = TimeSpan.FromSeconds(5);
    private readonly Func<Task> refresh;
    private readonly TimeProvider clock;
    private readonly ITimer timer;
    private readonly Lock gate = new();
    private readonly long created;
    // The first endpoint notification and the first and last property notifications since the last refresh began, as time since the
    // schedule was made on the clock's timestamps, which a correction of the system clock does not move.
    private TimeSpan? firstEndpoint, firstProperty, lastProperty, lastStarted;
    private bool refreshing, disposed;

    // refresh runs on the clock's timer thread; the next one begins once its task has ended.
    public DeviceRefreshSchedule(Func<Task> refresh, TimeProvider clock)
    {
        this.refresh = refresh; this.clock = clock;
        created = clock.GetTimestamp();
        timer = clock.CreateTimer(_ => Run(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public void Notify(DeviceNotification notification)
    {
        lock (gate)
        {
            var now = Now;
            if (notification == DeviceNotification.Endpoint) firstEndpoint ??= now;
            else { firstProperty ??= now; lastProperty = now; }
            Arm();
        }
    }

    private TimeSpan Now => clock.GetElapsedTime(created);

    private TimeSpan? NextRefresh()
    {
        TimeSpan? property = null;
        if (firstProperty is { } firstOfThem && lastProperty is { } last)
        {
            var quiet = last + PropertyQuiet; var longest = firstOfThem + PropertyLongestWait;
            property = quiet < longest ? quiet : longest;
            if (lastStarted is { } started && started + PropertyInterval > property) property = started + PropertyInterval;
        }
        if (firstEndpoint is not { } first) return property;
        var endpoint = first + EndpointDelay;
        return property is { } byProperty && byProperty < endpoint ? byProperty : endpoint;
    }

    private void Arm()
    {
        if (refreshing || disposed || NextRefresh() is not { } next) return;
        var wait = next - Now;
        timer.Change(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private void Run()
    {
        lock (gate)
        {
            if (refreshing || disposed || NextRefresh() is not { } next) return;
            var now = Now;
            // A property notification after the timer was set moved the refresh later.
            if (next > now) { Arm(); return; }
            refreshing = true; lastStarted = now; firstEndpoint = firstProperty = lastProperty = null;
        }
        refresh().ContinueWith(_ => Finish(), TaskContinuationOptions.ExecuteSynchronously);
    }

    private void Finish() { lock (gate) { refreshing = false; Arm(); } }

    public void Dispose()
    {
        lock (gate) disposed = true;
        timer.Dispose();
    }
}
