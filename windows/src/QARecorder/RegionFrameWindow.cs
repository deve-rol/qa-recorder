using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using QARecorder.Core;

namespace QARecorder.App;

internal enum FrameStyle
{
    Recording,
    Paused,
    Preview,
}

/// <summary>
/// A coloured frame drawn just outside the recorded region: red while recording, orange and
/// dashed while paused, blue as a preview of a freshly chosen region. Clicks go through it, it
/// never takes the keyboard, and it is hidden from screen capture, so it never gets into the video.
/// </summary>
internal sealed class RegionFrameWindow : Window
{
    /// <summary>In WPF units; on screen it is thicker by the monitor's scaling.</summary>
    private const double LineWidth = 3;

    private static readonly Brush Red = Frozen(0xE5, 0x34, 0x3A);
    private static readonly Brush Orange = Frozen(0xF5, 0x9E, 0x0B);
    private static readonly Brush Blue = Frozen(0x2F, 0x80, 0xED);
    private static readonly Brush Yellow = Frozen(0xFF, 0xD6, 0x0A);

    private readonly Rectangle outline = new() { StrokeThickness = LineWidth, SnapsToDevicePixels = true };
    private FrameStyle style;
    private int pulses;

    public RegionFrameWindow(ResolvedRegion region, FrameStyle style)
    {
        Region = region;
        this.style = style;
        TargetRect = Regions.FrameRect(region, Math.Max(2, (int)Math.Round(LineWidth * region.Display.Scaling)));
        Title = "QA Recorder — рамка области записи";
        Background = Brushes.Transparent;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        Content = outline;
        Overlay.Attach(this, TargetRect, clickThrough: true, hiddenFromCapture: true, handle => Handle = handle);
        Apply();
    }

    public ResolvedRegion Region { get; }

    /// <summary>Where the frame must be on the desktop, in screen pixels.</summary>
    public PixelRect TargetRect { get; }

    /// <summary>The system window, once it exists.</summary>
    public nint Handle { get; private set; }

    public void SetStyle(FrameStyle updated)
    {
        style = updated;
        Apply();
    }

    /// <summary>Briefly turns the frame yellow: confirmation that a bug was marked.</summary>
    public void Pulse()
    {
        pulses++;
        Apply();
        After(TimeSpan.FromSeconds(1.2), () =>
        {
            pulses--;
            Apply();
        });
    }

    /// <summary>Shows a frame for a moment, e.g. right after a region was chosen.</summary>
    public static void Flash(ResolvedRegion region, double seconds = 1.2)
    {
        var frame = new RegionFrameWindow(region, FrameStyle.Preview);
        frame.Show();
        After(TimeSpan.FromSeconds(seconds), frame.Close);
    }

    private void Apply()
    {
        var (brush, dashed) = pulses > 0
            ? (Yellow, false)
            : style switch
            {
                FrameStyle.Paused => (Orange, true),
                FrameStyle.Preview => (Blue, false),
                _ => (Red, false),
            };
        outline.Stroke = brush;
        // In units of the line width: dashes of 10 with gaps of 6, as in the macOS app.
        outline.StrokeDashArray = dashed ? [10 / LineWidth, 6 / LineWidth] : null;
    }

    private static void After(TimeSpan delay, Action action)
    {
        var timer = new DispatcherTimer { Interval = delay };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            action();
        };
        timer.Start();
    }

    private static Brush Frozen(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }
}
