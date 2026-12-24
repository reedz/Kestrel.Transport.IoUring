using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace Kestrel.Transport.IoUring.Transport;

/// <summary>
/// Runs application continuations on the ThreadPool, handing over what one completion pass produced as a batch. Queueing every
/// continuation by itself wakes a worker for nearly every request. The method is that of .NET 10's socket engine:
/// before a worker starts on an item it makes sure that another worker takes over if there are more, so an item that blocks
/// delays nothing but itself.
/// </summary>
internal sealed class BatchingApplicationScheduler(ILogger logger) : PipeScheduler, IThreadPoolWorkItem
{
    // A worker returns to the pool after this long, so that other users of the pool get their turn.
    private const int QuantumMilliseconds = 15;

    private readonly ConcurrentQueue<(Action<object?> Action, object? State)> _items = new();
    private int _workerRequested; // 1 from asking the pool for a worker until that worker looks at the queue
    private int _loopThreadId;
    private bool _flushOwed; // loop thread only

    /// <summary>From now on, what the calling thread schedules waits for its next <see cref="Flush"/>.</summary>
    public void AttachLoop() => Volatile.Write(ref _loopThreadId, Environment.CurrentManagedThreadId);

    /// <summary>
    /// Any thread: the loop has ended or is stuck. Hands over whatever it still held back; later items are handed over at once.
    /// </summary>
    public void DetachLoop()
    {
        Volatile.Write(ref _loopThreadId, 0);
        EnsureWorker();
    }

    public override void Schedule(Action<object?> action, object? state)
    {
        _items.Enqueue((action, state));
        if (Environment.CurrentManagedThreadId == Volatile.Read(ref _loopThreadId))
            _flushOwed = true;
        else
            EnsureWorker();
    }

    /// <summary>Loop thread: must be called before the loop waits.</summary>
    public void Flush()
    {
        if (!_flushOwed)
            return;

        _flushOwed = false;
        EnsureWorker();
    }

    private void EnsureWorker()
    {
        if (Interlocked.Exchange(ref _workerRequested, 1) == 0)
            System.Threading.ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
    }

    void IThreadPoolWorkItem.Execute()
    {
        // Fully fenced: whoever enqueues from here on either is seen by TryDequeue or asks for another worker.
        Interlocked.Exchange(ref _workerRequested, 0);
        if (!_items.TryDequeue(out var item))
            return;

        // The item may block, or wait for one that is still queued: somebody else has to be on the way.
        if (!_items.IsEmpty)
            EnsureWorker();

        // The pool gives every work item a clean context; so must this.
        ExecutionContext clean = ExecutionContext.Capture()!;
        long started = Environment.TickCount64;
        do
        {
            try
            {
                item.Action(item.State);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "An application callback failed.");
            }
            ExecutionContext.Restore(clean);
            if (SynchronizationContext.Current != null)
                SynchronizationContext.SetSynchronizationContext(null);
        }
        // A handler for AsyncLocal changes can make the restored context dirty again; the pool cleans up after that too.
        while (ReferenceEquals(ExecutionContext.Capture(), clean) &&
            Environment.TickCount64 - started < QuantumMilliseconds &&
            _items.TryDequeue(out item));
    }
}
