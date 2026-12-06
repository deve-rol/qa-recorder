using System.Collections.Concurrent;
using System.Diagnostics;
using QARecorder.Core;
using static TerraFX.Interop.Windows.Windows;

namespace QARecorder.Win;

/// <summary>What to capture. The picture size comes from the writer's encoder settings.</summary>
/// <param name="Area"><c>null</c> for the whole monitor.</param>
public sealed record CaptureRequest(DisplayInfo Display, PixelRect? Area, int Fps, bool ShowsCursor);

/// <summary>
/// Connects the screen capture to a <see cref="SegmentedVideoWriter"/>. Frames, file rotation and
/// capture state all live on one dedicated thread; the capture can be stopped and started again
/// (pause/resume) while the writer keeps numbering files within the session.
///
/// The thread looks for a new picture once per frame interval, which also caps the frame rate:
/// Windows itself offers pictures as often as the screen changes.
/// </summary>
public sealed class CaptureEngine : IRecordingEngine
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(500);
    /// <summary>A frame timestamp further than this from our clock is not trusted.</summary>
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(1);

    private readonly SegmentedVideoWriter writer;
    private readonly EncoderSettings encoder;
    private readonly BlockingCollection<Action?> commands = [];
    private readonly Thread thread;

    // Touched only on the engine thread.
    private ScreenCapture? capture;
    private TimeSpan frameInterval;
    private TimeSpan nextFrameAt;
    private TimeSpan nextTickAt;
    private TimeSpan latestTime;
    private bool fineTimer;

    /// <summary>
    /// Called on the engine's thread when the capture stops by itself: monitor disconnected,
    /// resolution changed under a selected area, graphics driver restarted. The current file is
    /// already closed; <see cref="StartStreamAsync"/> may be called again.
    /// </summary>
    public Action<Exception>? OnStreamStopped { get; set; }

    /// <summary>How the last capture was set up; for diagnostics.</summary>
    public string? CaptureDescription { get; private set; }

    public int NextFileIndex => writer.NextIndex;

    public CaptureEngine(SegmentedVideoWriter writer, EncoderSettings encoder)
    {
        this.writer = writer;
        this.encoder = encoder;
        thread = new Thread(Run) { Name = "QA Recorder capture", IsBackground = true };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    /// <summary>The monotonic clock frames are stamped with (time since the computer started).</summary>
    public static TimeSpan HostTimeNow() => Stopwatch.GetElapsedTime(0);

    public Task StartStreamAsync(ResolvedRegion region, int fps, bool showsCursor) =>
        StartStreamAsync(new CaptureRequest(region.Display, region.CaptureArea, fps, showsCursor));

    public Task StartStreamAsync(CaptureRequest request) => Post(() =>
    {
        StopCapture();
        capture = new ScreenCapture(request.Display, request.Area, encoder.Width, encoder.Height, request.ShowsCursor);
        CaptureDescription = capture.Description;
        var now = HostTimeNow();
        // File names follow the wall clock: re-anchor it, the computer may have slept meanwhile.
        writer.SetClockReference(now, DateTime.Now);
        frameInterval = TimeSpan.FromSeconds(1.0 / Math.Clamp(request.Fps, 1, 60));
        nextFrameAt = now;
        nextTickAt = now + TickInterval;
        // Windows timers tick every 15.6 ms by default: too coarse for 24 or 30 frames a second.
        if (frameInterval < TimeSpan.FromMilliseconds(60))
        {
            fineTimer = timeBeginPeriod(1) == 0;
        }
        return true;
    });

    /// <summary>Stops capturing and closes the current file. Used for pause and for stop.</summary>
    public Task StopStreamAsync() => Post(() =>
    {
        StopCapture();
        writer.CloseSegment(Later(HostTimeNow()));
        return true;
    });

    public Task<SegmentedVideoWriter.BugMark> MarkBugAsync() => Post(() => writer.MarkBug(HostTimeNow()));

    /// <summary>Waits until every file handed to the encoder is completely written.</summary>
    public async Task WaitForPendingFilesAsync()
    {
        await await Post(writer.WhenIdleAsync).ConfigureAwait(false);
    }

    /// <summary>Stops the engine's thread. Stop the stream first if files must be completed.</summary>
    public void Dispose()
    {
        if (commands.IsAddingCompleted) return;
        commands.Add(null);
        commands.CompleteAdding();
        if (Thread.CurrentThread != thread) thread.Join(TimeSpan.FromSeconds(5));
    }

    private Task<T> Post<T>(Func<T> work)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            commands.Add(() =>
            {
                try
                {
                    completion.SetResult(work());
                }
                catch (Exception error)
                {
                    completion.SetException(error);
                }
            });
        }
        catch (InvalidOperationException)
        {
            completion.SetException(new ObjectDisposedException(nameof(CaptureEngine)));
        }
        return completion.Task;
    }

    private void Run()
    {
        Native.EnsureCom();
        while (true)
        {
            var wait = Timeout.InfiniteTimeSpan;
            if (capture is not null)
            {
                var due = nextFrameAt < nextTickAt ? nextFrameAt : nextTickAt;
                wait = due - HostTimeNow();
                if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
            }
            if (commands.TryTake(out var command, wait))
            {
                if (command is null) break;
                command();
                continue;
            }
            if (capture is null) continue;

            try
            {
                Step();
            }
            catch (Exception error)
            {
                StopCapture();
                writer.CloseSegment(Later(HostTimeNow()));
                OnStreamStopped?.Invoke(error);
            }
        }
        StopCapture();
    }

    private void Step()
    {
        var active = capture!;
        if (active.IsClosed)
        {
            throw new CaptureStoppedException("Монитор отключён или Windows прекратила запись экрана.");
        }
        var now = HostTimeNow();
        if (now >= nextFrameAt)
        {
            nextFrameAt += frameInterval;
            if (nextFrameAt <= now) nextFrameAt = now + frameInterval;
            if (active.TryCapture(out var captured) is { } frame)
            {
                // Windows stamps frames with the same clock as ours; anything else is not believed.
                var time = (captured - now).Duration() <= ClockTolerance ? captured : now;
                writer.Append(frame, Later(time));
            }
        }
        if (now >= nextTickAt)
        {
            nextTickAt = now + TickInterval;
            writer.Tick(Later(HostTimeNow()));
        }
    }

    /// <summary>
    /// The writer wants times that only grow. A frame composed a moment before the last tick
    /// (but picked up after it) is nudged past it instead of being dropped.
    /// </summary>
    private TimeSpan Later(TimeSpan time)
    {
        if (time <= latestTime) time = latestTime + TimeSpan.FromTicks(1);
        latestTime = time;
        return time;
    }

    private void StopCapture()
    {
        capture?.Dispose();
        capture = null;
        if (fineTimer)
        {
            _ = timeEndPeriod(1);
            fineTimer = false;
        }
    }
}
