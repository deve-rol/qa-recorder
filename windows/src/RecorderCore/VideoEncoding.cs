namespace QARecorder.Core;

/// <summary>
/// One captured picture, already cropped and scaled to the encoder's frame size.
/// <see cref="SegmentedVideoWriter.Append"/> takes ownership: the writer keeps the latest frame
/// (to open the next file with it) and disposes it once a newer one arrives or the file is closed.
/// An encoder that needs a frame beyond <see cref="ISegmentEncoder.WriteFrame"/> keeps its own reference.
/// </summary>
public interface IVideoFrame : IDisposable;

/// <summary>Writes one video file. Created per file by <see cref="ISegmentEncoderFactory"/>.</summary>
public interface ISegmentEncoder
{
    /// <summary>
    /// False while the encoder's queue is full: the writer then drops the frame instead of
    /// stalling the capture.
    /// </summary>
    bool IsReadyForFrame { get; }

    /// <summary>Adds a frame shown from <paramref name="time"/> (counted from the start of the file).</summary>
    void WriteFrame(IVideoFrame frame, TimeSpan time);

    /// <summary>
    /// Ends the file at <paramref name="end"/>: the last frame stays on screen until then. The task
    /// completes when the file is fully on disk and closed, or fails if it could not be written.
    /// </summary>
    Task FinishAsync(TimeSpan end);

    /// <summary>Releases the file without completing it. What is already on disk stays. Never throws.</summary>
    void Abort();
}

public interface ISegmentEncoderFactory
{
    /// <summary>Creates the file at <paramref name="path"/> and gets ready for frames.</summary>
    ISegmentEncoder Create(string path, EncoderSettings settings);
}

public enum WriterFailure
{
    CannotStart,
    AppendFailed,
    FinishFailed,
}

public sealed class WriterException(WriterFailure failure, Exception? inner)
    : Exception(Describe(failure, inner), inner)
{
    public WriterFailure Failure { get; } = failure;

    private static string Describe(WriterFailure failure, Exception? inner)
    {
        var text = failure switch
        {
            WriterFailure.CannotStart => "Не удалось создать видеофайл.",
            WriterFailure.AppendFailed => "Не удалось записать кадр в файл.",
            _ => "Не удалось завершить видеофайл.",
        };
        return inner is null ? text : $"{text} {inner.Message}";
    }
}
