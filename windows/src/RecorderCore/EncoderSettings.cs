namespace QARecorder.Core;

/// <summary>
/// Quality preset exposed in the UI. Expressed as bits per pixel per frame, so the
/// bitrate scales with the size of the recorded region and the frame rate.
/// </summary>
public enum QualityPreset
{
    Economy,
    Standard,
    High,
}

public static class QualityPresetExtensions
{
    public static double BitsPerPixelPerFrame(this QualityPreset quality) => quality switch
    {
        QualityPreset.Economy => 0.03,
        QualityPreset.High => 0.09,
        _ => 0.05,
    };
}

public sealed record EncoderSettings
{
    public int Width { get; init; }
    public int Height { get; init; }
    public int Fps { get; init; }

    /// <summary>Average bitrate target, bits per second.</summary>
    public int Bitrate { get; init; }

    /// <summary>A keyframe costs as much as dozens of regular frames on screen content, so they are rare.</summary>
    public double KeyframeIntervalSeconds { get; init; } = 30;

    /// <summary>
    /// The file is written in fragments: after a crash everything up to the last fragment stays playable.
    /// </summary>
    public double FragmentIntervalSeconds { get; init; } = 5;

    public EncoderSettings(int width, int height, int fps, int bitrate)
    {
        Width = width;
        Height = height;
        Fps = fps;
        Bitrate = bitrate;
    }

    public static EncoderSettings ForQuality(int width, int height, int fps, QualityPreset quality) =>
        new(width, height, fps, BitrateFor(width, height, fps, quality));

    public static int BitrateFor(int width, int height, int fps, QualityPreset quality)
    {
        var raw = (double)width * height * fps * quality.BitsPerPixelPerFrame();
        return (int)Math.Clamp(raw, 150_000, 8_000_000);
    }

    /// <summary>Upper estimate of disk usage for an hour of continuous on-screen activity.</summary>
    public double MegabytesPerHour => Bitrate * 3600.0 / 8 / 1_000_000;

    /// <summary>
    /// Output frame size for a region of <paramref name="sourceWidth"/> × <paramref name="sourceHeight"/>
    /// screen pixels scaled by <paramref name="scale"/> (1 = as on screen, 0.5 = half for a 200 % display),
    /// clamped to what H.264 hardware encoders accept. Dimensions are even because H.264 stores
    /// colour at half resolution.
    /// </summary>
    public static (int Width, int Height) FrameSize(double sourceWidth, double sourceHeight, double scale)
    {
        var width = Math.Max(sourceWidth * scale, 2);
        var height = Math.Max(sourceHeight * scale, 2);
        var (maxWidth, maxHeight) = width >= height ? (4096.0, 2304.0) : (2304.0, 4096.0);
        var fit = Math.Min(1, Math.Min(maxWidth / width, maxHeight / height));
        width *= fit;
        height *= fit;
        return (Even(width), Even(height));

        static int Even(double value) => Math.Max(2, (int)value & ~1);
    }
}
