using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;

namespace PrivateFlow.Windows;

internal enum BrandState { Idle, Recording, Meeting, Processing }

// All shell and tray sizes share the speech bubble and waveform in a 32-unit coordinate system.
internal static class BrandArt
{
    private static readonly Geometry Bubble = Geometry.Parse("M6,6 H26 A3,3 0 0 1 29,9 V20 A3,3 0 0 1 26,23 H13 L7,28 V23 H6 A3,3 0 0 1 3,20 V9 A3,3 0 0 1 6,6 Z");
    private static readonly double[] Bars = [0, 6, 10, 5, 0];
    private static readonly int[] IconSizes = [16, 20, 24, 32, 40, 48, 64, 256];
    private static readonly Dictionary<(BrandState, int), System.Drawing.Icon> trayCache = new();
    public static BitmapSource WindowIcon { get; } = Render(64);

    public static BitmapSource Render(int size, BrandState state = BrandState.Idle, double phase = 0)
    {
        var visual = new DrawingVisual();
        using (var g = visual.RenderOpen())
        {
            g.PushTransform(new ScaleTransform(size / 32.0, size / 32.0));
            var fill = state switch
            {
                BrandState.Recording => Color.FromRgb(255, 59, 59),
                BrandState.Meeting => Color.FromRgb(255, 139, 66),
                BrandState.Processing => Color.FromRgb(142, 183, 255),
                _ => Color.FromRgb(82, 199, 180)
            };
            g.DrawGeometry(new SolidColorBrush(fill), null, Bubble);
            var ink = new SolidColorBrush(Color.FromRgb(4, 32, 28));
            for (var index = 0; index < Bars.Length; index++)
            {
                var height = state == BrandState.Processing ? 2 + 4 * (1 + Math.Sin(index * 1.4 - phase)) : Bars[index];
                g.DrawRoundedRectangle(ink, null, new Rect(7.8 + index * 3.5, 13.3 - height / 2, 2.4, height + 2.4), 1.2, 1.2);
            }
            if (state is BrandState.Recording or BrandState.Meeting)
            {
                var outline = new System.Windows.Media.Pen(Brushes.White, 1.5);
                if (state == BrandState.Recording) g.DrawEllipse(ink, outline, new System.Windows.Point(26, 7), 4, 4);
                else g.DrawRoundedRectangle(ink, outline, new Rect(21, 3, 9, 8), 1, 1);
            }
            g.Pop();
        }
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    // Vista+ icons may hold PNG frames; one file covers every shell size.
    public static byte[] IconFile(BrandState state = BrandState.Idle, double phase = 0)
    {
        var frames = IconSizes.Select(size =>
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(Render(size, state, phase)));
            using var png = new MemoryStream();
            encoder.Save(png);
            return (size, data: png.ToArray());
        }).ToArray();
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write((short)0); writer.Write((short)1); writer.Write((short)frames.Length);
        var offset = 6 + 16 * frames.Length;
        foreach (var (size, data) in frames)
        {
            writer.Write((byte)(size >= 256 ? 0 : size)); writer.Write((byte)(size >= 256 ? 0 : size));
            writer.Write((byte)0); writer.Write((byte)0); writer.Write((short)1); writer.Write((short)32);
            writer.Write(data.Length); writer.Write(offset);
            offset += data.Length;
        }
        foreach (var (_, data) in frames) writer.Write(data);
        writer.Flush();
        return output.ToArray();
    }

    public static System.Drawing.Icon TrayIcon(BrandState state, int frame = 0)
    {
        var size = System.Windows.Forms.SystemInformation.SmallIconSize.Width;
        if (trayCache.TryGetValue((state, frame), out var cached)) return cached;
        var icon = new System.Drawing.Icon(new MemoryStream(IconFile(state, frame * .7)), size, size);
        trayCache[(state, frame)] = icon;
        return icon;
    }
}
