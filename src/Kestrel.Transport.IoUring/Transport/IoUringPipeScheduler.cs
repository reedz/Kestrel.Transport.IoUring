using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Threading;

namespace Kestrel.Transport.IoUring.Transport;

/// <summary>
/// A <see cref="PipeScheduler"/> that schedules work on the IO loop thread.
/// When the application writes to the output pipe and flushes, the pipe's reader
/// continuation is enqueued here and executed on the IO loop thread — not the ThreadPool.
/// This matches the architecture of Kestrel's socket transport IOQueue.
/// </summary>
internal sealed class IoUringPipeScheduler : PipeScheduler
{
    private readonly ConcurrentQueue<Work> _queue = new();
    private readonly Action _wakeIoLoop;
    // 0 = no signal pending, 1 = eventfd write already issued and not yet drained.
    private int _signalPending;

    private int _ioThreadId;

    /// <summary>Marks the calling thread as the IO loop thread; calls to Schedule from this
    /// thread will enqueue work but will NOT write the eventfd (the outer loop drains inline).</summary>
    public void MarkIoThread() => Volatile.Write(ref _ioThreadId, Environment.CurrentManagedThreadId);

    /// <summary>Last drain count — diagnostic only, exposed to logs.</summary>
    public int LastDrainedCount;

    /// <summary>True if the queue has work waiting and we have NOT signalled yet (IO thread can avoid parking).</summary>
    public bool HasWork => !_queue.IsEmpty;

    private readonly struct Work
    {
        public readonly Action<object?> Callback;
        public readonly object? State;

        public Work(Action<object?> callback, object? state)
        {
            Callback = callback;
            State = state;
        }
    }

    public IoUringPipeScheduler(Action wakeIoLoop)
    {
        _wakeIoLoop = wakeIoLoop;
    }

    public override void Schedule(Action<object?> action, object? state)
    {
        _queue.Enqueue(new Work(action, state));

        if (Environment.CurrentManagedThreadId == Volatile.Read(ref _ioThreadId))
            return;

        // Strict CAS coalesce. Only one off-loop producer wins the race
        // to write the eventfd between drains.
        if (Interlocked.Exchange(ref _signalPending, 1) == 0)
        {
            _wakeIoLoop();
        }
    }

    /// <summary>
    /// Drains all queued work items. Called by the IO loop on each iteration.
    /// </summary>
    public void DrainWorkItems()
    {
        // Clear before draining, with a full fence: a producer that still saw the old value skips its wake, so its item
        // must be visible to the drain below. A release store does not order that (Kestrel's IOQueue fences here too).
        Interlocked.Exchange(ref _signalPending, 0);
        int drained = 0;
        while (_queue.TryDequeue(out var work))
        {
            work.Callback(work.State);
            drained++;
        }
        LastDrainedCount = drained;
    }
}
