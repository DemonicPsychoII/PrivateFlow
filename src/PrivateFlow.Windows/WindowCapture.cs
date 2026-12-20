using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using PrivateFlow.Core;
using Bitmap = System.Drawing.Bitmap;
using Graphics = System.Drawing.Graphics;
using ImageFormat = System.Drawing.Imaging.ImageFormat;
using PixelFormat = System.Drawing.Imaging.PixelFormat;
using Rectangle = System.Drawing.Rectangle;

namespace PrivateFlow.Windows;

// The screenshot of a mark: the window in front and only that window, read with PrintWindow from what Windows composes for it, so
// windows over it and the rest of the screen are not in the picture. It is saved as PNG in the meeting's folder and sent nowhere.
// Windows Graphics Capture would need the Windows SDK projection in the package; PrintWindow does not, and a window that keeps itself
// out of screenshots is refused before it is read (MeetingMarks.ScreenshotRefusal).
internal static class WindowCapture
{
    // A window that holds up its painting does not hold up the mark: past this, the mark is kept without a picture.
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);
    public const string StillReading = "the window in front of an earlier mark is still being read.";
    // 1 from the start of a read until PrintWindow has returned, also past Limit, so only one window is read at a time.
    private static int reading;

    private static readonly string OwnProcessName = Process.GetCurrentProcess().ProcessName;
    private static readonly string? OwnProduct = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyProductAttribute>(typeof(WindowCapture).Assembly)?.Product;
    // A copy of this program under another file name, such as a renamed portable copy, by the product name in its file's version.
    private static bool? IsThisProduct(uint processId)
    {
        if (string.IsNullOrEmpty(OwnProduct)) return null;
        try
        {
            using var process = Process.GetProcessById((int)processId);
            if (process.MainModule?.FileName is not { } file) return null;
            var product = FileVersionInfo.GetVersionInfo(file).ProductName;
            return string.IsNullOrWhiteSpace(product) ? null : product.Equals(OwnProduct, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or IOException or NotSupportedException or UnauthorizedAccessException) { return null; }
    }
    // What decides whether this window may be captured (MeetingMarks.ScreenshotRefusal) and whether it is still the window that was
    // checked; the verification reads it for its own fixture window, which needs no foreground.
    public static ForegroundWindow Facts(nint window, bool secureDesktop)
    {
        if (window == 0) return new(false, secureDesktop, false, "", false, false, false, 0, 0, false, 0, 0, 0, false);
        var threadId = GetWindowThreadProcessId(window, out var processId);
        var (name, started) = ("", 0L);
        try { using var process = Process.GetProcessById((int)processId); (name, started) = (process.ProcessName, process.StartTime.ToUniversalTime().Ticks); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { }
        // In pixels on every thread, as the picture is read, so the facts at the mark and at the capture compare.
        var previous = SetThreadDpiAwarenessContext(PerMonitorAwareV2);
        var size = GetWindowRect(window, out var bounds) ? (Width: bounds.Right - bounds.Left, Height: bounds.Bottom - bounds.Top) : (Width: 0, Height: 0);
        if (previous != 0) SetThreadDpiAwarenessContext(previous);
        var hidden = !IsWindowVisible(window) || DwmGetWindowAttribute(window, Cloaked, out int cloak, sizeof(int)) == 0 && cloak != 0;
        var excluded = !GetWindowDisplayAffinity(window, out var affinity) || affinity != 0;
        // Another process of this program counts as Private Flow too, such as the message of a second start: it is never captured.
        var own = processId == Environment.ProcessId || name.Equals(OwnProcessName, StringComparison.OrdinalIgnoreCase) ? true : IsThisProduct(processId);
        return new(true, secureDesktop, own == true, own is null ? "" : name, IsIconic(window), hidden, IsHungAppWindow(window), size.Width, size.Height,
            excluded, processId, threadId, started, GetForegroundWindow() == window);
    }
    // The facts of this window now, on the desktop that takes the input now.
    public static ForegroundWindow FactsNow(nint window) => Facts(window, !OnUsersDesktop());

    // Saves the window in front, read now, into file; returns why there is no picture, or null when it is saved.
    public static Task<string?> SaveForegroundAsync(string file) => SaveIfAllowedAsync(GetForegroundWindow(), !OnUsersDesktop(), file);
    // Saves this window into file unless MeetingMarks.ScreenshotRefusal refuses it, as the window in front would be.
    public static Task<string?> SaveIfAllowedAsync(nint window, bool secureDesktop, string file)
    {
        var facts = Facts(window, secureDesktop);
        return MeetingMarks.ScreenshotRefusal(facts) is { } refusal ? Task.FromResult<string?>(refusal) : SaveAsync(window, facts, file);
    }
    // Saves this window as it is now, without the refusals; the verification passes its own fixture window.
    public static Task<string?> SaveAsync(nint window, string file) => SaveAsync(window, FactsNow(window), file);

    // Saves one window into file while it is still the window checked at the mark (MeetingMarks.CaptureRefusal). The picture is read
    // on a thread of its own, not the thread pool, and only a picture read within Limit is written, as a new file (MeetingArchive.WriteNew).
    public static async Task<string?> SaveAsync(nint window, ForegroundWindow checkedAtMark, string file)
    {
        if (Interlocked.Exchange(ref reading, 1) == 1) return StillReading;
        var read = Task.Factory.StartNew(() => { try { return Read(window, checkedAtMark); } finally { Volatile.Write(ref reading, 0); } },
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        if (await Task.WhenAny(read, Task.Delay(Limit)) != read) return "the window in front took too long to be read.";
        var (png, refusal) = await read;
        if (png is null) return refusal;
        await Task.Run(() => MeetingArchive.WriteNew(file, png));
        return null;
    }

    private static (byte[]? Png, string? Refusal) Read(nint window, ForegroundWindow checkedAtMark)
    {
        if (MeetingMarks.CaptureRefusal(checkedAtMark, FactsNow(window)) is { } before) return (null, before);
        var png = Png(window);
        if (MeetingMarks.CaptureRefusal(checkedAtMark, FactsNow(window)) is { } after) return (null, after);
        return png is null ? (null, "the window in front cannot be read.") : (png, null);
    }

    private static byte[]? Png(nint window)
    {
        // The window's own pixels, not the size Windows reports to a process that is not aware of the monitor's scaling.
        var previous = SetThreadDpiAwarenessContext(PerMonitorAwareV2);
        try
        {
            if (!GetWindowRect(window, out var bounds)) return null;
            int width = bounds.Right - bounds.Left, height = bounds.Bottom - bounds.Top;
            if (width <= 0 || height <= 0 || width > 16384 || height > 16384) return null;
            using var picture = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            using (var graphics = Graphics.FromImage(picture))
            {
                var context = graphics.GetHdc();
                try { if (!PrintWindow(window, context, RenderFullContent)) return null; }
                finally { graphics.ReleaseHdc(context); }
            }
            // The window rectangle also holds the invisible resize border around the visible frame, which the picture leaves out.
            var whole = new Rectangle(0, 0, width, height);
            var visible = DwmGetWindowAttribute(window, ExtendedFrameBounds, out WindowRectangle frame, Marshal.SizeOf<WindowRectangle>()) == 0
                ? Rectangle.Intersect(whole, new(frame.Left - bounds.Left, frame.Top - bounds.Top, frame.Right - frame.Left, frame.Bottom - frame.Top)) : whole;
            using var cropped = picture.Clone(visible.Width > 0 && visible.Height > 0 ? visible : whole, picture.PixelFormat);
            using var stream = new MemoryStream();
            cropped.Save(stream, ImageFormat.Png);
            return stream.ToArray();
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException or OutOfMemoryException) { return null; }
        finally { if (previous != 0) SetThreadDpiAwarenessContext(previous); }
    }

    // False on a secure desktop, such as the sign-in screen or a security prompt, and when the input desktop cannot be read.
    internal static bool OnUsersDesktop()
    {
        var desktop = OpenInputDesktop(0, false, DesktopReadObjects);
        if (desktop == 0) return false;
        try
        {
            var name = new char[64];
            return GetUserObjectInformation(desktop, ObjectName, name, name.Length * sizeof(char), out _)
                && new string(name).TrimEnd('\0').Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(desktop); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct WindowRectangle { public int Left, Top, Right, Bottom; }
    private const uint RenderFullContent = 2, DesktopReadObjects = 1;
    private const int ObjectName = 2, ExtendedFrameBounds = 9, Cloaked = 14;
    private static readonly nint PerMonitorAwareV2 = -4;
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out WindowRectangle rectangle);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(nint window);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);
    [DllImport("user32.dll")] private static extern bool PrintWindow(nint window, nint context, uint flags);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(nint handle, int index, [Out] char[] information, int length, out int needed);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out WindowRectangle value, int size);
}
