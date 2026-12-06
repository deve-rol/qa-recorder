namespace QARecorder.Core;

/// <summary>A rectangle in screen pixels.</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public static PixelRect FromCorners(int x1, int y1, int x2, int y2) =>
        new(Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1));

    public PixelRect Offset(int dx, int dy) => this with { X = X + dx, Y = Y + dy };

    /// <summary>Grown by <paramref name="by"/> on every side.</summary>
    public PixelRect Inflate(int by) => new(X - by, Y - by, Width + 2 * by, Height + 2 * by);

    /// <summary>The common part; an empty rectangle if there is none.</summary>
    public PixelRect Intersect(PixelRect other)
    {
        var left = Math.Max(X, other.X);
        var top = Math.Max(Y, other.Y);
        var right = Math.Min(Right, other.Right);
        var bottom = Math.Min(Bottom, other.Bottom);
        return right > left && bottom > top ? new PixelRect(left, top, right - left, bottom - top) : default;
    }
}

/// <summary>A monitor that is connected right now.</summary>
/// <param name="Id">Stays the same across restarts and replugging; settings refer to the monitor by it.</param>
/// <param name="Name">For people: «DELL U2720Q», or «Экран 2» if the monitor does not tell its name.</param>
/// <param name="Handle">The system handle (HMONITOR); valid until the set of monitors changes.</param>
/// <param name="X">Position and size on the desktop, in screen pixels.</param>
/// <param name="Scaling">Windows display scaling: 1.5 for 150 %.</param>
public sealed record DisplayInfo(string Id, string Name, nint Handle, int X, int Y, int Width, int Height,
                                 double Scaling, bool IsPrimary)
{
    /// <summary>Where the monitor lies on the desktop.</summary>
    public PixelRect Bounds => new(X, Y, Width, Height);
}

/// <summary>A saved <see cref="CaptureRegion"/> matched to a monitor that is connected right now.</summary>
/// <param name="Area">In pixels from the top-left corner of the monitor; never leaves it.</param>
public sealed record ResolvedRegion(DisplayInfo Display, PixelRect Area, bool IsFullScreen)
{
    /// <summary>Anything smaller is a slip of the hand, not a region to record.</summary>
    public const int MinimumSide = 40;

    /// <summary>The same area on the desktop.</summary>
    public PixelRect ScreenRect => Area.Offset(Display.X, Display.Y);

    /// <summary>What the capture is asked for: <c>null</c> follows the whole monitor even if its resolution changes.</summary>
    public PixelRect? CaptureArea => IsFullScreen ? null : Area;
}

/// <summary>What a mouse gesture in the region selector means.</summary>
public enum SelectionKind
{
    /// <summary>A rectangle was dragged out.</summary>
    Region,

    /// <summary>A click without dragging: the whole monitor.</summary>
    WholeDisplay,

    /// <summary>Dragged, but too small to record.</summary>
    TooSmall,
}

public static class Regions
{
    public static CaptureRegion FullScreen(DisplayInfo display) => new()
    {
        DisplayId = display.Id, DisplayName = display.Name,
        X = 0, Y = 0, Width = display.Width, Height = display.Height, IsFullScreen = true,
    };

    /// <summary>What is recorded when nothing was chosen: the whole primary monitor.</summary>
    public static CaptureRegion? Default(IReadOnlyList<DisplayInfo> displays) =>
        (displays.FirstOrDefault(display => display.IsPrimary) ?? displays.FirstOrDefault()) is { } display ? FullScreen(display) : null;

    /// <summary><c>null</c> if the monitor is not connected or the area no longer fits on it.</summary>
    public static ResolvedRegion? Resolve(this CaptureRegion region, IReadOnlyList<DisplayInfo> displays)
    {
        var display = displays.FirstOrDefault(candidate => string.Equals(candidate.Id, region.DisplayId, StringComparison.OrdinalIgnoreCase));
        if (display is null) return null;
        var bounds = new PixelRect(0, 0, display.Width, display.Height);
        var area = region.IsFullScreen ? bounds : new PixelRect(region.X, region.Y, region.Width, region.Height).Intersect(bounds);
        if (area.Width < ResolvedRegion.MinimumSide || area.Height < ResolvedRegion.MinimumSide) return null;
        return new ResolvedRegion(display, area, region.IsFullScreen);
    }

    /// <summary>
    /// Reads a mouse gesture made on <paramref name="display"/>. <paramref name="selection"/> is
    /// what was dragged out, in pixels from the monitor's top-left corner.
    /// </summary>
    public static (SelectionKind Kind, CaptureRegion? Region) FromSelection(DisplayInfo display, PixelRect selection)
    {
        // A hand never clicks without moving a pixel or two; the allowance grows with the scaling.
        var slip = Math.Max(4, (int)Math.Round(4 * display.Scaling));
        if (selection.Width < slip && selection.Height < slip) return (SelectionKind.WholeDisplay, FullScreen(display));

        var area = selection.Intersect(new PixelRect(0, 0, display.Width, display.Height));
        if (area.Width < ResolvedRegion.MinimumSide || area.Height < ResolvedRegion.MinimumSide) return (SelectionKind.TooSmall, null);
        return (SelectionKind.Region, new CaptureRegion
        {
            DisplayId = display.Id, DisplayName = display.Name,
            X = area.X, Y = area.Y, Width = area.Width, Height = area.Height, IsFullScreen = false,
        });
    }

    /// <summary>
    /// Where on the desktop the coloured frame around a region goes: just outside the region where
    /// there is room; along the monitor's edge it overlaps the region.
    /// </summary>
    public static PixelRect FrameRect(ResolvedRegion region, int lineWidth) =>
        region.ScreenRect.Inflate(lineWidth).Intersect(region.Display.Bounds);

    /// <summary>Picture size and bitrate for recording <paramref name="region"/> with the user's settings.</summary>
    public static EncoderSettings EncoderFor(RecorderSettings settings, ResolvedRegion region)
    {
        var (width, height) = EncoderSettings.FrameSize(region.Area.Width, region.Area.Height,
                                                        settings.Scale.Factor(region.Display.Scaling));
        return EncoderSettings.ForQuality(width, height, settings.Fps, settings.Quality);
    }
}
