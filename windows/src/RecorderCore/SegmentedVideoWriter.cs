namespace QARecorder.Core;

/// <summary>
/// Writes a continuous stream of frames into consecutive MP4 files of a fixed duration.
///
/// Not thread-safe: call every method from one thread at a time (the capture queue). Times are
/// monotonic host-clock timestamps of the frames, as delivered by the screen capture.
///
/// Windows sends a frame only when something on screen changes, so the writer does not rely on
/// frames to cut files: <see cref="Tick"/> closes a file on time even when the screen is static,
/// and each new file opens with the last known image.
///
/// When the screen goes still, <see cref="Tick"/> also repeats the last frame a couple of times:
/// the encoder spends those nearly free frames on sharpening an image that was compressed hard in
/// motion (e.g. text right after scrolling), which otherwise would stay blurry until the next change.
///
/// <see cref="MarkBug"/> marks the file with that moment: «_БАГ» at the end of its name. Files keep
/// their regular length; only stopping the recording cuts one short.
/// </summary>
public sealed class SegmentedVideoWriter
{
    public sealed class Configuration
    {
        public required string Directory { get; init; }
        public required string Title { get; init; }
        public required EncoderSettings Encoder { get; init; }
        public required TimeSpan SegmentDuration { get; init; }

        /// <summary>Tests feed frames faster than real time: wait for the encoder instead of dropping frames.</summary>
        public bool WaitForEncoder { get; init; }

        /// <summary>Repeats of the last frame once the screen goes still, one per second.</summary>
        public int RefinementFrames { get; init; } = 2;

        /// <summary>A mark this early in a file marks the previous file too: the bug most likely started there.</summary>
        public TimeSpan BugLookback { get; init; } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// On a screen that stays still, repeat the last frame this often (after the sharpening
        /// repeats). A repeat costs a few dozen bytes and lets the file on disk keep up with the
        /// clock: after a crash it ends seconds before the crash, not at the last change on screen.
        /// <c>null</c> turns it off.
        /// </summary>
        public TimeSpan? KeepAliveInterval { get; init; }

        /// <summary>
        /// Number of the first file. A session that has to change its picture size (the monitor's
        /// resolution changed) goes on with a new writer; its files continue the numbering.
        /// </summary>
        public int FirstIndex { get; init; } = 1;
    }

    public sealed record Segment(string Path, int Index, TimeSpan Duration, long Bytes, int Frames, bool IsBug);

    /// <summary>Result of <see cref="MarkBug"/>: names the marked files have (or will have once written).</summary>
    /// <param name="CurrentFile">The file being recorded now; it is renamed when it is complete.</param>
    /// <param name="PreviousFile">
    /// The previous file: marked when the mark comes early in the current file, or on its own
    /// while the recording is paused.
    /// </param>
    public readonly record struct BugMark(string? CurrentFile, string? PreviousFile)
    {
        public bool IsEmpty => CurrentFile is null && PreviousFile is null;
    }

    /// <summary>Called on an arbitrary thread once a file is completely written.</summary>
    public Action<Segment>? OnSegmentFinished { get; set; }

    /// <summary>Called on an arbitrary thread. After a failure the writer ignores further frames.</summary>
    public Action<Exception>? OnFailure { get; set; }

    public bool HasFailed { get; private set; }
    public int DroppedFrames { get; private set; }
    public string? CurrentSegmentPath => current?.Path;

    /// <summary>The number the next file will get.</summary>
    public int NextIndex => nextIndex;

    /// <summary>Everything except the lock-guarded bug state is touched only on the writer's thread.</summary>
    private sealed class OpenSegment(string path, int index, ISegmentEncoder encoder, TimeSpan start, TimeSpan end)
    {
        public string Path { get; } = path;
        public int Index { get; } = index;
        public ISegmentEncoder Encoder { get; } = encoder;
        public TimeSpan Start { get; } = start;
        public TimeSpan End { get; } = end;
        public TimeSpan? LastTime { get; set; }
        public int Frames { get; set; }

        /// <summary>Guards <see cref="IsBug"/> and <see cref="WrittenPath"/>: files are finished on other threads.</summary>
        public Lock Gate { get; } = new();
        public bool IsBug { get; set; }

        /// <summary>Where the finished file ended up (with the suffix if it was marked in time).</summary>
        public string? WrittenPath { get; set; }
    }

    /// <summary>How long <see cref="Tick"/> waits past a boundary for late frames before cutting the file itself.</summary>
    private static readonly TimeSpan RotationGrace = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan RefinementPause = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan EncoderWaitLimit = TimeSpan.FromSeconds(10);

