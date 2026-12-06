using System.Collections.Concurrent;

namespace QARecorder.Check;

/// <summary>
/// Runs a piece of asynchronous code so that all of it, after every <c>await</c>, stays on one
/// thread. The application has its interface thread for that; this console program has none, and
/// the recording controller is written to live on a single thread.
/// </summary>
internal sealed class SingleThread : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> queue = [];

    public override void Post(SendOrPostCallback callback, object? state)
    {
        try
        {
            queue.Add((callback, state));
        }
        catch (InvalidOperationException)
        {
            // The run is over; a late callback has nowhere to go.
        }
    }

    /// <summary>Returns when <paramref name="body"/> has finished; its exception, if any, is thrown here.</summary>
    public static void Run(Func<Task> body)
    {
        var previous = Current;
        var context = new SingleThread();
        SetSynchronizationContext(context);
        try
        {
            var task = body();
            _ = task.ContinueWith(_ => context.queue.CompleteAdding(), TaskScheduler.Default);
            foreach (var (callback, state) in context.queue.GetConsumingEnumerable()) callback(state);
            task.GetAwaiter().GetResult();
        }
        finally
        {
            SetSynchronizationContext(previous);
        }
    }
}
