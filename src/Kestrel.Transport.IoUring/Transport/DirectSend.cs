using System;
using System.Collections.Generic;
using System.Threading;
using Kestrel.Transport.IoUring.Native;

namespace Kestrel.Transport.IoUring.Transport;

/// <summary>
/// The sends of a ring that it offers to ThreadPool threads. Used on the ring's thread only.
/// <para>
/// A ring sends inside io_uring_enter, on its own thread: about 40 us for 128 KB. If there is much to send, it falls behind while other
/// processors are idle, and once behind it took up to half a second to catch up (measured at 70% load). So what exceeds a limit in one
/// submission is offered to other threads, which send with a system call as SocketTransport does. That costs more in total, hence not
/// everything. The ring takes back what nobody has begun when it has nothing else to do, or after a while: the ThreadPool's threads may
/// all be blocked.
/// </para>
/// The limit is the number of bytes the ring sends itself in one submission. int.MaxValue: everything. 0: nothing, not even small sends
/// (tests).
/// </summary>
internal sealed class DirectSends(Ring ring, IoUringPipeScheduler scheduler, int limit)
{
    internal const int DefaultLimit = 512 * 1024;
    private const int SmallSend = 16 * 1024; // cheaper than handing it over

    private const int PatientPasses = 64; // some milliseconds

    // More would only wait: so many threads can send at the same time, and as many again are ready for them.
    private static readonly int s_capacity = 2 * Environment.ProcessorCount;
    private readonly List<DirectSend> _open = [];
    // Work items the ThreadPool has not run yet, also those whose sends have been taken back: they must not pile up if it is blocked.
    private int _queued;
    private int _passes;
    private int _waits;

    internal IoUringPipeScheduler Scheduler => scheduler;

    internal long OfferedForTests { get; private set; }
    internal long SentElsewhereForTests { get; private set; }

    /// <summary>Whether the ring has enough to send already. (A poll thread of the kernel is another thread anyway.)</summary>
    internal bool ShouldOffer(int bytes) =>
        limit != int.MaxValue &&
        ring.StagedSendBytes + bytes > limit &&
        (bytes >= SmallSend || limit == 0) &&
        _open.Count < s_capacity &&
        Volatile.Read(ref _queued) < s_capacity &&
        !ring.UsesSqPollThread &&
        !ring.IsSealed;

    internal static int Capacity => s_capacity;

    internal void OnQueueing() => Interlocked.Increment(ref _queued);

    /// <summary>Any thread.</summary>
    internal void OnDequeued() => Interlocked.Decrement(ref _queued);

    internal void OnSentElsewhere() => SentElsewhereForTests++;

    internal void Add(DirectSend send)
    {
        send.Index = _open.Count;
        _open.Add(send);
        ring.DirectSends++;
        OfferedForTests++;
    }

    internal void Remove(DirectSend send)
    {
        DirectSend last = _open[^1];
        _open[send.Index] = last;
        last.Index = send.Index;
        _open.RemoveAt(_open.Count - 1);
        ring.DirectSends--;
    }

    /// <summary>
    /// Once in each pass of the loop. If the ring is about to wait, or has been busy for long, it does what no other thread has begun, but
    /// stops once it has <c>limit</c> bytes (the last send may exceed that). It used to take everything back: if that was much, it was busy
    /// for so long that it had to do most of the next sends as well, and fell behind by up to half a second. True if there was something,
    /// and then there may be more.
    /// </summary>
    internal bool TakeBack(bool idle)
    {
        if (_open.Count == 0)
        {
            _passes = 0;
            return false;
        }

        // Tests that offer everything want both to happen.
        if (idle ? limit == 0 && ++_waits % 2 == 0 : ++_passes < PatientPasses)
            return false;

        _passes = 0;
        int before = _open.Count;
        long taken = 0;
        // Newer ones first, roughly; the ThreadPool begins with the oldest.
        for (int i = before - 1; i >= 0 && (limit == 0 || taken < limit); i--)
            taken += _open[i].TryTakeBack();
        return _open.Count != before;
    }
}

/// <summary>
/// A connection's current send, if it was offered to other threads. Either one of them claims it or the ring takes it back, never both.
/// Whoever has it may use the socket and the memory. A claimed one is a send in flight like any other: until the ring has seen the result,
/// the connection sends nothing else and releases neither the memory nor the descriptor.
/// </summary>
internal sealed unsafe class DirectSend(IoUringConnection connection, int socketFd, DirectSends sends) : IThreadPoolWorkItem
{
    private const int Idle = 0, Offered = 1, Claimed = 2;

    private int _state;
    private void* _data;
    private int _length;
    private bool _isMessage; // _data is a struct msghdr
    private int _result;

    /// <summary>Its place among the open sends of the ring.</summary>
    internal int Index;

    /// <summary>The next one in the scheduler's list of finished sends.</summary>
    internal DirectSend? NextFinished;

    // Test seams: instead of the ThreadPool, and before the system call.
    internal static Action<IThreadPoolWorkItem>? QueueForTests { get; set; }
    internal static Action? SendingForTests { get; set; }

    /// <summary>Another thread may be using the descriptor.</summary>
    internal bool IsOpen => Volatile.Read(ref _state) != Idle;

    /// <summary>Ring's thread. False: the ring has to send it.</summary>
    internal bool TryOffer(void* data, int length, bool isMessage)
    {
        sends.Add(this);
        _data = data;
        _length = length;
        _isMessage = isMessage;
        Volatile.Write(ref _state, Offered);
        sends.OnQueueing(); // should queueing itself fail, there is room for one less from now on
        try
        {
            if (QueueForTests is { } queue)
                queue(this);
            else
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
            return true;
        }
        catch (Exception)
        {
            // The ThreadPool can fail to start a thread after it has queued the send (limit for threads), so one may be sending it already.
            if (Interlocked.CompareExchange(ref _state, Idle, Offered) != Offered)
                return true;
            sends.Remove(this);
            return false;
        }
    }

    /// <summary>
    /// Ring's thread: if no other thread has begun, the connection goes on as if the socket had been full. Returns how many bytes that are.
    /// </summary>
    internal int TryTakeBack()
    {
        if (Interlocked.CompareExchange(ref _state, Idle, Offered) != Offered)
            return 0;
        int length = _length; // the connection may offer its next send
        End(-IoUringConstants.EAGAIN);
        return length;
    }

    void IThreadPoolWorkItem.Execute()
    {
        sends.OnDequeued();
        // It may have been taken back, or even been offered again and be queued twice.
        if (Interlocked.CompareExchange(ref _state, Claimed, Offered) != Offered)
            return;

        try
        {
            SendingForTests?.Invoke();
            // The ring may be stuck and unable to apply an abort, but nothing may be sent after one.
            _result = connection.IsShutDown ? -IoUringConstants.EAGAIN : Libc.SendWithoutWaiting(socketFd, _data, _isMessage ? -1 : _length);
        }
        catch (Exception)
        {
            _result = -IoUringConstants.ENOMEM;
        }

        // An exception would end the process. The result is reported before anything in here can fail.
        try { sends.Scheduler.Finish(this); }
        catch (Exception) { }
    }

    /// <summary>Ring's thread: the other one is done.</summary>
    internal void Complete()
    {
        Volatile.Write(ref _state, Idle);
        if (_result > 0)
            sends.OnSentElsewhere();
        End(_result);
    }

    private void End(int result)
    {
        sends.Remove(this);
        connection.CompleteSend(result);
    }
}
