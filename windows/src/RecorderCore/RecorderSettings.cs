using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QARecorder.Core;

public enum CaptureScale
{
    /// <summary>Divided by the display's scaling (150 %, 200 %…): fewer pixels, text stays readable.</summary>
    Standard,

    /// <summary>Every screen pixel, as on a high-DPI display: sharper, heavier files.</summary>
    Native,
}

public static class CaptureScaleExtensions
{
    /// <summary>
    /// How much the recorded area is shrunk on a display with the given Windows scaling
    /// (1.5 for 150 %). Standard clarity records what the picture would be at 100 %, but only
    /// from 150 % up: at 125 % the saving is small and the text would visibly soften.
    /// </summary>
    public static double Factor(this CaptureScale scale, double displayScaling) =>
        scale == CaptureScale.Standard && displayScaling >= 1.5 ? 1 / displayScaling : 1;
}

/// <summary>
/// Area of one display to record. Stored between launches, so the display is identified by a
/// stable id rather than by its position in the list of monitors.
/// </summary>
public sealed record CaptureRegion
{
    public required string DisplayId { get; init; }
    public required string DisplayName { get; init; }

    /// <summary>In screen pixels, counted from the top-left corner of the display.</summary>
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }

    /// <summary>Whole display: the size is re-read at start, in case the resolution has changed.</summary>
    public bool IsFullScreen { get; init; }
}

/// <summary>User settings. Same options and defaults as the macOS app.</summary>
public sealed class RecorderSettings
{
    public const int MinSegmentMinutes = 1;
    public const int MaxSegmentMinutes = 60;
    public const int MinRetentionDays = 1;
    public const int MaxRetentionDays = 365;
    public static readonly IReadOnlyList<int> FrameRates = [5, 10, 15, 24, 30];

    public string Title { get; set; } = "";

    /// <summary>No default: the user must pick a folder before the first recording.</summary>
    public string? OutputFolderPath { get; set; }

    /// <summary><c>null</c> means the whole primary display.</summary>
    public CaptureRegion? Region { get; set; }

    public int SegmentMinutes { get; set; } = 1;
    public int Fps { get; set; } = 10;
    public CaptureScale Scale { get; set; } = CaptureScale.Standard;
    public QualityPreset Quality { get; set; } = QualityPreset.Standard;
    public bool ShowsCursor { get; set; } = true;
    public bool AutoDeleteEnabled { get; set; } = true;
    public int RetentionDays { get; set; } = 3;

    /// <summary>Brings values typed by hand or read from an old file back into the allowed ranges.</summary>
    public void Normalize()
    {
        Title ??= "";
        if (string.IsNullOrWhiteSpace(OutputFolderPath)) OutputFolderPath = null;
        SegmentMinutes = Math.Clamp(SegmentMinutes, MinSegmentMinutes, MaxSegmentMinutes);
        RetentionDays = Math.Clamp(RetentionDays, MinRetentionDays, MaxRetentionDays);
        if (!FrameRates.Contains(Fps)) Fps = 10;
        if (!Enum.IsDefined(Scale)) Scale = CaptureScale.Standard;
        if (!Enum.IsDefined(Quality)) Quality = QualityPreset.Standard;
        if (Region is { Width: <= 0 } or { Height: <= 0 }) Region = null;
    }
}

/// <summary>Keeps <see cref="RecorderSettings"/> in a JSON file.</summary>
public sealed class SettingsStore(string path)
{
    /// <summary><c>%AppData%\QA Recorder\settings.json</c></summary>
    public static string DefaultPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "QA Recorder", "settings.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public string Path { get; } = path;

    /// <summary>A missing or damaged file gives the defaults: the app must always start.</summary>
    public RecorderSettings Load()
    {
        RecorderSettings? settings = null;
        try
        {
            if (File.Exists(Path))
            {
                settings = JsonSerializer.Deserialize<RecorderSettings>(File.ReadAllText(Path), Json);
            }
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
        }
        settings ??= new RecorderSettings();
        settings.Normalize();
        return settings;
    }

    /// <summary>Writes through a temporary file, so a crash mid-write cannot leave half a file.</summary>
    public void Save(RecorderSettings settings)
    {
        var folder = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
        var temporary = Path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(settings, Json));
        File.Move(temporary, Path, overwrite: true);
    }
}
