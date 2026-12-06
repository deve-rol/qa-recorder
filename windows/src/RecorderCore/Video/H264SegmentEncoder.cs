using QARecorder.Core.Mp4;

namespace QARecorder.Core.Video;

/// <summary>One compressed picture as the encoder returns it: an H.264 access unit in Annex B form.</summary>
/// <param name="Sequence">The number given to the picture when it went into the encoder.</param>
public readonly record struct EncodedPicture(long Sequence, byte[] Data);

/// <summary>
/// An H.264 encoder for one video file. The first picture it returns is a keyframe that carries
/// the stream parameters (SPS, PPS); pictures come out in the order they went in.
/// </summary>
public interface IH264Encoder : IDisposable
{
    /// <summary>
    /// Compresses a picture. Whatever is ready (this picture, earlier ones, or nothing yet) is
    /// added to <paramref name="output"/>.
    /// </summary>
    void Encode(Nv12Frame frame, long sequence, List<EncodedPicture> output);

    /// <summary>Hands over the pictures still inside the encoder. Nothing can be encoded afterwards.</summary>
    void Drain(List<EncodedPicture> output);
}

public interface IH264EncoderFactory
{
    IH264Encoder Create(EncoderSettings settings);
}

/// <summary>Writes a video file: pictures go through an <see cref="IH264Encoder"/> into an <see cref="Mp4FileWriter"/>.</summary>
public sealed class H264SegmentEncoder : ISegmentEncoder
{
    private readonly string path;
    private readonly EncoderSettings settings;
    private readonly IH264Encoder encoder;
    private readonly Mp4FileWriter file;
    private readonly Dictionary<long, TimeSpan> times = [];
    private readonly List<EncodedPicture> output = [];
    private long nextSequence;
    private bool closed;

    public H264SegmentEncoder(string path, EncoderSettings settings, IH264EncoderFactory encoders)
    {
        this.path = path;
        this.settings = settings;
        encoder = encoders.Create(settings);
        try
        {
            file = new Mp4FileWriter(path, settings.Width, settings.Height,
                                     TimeSpan.FromSeconds(settings.FragmentIntervalSeconds));
        }
        catch
        {
            encoder.Dispose();
            throw;
        }
    }

    /// <summary>Encoding happens right in <see cref="WriteFrame"/>, so there is never a queue to overflow.</summary>
    public bool IsReadyForFrame => true;

    public void WriteFrame(IVideoFrame frame, TimeSpan time)
    {
        if (frame is not Nv12Frame picture || picture.Width != settings.Width || picture.Height != settings.Height)
        {
            throw new ArgumentException("Кадр не подходит кодировщику по формату или размеру.");
        }
        var sequence = nextSequence++;
        times[sequence] = time;
        encoder.Encode(picture, sequence, output);
        Deliver();
    }

    public Task FinishAsync(TimeSpan end)
    {
        // Completing a file means disk writes: keep them off the capture thread.
        return Task.Run(() =>
        {
            try
            {
                encoder.Drain(output);
                Deliver();
                file.Finish(end);
            }
            catch
            {
                Close();
                if (file.SamplesWritten == 0) TryDelete(path);
                throw;
            }
            Close();
        });
    }

    public void Abort() => Close();

    private void Deliver()
    {
        foreach (var picture in output)
        {
            if (times.Remove(picture.Sequence, out var time))
            {
                file.AddSample(time, H264Bitstream.ToSample(picture.Data));
            }
        }
        output.Clear();
    }

    private void Close()
    {
        if (closed) return;
        closed = true;
        try
        {
            encoder.Dispose();
        }
        catch (Exception)
        {
            // Releasing a failed encoder must not hide the error that made us close.
        }
        file.Dispose();
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }
}

public sealed class H264SegmentEncoderFactory(IH264EncoderFactory encoders) : ISegmentEncoderFactory
{
    public ISegmentEncoder Create(string path, EncoderSettings settings) => new H264SegmentEncoder(path, settings, encoders);
}