    private readonly Configuration config;
    private readonly ISegmentEncoderFactory encoders;
    private readonly Lock pendingGate = new();
    private readonly List<Task> pending = [];
    private OpenSegment? current;
    /// <summary>The last closed file, for a bug mark that comes early in the next one or during a pause.</summary>
    private OpenSegment? previous;
    private int nextIndex;
    private IVideoFrame? lastFrame;
    private TimeSpan lastFrameTime;
    private int refinementsDone;
    private (TimeSpan Host, DateTime Date) reference;

    public SegmentedVideoWriter(Configuration configuration, ISegmentEncoderFactory encoders,
                                TimeSpan referenceHostTime, DateTime? referenceDate = null)
    {
        config = configuration;
        this.encoders = encoders;
        nextIndex = Math.Max(1, configuration.FirstIndex);
        reference = (referenceHostTime, referenceDate ?? DateTime.Now);
    }

    /// <summary>
    /// Maps host time to wall-clock time for file names. Refresh it after a pause: the computer may
    /// have slept or the system clock may have been adjusted meanwhile.
    /// </summary>
    public void SetClockReference(TimeSpan hostTime, DateTime date)
    {
        reference = (hostTime, date);
    }

    /// <summary>Adds a frame captured at <paramref name="time"/>. The writer owns the frame from here on.</summary>
    public void Append(IVideoFrame frame, TimeSpan time)
    {
        if (HasFailed)
        {
            frame.Dispose();
            return;
        }
        if (current is null)
        {
            Open(time, seed: null, firstFrameAt: time);
        }
        while (current is { } open && time >= open.End)
        {
            Rotate(open.End, time, firstFrameAt: time);
        }
        if (current is { } segment)
        {
            Write(frame, time, segment);
        }
        if (HasFailed)
        {
            frame.Dispose();
            return;
        }
        ReplaceLastFrame(frame);
        lastFrameTime = time;
        refinementsDone = 0;
    }

    /// <summary>Call regularly (twice a second is plenty) so files are cut on time on a static screen.</summary>
    public void Tick(TimeSpan now)
    {
        if (HasFailed || current is not { } segment) return;
        if (now >= segment.End + RotationGrace)
        {
            Rotate(segment.End, now, firstFrameAt: null);
            return;
        }
        if (lastFrame is not { } frame || now >= segment.End) return;
        var still = now - lastFrameTime;
        var refine = refinementsDone < config.RefinementFrames;
        if (refine ? still >= RefinementPause : config.KeepAliveInterval is { } interval && still >= interval)
        {
            Write(frame, now, segment);
            lastFrameTime = now;
            if (refine) refinementsDone++;
        }
    }

    /// <summary>Closes the current file at <paramref name="time"/> (pause or stop). The next frame opens a new file.</summary>
    public void CloseSegment(TimeSpan time)
    {
        ReplaceLastFrame(null);
        if (current is not { } segment) return;
        current = null;
        Finish(segment, time);
    }

    /// <summary>
    /// Marks <paramref name="time"/> as the moment of a bug. The file recording it is marked when
    /// complete; its length and the recording are not affected.
    /// </summary>
    public BugMark MarkBug(TimeSpan time)
    {
        if (current is not { } segment)
        {
            // Paused: the last written file is the one that shows the bug.
            return new BugMark(null, previous is null ? null : MarkClosed(previous));
        }
        lock (segment.Gate)
        {
            segment.IsBug = true;
        }
        var previousFile = time - segment.Start < config.BugLookback && previous is not null ? MarkClosed(previous) : null;
        return new BugMark(FileNaming.BugFileName(Path.GetFileName(segment.Path)), previousFile);
    }

    /// <summary>Completes once every file handed to the encoder so far is fully written.</summary>
    public Task WhenIdleAsync()
    {
        lock (pendingGate)
        {
            return Task.WhenAll(pending.ToArray());
        }
    }

    private void Rotate(TimeSpan boundary, TimeSpan now, TimeSpan? firstFrameAt)
    {
        if (current is not { } segment) return;
        current = null;
        Finish(segment, boundary);
        // The next file starts exactly where the previous one ended. If the process was stalled
        // for longer than a whole file, start from now instead of producing empty files.
        var start = now - boundary < config.SegmentDuration ? boundary : now;
        Open(start, lastFrame, firstFrameAt);
    }

