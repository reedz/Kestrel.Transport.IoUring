using System.Buffers;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Kestrel.Transport.IoUring.Diagnostics;
using Kestrel.Transport.IoUring.Native;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace Kestrel.Transport.IoUring.Transport;

/// <summary>
/// One accepted connection. docs/LIFECYCLE.md is the contract: who owns each pipe end, how receiving and sending end, and
/// what a shutdown does. Members are for the ring's owner (the IO loop thread) unless they say otherwise.
/// </summary>
internal sealed class IoUringConnection : ConnectionContext, IValueTaskSource<int>,
    IConnectionIdFeature,
    IConnectionTransportFeature,
    IConnectionItemsFeature,
    IMemoryPoolFeature,
    IConnectionLifetimeFeature,
    IConnectionEndPointFeature,
    IConnectionSocketFeature
{
    internal enum RecvOutcome
    {
        /// <summary>The data is in the pipe; keep receiving.</summary>
        Continue,

        /// <summary>The pipe is paused; receiving resumes when its flush completes.</summary>
        Deferred,

        /// <summary>Receiving has ended: the input writer is completed.</summary>
        Ended,

        /// <summary>A shutdown was recorded; the listener applies it.</summary>
        Shutdown,
    }

    private const ulong OpTypeMask = 0xFF;
    private const ulong GenerationMask = 0xFFFF;
    private const int GenerationShift = 8;
    private const int ConnectionIdShift = 24;

    public enum OpType : byte { Accept = 0, Recv = 1, Send = 2, Cancel = 3 }

    public static ulong EncodeUserData(long connectionId, ushort generation, OpType opType) =>
        ((ulong)connectionId << ConnectionIdShift) | ((ulong)generation << GenerationShift) | (byte)opType;

    public static (long ConnectionId, ushort Generation, OpType OpType) DecodeUserData(ulong userData) =>
        ((long)(userData >> ConnectionIdShift),
         (ushort)((userData >> GenerationShift) & GenerationMask),
         (OpType)(userData & OpTypeMask));

    private sealed record ShutdownInfo(Exception Reason, bool Reset);

    private readonly long _connectionId;
    private readonly int _socketFd;
    private readonly int _fileIndex; // registered file index, or -1
    private readonly Ring _ring;
    private readonly ILogger _logger;
    private readonly int _receiveBufferSize;
    private readonly MemoryPool<byte>? _memoryPool;
    private readonly ReceiveBudget _receiveBudget;
    private readonly bool _finOnError;
    private readonly Pipe _inputPipe;
    private readonly Pipe _outputPipe;
    // The pair the application was given: middleware may replace Transport, DisposeAsync completes these.
    private readonly DuplexPipe _originalTransport;

    /// <summary>
    /// Generation of this slot's occupant: incremented each time the slot is reused. It is 64-bit and never wraps,
    /// so the listener's control queues (shutdown, receive resubmit, send retry, cancel retry) use it to reject a
    /// request left over from an earlier occupant. Only its low 16 bits fit in a completion's user_data
    /// (<see cref="WireGeneration"/>); that is safe because a slot is reused only after every request of the
    /// previous occupant has completed, so no completion can arrive for a stale occupant.
    /// </summary>
    internal long Generation { get; set; }

    private ushort WireGeneration => (ushort)Generation;

    private Action<long, long>? _requestRecvResubmit;
    private Action<long, long>? _requestSendRetry;
    private Action<long, long>? _requestShutdown;
    private Action<IoUringConnection>? _sendLoopEnded;

    public override string ConnectionId { get; set; }
    public override IFeatureCollection Features { get; }
    public override IDictionary<object, object?> Items
    {
        get => _items ??= new ConnectionItems();
        set => _items = value;
    }
    private IDictionary<object, object?>? _items;
    public override IDuplexPipe Transport { get; set; }
    public override CancellationToken ConnectionClosed { get; set; }

    public int SocketFd => _socketFd;
    public long NumericConnectionId => _connectionId;

    /// <summary>Input pipe pause threshold (SocketTransportOptions.MaxReadBufferSize; 0 = unlimited).</summary>
    internal long InputPauseThreshold { get; }

    /// <summary>Output pipe pause threshold (SocketTransportOptions.MaxWriteBufferSize; 0 = unlimited).</summary>
    internal long OutputPauseThreshold { get; }

    private static long s_connectionOrdinal;

    // Receive buffer of the single-shot path. Null with the provided-buffer ring, where the kernel picks a buffer.
    private readonly byte[]? _pinnedRecvBuf;
    private readonly unsafe byte* _pinnedRecvPtr;

    public IoUringConnection(
        long connectionId,
        int socketFd,
        int fileIndex,
        Ring ring,
        EndPoint? remoteEndPoint,
        EndPoint? localEndPoint,
        int receiveBufferSize,
        IoUringPipeScheduler transportScheduler,
        PipeScheduler applicationScheduler,
        ILogger logger,
        bool useBufferRing = false,
        long? maxReadBufferSize = 1024 * 1024,
        long? maxWriteBufferSize = 64 * 1024,
        MemoryPool<byte>? memoryPool = null,
        ReceiveBudget? receiveBudget = null,
        bool finOnError = false,
        DirectSends? directSends = null)
    {
        _connectionId = connectionId;
        _socketFd = socketFd;
        _fileIndex = fileIndex;
        _ring = ring;
        _logger = logger;
        _receiveBufferSize = receiveBufferSize;
        _memoryPool = memoryPool;
        _receiveBudget = receiveBudget ?? ReceiveBudget.Shared;
        _directSends = directSends;
        _finOnError = finOnError;
        _maxPendingRecvBytes = (int)Math.Min(
            int.MaxValue,
            Math.Max(MinPendingRecvLimitBytes, (long)ring.CqEntries * receiveBufferSize));
        UsingBufferRing = useBufferRing;
        // Process-wide, not the slot/generation pair: that repeats across workers and listeners, and Kestrel logs
        // and correlates by this string.
        ConnectionId = "iouring:" + Interlocked.Increment(ref s_connectionOrdinal).ToString("x");
        RemoteEndPoint = remoteEndPoint;
        LocalEndPoint = localEndPoint;
        ConnectionClosed = _connectionClosedCts.Token;

        if (!useBufferRing)
        {
            _pinnedRecvBuf = GC.AllocateArray<byte>(receiveBufferSize, pinned: true);
            unsafe { fixed (byte* p = _pinnedRecvBuf) _pinnedRecvPtr = p; }
        }

        // Like SocketTransport: MaxReadBufferSize / MaxWriteBufferSize pause the writer, resume at half,
        // and null (or 0) means no limit.
        InputPauseThreshold = maxReadBufferSize ?? 0;
        // The pipe pauses only at a flush, so this is how much more than its limit it can hold: 64 KB with the default of 1 MB.
        _maxUnflushedBytes = InputPauseThreshold == 0 ? 64 * 1024 : (int)Math.Min(64 * 1024, InputPauseThreshold / 16);
        OutputPauseThreshold = maxWriteBufferSize ?? 0;
        _inputPipe = new Pipe(new PipeOptions(
            pool: memoryPool,
            writerScheduler: transportScheduler,
            readerScheduler: applicationScheduler,
            pauseWriterThreshold: InputPauseThreshold,
            resumeWriterThreshold: InputPauseThreshold / 2,
            useSynchronizationContext: false));
        _outputPipe = new Pipe(new PipeOptions(
            pool: memoryPool,
            writerScheduler: applicationScheduler,
            readerScheduler: transportScheduler,
            pauseWriterThreshold: OutputPauseThreshold,
            resumeWriterThreshold: OutputPauseThreshold / 2,
            useSynchronizationContext: false));
        Transport = _originalTransport = new DuplexPipe(_inputPipe.Reader, _outputPipe.Writer);

        var features = new FeatureCollection(initialCapacity: 16);
        features.Set<IConnectionIdFeature>(this);
        features.Set<IConnectionTransportFeature>(this);
        features.Set<IConnectionItemsFeature>(this);
        features.Set<IMemoryPoolFeature>(this);
        features.Set<IConnectionLifetimeFeature>(this);
        features.Set<IConnectionEndPointFeature>(this);
        features.Set<IConnectionSocketFeature>(this);
        Features = features;
    }

    MemoryPool<byte> IMemoryPoolFeature.MemoryPool => _memoryPool ?? MemoryPool<byte>.Shared;

    void IConnectionLifetimeFeature.Abort() => Abort(new ConnectionAbortedException(
        "The connection was aborted by the application via IConnectionLifetimeFeature.Abort()."));

    public void InitializeIoCallbacks(
        Action<long, long> requestRecvResubmit,
        Action<long, long> requestSendRetry,
        Action<long, long> requestShutdown,
        Action<IoUringConnection> sendLoopEnded)
    {
        _requestRecvResubmit = requestRecvResubmit;
        _requestSendRetry = requestSendRetry;
        _requestShutdown = requestShutdown;
        _sendLoopEnded = sendLoopEnded;
    }

    // ── Shutdown ──

    // Written once, by whichever thread shuts the connection down first; everyone else only reads it.
    private ShutdownInfo? _shutdown;

    /// <summary>The owner has applied the shutdown: no more sends, and the wire action has happened.</summary>
    internal bool ShutdownApplied { get; private set; }

    /// <summary>Nothing may be sent or delivered any more, even if the owner has yet to end the TCP connection. Any thread.</summary>
    internal bool IsShutDown => Volatile.Read(ref _shutdown) != null;

    /// <summary>The recorded shutdown resets the peer rather than finishing the stream.</summary>
    internal bool ShutdownResets => Volatile.Read(ref _shutdown)?.Reset == true;

    /// <summary>
    /// Records why the connection ends; the first reason wins. Any thread. Null is a graceful end (FIN), a reason resets the
    /// peer unless FinOnError is set. The owner must then apply it (<see cref="ApplyShutdown"/>).
    /// </summary>
    internal void RecordShutdown(Exception? reason)
    {
        if (Volatile.Read(ref _shutdown) != null)
            return;

        Interlocked.CompareExchange(
            ref _shutdown,
            new ShutdownInfo(
                reason ?? new ConnectionAbortedException("The io_uring transport's send loop completed gracefully."),
                Reset: reason != null && !_finOnError),
            null);
    }

    /// <summary>
    /// Applies the recorded shutdown once: ends the TCP connection, which also completes the requests in flight, and wakes the
    /// send loop from whatever it waits for. It does not end receiving; the caller does.
    /// </summary>
    internal void ApplyShutdown()
    {
        if (ShutdownApplied)
            return;

        ShutdownApplied = true;
        ShutdownInfo shutdown = Volatile.Read(ref _shutdown)!;
        // The reason is the application's: only the logger may touch it, which contains what it throws.
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Connection {ConnectionId} sends {Kind}: {Reason}", ConnectionId, shutdown.Reset ? "RST" : "FIN", shutdown.Reason);
        if (!shutdown.Reset || !TryDisconnect())
            ShutdownSocket();

        if (SendLoopCompleted)
            return;
        _outputPipe.Reader.CancelPendingRead();
        ResumeSendRetry();
        _directSend?.TryTakeBack();
    }

    /// <summary>
    /// connect(AF_UNSPEC) resets the TCP connection at once. Closing with linger 0 would not: a request in flight, a fixed-file
    /// slot or a duplicated descriptor keeps the socket open.
    /// </summary>
    private bool TryDisconnect()
    {
        if (Libc.Disconnect(_socketFd) == 0)
            return true;

        _logger.LogDebug("connect(fd={Fd}, AF_UNSPEC) failed with errno {Errno}", _socketFd, Marshal.GetLastPInvokeError());
        Libc.SetLingerZero(_socketFd);
        return false;
    }

    private void ShutdownSocket()
    {
        if (Libc.shutdown(_socketFd, IoUringConstants.SHUT_RDWR) < 0)
        {
            int errno = Marshal.GetLastPInvokeError();
            if (errno != IoUringConstants.ENOTCONN)
                _logger.LogDebug("shutdown(fd={Fd}) failed with errno {Errno}", _socketFd, errno);
        }
    }

    /// <summary>Any thread. Returns before the owner has acted on it.</summary>
    public override void Abort(ConnectionAbortedException abortReason)
    {
        RecordShutdown(abortReason);
        _requestShutdown?.Invoke(_connectionId, Generation);
    }

    // ── Receiving ──

    /// <summary>Tracks whether a RECV SQE is currently in-flight for this connection.</summary>
    internal bool HasRecvInFlight { get; set; }

    /// <summary>
    /// Monotonically tracks successful receive arms so cancel retries can target
    /// the same live receive and diagnostics can detect stale retry origins.
    /// </summary>
    internal ulong RecvEpoch { get; private set; }

    /// <summary>True when receive buffers are selected from the provided buffer ring.</summary>
    internal bool UsingBufferRing { get; }

    internal bool RecvCancelPending { get; set; }

    /// <summary>The input pipe is paused: its flush has not completed yet.</summary>
    internal bool RecvRearmPending { get; private set; }

    /// <summary>The peer's FIN arrived behind a paused flush; it is published after the data received before it.</summary>
    internal bool ReceiveEofPending { get; private set; }

    /// <summary>The input writer is completed; whatever still arrives is discarded.</summary>
    internal bool ReceiveEnded { get; private set; }

    /// <summary>More data may be received: receiving has neither ended nor paused.</summary>
    internal bool WantsReceive => !ReceiveEnded && !ShutdownApplied && !RecvRearmPending && !ReceiveEofPending;

    /// <summary>The single condition for arming a receive.</summary>
    internal bool CanArmReceive => WantsReceive && !HasRecvInFlight && !RecvCancelPending;

    // Receiving ends as soon as the cancelled flush has settled.
    private bool _receiveStopping;
    private Exception? _receiveError;
    private bool _inputReaderCompleted;
    private Queue<byte[]>? _pendingRecvData;
    private int _pendingRecvBytes;

    // Upper bound for receive data queued while the application's input pipe is paused. The multishot receive is
    // cancelled when the pipe pauses, but completions already posted keep arriving until the cancel takes
    // effect: up to a full completion queue of buffers, plus whatever the peer's socket buffer holds (a few MiB
    // on loopback). That data was already received and cannot be dropped, so this is a runaway guard, not the
    // backpressure mechanism: once the cancel lands, TCP flow control throttles the peer.
    private const int MinPendingRecvLimitBytes = 8 * 1024 * 1024;
    private readonly int _maxPendingRecvBytes;

    // Widened so a cap near int.MaxValue (huge ring x huge buffers) still rejects instead of wrapping negative.
    internal static bool ExceedsPendingRecvLimit(int pendingBytes, int incomingBytes, int limitBytes) =>
        (long)pendingBytes + incomingBytes > limitBytes;

    /// <summary>Sets the fd on an SQE, using fixed-file index if registered.</summary>
    private unsafe void SetSqeFd(IoUringSqe* sqe)
    {
        sqe->Flags = 0; // ensure clean slate — SQEs are reused; |= below would carry stale bits
        if (_fileIndex >= 0)
        {
            sqe->Fd = _fileIndex;
            sqe->Flags |= IoUringConstants.IOSQE_FIXED_FILE;
        }
        else
        {
            sqe->Fd = _socketFd;
        }
    }

    /// <summary>
    /// Submits a RECV SQE using the pre-pinned buffer. Returns false if the SQ is full.
    /// </summary>
    public unsafe bool SubmitRecv()
    {
        if (_ring.TryGetSqe(out IoUringSqe* sqe))
        {
            sqe->Opcode = IoUringConstants.IORING_OP_RECV;
            SetSqeFd(sqe);
            sqe->AddrOrSpliceOffIn = (ulong)_pinnedRecvPtr;
            sqe->Len = (uint)_receiveBufferSize;
            sqe->OpFlags = 0;
            sqe->IoPrio = 0;
            sqe->UserData = EncodeUserData(_connectionId, WireGeneration, OpType.Recv);
            HasRecvInFlight = true;
            RecvEpoch++;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Receives into buffers of the ring, until it is cancelled, or once if too much data is waiting for applications already.
    /// Returns true if the SQE was queued; false if the SQ was full (caller should retry).
    /// </summary>
    public unsafe bool SubmitBufferRingRecv(ushort bufferGroupId)
    {
        if (!_ring.TryGetSqe(out IoUringSqe* sqe))
        {
            // S0.2: previously this returned silently, leaving the connection without
            // an armed recv (it would never receive again). Caller must add to the
            // retry set so the IO loop reattempts on the next iteration.
            return false;
        }

        sqe->Opcode = IoUringConstants.IORING_OP_RECV;
        SetSqeFd(sqe);
        sqe->AddrOrSpliceOffIn = 0; // kernel selects buffer
        sqe->Len = 0;
        sqe->OpFlags = 0; // recv_flags (MSG_xxx) — none
        sqe->IoPrio = _receiveBudget.IsScarce ? (ushort)0 : (ushort)IoUringConstants.IORING_RECV_MULTISHOT;
        sqe->Flags |= IoUringConstants.IOSQE_BUFFER_SELECT;
        sqe->BufIndexOrGroup = bufferGroupId;
        sqe->UserData = EncodeUserData(_connectionId, WireGeneration, OpType.Recv);
        HasRecvInFlight = true;
        RecvEpoch++;
        return true;
    }

    public unsafe bool SubmitRecvCancel()
    {
        if (!_ring.TryGetSqe(out IoUringSqe* sqe))
            return false;

        sqe->Opcode = IoUringConstants.IORING_OP_ASYNC_CANCEL;
        sqe->Fd = -1;
        sqe->AddrOrSpliceOffIn = EncodeUserData(_connectionId, WireGeneration, OpType.Recv);
        sqe->UserData = EncodeUserData(_connectionId, WireGeneration, OpType.Cancel);
        RecvCancelPending = true;
        return true;
    }

    /// <summary>Data of a single-shot receive.</summary>
    internal RecvOutcome OnReceived(int length) => OnReceived(_pinnedRecvBuf.AsSpan(0, length));

    /// <summary>
    /// Copies received data into the input pipe, or queues it while the pipe is paused. If <paramref name="moreFollows"/>, the next
    /// completion the loop handles has more, and the application is woken for all of it at once.
    /// </summary>
    internal RecvOutcome OnReceived(ReadOnlySpan<byte> data, bool moreFollows = false)
    {
        if (ReceiveEnded || _receiveStopping)
            return RecvOutcome.Ended;
        return RecvRearmPending ? QueueBehindFlush(data) : WriteAndFlush(data, moreFollows);
    }

    private RecvOutcome QueueBehindFlush(ReadOnlySpan<byte> data)
    {
        if (ExceedsPendingRecvLimit(_pendingRecvBytes, data.Length, _maxPendingRecvBytes))
        {
            TransportMetrics.OnReceiveLimitExceeded();
            RecordShutdown(new ConnectionAbortedException("Receive backpressure buffer limit exceeded."));
            return RecvOutcome.Shutdown;
        }
        if (!_receiveBudget.TryReserve(data.Length))
        {
            TransportMetrics.OnReceiveLimitExceeded();
            RecordShutdown(new ConnectionAbortedException("The process-wide budget for received data waiting for applications is exhausted."));
            return RecvOutcome.Shutdown;
        }

        try
        {
            (_pendingRecvData ??= new Queue<byte[]>()).Enqueue(data.ToArray());
        }
        catch
        {
            _receiveBudget.Release(data.Length);
            throw;
        }

        _pendingRecvBytes += data.Length;
        return RecvOutcome.Deferred;
    }

    // Written to the input pipe, but not flushed yet.
    private int _unflushedBytes;
    private readonly int _maxUnflushedBytes;

    private RecvOutcome WriteAndFlush(ReadOnlySpan<byte> data, bool moreFollows = false)
    {
        // The application may have aborted in response to the data before this.
        if (IsShutDown)
            return RecvOutcome.Shutdown;

        ValueTask<FlushResult> flush;
        try
        {
            // Write fills one pool block after another. Asking for a span of the whole length would bypass the pool when
            // the receive buffer is larger than its blocks.
            _inputPipe.Writer.Write(data);
            _unflushedBytes += data.Length;
            if (moreFollows && _unflushedBytes < _maxUnflushedBytes)
                return RecvOutcome.Continue;

            _unflushedBytes = 0;
            // Copying takes a moment.
            if (IsShutDown)
                return RecvOutcome.Shutdown;
            flush = _inputPipe.Writer.FlushAsync();
            if (flush.IsCompleted)
            {
                if (!flush.GetAwaiter().GetResult().IsCompleted)
                    return RecvOutcome.Continue;
                CompleteInput(null);
                return RecvOutcome.Ended;
            }
        }
        catch (Exception ex)
        {
            // The application completed its reader with an exception, or the pool failed. Sending may go on.
            CompleteInput(ex);
            return RecvOutcome.Ended;
        }

        RecvRearmPending = true;
        _ = AwaitPausedFlushAsync(flush);
        return RecvOutcome.Deferred;
    }

    // The pipe schedules the continuation on its writer scheduler, so all of this runs on the owner.
    private async Task AwaitPausedFlushAsync(ValueTask<FlushResult> flush)
    {
        try
        {
            FlushResult result = await flush.ConfigureAwait(false);
            _inputReaderCompleted = result.IsCompleted;
        }
        catch (Exception ex)
        {
            _receiveError ??= ex;
            _receiveStopping = true;
        }

        _requestRecvResubmit?.Invoke(_connectionId, Generation);
    }

    /// <summary>The paused flush has completed: ends receiving if that was waiting for it, else delivers what queued up.</summary>
    internal RecvOutcome ResumeReceiveAfterFlush()
    {
        if (ReceiveEnded)
            return RecvOutcome.Ended;

        RecvRearmPending = false;
        if (_receiveStopping || _inputReaderCompleted || IsShutDown)
        {
            CompleteInput(_receiveError);
            return RecvOutcome.Ended;
        }

        while (_pendingRecvData is { Count: > 0 })
        {
            byte[] data = _pendingRecvData.Dequeue();
            _pendingRecvBytes -= data.Length;
            _receiveBudget.Release(data.Length);
            RecvOutcome outcome = WriteAndFlush(data);
            if (outcome != RecvOutcome.Continue)
                return outcome;
        }

        if (!ReceiveEofPending)
            return RecvOutcome.Continue;
        CompleteInput(null);
        return RecvOutcome.Ended;
    }

    /// <summary>The peer's FIN. Published now, or after the data that arrived before it.</summary>
    internal void OnReceiveEof()
    {
        if (RecvRearmPending && !_receiveStopping && !IsShutDown)
            ReceiveEofPending = true;
        else
            EndReceive(null);
    }

    /// <summary>
    /// Ends receiving without delivering what is still queued. A recorded shutdown reason wins over <paramref name="error"/>.
    /// With a flush pending it ends once the cancelled flush has settled (<see cref="ResumeReceiveAfterFlush"/>).
    /// </summary>
    internal void EndReceive(Exception? error)
    {
        if (ReceiveEnded)
            return;

        DropQueuedReceives();
        if (!RecvRearmPending)
        {
            CompleteInput(error);
            return;
        }

        _receiveError ??= error;
        if (!_receiveStopping)
        {
            _receiveStopping = true;
            _inputPipe.Writer.CancelPendingFlush();
        }
    }

    private void CompleteInput(Exception? error)
    {
        if (ReceiveEnded)
            return;

        ReceiveEnded = true;
        DropQueuedReceives();
        try
        {
            _inputPipe.Writer.Complete(Volatile.Read(ref _shutdown)?.Reason ?? error);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "A completion callback on the input of connection {ConnectionId} failed.", ConnectionId);
        }

        SignalConnectionClosed();
    }

    private void DropQueuedReceives()
    {
        if (_pendingRecvBytes == 0)
            return;

        _pendingRecvData!.Clear();
        _receiveBudget.Release(_pendingRecvBytes);
        _pendingRecvBytes = 0;
    }

    /// <summary>The exception a failed receive or send ends the connection with, as SocketConnection reports it.</summary>
    internal static Exception ToException(int errno)
    {
        SocketError error = errno switch
        {
            IoUringConstants.ECONNRESET => SocketError.ConnectionReset,
            IoUringConstants.EPIPE => SocketError.Shutdown,
            IoUringConstants.ECONNABORTED => SocketError.ConnectionAborted,
            IoUringConstants.ENOTCONN => SocketError.NotConnected,
            IoUringConstants.ETIMEDOUT => SocketError.TimedOut,
            IoUringConstants.EHOSTUNREACH => SocketError.HostUnreachable,
            IoUringConstants.ENETUNREACH => SocketError.NetworkUnreachable,
            IoUringConstants.ENETDOWN => SocketError.NetworkDown,
            IoUringConstants.ECANCELED => SocketError.OperationAborted,
            _ => SocketError.SocketError,
        };
        var socketException = error == SocketError.SocketError
            ? new SocketException((int)error, $"The socket failed with errno {errno}.")
            : new SocketException((int)error);
        return error is SocketError.ConnectionReset or SocketError.Shutdown
            ? new ConnectionResetException(socketException.Message, socketException)
            : socketException;
    }

    // ── ConnectionClosed and disposal ──

    private readonly CancellationTokenSource _connectionClosedCts = new();
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // DisposeAsync waits for three things: the application's pipe ends are completed, the socket is reclaimed, and the
    // ConnectionClosed callbacks have returned.
    private int _endsOutstanding = 3;
    private int _closedSignaled;
    private int _finalized;
    private int _abandoned;
    private int _disposed;

    /// <summary>
    /// Cancels <see cref="ConnectionClosed"/>. The callbacks are application code and may block, so they never run on the
    /// calling thread, which is usually the ring's.
    /// </summary>
    private void SignalConnectionClosed()
    {
        if (Interlocked.Exchange(ref _closedSignaled, 1) != 0)
            return;

        ThreadPool.UnsafeQueueUserWorkItem(
            static connection =>
            {
                try
                {
                    connection._connectionClosedCts.Cancel();
                }
                catch (Exception ex)
                {
                    connection._logger.LogError(ex, "ConnectionClosed callbacks of connection {ConnectionId} failed.", connection.ConnectionId);
                }
                connection.CompleteOneEnd();
            },
            this,
            preferLocal: false);
    }

    /// <summary>
    /// The transport is done with this connection: its socket is reclaimed, or the transport stopped and can make no further
    /// progress. Lets <see cref="DisposeAsync"/> complete. Any thread.
    /// </summary>
    internal void MarkFinalized()
    {
        if (Interlocked.Exchange(ref _finalized, 1) == 0)
            CompleteOneEnd();
    }

    private void CompleteOneEnd()
    {
        if (Interlocked.Decrement(ref _endsOutstanding) == 0)
            _ended.TrySetResult();
    }

    /// <summary>True once the application has disposed the connection (its final response may still be sending).</summary>
    internal bool ApplicationDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// Any thread. Completes the application's pipe ends, which lets the send loop finish, then waits until the socket is
    /// reclaimed. Must not be waited for on the ring's thread.
    /// </summary>
    public override ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try { _originalTransport.Input.Complete(); } catch (Exception ex) { LogCleanupFailure(ex); }
            try { _originalTransport.Output.Complete(); } catch (Exception ex) { LogCleanupFailure(ex); }
            CompleteOneEnd();
        }

        return new ValueTask(_ended.Task);
    }

    /// <summary>Aborts and disposes a connection no application received. Any thread; waits for nothing.</summary>
    internal void Discard(string reason)
    {
        Abort(new ConnectionAbortedException(reason));
        _ = DisposeAsync();
    }

    /// <summary>
    /// The ring is idle and its loop has stopped, but this connection never finished: completes the transport's ends on the
    /// disposing thread, which now owns them.
    /// </summary>
    internal void ForceCleanupAfterRingClosed()
    {
        RecordShutdown(new ConnectionAbortedException("Transport is shutting down."));
        DisposeSendPin();
        try { _outputPipe.Reader.Complete(); } catch (Exception ex) { LogCleanupFailure(ex); }
        CompleteInput(null);
        MarkFinalized();
    }

    /// <summary>
    /// The loop has stopped, but the kernel may still use this connection's memory (quarantine): wakes the application and
    /// leaves the output pipe's blocks, the send pins and the receive buffer alone. Later IO need not finish.
    /// </summary>
    internal void AbandonAfterFailedTeardown()
    {
        // The ending loop and the disposing thread both get here.
        if (Interlocked.Exchange(ref _abandoned, 1) != 0)
            return;

        RecordShutdown(new ConnectionAbortedException("Transport is shutting down."));
        ReleaseApplication(static connection => connection.CompleteInput(null));
    }

    /// <summary>
    /// The loop is stuck and still owns this connection: only wakes the application's current read and flush, once.
    /// </summary>
    internal void AbandonWhileLoopIsWedged()
    {
        // The loop cannot end the TCP connection, but another thread that was offered a send must not begin it any more.
        RecordShutdown(new ConnectionAbortedException("Transport is shutting down."));
        ReleaseApplication(static connection => connection._inputPipe.Reader.CancelPendingRead());
    }

    /// <summary>
    /// Ends every wait of the application: for DisposeAsync, ConnectionClosed, a read and a flush. Waking one can run application
    /// code that waits for another, so none of them may be behind that code.
    /// </summary>
    private void ReleaseApplication(Action<IoUringConnection> endRead)
    {
        MarkFinalized();
        SignalConnectionClosed();
        Queue(endRead);
        Queue(static connection => connection._outputPipe.Writer.CancelPendingFlush());

        void Queue(Action<IoUringConnection> step) => ThreadPool.UnsafeQueueUserWorkItem(
            static state =>
            {
                try { state.step(state.connection); } catch (Exception ex) { state.connection.LogCleanupFailure(ex); }
            },
            (connection: this, step),
            preferLocal: false);
    }

    private void LogCleanupFailure(Exception ex) =>
        _logger.LogWarning(ex, "Cleaning up connection {ConnectionId} failed; continuing.", ConnectionId);

    // ── Socket descriptor ──

    private readonly Lock _socketLock = new();
    private Socket? _socketFeature;
    private bool _descriptorRetired;
    private int _socketClosed;

    /// <summary>
    /// A duplicate of the connection's descriptor for socket options and the like. It shares the TCP connection, but closing
    /// it is harmless, and because it is its own descriptor it can never refer to another connection. Any thread.
    /// </summary>
    Socket IConnectionSocketFeature.Socket
    {
        get
        {
            lock (_socketLock)
            {
                if (_socketFeature != null)
                    return _socketFeature;
                ObjectDisposedException.ThrowIf(_descriptorRetired, this);
                int duplicate = Libc.fcntl(_socketFd, IoUringConstants.F_DUPFD_CLOEXEC, 0);
                if (duplicate < 0)
                    throw ToException(Marshal.GetLastPInvokeError());
                return _socketFeature = new Socket(new SafeSocketHandle(duplicate, ownsHandle: true));
            }
        }
    }

    /// <summary>
    /// Closes the descriptor once every request on it has completed. Still attempts close(2) if the fixed-file removal fails;
    /// callers contain what it throws.
    /// </summary>
    internal void CloseSocketFd()
    {
        Socket? feature;
        lock (_socketLock)
        {
            _descriptorRetired = true;
            feature = _socketFeature;
        }
        if (feature != null)
            ThreadPool.UnsafeQueueUserWorkItem(static socket => socket.Dispose(), feature, preferLocal: false);

        var closeAdapter = new ConnectionSocketClose.ProductionCloseAdapter(_ring, _logger);
        ConnectionSocketClose.Run(_fileIndex, _socketFd, ref _socketClosed, ref closeAdapter);
    }

    // ── Sending ──

    /// <summary>Tracks whether a SEND SQE is currently in-flight for this connection.</summary>
    internal bool HasSendInFlight { get; private set; }

    /// <summary>
    /// True while another thread sends, which knows the socket only by the number of its descriptor. It must not be closed until then: the
    /// number could be given to something else.
    /// </summary>
    internal bool SendNeedsDescriptor => _directSend is { IsOpen: true };
    private readonly DirectSends? _directSends;
    private DirectSend? _directSend;

    /// <summary>Offers the prepared send to other threads if the ring has enough to send already.</summary>
    private unsafe bool TrySendDirectly(int length, bool gather)
    {
        if (_directSends?.ShouldOffer(length) != true)
            return false;

        _directSend ??= new DirectSend(this, _socketFd, _directSends);
        if (!_directSend.TryOffer(gather ? (void*)_gatherBlockPtr : _sendHandle.Pointer, length, isMessage: gather))
            return false;
        HasSendInFlight = true;
        return true;
    }

    /// <summary>True after the output-pipe send loop has stopped and cannot submit more sends.</summary>
    internal bool SendLoopCompleted { get; private set; } = true;

    private MemoryHandle _sendHandle;

    // Gather send: one SENDMSG covers many pipe segments. A 118 KB static file arrives as
    // ~29 segments of 4 KB; sending them one SEND + CQE at a time costs ~29 IO-loop round trips per response.
    private const int GatherSegments = 64;
    // 1 MB at once instead of 256 KB took about 15% less CPU for responses of that size. Few connections need it, so the array grows.
    private const int MaxGatherSegments = 256;
    private const int MsgHdrSize = 56; // sizeof(struct msghdr) on 64-bit Linux
    private byte[]? _gatherBlock;      // pinned: msghdr followed by the iovec array
    private nint _gatherBlockPtr;
    private List<MemoryHandle>? _gatherPins;

    // The send loop waits for one thing at a time, a send's completion or room in the submission queue, through one
    // reusable source. SetResult runs the loop inline, so every step of it stays on the owner.
    private ManualResetValueTaskSourceCore<int> _sendWait;
    private bool _waitingForSend;
    private bool _waitingForSqSpace;

    int IValueTaskSource<int>.GetResult(short token) => _sendWait.GetResult(token);
    ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => _sendWait.GetStatus(token);
    void IValueTaskSource<int>.OnCompleted(Action<object?> c, object? s, short t, ValueTaskSourceOnCompletedFlags f) =>
        _sendWait.OnCompleted(c, s, t, f);

    private ValueTask<int> WaitForSendCompletion()
    {
        _sendWait.Reset();
        _waitingForSend = true;
        return new ValueTask<int>(this, _sendWait.Version);
    }

    private ValueTask<int> WaitForSqSpace()
    {
        _sendWait.Reset();
        _waitingForSqSpace = true;
        _requestSendRetry?.Invoke(_connectionId, Generation);
        return new ValueTask<int>(this, _sendWait.Version);
    }

    /// <summary>A SEND completed.</summary>
    internal void CompleteSend(int result)
    {
        HasSendInFlight = false;
        try
        {
            DisposeSendPin();
        }
        finally
        {
            if (_waitingForSend)
            {
                _waitingForSend = false;
                _sendWait.SetResult(result);
            }
        }
    }

    /// <summary>Lets a send loop that waits for room in the submission queue try again.</summary>
    internal void ResumeSendRetry()
    {
        if (_waitingForSqSpace)
        {
            _waitingForSqSpace = false;
            _sendWait.SetResult(0);
        }
    }

    public void StartSendLoop()
    {
        SendLoopCompleted = false;
        _ = RunSendLoopAsync();
    }

    /// <summary>
    /// Sends what the application writes, one request at a time. Every continuation runs on the owner: the pipe schedules
    /// reads there, and completions are delivered there.
    /// </summary>
    private async Task RunSendLoopAsync()
    {
        PipeReader reader = _outputPipe.Reader;
        Exception? sendError = null;
        Exception? unexpected = null;
        try
        {
            while (true)
            {
                ReadResult result = await reader.ReadAsync().ConfigureAwait(false);
                if (IsShutDown || result.IsCanceled)
                    break;

                ReadOnlySequence<byte> buffer = result.Buffer;
                long sent = 0;
                bool socketFull = false;
                while (sent < buffer.Length)
                {
                    int length = PrepareSend(buffer.Slice(sent), out bool gather);
                    // Pinning may take a moment.
                    if (IsShutDown)
                        break;
                    // Only the ring can wait until the socket takes more.
                    if (socketFull || !TrySendDirectly(length, gather))
                    {
                        // Offering it in vain may have taken a moment.
                        if (IsShutDown)
                            break;
                        while (!(gather ? TrySubmitPreparedSendMsg(length) : TrySubmitPreparedSend(length)) && !IsShutDown)
                        {
                            await WaitForSqSpace().ConfigureAwait(false);
                            if (IsShutDown)
                                break;
                        }
                    }
                    if (IsShutDown && !HasSendInFlight)
                        break;

                    int count = await WaitForSendCompletion().ConfigureAwait(false);
                    socketFull = count < length;
                    if (count > 0)
                    {
                        sent += count;
                    }
                    else if (count is not (-IoUringConstants.EINTR or -IoUringConstants.EAGAIN))
                    {
                        sendError = ToException(count == 0 ? IoUringConstants.EPIPE : -count);
                        break;
                    }

                    // A short send's remainder must not follow a shutdown.
                    if (IsShutDown)
                        break;
                }

                if (sendError != null || IsShutDown)
                    break;
                reader.AdvanceTo(buffer.End);
                if (result.IsCompleted)
                    break;
            }
        }
        catch (Exception ex)
        {
            sendError = unexpected = ex;
            _logger.LogError(ex, "The send loop of connection {ConnectionId} failed.", ConnectionId);
        }
        finally
        {
            // Nothing is in flight here: pins are only left if preparing or staging a send failed.
            DisposeSendPin();
            SendLoopCompleted = true;
            RecordShutdown(sendError);
            ApplyShutdown();
            if (sendError is SocketException { SocketErrorCode: not SocketError.OperationAborted } &&
                Volatile.Read(ref _shutdown)!.Reason == sendError)
            {
                unexpected = sendError;
            }
            try { reader.Complete(unexpected); } catch (Exception ex) { LogCleanupFailure(ex); }
            EndReceive(null);
            _sendLoopEnded?.Invoke(this);
        }
    }

    /// <summary>Describes one send for as much of <paramref name="data"/> as fits. Returns its length in bytes.</summary>
    private int PrepareSend(in ReadOnlySequence<byte> data, out bool gather)
    {
        gather = !data.IsSingleSegment;
        if (gather)
            return PrepareGather(data);

        // The pool's blocks are pinned for good, so this costs nothing.
        ReadOnlyMemory<byte> memory = data.First;
        _sendHandle = memory.Pin();
        return memory.Length;
    }

    /// <summary>
    /// Pins up to <see cref="MaxGatherSegments"/> segments of <paramref name="remaining"/> and describes them
    /// with an iovec array for one SENDMSG. Returns the number of bytes described. IO-loop thread only.
    /// </summary>
    private unsafe int PrepareGather(in ReadOnlySequence<byte> remaining)
    {
        if (_gatherBlock == null)
            AllocateGatherBlock(GatherSegments);

        // Before the first pin: whatever fails after one has to find it there.
        _gatherPins ??= new List<MemoryHandle>(GatherSegments);
        var iov = (IoUringIoVec*)(_gatherBlockPtr + MsgHdrSize);
        int capacity = (_gatherBlock!.Length - MsgHdrSize) / sizeof(IoUringIoVec);
        int count = 0;
        long total = 0;
        foreach (ReadOnlyMemory<byte> segment in remaining)
        {
            if (segment.IsEmpty)
                continue;
            if (count == capacity)
            {
                if (count == MaxGatherSegments)
                    break;
                // Nothing is in flight, so the kernel does not use the old block.
                var filled = new ReadOnlySpan<byte>(_gatherBlock, 0, MsgHdrSize + capacity * sizeof(IoUringIoVec));
                AllocateGatherBlock(capacity = MaxGatherSegments);
                _gatherPins.EnsureCapacity(MaxGatherSegments); // a pin must not fail to get in
                filled.CopyTo(_gatherBlock);
                iov = (IoUringIoVec*)(_gatherBlockPtr + MsgHdrSize);
            }

            MemoryHandle pin = segment.Pin();
            _gatherPins.Add(pin);
            iov[count].Base = (nint)pin.Pointer;
            iov[count].Len = (nuint)segment.Length;
            total += segment.Length;
            count++;
        }

        // struct msghdr: name, namelen, iov, iovlen, control, controllen, flags (only iov/iovlen are used).
        byte* block = (byte*)_gatherBlockPtr;
        new Span<byte>(block, MsgHdrSize).Clear();
        *(IoUringIoVec**)(block + 16) = iov;
        *(nuint*)(block + 24) = (nuint)count;
        return (int)Math.Min(total, int.MaxValue);
    }

    private unsafe void AllocateGatherBlock(int segments)
    {
        byte[] block = GC.AllocateArray<byte>(MsgHdrSize + segments * sizeof(IoUringIoVec), pinned: true);
        fixed (byte* pointer = block)
            _gatherBlockPtr = (nint)pointer;
        _gatherBlock = block;
    }

    /// <summary>
    /// Makes room in a full submission queue by submitting what is in it. That takes long enough for an abort, after which nothing may be
    /// sent.
    /// </summary>
    private unsafe bool TryGetSendSqe(out IoUringSqe* sqe)
    {
        if (_ring.TryGetSqe(out sqe))
            return true;
        _ring.Submit();
        return !IsShutDown && _ring.TryGetSqe(out sqe);
    }

    private unsafe bool TrySubmitPreparedSendMsg(int length)
    {
        if (!TryGetSendSqe(out IoUringSqe* sqe))
            return false;

        sqe->Opcode = IoUringConstants.IORING_OP_SENDMSG;
        SetSqeFd(sqe);
        sqe->AddrOrSpliceOffIn = (ulong)_gatherBlockPtr;
        sqe->Len = 1;
        sqe->OpFlags = IoUringConstants.MSG_NOSIGNAL;
        sqe->IoPrio = 0;
        sqe->UserData = EncodeUserData(_connectionId, WireGeneration, OpType.Send);
        _ring.StagedSendBytes += length;
        HasSendInFlight = true;
        return true;
    }

    private unsafe bool TrySubmitPreparedSend(int length)
    {
        if (!TryGetSendSqe(out IoUringSqe* sqe))
            return false;

        sqe->Opcode = IoUringConstants.IORING_OP_SEND;
        SetSqeFd(sqe);
        sqe->AddrOrSpliceOffIn = (ulong)_sendHandle.Pointer;
        sqe->Len = (uint)length;
        sqe->OpFlags = IoUringConstants.MSG_NOSIGNAL;
        sqe->IoPrio = 0;
        sqe->UserData = EncodeUserData(_connectionId, WireGeneration, OpType.Send);
        _ring.StagedSendBytes += length;
        HasSendInFlight = true;
        return true;
    }

    /// <summary>Disposes the current SEND pin (if any) and records diagnostic counters.</summary>
    private unsafe void DisposeSendPin()
    {
        // Forgotten before it is released: should that throw, it must not happen a second time.
        MemoryHandle handle = _sendHandle;
        _sendHandle = default;
        if (handle.Pointer != null)
        {
            Release(handle);
        }
        while (_gatherPins is { Count: > 0 })
        {
            handle = _gatherPins[^1];
            _gatherPins.RemoveAt(_gatherPins.Count - 1);
            Release(handle);
        }

        void Release(MemoryHandle pin)
        {
            try { pin.Dispose(); } catch (Exception ex) { LogCleanupFailure(ex); }
        }
    }

    private sealed class DuplexPipe(PipeReader reader, PipeWriter writer) : IDuplexPipe
    {
        public PipeReader Input { get; } = reader;
        public PipeWriter Output { get; } = writer;
    }
}
