using QARecorder.Core;
using QARecorder.Core.Video;
using QARecorder.Win;

namespace QARecorder.Check;

/// <summary>What to record in a check run. Mirrors the app's settings.</summary>
internal sealed record RecordingOptions
{
    public required DisplayInfo Display { get; init; }
    public PixelRect? Area { get; init; }
    public CaptureScale Scale { get; init; } = CaptureScale.Standard;
    public QualityPreset Quality { get; init; } = QualityPreset.Standard;
    public int Fps { get; init; } = 10;
    public bool ShowsCursor { get; init; } = true;
    public double Seconds { get; init; } = 10;
    public double SegmentSeconds { get; init; } = 60;
    public double? BugAtSeconds { get; init; }
    public string Title { get; init; } = "Проверка";
}

internal sealed record RecordingResult(string Folder, EncoderSettings Encoder, string? CaptureDescription, string? EncoderDescription,
                                       IReadOnlyList<SegmentedVideoWriter.Segment> Files, IReadOnlyList<Exception> Errors,
                                       SegmentedVideoWriter.BugMark? Bug, int DroppedFrames);

/// <summary>
/// Records the screen for a while the way the app will: a session folder, files of a fixed
/// length, an optional bug mark. A small stand-in for the recording controller of the app.
/// </summary>
internal static class ScreenRecording
{
    public static async Task<RecordingResult> RunAsync(string root, RecordingOptions options, Action<double>? progress = null)
    {
        var display = options.Display;
        var (sourceWidth, sourceHeight) = options.Area is { } area ? (area.Width, area.Height) : (display.Width, display.Height);
        var (width, height) = EncoderSettings.FrameSize(sourceWidth, sourceHeight, options.Scale.Factor(display.Scaling));
        var encoder = EncoderSettings.ForQuality(width, height, options.Fps, options.Quality);

        var folder = FileNaming.CreateSessionFolder(root, options.Title, DateTime.Now);
        var files = new List<SegmentedVideoWriter.Segment>();
        var errors = new List<Exception>();
        var encoders = new MediaFoundationEncoders();
        var writer = new SegmentedVideoWriter(
            new SegmentedVideoWriter.Configuration
            {
                Directory = folder, Title = options.Title, Encoder = encoder,
                SegmentDuration = TimeSpan.FromSeconds(options.SegmentSeconds),
                KeepAliveInterval = TimeSpan.FromSeconds(5),
            },
            new H264SegmentEncoderFactory(encoders), CaptureEngine.HostTimeNow())
        {
            OnSegmentFinished = segment => { lock (files) files.Add(segment); },
            OnFailure = error => { lock (errors) errors.Add(error); },
        };

        using var engine = new CaptureEngine(writer, encoder);
        engine.OnStreamStopped = error => { lock (errors) errors.Add(error); };
        SegmentedVideoWriter.BugMark? bug = null;
        try
        {
            await engine.StartStreamAsync(new CaptureRequest(display, options.Area, options.Fps, options.ShowsCursor));
            var started = DateTime.UtcNow;
            while (true)
            {
                var elapsed = (DateTime.UtcNow - started).TotalSeconds;
                if (elapsed >= options.Seconds) break;
                if (bug is null && options.BugAtSeconds is { } at && elapsed >= at)
                {
                    bug = await engine.MarkBugAsync();
                }
                progress?.Invoke(elapsed);
                await Task.Delay(200);
            }
        }
        finally
        {
            await engine.StopStreamAsync();
            await engine.WaitForPendingFilesAsync();
        }
        FileNaming.RemoveSessionFolderIfEmpty(folder);
        return new RecordingResult(folder, encoder, engine.CaptureDescription, encoders.LastEncoderDescription,
                                   files.OrderBy(file => file.Index).ToList(), errors, bug, writer.DroppedFrames);
    }
}