    private void Open(TimeSpan start, IVideoFrame? seed, TimeSpan? firstFrameAt)
    {
        var index = nextIndex++;
        var date = reference.Date + (start - reference.Host);
        var path = Path.Combine(config.Directory, FileNaming.SegmentFileName(config.Title, index, date));
        ISegmentEncoder encoder;
        try
        {
            encoder = encoders.Create(path, config.Encoder);
        }
        catch (Exception error)
        {
            Fail(new WriterException(WriterFailure.CannotStart, error));
            return;
        }
        var segment = new OpenSegment(path, index, encoder, start, start + config.SegmentDuration);
        current = segment;
        // Open with the image that is on screen right now, unless a fresh frame lands exactly
        // on the boundary and takes its place.
        if (seed is not null && (firstFrameAt is not { } first || first > start))
        {
            Write(seed, start, segment);
        }
    }

    private void Write(IVideoFrame frame, TimeSpan time, OpenSegment segment)
    {
        var t = time - segment.Start;
        if (t < TimeSpan.Zero || (segment.LastTime is { } last && t <= last)) return;

        var encoder = segment.Encoder;
        try
        {
            if (!encoder.IsReadyForFrame && config.WaitForEncoder)
            {
                var deadline = DateTime.UtcNow + EncoderWaitLimit;
                while (!encoder.IsReadyForFrame && DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(1);
                }
            }
            if (!encoder.IsReadyForFrame)
            {
                DroppedFrames++;
                return;
            }
            encoder.WriteFrame(frame, t);
        }
        catch (Exception error)
        {
            Fail(new WriterException(WriterFailure.AppendFailed, error));
            return;
        }
        segment.LastTime = t;
        segment.Frames++;
    }

    private void Finish(OpenSegment segment, TimeSpan time)
    {
        if (segment.Frames == 0 || segment.LastTime is not { } lastTime)
        {
            segment.Encoder.Abort();
            TryDelete(segment.Path);
            return;
        }
        previous = segment;
        // The last frame stays on screen until the end of the file.
        var oneFrame = TimeSpan.FromSeconds(1.0 / Math.Max(config.Encoder.Fps, 1));
        var end = Max(time - segment.Start, lastTime + oneFrame);
        var task = FinishAsync(segment, end, OnSegmentFinished, OnFailure);
        lock (pendingGate)
        {
            pending.RemoveAll(done => done.IsCompleted);
            pending.Add(task);
        }
    }

    /// <summary>Never faults: failures go to <paramref name="onFailure"/>.</summary>
    private static async Task FinishAsync(OpenSegment segment, TimeSpan end,
                                          Action<Segment>? onFinished, Action<Exception>? onFailure)
    {
        try
        {
            try
            {
                await segment.Encoder.FinishAsync(end).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                onFailure?.Invoke(new WriterException(WriterFailure.FinishFailed, error));
                return;
            }
            string path;
            lock (segment.Gate)
            {
                path = segment.IsBug ? MarkFileAsBug(segment.Path) : segment.Path;
                segment.WrittenPath = path;
            }
            long bytes = 0;
            try
            {
                bytes = new FileInfo(path).Length;
            }
            catch (IOException)
            {
            }
            onFinished?.Invoke(new Segment(path, segment.Index, end, bytes, segment.Frames, path != segment.Path));
        }
        catch (Exception)
        {
            // A throwing callback must not leave WhenIdleAsync() faulted.
        }
    }

    /// <summary>
    /// Marks a file that is already closed; renames it right away if the encoder is done with it,
    /// otherwise the finishing continuation does.
    /// </summary>
    private static string MarkClosed(OpenSegment segment)
    {
        lock (segment.Gate)
        {
            if (!segment.IsBug)
            {
                segment.IsBug = true;
                if (segment.WrittenPath is { } written)
                {
                    segment.WrittenPath = MarkFileAsBug(written);
                }
            }
            return FileNaming.BugFileName(Path.GetFileName(segment.Path));
        }
    }

    /// <summary>Renames a written file to its «_БАГ» name; returns where it ended up.</summary>
    private static string MarkFileAsBug(string path)
    {
        var target = Path.Combine(Path.GetDirectoryName(path) ?? "", FileNaming.BugFileName(Path.GetFileName(path)));
        if (target == path) return path;
        // On Windows a fresh file is often held for a moment by the antivirus or the search
        // indexer, and a rename fails while it is open: retry briefly.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(path, target);
                return target;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (attempt == 5 || !File.Exists(path)) return path;
                Thread.Sleep(100);
            }
        }
    }

    private void Fail(Exception error)
    {
        HasFailed = true;
        // A failed file cannot be completed, but what is already on disk stays.
        current?.Encoder.Abort();
        current = null;
        ReplaceLastFrame(null);
        OnFailure?.Invoke(error);
    }

    private void ReplaceLastFrame(IVideoFrame? frame)
    {
        if (!ReferenceEquals(lastFrame, frame))
        {
            lastFrame?.Dispose();
        }
        lastFrame = frame;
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

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}
