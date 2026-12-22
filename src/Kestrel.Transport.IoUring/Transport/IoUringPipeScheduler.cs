using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Threading;

namespace Kestrel.Transport.IoUring.Transport;

/// <summary>
/// Runs work on the ring's thread: a pipe schedules the transport's side here, for example the send loop when the application
/// flushes. That matches the IOQueue of Kestrel's socket transport.
/// <para>
/// Only a parked loop has to be woken. The loop announces that it is about to wait (<see cref="TryPark"/>) and then looks at the queue
/// once more; a producer enqueues and then looks at the announcement. With a full fence between the two steps on both sides, at
/// least one of them sees the other.
/// </para>
/// </summary>
internal sealed class IoUringPipeScheduler(Action wakeIoLoop) : PipeScheduler
{
    private readonly ConcurrentQueue<(Action<object?> Callback, object? State)> _queue = new();
    private int _parked; // 1 while the loop waits and nobody has woken it yet
    private int _ioThreadId;

    /// <summary>The calling thread is the loop. What it schedules itself needs no wake-up.</summary>
    public void MarkIoThread() => Volatile.Write(ref _ioThreadId, Environment.CurrentManagedThreadId);

    /// <summary>How many items the last drain ran.</summary>
    public int LastDrainedCount { get; private set; }

    /// <summary>True if the queue has work.</summary>
    public bool HasWork => !_queue.IsEmpty;

    public override void Schedule(Action<object?> action, object? state)
    {
        _queue.Enqueue((action, state));
        if (Environment.CurrentManagedThreadId == Volatile.Read(ref _ioThreadId))
            return;

        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref _parked) != 0 && Interlocked.Exchange(ref _parked, 0) != 0)
            wakeIoLoop();
    }

    /// <summary>Loop thread, before it waits in the kernel. False: there is work, so it must not wait.</summary>
    public bool TryPark()
    {
        Interlocked.Exchange(ref _parked, 1);
        if (_queue.IsEmpty)
            return true;

        Unpark();
        return false;
    }

    /// <summary>Loop thread, when it runs again. What is scheduled from now on is seen before it waits the next time.</summary>
    public void Unpark() => Volatile.Write(ref _parked, 0);

    /// <summary>Loop thread: runs everything that is queued.</summary>
    public void DrainWorkItems()
    {
        int drained = 0;
        while (_queue.TryDequeue(out var work))
        {
            work.Callback(work.State);
            drained++;
        }
        LastDrainedCount = drained;
    }
}
