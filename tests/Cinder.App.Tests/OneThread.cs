using System.Collections.Concurrent;

namespace Cinder.App.Tests;

/// <summary>
/// Runs a test the way the window runs: everything after an await comes back to one thread, in
/// order. Without it a test can see orders of events that the app cannot produce.
/// </summary>
internal sealed class OneThread : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback Call, object? State)> _queue = [];

    public override void Post(SendOrPostCallback d, object? state)
    {
        try
        {
            _queue.Add((d, state));
        }
        catch (InvalidOperationException)
        {
            // The test is over; nobody is left to look at the result.
        }
    }

    public static void Run(Func<Task> test)
    {
        var previous = Current;
        var context = new OneThread();
        SetSynchronizationContext(context);
        try
        {
            var task = test();
            task.ContinueWith(_ => context._queue.CompleteAdding(), TaskScheduler.Default);
            foreach (var (call, state) in context._queue.GetConsumingEnumerable())
            {
                call(state);
            }
            task.GetAwaiter().GetResult();
        }
        finally
        {
            SetSynchronizationContext(previous);
        }
    }
}
