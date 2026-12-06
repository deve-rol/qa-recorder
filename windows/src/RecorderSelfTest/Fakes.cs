using QARecorder.Core;

namespace QARecorder.SelfTest;

/// <summary>A frame without a picture that counts how it is released.</summary>
public sealed class FakeFrame : IVideoFrame
{
    private static int live;
    private static int doubleDisposed;
    private static int usedAfterDispose;
    private int disposed;

    public static int Live => Volatile.Read(ref live);
    public static int DoubleDisposed => Volatile.Read(ref doubleDisposed);
    public static int UsedAfterDispose => Volatile.Read(ref usedAfterDispose);

    public FakeFrame()
    {
        Interlocked.Increment(ref live);
    }

    public static void Reset()
    {
        live = 0;
        doubleDisposed = 0;
        usedAfterDispose = 0;
    }

    /// <summary>Called by the fake encoder: a real one would read the pixels here.</summary>
    public void Use()
    {
        if (Volatile.Read(ref disposed) != 0) Interlocked.Increment(ref usedAfterDispose);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            Interlocked.Decrement(ref live);
        }
        else
        {
            Interlocked.Increment(ref doubleDisposed);
        }
    }
}

/// <summary>Creates encoders that record what they were asked to do instead of encoding video.</summary>
public sealed class FakeEncoders : ISegmentEncoderFactory
{
    public List<FakeEncoder> Created { get; } = [];
    public TimeSpan FinishDelay { get; set; } = TimeSpan.FromMilliseconds(15);
    public bool Ready { get; set; } = true;
    public bool FailCreate { get; set; }
    public bool FailFinish { get; set; }
    public int? FailWriteAfterFrames { get; set; }

    public ISegmentEncoder Create(string path, EncoderSettings settings)
    {
        if (FailCreate) throw new IOException("Диск недоступен.");
        var encoder = new FakeEncoder(path, this);
        Created.Add(encoder);
        return encoder;
    }

    /// <summary>The encoder of the file that was created under <paramref name="originalName"/>.</summary>
    public FakeEncoder? For(string originalName) =>
        Created.FirstOrDefault(encoder => Path.GetFileName(encoder.Path) == originalName);
}

public sealed class FakeEncoder : ISegmentEncoder
{
    private readonly FakeEncoders owner;

    public string Path { get; }
    public List<TimeSpan> FrameTimes { get; } = [];
    public TimeSpan? End { get; private set; }
    public bool Aborted { get; private set; }

    public FakeEncoder(string path, FakeEncoders owner)
    {
        Path = path;
        this.owner = owner;
        File.WriteAllBytes(path, []);
    }

    public bool IsReadyForFrame => owner.Ready;

    public void WriteFrame(IVideoFrame frame, TimeSpan time)
    {
        if (owner.FailWriteAfterFrames is { } limit && FrameTimes.Count >= limit) throw new IOException("Диск переполнен.");
        ((FakeFrame)frame).Use();
        FrameTimes.Add(time);
    }

    public async Task FinishAsync(TimeSpan end)
    {
        End = end;
        // Like a real encoder: the file is completed a moment later, on another thread.
        await Task.Delay(owner.FinishDelay).ConfigureAwait(false);
        if (owner.FailFinish) throw new IOException("Файл не дописан.");
        File.WriteAllBytes(Path, new byte[FrameTimes.Count * 100]);
    }

    public void Abort()
    {
        Aborted = true;
    }
}
