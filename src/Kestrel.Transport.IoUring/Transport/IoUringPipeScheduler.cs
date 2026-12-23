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
    private DirectSend? _finishedSends; // linked, because finishing one must not fail for lack of memory
    private const int Running = 0, Parked = 1, Woken = 2; // Parked: it waits and nobody has woken it yet
    private int _loopState;
    private int _ioThreadId;

    /// <summary>The calling thread is the loop. What it schedules itself needs no wake-up.</summary>
    public void MarkIoThread() => Volatile.Write(ref _ioThreadId, Environment.CurrentManagedThreadId);

    /// <summary>How many items the last drain ran.</summary>
    public int LastDrainedCount { get; private set; }

    /// <summary>True if the queue has work.</summary>
    public bool HasWork => !_queue.IsEmpty || Volatile.Read(ref _finishedSends) != null;

    public override void Schedule(Action<object?> action, object? state)
    {
        _queue.Enqueue((action, state));
        WakeParkedLoop();
    }

    /// <summary>Any thread: the loop sees the result of <paramref name="send"/> when it drains the next time.</summary>
    public void Finish(DirectSend send)
    {
        Link(send);
        WakeParkedLoop();
    }

    private void Link(DirectSend send)
    {
        DirectSend? first = Volatile.Read(ref _finishedSends);
        while (true)
        {
            send.NextFinished = first;
            DirectSend? seen = Interlocked.CompareExchange(ref _finishedSends, send, first);
            if (seen == first)
                return;
            first = seen;
        }
    }

    private void WakeParkedLoop()
    {
        if (Environment.CurrentManagedThreadId == Volatile.Read(ref _ioThreadId))
            return;

        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref _loopState) == Parked && Interlocked.CompareExchange(ref _loopState, Woken, Parked) == Parked)
            wakeIoLoop();
    }

    /// <summary>Any thread: somebody has woken the loop, and it has not run since. Only a hint, it can be over at any moment.</summary>
    public bool IsLoopAboutToRun => Volatile.Read(ref _loopState) == Woken;

    /// <summary>Loop thread, before it waits in the kernel. False: there is work, so it must not wait.</summary>
    public bool TryPark()
    {
        Interlocked.Exchange(ref _loopState, Parked);
        if (!HasWork)
            return true;

        Unpark();
        return false;
    }

    /// <summary>Loop thread, when it runs again. What is scheduled from now on is seen before it waits the next time.</summary>
    public void Unpark() => Volatile.Write(ref _loopState, Running);

    // The loop has completions to handle and commands to follow in between, even if work keeps coming.
    private const int MaxDrained = 1024;

    /// <summary>Loop thread: runs what is queued, but not without end. The loop does not wait while there is more.</summary>
    public void DrainWorkItems()
    {
        int drained = 0;
        LastDrainedCount = 0;
        for (DirectSend? send = Interlocked.Exchange(ref _finishedSends, null); send != null; drained++)
        {
            DirectSend? next = send.NextFinished;
            send.NextFinished = null; // or a connection that stays would keep others that have ended
            try
            {
                send.Complete();
            }
            catch
            {
                // The others must not be forgotten.
                for (send = next; send != null; send = next)
                {
                    next = send.NextFinished;
                    Link(send);
                }
                throw;
            }
            send = next;
        }
        for (int i = 0; i < MaxDrained && _queue.TryDequeue(out var work); i++)
        {
            work.Callback(work.State);
            drained++;
        }
        LastDrainedCount = drained;
    }
}
