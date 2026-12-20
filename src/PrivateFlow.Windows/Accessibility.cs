using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using SystemColors = System.Windows.SystemColors;

namespace PrivateFlow.Windows;

// A binding keeps a shared brush live even inside a sealed template or a window already open when the user changes themes.
internal sealed class ContrastBrushExtension : MarkupExtension, INotifyPropertyChanged
{
    public Color Color { get; set; }
    public string Role { get; set; } = "Text";
    public event PropertyChangedEventHandler? PropertyChanged;
    public Color Current => !SystemParameters.HighContrast ? Color : Role switch
    {
        "Surface" => SystemColors.WindowColor,
        "Accent" => SystemColors.HighlightColor,
        "OnAccent" => SystemColors.HighlightTextColor,
        "Link" => SystemColors.HotTrackColor,
        "Selection" => Tint(SystemColors.WindowColor, SystemColors.WindowTextColor),
        _ => SystemColors.WindowTextColor
    };

    private static Color Tint(Color background, Color foreground)
    {
        static byte Channel(byte first, byte second) => (byte)((7 * first + second) / 8);
        return Color.FromRgb(Channel(background.R, foreground.R), Channel(background.G, foreground.G), Channel(background.B, foreground.B));
    }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var brush = new SolidColorBrush();
        BindingOperations.SetBinding(brush, SolidColorBrush.ColorProperty, new System.Windows.Data.Binding(nameof(Current)) { Source = this });
        SystemParameters.StaticPropertyChanged += (_, _) => PropertyChanged?.Invoke(this, new(nameof(Current)));
        return brush;
    }
}

internal static class Announcements
{
    public static void Say(UIElement source, string message, string activity)
    {
        if (message.Length == 0 || !AutomationPeer.ListenerExists(AutomationEvents.Notification)) return;
        UIElementAutomationPeer.CreatePeerForElement(source)?.RaiseNotificationEvent(AutomationNotificationKind.Other,
            AutomationNotificationProcessing.MostRecent, message, activity);
    }
}
