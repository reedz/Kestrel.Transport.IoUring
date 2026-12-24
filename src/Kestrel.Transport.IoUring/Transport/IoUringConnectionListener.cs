using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Kestrel.Transport.IoUring.Native;
using Microsoft.AspNetCore.Connections;
using Microsoft.Win32.SafeHandles;
using Microsoft.Extensions.Logging;

namespace Kestrel.Transport.IoUring.Transport;

internal sealed class IoUringConnectionListener : IConnectionListener, IMultiListenerWorker, IIoUringListenerInfo
{
    private readonly Ring _ring;
    private readonly ILogger _logger;
    private readonly Socket _listenSocket;
    // False when a multi-ring listener lent every ring the same listening socket: then only the lender may shut it
    // down or close it (doing so here would stop the sibling rings too).
    private readonly bool _ownsListenSocket;
    private readonly Channel<ConnectionContext> _acceptChannel;
    private IoUringConnection?[] _connectionSlots; // grow with the number of connections
    private long[] _slotGenerations;
    // Round-7: free-list of available slot indices. Acquire a slot on accept, release
    // on RemoveConnection. Prevents the pre-R7 `connId % maxConn` collision that
    // orphaned prior connections at c=2048 under default MaxConnections=1024.
    // All access is on the single IO-loop thread, so Stack<T> (no locks) is safe.
    private readonly Stack<int> _freeSlots;
    private readonly CancellationTokenSource _cts = new();
    private readonly int _maxConnections;
    private readonly ConnectionAdmission _admission;
    private int _receiveBufferSize; // set by Bind
    private readonly IoUringTransportOptions _options;
    // Pipe memory for this listener's connections; disposed only once every connection is closed, never in quarantine.
    private readonly System.Buffers.MemoryPool<byte> _memoryPool;

    // Connections that need RECV resubmitted (after async pipe flush completes).
    private readonly ConcurrentQueue<(long ConnectionId, long Generation)> _recvResubmitQueue = new();
    // Connections whose recorded shutdown the loop still has to apply (IoUringConnection.Abort, any thread).
    private readonly ConcurrentQueue<(long ConnectionId, long Generation)> _shutdownRequestQueue = new();

    // Pipe scheduler — routes output pipe reader continuations to the IO loop thread.
    private IoUringPipeScheduler? _pipeScheduler;
    private DirectSends? _directSends;

    private readonly PipeScheduler _applicationScheduler;
    private readonly BatchingApplicationScheduler? _applicationBatches; // null with inline scheduling
    private ThrottledWarning _rejectionWarning = new(TimeSpan.FromSeconds(10));
    private ThrottledWarning _acceptWarning = new(TimeSpan.FromSeconds(10));

    // Connections whose RECV failed due to SQ-full or whose RECV_CANCEL needs retry.
    private readonly ListenerRecvRetryState _recvRetryState = new();
    private ListenerEventFdReadState _eventFdReadState;
    private readonly ListenerSendRetryState _sendRetryState;

    // eventfd used to wake the IO loop for listener-owned cross-thread work.
    private readonly ListenerEventFdWakeState _eventFdWakeState = new();
    private readonly int _eventFd;
    private readonly ulong[] _eventFdReadBuf;
    private readonly MemoryHandle _eventFdReadHandle;
    private readonly ulong[] _eventFdWriteBuf;
    private readonly MemoryHandle _eventFdWriteHandle;

    // setsockopt value buffer (pinned for P/Invoke).

    // Provided buffer ring for multishot recv — kernel picks buffers from this pool.
    private ProvidedBufferRing? _bufferRing;
    private const ushort RECV_BUF_GROUP_ID = 0;

    private int _activeConnectionCount;
    private int _consecutiveErrors;
    private readonly TaskCompletionSource _ioLoopStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Completed by the IO loop once it owns the ring (after enabling a ring created disabled for SINGLE_ISSUER).
    private readonly TaskCompletionSource _loopActivated = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _connectionsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _listenSocketFd;
    private bool _listenSocketFdRefAdded;
    private int _listenSocketReferenceReleased;

    /// <summary>
    /// True while this ring still holds its reference to the listening socket's handle (a wedged, quarantined ring
    /// never drops it). The lender of a shared socket must not close it then: closing waits for the reference.
    /// </summary>
    internal bool HoldsListenSocketReference =>
        _listenSocketFdRefAdded && Volatile.Read(ref _listenSocketReferenceReleased) == 0;
    private uint _lastOverflowCount;
    private bool _acceptMultishotActive;
    private bool _useMultishotAccept;
    private bool _acceptInFlight;
    private bool _acceptRetryRequired;
    private readonly Timer _acceptRetryTimer;
    private readonly Timer _recvRetryTimer;
    // NEW-14: a fixed-file unregister that failed leaves the socket referenced by the ring's table (the slot is not
    // reused). It is retried from the loop; this timer wakes an otherwise idle loop to do so.
    private readonly Timer _unregisterRetryTimer;
    private int _unregisterRetryAttempts;
    private long _unregisterRetryNotBeforeTimestamp;
    private const int UnregisterRetryWarnAttempts = 32;
    private long _acceptRetryNotBeforeTimestamp;
    private long _recvRetryNotBeforeTimestamp;
    // Set by each retry timer when it fires. Timers run on the coarse monotonic clock and can fire a few
    // milliseconds before the Stopwatch deadline the retry checks; a retry found not yet due after its timer fired
    // re-arms the timer for the remainder (RearmIfFiredEarly), or an idle loop would park with nothing left to wake it.
    private int _acceptRetryTimerFired;
    private int _recvRetryTimerFired;
    private int _unregisterRetryTimerFired;
    private int _acceptErrorBackoffMs;
    private int _recvErrorBackoffMs;
    // Consecutive ENOBUFS completions with no successful buffer receive in between.
    private int _enobufsStreak;
    private volatile bool _stopping;
    private int _ringFailed;
    // Test seam: invoked at the top of every IO-loop iteration so tests can inject loop faults. Null in production.
    internal Action? IoLoopIterationHook { get; set; }

    // Test seam: invoked before the first receive of a connection is armed. Null in production.
    internal Action? ReceiveArmingForTests { get; set; }

    internal enum TeardownOutcome { NotRun, Quiesced, Quarantined }

    // Written by the thread that drained the ring (the IO loop, or the disposing thread if the loop never ran).
    private int _teardownOutcome;
    private int _teardownCancelsInFlight; // owner thread only

    /// <summary>Whether disposal proved the ring idle before releasing memory, or had to quarantine it.</summary>
    internal TeardownOutcome Teardown => (TeardownOutcome)Volatile.Read(ref _teardownOutcome);

    /// <summary>How long disposal waits for every request's final completion before quarantining the ring.</summary>
    internal TimeSpan TeardownDrainTimeout { get; set; } = TimeSpan.FromSeconds(5);

    // Test seam: issue no cancel requests while draining, so a request the listener does not know about never ends.
    internal bool SuppressTeardownCancels { get; set; }

    // Upper bound for each step of disposal that waits on another party (accept shutdown, connection drain, the loop
    // stopping). Settable for tests.
    internal TimeSpan ShutdownStepTimeout { get; set; } = TimeSpan.FromSeconds(5);

    internal Task IoLoopStopped => _ioLoopStopped.Task;

    /// <summary>True when connections of this listener receive through the provided-buffer ring (multishot).</summary>
    internal bool UsesBufferRing => _bufferRing != null;
    private int _unbindStarted;
    private readonly object _disposeLock = new();
    private Task? _disposeTask;
    private bool _ioLoopStarted;

    // Unbind only stops accepting: the IO loop keeps serving established connections until DisposeAsync
    // (Kestrel gracefully closes them between UnbindAsync and DisposeAsync). Accept shutdown is driven by the
    // IO loop so the cancel SQE, any racing accept CQEs and the listen-socket close have a single owner.
    private readonly TaskCompletionSource _acceptStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _acceptStopRequested;   // set by UnbindAsync (any thread), consumed by the IO loop
    private bool _acceptStopBegun;      // IO loop only
    private bool _acceptCancelInFlight; // IO loop only
    // A cancel was submitted against the current accept request (unbind or pause); its ECANCELED is expected.
    private bool _acceptCancelRequested; // IO loop only
    // H-03: accepted connections waiting for room in the accept channel, while accepting is paused.
    private readonly Queue<IoUringConnection> _pendingAccepts = new(); // IO loop only
    private bool _acceptPaused; // IO loop only
    private int _acceptPausedSignal; // read by AcceptAsync, so a consumer wakes the loop to resume
    private int _forceCloseRequested;   // set by DisposeAsync (any thread), consumed by the IO loop
    private bool _forceCloseBegun;      // IO loop only
    private int _listenSocketReleased;
    // Registered file indices for fixed-fd SQEs (-1 = not registered).
    private int _listenSocketFileIndex = -1;
    private int _eventFdFileIndex = -1;

    internal static long s_activeConnections;

    public EndPoint EndPoint { get; private set; }

    int IIoUringListenerInfo.RingCount => 1;

    uint IIoUringListenerInfo.SetupFlags => _ring.SetupFlags;

    bool IIoUringListenerInfo.UsesProvidedBufferRing => _bufferRing != null;

    public IoUringConnectionListener(
        EndPoint endPoint,
        Ring ring,
        IoUringTransportOptions options,
        ILogger logger,
        ConnectionAdmission? admission = null,
        Socket? sharedListenSocket = null)
    {
        EndPoint = endPoint;
        _ring = ring;
        _logger = logger = new ContainedLogger(logger);
        // A multi-ring listener passes one admission shared by all of its rings.
        _admission = admission ?? new ConnectionAdmission(options.MaxConnections);
        _maxConnections = options.MaxConnections;
        _options = options;
        _applicationScheduler = options.UnsafeInlineScheduling
            ? new InlineApplicationScheduler(logger)
            : _applicationBatches = new BatchingApplicationScheduler(logger);
        // First, before anything that needs releasing: the factory may throw.
        _memoryPool = options.MemoryPoolFactory?.Invoke() ?? new PinnedBlockMemoryPool();
        _eventFd = -1;
        try
        {
            _useMultishotAccept = IoUringKernelFeatures.ShouldUseMultishotAccept(
                options.EnableMultishotAccept, IoUringKernelFeatures.CurrentKernel());
            _connectionSlots = [];
            _slotGenerations = [];
            _freeSlots = new Stack<int>();
            AddSlots();
            // A multi-ring listener can hand every ring the same bound, listening socket; it stays the owner's.
            _ownsListenSocket = sharedListenSocket is null;
            _listenSocket = sharedListenSocket ??
                new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            _acceptChannel = Channel.CreateBounded<ConnectionContext>(
                new BoundedChannelOptions(options.AcceptQueueCapacity)
                {
                    FullMode = BoundedChannelFullMode.Wait,
                    // AcceptAsync and disposal, which takes out what nobody accepted.
                    SingleReader = false,
                    SingleWriter = true,
                });

            // Create an eventfd for waking the IO loop when a send is enqueued.
            // EFD_NONBLOCK = 0x800 prevents writes from blocking when the counter saturates.
            _eventFd = Libc.eventfd(0, IoUringConstants.EFD_NONBLOCK);
            if (_eventFd < 0)
                throw new InvalidOperationException($"eventfd failed: {Marshal.GetLastPInvokeError()}");

            _eventFdReadBuf = GC.AllocateUninitializedArray<ulong>(1, pinned: true);
            _eventFdReadHandle = _eventFdReadBuf.AsMemory().Pin();

            _eventFdWriteBuf = GC.AllocateUninitializedArray<ulong>(1, pinned: true);
            _eventFdWriteBuf[0] = 1UL;
            _eventFdWriteHandle = _eventFdWriteBuf.AsMemory().Pin();

            _sendRetryState = new(WakeIoLoop);
            _acceptRetryTimer = new Timer(
                static state =>
                {
                    var listener = (IoUringConnectionListener)state!;
                    Volatile.Write(ref listener._acceptRetryTimerFired, 1);
                    listener.WakeIoLoop();
                },
                this,
                Timeout.Infinite,
                Timeout.Infinite);
            _recvRetryTimer = new Timer(
                static state =>
                {
                    var listener = (IoUringConnectionListener)state!;
                    Volatile.Write(ref listener._recvRetryTimerFired, 1);
                    listener.WakeIoLoop();
                },
                this,
                Timeout.Infinite,
                Timeout.Infinite);
            _unregisterRetryTimer = new Timer(
                static state =>
                {
                    var listener = (IoUringConnectionListener)state!;
                    Volatile.Write(ref listener._unregisterRetryTimerFired, 1);
                    listener.WakeIoLoop();
                },
                this,
                Timeout.Infinite,
                Timeout.Infinite);
        }
        catch
        {
            // There is no listener to dispose: release what this constructor acquired.
            _unregisterRetryTimer?.Dispose();
            _recvRetryTimer?.Dispose();
            _acceptRetryTimer?.Dispose();
            _eventFdWriteHandle.Dispose();
            _eventFdReadHandle.Dispose();
            if (_eventFd >= 0)
                Libc.close(_eventFd);
            if (_ownsListenSocket)
                _listenSocket?.Dispose();
            _memoryPool.Dispose();
            throw;
        }
    }

    private void BindOwnedListenSocket(int listenBacklog, bool reusePort)
    {
        // Only the per-ring sockets of a multi-ring listener with EnableReusePort share a port. Setting ReuseAddress
        // unconditionally (as before) is both unnecessary (plain sockets rebind fine through TIME_WAIT) and harmful:
        // .NET also enables SO_REUSEPORT for it on Linux, so a second instance of the application would bind the same
        // port without error and silently split the traffic, unlike stock Kestrel, which fails with "address already
        // in use".
        if (reusePort)
        {
            _listenSocket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            EnableSocketOption(_listenSocket, IoUringConstants.SOL_SOCKET, IoUringConstants.SO_REUSEPORT);
        }

        Bind(_listenSocket, EndPoint);
        Listen(_listenSocket, listenBacklog, _options.NoDelay);
        EndPoint = _listenSocket.LocalEndPoint ?? EndPoint;
    }

    /// <summary>
    /// Binds and listens like Kestrel's socket transport: dual-stack for IPv6, and a port conflict raised as the
    /// <see cref="AddressInUseException"/> Kestrel's address binder expects (it produces its standard "address
    /// already in use" error and tolerates it for localhost dual binding).
    /// </summary>
    internal static void Bind(Socket socket, EndPoint endPoint)
    {
        if (socket.AddressFamily == AddressFamily.InterNetworkV6)
            socket.DualMode = true;

        try
        {
            socket.Bind(endPoint);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            throw new AddressInUseException(ex.Message, ex);
        }
    }

    internal static void Listen(Socket socket, int backlog, bool noDelay)
    {
        // Accepted sockets inherit it.
        socket.NoDelay = noDelay;
        socket.Listen(backlog);
    }

    public void Bind(int listenBacklog, bool reusePort = false)
    {
        if (!_ownsListenSocket)
        {
            // A lent socket is already bound and listening; this ring only accepts from it.
            if (reusePort)
                throw new InvalidOperationException("A shared listening socket cannot also use SO_REUSEPORT.");
            EndPoint = _listenSocket.LocalEndPoint ?? EndPoint;
        }
        else
        {
            BindOwnedListenSocket(listenBacklog, reusePort);
        }

        // Safely acquire the socket fd with proper ref counting.
        bool refAdded = false;
        _listenSocket.SafeHandle.DangerousAddRef(ref refAdded);
        _listenSocketFdRefAdded = refAdded;
        _listenSocketFd = (int)_listenSocket.SafeHandle.DangerousGetHandle();

        // Register fixed file table for IOSQE_FIXED_FILE optimization.
        // Table size: listen socket + eventfd + maxConnections.
        // Connections beyond it use their descriptors.
        if (_options.EnableRegisteredFiles && _ring.InitFileTable(Math.Min(_maxConnections, MaxRegisteredFiles) + 2))
        {
            _listenSocketFileIndex = _ring.RegisterFd(_listenSocketFd);
            _eventFdFileIndex = _ring.RegisterFd(_eventFd);
        }

        // Provided buffer ring for multishot recv — eliminates per-recv Pin()/Dispose().
        Version? kernel = IoUringKernelFeatures.CurrentKernel();
        if (_options.EnableBufferRing && !IoUringKernelFeatures.ShouldUseBufferRing(true, kernel))
        {
            _logger.LogInformation(
                "Kernel {Kernel} has no multishot receive (needs {Minimum}+); using single-shot receive.",
                kernel?.ToString() ?? "unknown",
                IoUringKernelFeatures.MultishotRecvMinimum);
            _bufferRing = null;
        }
        else if (_options.EnableBufferRing)
        {
            try
            {
                _bufferRing = new ProvidedBufferRing(
                    _ring.Fd, RECV_BUF_GROUP_ID,
                    _options.EffectiveBufferRingSize, _options.GetReceiveBufferSize(shared: true), _options.InitialReceiveBuffers,
                    ReceiveBufferMemory.Shared, minimumBuffers: _options.BufferRingSize != 0 ? _options.BufferRingSize : 8);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to register buffer ring — falling back to single-shot recv.");
                _bufferRing = null;
            }
        }
        else
        {
            _bufferRing = null;
        }
        _receiveBufferSize = _options.GetReceiveBufferSize(shared: _bufferRing != null);

        if (_options.EnableSingleIssuer &&
            (_ring.SetupFlags & IoUringConstants.IORING_SETUP_SINGLE_ISSUER) == 0)
        {
            _logger.LogDebug("IORING_SETUP_SINGLE_ISSUER is not supported by this kernel; continuing without it.");
        }
        _pipeScheduler = new IoUringPipeScheduler(WakeIoLoop);
        _directSends = new DirectSends(_ring, _pipeScheduler, _options.DirectSendLimit);

        var ioThread = new Thread(RunIoLoop)
        {
            IsBackground = true,
            Name = "io_uring IO Loop",
        };
        _ioLoopStarted = true;
        try
        {
            // Without the binding code's execution context, which application code run inline would see.
            ioThread.UnsafeStart();
        }
        catch
        {
            _ioLoopStarted = false;
            throw;
        }

        // The loop owns the ring from here on; wait until it has taken it over (enabled a disabled ring).
        if (Task.WaitAny([_loopActivated.Task], ShutdownStepTimeout) < 0)
            throw new InvalidOperationException("The io_uring loop did not start.");
        _loopActivated.Task.GetAwaiter().GetResult();
        LoopActivatedInBindForTests?.Invoke();
    }

    // Only the IO loop uses the slots. One is taken from _freeSlots for a new connection and returned when the connection has ended.
    private IoUringConnection? GetConnection(long slot) =>
        (ulong)slot < (ulong)_connectionSlots.Length ? _connectionSlots[slot] : null;

    private const int MaxRegisteredFiles = 16 * 1024;

    /// <summary>Doubles the number of slots, up to <see cref="IoUringTransportOptions.MaxConnections"/>. False if there are that many.</summary>
    private bool AddSlots()
    {
        int count = _connectionSlots.Length;
        int newCount = (int)Math.Min(_maxConnections, Math.Max(256, count * 2L));
        if (newCount <= count)
            return false;

        // First, so that returning a slot never allocates: a connection that ends must not fail to.
        _freeSlots.EnsureCapacity(newCount);
        Array.Resize(ref _slotGenerations, newCount);
        // Last: disposal reads the slots of a loop that is stuck.
        var slots = new IoUringConnection?[newCount];
        Array.Copy(_connectionSlots, slots, count);
        Volatile.Write(ref _connectionSlots, slots);
        // The lowest is used first.
        for (int i = newCount - 1; i >= count; i--)
            _freeSlots.Push(i);
        return true;
    }

    private void SetConnection(long slot, IoUringConnection conn)
    {
        int s = (int)slot;
        _slotGenerations[s]++;
        conn.Generation = _slotGenerations[s];
        _connectionSlots[s] = conn;
        _activeConnectionCount++;
        Interlocked.Increment(ref s_activeConnections);
    }

    // Test seam: positions a free slot's generation counter (the next occupant gets generation + 1), for example so
    // that its 16-bit wire value repeats an earlier occupant's. Call only while the slot is free and the loop idle.
    internal void SetSlotGenerationForTests(int slot, long generation) => _slotGenerations[slot] = generation;

    internal void WakeIoLoopForTests() => WakeIoLoop();

    internal System.IO.Pipelines.PipeScheduler? LoopSchedulerForTests => _pipeScheduler;

    internal DirectSends DirectSendsForTests => _directSends!;

    internal System.Buffers.MemoryPool<byte> MemoryPoolForTests => _memoryPool;

    // Test seams: the IO loop owns the count; tests read it once the ring is idle.
    internal int ActiveConnectionCountForTests => Volatile.Read(ref _activeConnectionCount);

    internal bool OwnsListenSocket => _ownsListenSocket;

    // Test seam: runs in Bind once the IO loop has taken over the ring (a throw makes Bind fail at that point).
    internal Action? LoopActivatedInBindForTests { get; set; }

    internal bool UsesMultishotAcceptForTests => _useMultishotAccept;

    /// <summary>
    /// Returns the admission reservations and gauge share of connections still counted. Only the ring's owner (or
    /// disposal once no loop runs) may call it; it zeroes the count, so it releases each reservation once.
    /// </summary>
    private void ReleaseResidualAccounting()
    {
        int residual = _activeConnectionCount;
        if (residual == 0)
            return;

        _activeConnectionCount = 0;
        Interlocked.Add(ref s_activeConnections, -residual);
        _admission.Release(residual);
    }

    private void RemoveConnection(long slot)
    {
        int s = (int)slot;
        if (_connectionSlots[s] != null)
        {
            _recvRetryState.OnConnectionReleased(slot);
            _connectionSlots[s] = null;
            _activeConnectionCount--;
            Interlocked.Decrement(ref s_activeConnections);
            _admission.Release();
            _freeSlots.Push(s);
            if (_stopping && _activeConnectionCount == 0)
                _connectionsDrained.TrySetResult();
        }
    }

    private unsafe bool SubmitAccept()
    {
        if (_acceptInFlight)
            return true;

        if (_ring.TryGetSqe(out IoUringSqe* sqe))
        {
            sqe->Opcode = IoUringConstants.IORING_OP_ACCEPT;
            sqe->Flags = 0;
            sqe->AddrOrSpliceOffIn = 0;
            sqe->OffOrAddr2 = 0;
            sqe->Len = 0;
            sqe->OpFlags = IoUringConstants.SOCK_NONBLOCK | IoUringConstants.SOCK_CLOEXEC;
            sqe->IoPrio = 0;
            sqe->UserData = IoUringConstants.ACCEPT_USER_DATA;
            if (_useMultishotAccept)
                sqe->IoPrio = (ushort)IoUringConstants.IORING_ACCEPT_MULTISHOT; // multishot is set in ioprio, NOT op_flags
            if (_listenSocketFileIndex >= 0)
            {
                sqe->Fd = _listenSocketFileIndex;
                sqe->Flags |= IoUringConstants.IOSQE_FIXED_FILE;
            }
            else
            {
                sqe->Fd = _listenSocketFd;
            }
            _acceptMultishotActive = _useMultishotAccept;
            _acceptInFlight = true;
            _acceptRetryRequired = false;
            _acceptCancelRequested = false;
            _acceptControlUnsubmitted = true;
            return true;
        }

        _acceptRetryRequired = true;
        _acceptControlUnsubmitted = true; // SQ full: let the fairness point drain it
        return false;
    }

    /// <summary>Submits a READ SQE on the eventfd.</summary>
    private unsafe bool SubmitEventFdRead()
    {
        var adapter = new EventFdReadSubmitAdapter(this);
        return _eventFdReadState.TrySubmitEventFdRead(ref adapter);
    }

    private readonly unsafe struct EventFdReadSubmitAdapter(IoUringConnectionListener listener)
        : ListenerEventFdReadState.IEventFdReadSubmitAdapter<EventFdReadSubmitAdapter>
    {
        private readonly IoUringConnectionListener _listener = listener;

        public static bool TrySubmitEventFdRead(ref EventFdReadSubmitAdapter self)
        {
            if (!self._listener._ring.TryGetSqe(out IoUringSqe* sqe))
                return false;

            sqe->Opcode = IoUringConstants.IORING_OP_READ;
            sqe->Flags = 0;
            sqe->AddrOrSpliceOffIn = (ulong)(nint)Unsafe.AsPointer(ref self._listener._eventFdReadBuf[0]);
            sqe->Len = sizeof(ulong);
            sqe->OpFlags = 0;
            sqe->IoPrio = 0;
            sqe->UserData = IoUringConstants.EVENTFD_USER_DATA;
            if (self._listener._eventFdFileIndex >= 0)
            {
                sqe->Fd = self._listener._eventFdFileIndex;
                sqe->Flags |= IoUringConstants.IOSQE_FIXED_FILE;
            }
            else
            {
                sqe->Fd = self._listener._eventFd;
            }

            return true;
        }
    }

    /// <summary>
    /// Wakes the IO loop immediately by writing to the eventfd.
    /// Called from drain task threads when recv resubmission is needed.
    /// </summary>
    private unsafe void WakeIoLoop()
    {
        var adapter = new EventFdWakeAdapter(this);
        _eventFdWakeState.Wake(ref adapter);
    }

    private readonly unsafe struct EventFdWakeAdapter(IoUringConnectionListener listener)
        : ListenerEventFdWakeState.IEventFdWakeAdapter<EventFdWakeAdapter>
    {
        private readonly IoUringConnectionListener _listener = listener;

        public static void Write(ref EventFdWakeAdapter self)
        {
            nint written;
            do
            {
                written = Libc.write(
                    self._listener._eventFd,
                    Unsafe.AsPointer(ref self._listener._eventFdWriteBuf[0]),
                    sizeof(ulong));
            }
            while (written < 0 && Marshal.GetLastPInvokeError() == IoUringConstants.EINTR);

            // EAGAIN means the counter is saturated: a wake is pending anyway. Nothing else is expected.
            if (written < 0 && Marshal.GetLastPInvokeError() != IoUringConstants.EAGAIN)
                self._listener._logger.LogError("Waking the io_uring loop failed with errno {Errno}.", Marshal.GetLastPInvokeError());
        }

        public static ValueTask CloseAsync(ref EventFdWakeAdapter self)
        {
            if (Libc.close(self._listener._eventFd) < 0)
            {
                self._listener._logger.LogWarning(
                    "close(fd={Fd}) failed with errno {Errno}",
                    self._listener._eventFd,
                    Marshal.GetLastPInvokeError());
            }

            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Loop thread, which looks at the queue before it waits.</summary>
    private void RequestRecvResubmit(long connectionId, long generation) =>
        _recvResubmitQueue.Enqueue((connectionId, generation));

    private void RequestShutdown(long connectionId, long generation)
    {
        _shutdownRequestQueue.Enqueue((connectionId, generation));
        WakeIoLoop();
    }

    private void RequestSendRetry(long connectionId, long generation)
    {
        _sendRetryState.RequestSendRetry(connectionId, generation);
    }

    /// <summary>Switches on a socket option that <see cref="Socket"/> has no name for.</summary>
    private static unsafe void EnableSocketOption(Socket socket, int level, int optname)
    {
        int on = 1;
        if (Libc.setsockopt((int)socket.SafeHandle.DangerousGetHandle(), level, optname, (nint)(&on), sizeof(int)) < 0)
            throw new SocketException(Marshal.GetLastPInvokeError());
    }

    private void RunIoLoop()
    {
        // OPT B: mark this thread so PipeScheduler.Schedule called on the IO loop
        // (e.g. via SetResult-inlined async continuations during ProcessCompletions)
        // skips the eventfd write — the outer loop will drain on next iteration.
        _pipeScheduler!.MarkIoThread();

        // OPT C: spin budget before parking on SubmitAndWait. Configurable via
        // env var IOURING_SPIN_COUNT. 0 disables (legacy behaviour: always block).
        // When >0, after a productive iteration we spin briefly polling for new
        // CQEs / pipe-scheduler work before re-blocking — reduces wakeup latency
        // under sustained load (epoll-style busy poll).
        int spinBudget = 0;
        var spinEnv = Environment.GetEnvironmentVariable("IOURING_SPIN_COUNT");
        if (!string.IsNullOrEmpty(spinEnv) && int.TryParse(spinEnv, out var parsed) && parsed > 0)
            spinBudget = parsed;

        var token = _cts.Token;
        try
        {
            try
            {
                if (_applicationBatches != null)
                {
                    _applicationBatches.AttachLoop();
                    // An application that writes a response in pieces wakes this thread with the first one. If that interrupted the
                    // application, each piece would be sent by itself, at twice the cost for a large response over TLS.
                    Libc.TryStopPreemptingOnWakeUp();
                }
                _ring.EnableRings();
                _ring.TakeOwnership();
                // A host can allow setting a ring up and forbid entering it. While Bind waits, there is still a way back.
                if (_ring.CheckEnter() is not 0 and var errno)
                    throw new InvalidOperationException($"io_uring_enter failed with errno {errno}");
                // Only now, or the ring would count as busy. And only here: the kernel cancels a thread's requests when it exits.
                SubmitAccept();
                SubmitEventFdRead();
                _loopActivated.TrySetResult();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Enabling the io_uring ring on its IO loop failed.");
                _loopActivated.TrySetException(ex);
                return;
            }

            while (!token.IsCancellationRequested)
            {
                try
                {
                    IoLoopIterationHook?.Invoke();
                    ProcessLifecycleCommands();
                    AcceptHandedOver();
                    FlushPendingAccepts();
                    // Drain pipe scheduler work items (send loop continuations).
                    DrainShutdownRequests();
                    _pipeScheduler?.DrainWorkItems();
                    DrainRecvResubmitQueue();
                    RetryControlOperations();

                    bool didWork = false;
                    if (spinBudget > 0)
                    {
                        // Submit any pending SQEs (no wait). If CQEs are already there OR
                        // the pipe scheduler has work, process them without parking.
                        _ring.Submit();
                        for (int i = 0; i < spinBudget; i++)
                        {
                            // Finished requests that the kernel defers only show up after entering it.
                            if (i % 64 == 63 && _ring.NeedsGetEvents)
                                _ring.Submit();
                            if (_ring.TryPeekCompletion(out _))
                            {
                                ProcessCompletions();
                                didWork = true;
                                break;
                            }
                            if (_pipeScheduler != null && _pipeScheduler.HasWork)
                            {
                                _pipeScheduler.DrainWorkItems();
                                didWork = true;
                                break;
                            }
                        }
                    }

                    _applicationBatches?.Flush();
                    if (didWork)
                    {
                        _directSends!.TakeBack(idle: false);
                    }
                    else
                    {
                        // Sending takes place in this call, and usually leaves completions behind. Were it part of the wait below, every
                        // application thread that flushes meanwhile would take the loop for parked and wake it for nothing.
                        // Completions that found the queue full have to be fetched, even while there are always newer ones to handle.
                        if (_ring.HasUnsubmittedSqes || _ring.HasNodropOverflowBacklog)
                            _ring.Submit();
                        // A part at a time, but the ring must not wait while there are sends that nobody has begun.
                        for (bool idle = !_ring.TryPeekCompletion(out _); _directSends!.TakeBack(idle); idle = true)
                        {
                            _ring.Submit();
                            if (_ring.TryPeekCompletion(out _))
                                break;
                        }
                        if (!_ring.TryPeekCompletion(out _))
                            WaitForCompletions();
                        ProcessCompletions();
                    }
                    _consecutiveErrors = 0;

                    // Drain work items again — send completions during ProcessCompletions
                    // may have resumed send loops that filled new SQEs via PipeScheduler.
                    _pipeScheduler?.DrainWorkItems();
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _consecutiveErrors++;
                    _logger.LogError(ex, "Error in IO loop (consecutive: {Count})", _consecutiveErrors);
                    if (_consecutiveErrors > 5)
                    {
                        FailRing(new InvalidOperationException(
                            "The io_uring loop exceeded its consecutive error limit.",
                            ex));
                        break;
                    }
                    Thread.Yield();
                }
            }
        }
        finally
        {
            _applicationBatches?.DetachLoop();
            // A dead loop can no longer cancel its accept request, so stop the port accepting first (no-op once
            // unbind has released the listening socket).
            StopAcceptingAfterLoopExit();
            _stopping = true;
            // Nor will another connection be accepted, whatever ended the loop: release a waiting AcceptAsync.
            _acceptChannel.Writer.TryComplete();
            DiscardParkedAccepts();
            StopTakingOver();

            TeardownOutcome outcome;
            try
            {
                outcome = DrainKernelOperations() ? TeardownOutcome.Quiesced : TeardownOutcome.Quarantined;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Draining the io_uring ring during shutdown failed.");
                outcome = TeardownOutcome.Quarantined;
            }
            Volatile.Write(ref _teardownOutcome, (int)outcome);
            // No request names it any more. If this loop failed, whoever lent the socket can close it without waiting for the disposal.
            if (outcome == TeardownOutcome.Quiesced)
                ReleaseListenSocket(unregisterFixedFile: true);
            // Nothing will retry receives for this listener any more.
            ReportRecvRetryDepth(loopEnded: true);
            // Nor release connections through the normal close path: return their admission (shared with sibling
            // rings, which must not be starved by a ring that stopped or was quarantined) and gauge share now.
            ReleaseResidualAccounting();

            // The loop can make no further progress: settle what it could not finish, so that no application waits for it.
            foreach (var conn in _connectionSlots)
            {
                if (outcome == TeardownOutcome.Quiesced)
                    conn?.ForceCleanupAfterRingClosed();
                else
                    conn?.AbandonAfterFailedTeardown();
            }
            // Nothing will service lifecycle commands again: an unbind or dispose waiting for the IO loop to
            // stop accepting or to drain connections would otherwise wait forever.
            _acceptStopped.TrySetResult();
            _connectionsDrained.TrySetResult();
            _ioLoopStopped.TrySetResult();
        }
    }

    /// <summary>
    /// Ends every request the kernel still holds, so that the memory they reference can be released. Closing the
    /// ring fd is not enough: the kernel cancels requests asynchronously after close() returns, and a receive or
    /// send it is still running can touch its buffer after that. Must run on the thread that owns the ring.
    /// Aborts the remaining connections, shuts their sockets down, cancels every request and consumes completions
    /// (closing accepted sockets and finalizing connections as usual) until every submitted request has posted
    /// its final completion. Returns false if that did not happen before <see cref="TeardownDrainTimeout"/>.
    /// </summary>
    private bool DrainKernelOperations()
    {
        _stopping = true;
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        long deadline = Stopwatch.GetTimestamp() + (long)(TeardownDrainTimeout.TotalSeconds * Stopwatch.Frequency);
        long cancelInterval = Stopwatch.Frequency / 20;
        long nextCancel = 0;
        int consecutiveFailures = 0;

        AbortRemainingConnections();

        while (_ring.OutstandingOperations > 0)
        {
            long now = Stopwatch.GetTimestamp();
            if (now >= deadline)
                break;

            bool progressed = false;
            try
            {
                // Re-issued while requests remain: a cancel can race a request that is not cancellable yet.
                if (_teardownCancelsInFlight == 0 && now >= nextCancel)
                {
                    SubmitTeardownCancels();
                    nextCancel = now + cancelInterval;
                }

                _ring.Submit();
                _ring.EnterForTeardown();
                progressed = DrainTeardownCompletions();
                DrainLoopQueues();
                consecutiveFailures = 0;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An io_uring teardown drain step failed.");
                if (++consecutiveFailures > 5)
                    break;
            }

            if (!progressed && _ring.OutstandingOperations > 0)
                Thread.Sleep(1);
        }

        long outstanding = _ring.OutstandingOperations;
        if (outstanding == 0)
        {
            _ring.SealSubmissions();
            // The last completions may have queued the work that finalizes their connections.
            while (DrainLoopQueues())
            {
            }
            if (_ring.OutstandingOperations != 0)
                return false; // cannot happen: the ring is sealed
            // Unregistering fixed files is reserved to the issuer on newer SINGLE_ISSUER kernels, so the remaining
            // sockets are closed here, on the thread that owns the ring.
            CloseRemainingSockets();
            return true;
        }

        _logger.LogError(
            "{Outstanding} io_uring request(s) did not complete within {Timeout}; the ring and every buffer it may " +
            "still use are kept alive for the rest of the process instead of being released.",
            outstanding,
            TeardownDrainTimeout);
        // Close sockets accepted by completions already posted. Entering the ring for this is the issuer's privilege on a
        // SINGLE_ISSUER ring, so it happens here and not on the disposing thread.
        RunDisposeCleanupStep("quarantine completion snapshot drain", () =>
        {
            var result = ListenerStoppedCompletionDrain.Drain(_ring);
            if (result.Failure is not null)
                throw result.Failure;
            if (result.MaterializationErrno != 0)
                _logger.LogWarning("Materializing completions of a quarantined ring failed with errno {Errno}.", result.MaterializationErrno);
        });
        return false;
    }

    /// <summary>Runs everything other threads and completions queued for the loop. Returns whether there was anything.</summary>
    private bool DrainLoopQueues()
    {
        bool any = _pipeScheduler is { HasWork: true } || !_shutdownRequestQueue.IsEmpty || !_recvResubmitQueue.IsEmpty;
        DrainShutdownRequests();
        _pipeScheduler?.DrainWorkItems();
        DrainRecvResubmitQueue();
        return any;
    }

    private void CloseRemainingSockets() =>
        ListenerDisposeCleanup.RunIsolatedPerItem(
            LiveConnections(),
            "connection close",
            RunDisposeCleanupStep,
            static conn => conn.CloseSocketFd());

    private List<IoUringConnection> LiveConnections()
    {
        var connections = new List<IoUringConnection>();
        foreach (var conn in _connectionSlots)
        {
            if (conn != null)
                connections.Add(conn);
        }
        return connections;
    }

    private void AbortRemainingConnections()
    {
        foreach (var conn in _connectionSlots)
        {
            if (conn == null)
                continue;

            try
            {
                ShutDown(conn, new ConnectionAbortedException("Transport is shutting down."));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Aborting connection {Id} during shutdown failed.", conn.ConnectionId);
            }
        }
    }

    private void SubmitTeardownCancels()
    {
        if (SuppressTeardownCancels)
            return;

        // One request ends everything on Linux 5.19+. Older kernels fail it with EINVAL and rely on the targeted
        // cancels below and on the socket shutdowns, which complete the connections' receives and sends.
        TrySubmitTeardownCancel(
            0,
            IoUringConstants.IORING_ASYNC_CANCEL_ALL | IoUringConstants.IORING_ASYNC_CANCEL_ANY);
        if (_acceptInFlight)
            TrySubmitTeardownCancel(IoUringConstants.ACCEPT_USER_DATA, 0);
        if (_eventFdReadState.ReadInFlight)
            TrySubmitTeardownCancel(IoUringConstants.EVENTFD_USER_DATA, 0);
    }

    private unsafe void TrySubmitTeardownCancel(ulong targetUserData, uint cancelFlags)
    {
        if (!_ring.TryGetSqe(out IoUringSqe* sqe))
            return;

        sqe->Opcode = IoUringConstants.IORING_OP_ASYNC_CANCEL;
        sqe->Fd = -1;
        sqe->AddrOrSpliceOffIn = targetUserData;
        sqe->OpFlags = cancelFlags;
        sqe->UserData = IoUringConstants.TEARDOWN_CANCEL_USER_DATA;
        _teardownCancelsInFlight++;
    }

    private bool DrainTeardownCompletions()
    {
        bool drained = false;
        while (_ring.TryPeekCompletion(out var cqe))
        {
            drained = true;
            try
            {
                DispatchCompletion(cqe);
            }
            catch (Exception ex)
            {
                try
                {
                    HandleCompletionError(cqe, ex);
                }
                catch (Exception inner)
                {
                    _logger.LogWarning(inner, "Handling a failed completion during teardown failed.");
                }
            }
            finally
            {
                _ring.AdvanceCompletion();
            }
        }

        return drained;
    }

    /// <summary>
    /// A dead IO loop can no longer cancel its outstanding accept, and the kernel keeps accepting through that
    /// request (it holds its own reference to the listen socket, so closing our handle would not stop it).
    /// Shutting the listening socket down makes new clients get refused and fails the accept request, so the port
    /// stops accepting before unbind is acknowledged.
    /// </summary>
    private void StopAcceptingAfterLoopExit()
    {
        // A lent socket must keep serving the sibling rings; the drain cancels this ring's accept instead.
        if (!_ownsListenSocket || Volatile.Read(ref _listenSocketReleased) != 0)
            return;

        try
        {
            _listenSocket.Shutdown(SocketShutdown.Both);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // Already shut down or disposed: nothing left to stop.
        }
    }

    /// <summary>
    /// Runs IO-loop-owned lifecycle commands requested from other threads by <see cref="UnbindAsync"/>
    /// and <see cref="DisposeAsync"/>.
    /// </summary>
    private void ProcessLifecycleCommands()
    {
        if (Volatile.Read(ref _acceptStopRequested) != 0)
        {
            if (!_acceptStopBegun)
            {
                _acceptStopBegun = true;
                StopTakingOver();
                DiscardParkedAccepts();
                TryCompleteAcceptStop();
            }
            // Re-attempts the cancel while the accept request is still live (SQ was full, or the
            // cancel raced the accept's start and reported ENOENT).
            TrySubmitAcceptCancel();
        }

        if (Volatile.Read(ref _forceCloseRequested) != 0 && !_forceCloseBegun)
        {
            _forceCloseBegun = true;
            foreach (var conn in _connectionSlots)
            {
                // Connections the application has disposed may finish sending; everything else is aborted.
                if (conn != null && !conn.ApplicationDisposed)
                    ShutDown(conn, new ConnectionAbortedException("Transport is shutting down."));
            }

            if (_activeConnectionCount == 0)
                _connectionsDrained.TrySetResult();
        }
    }

    private unsafe void TrySubmitAcceptCancel()
    {
        if (!_acceptInFlight || _acceptCancelInFlight)
            return;

        if (!_ring.TryGetSqe(out IoUringSqe* sqe))
        {
            // SQ full: the next loop iteration flushes it and retries. Until then make the fairness point submit, so
            // the queue drains even while completions keep arriving.
            _acceptControlUnsubmitted = true;
            WakeIoLoop();
            return;
        }

        sqe->Opcode = IoUringConstants.IORING_OP_ASYNC_CANCEL;
        sqe->Fd = -1;
        sqe->AddrOrSpliceOffIn = IoUringConstants.ACCEPT_USER_DATA;
        sqe->UserData = IoUringConstants.ACCEPT_CANCEL_USER_DATA;
        _acceptCancelInFlight = true;
        _acceptCancelRequested = true;
        _acceptControlUnsubmitted = true;
    }

    /// <summary>
    /// Completes accept shutdown once no accept or cancel request is outstanding: closes the listen socket
    /// (new clients are refused from here on) and releases <see cref="UnbindAsync"/>.
    /// </summary>
    private void TryCompleteAcceptStop()
    {
        if (!_stopping || !_acceptStopBegun || _acceptInFlight || _acceptCancelInFlight)
            return;

        ReleaseListenSocket(unregisterFixedFile: true);
        _acceptStopped.TrySetResult();
    }

    private void ReleaseListenSocket(bool unregisterFixedFile)
    {
        if (Interlocked.Exchange(ref _listenSocketReleased, 1) != 0)
            return;

        // Stop listening before anything else: closing our descriptor alone does not, while a fixed-file slot whose
        // unregister failed, or a ring that is kept (quarantine), still references the socket.
        StopListening();

        // Only valid while the ring is open (fd numbers can be reused after it closes).
        if (unregisterFixedFile && _listenSocketFileIndex >= 0)
        {
            try { _ring.UnregisterFd(_listenSocketFileIndex); } catch { }
            _listenSocketFileIndex = -1;
        }

        RunDisposeCleanupStep("listen socket handle release", () =>
        {
            if (_listenSocketFdRefAdded)
            {
                _listenSocket.SafeHandle.DangerousRelease();
                Volatile.Write(ref _listenSocketReferenceReleased, 1);
            }
        });
        // A lent socket is shut down and closed by its owner once every ring has stopped accepting.
        if (_ownsListenSocket)
            RunDisposeCleanupStep("listen socket dispose", _listenSocket.Dispose);
    }

    /// <summary>
    /// shutdown(2) on a listening TCP socket stops it listening (the kernel unhashes it, so new clients are refused
    /// and pending accepts fail) whoever else still holds a reference to it. Best effort and thread-safe (the
    /// socket's handle is reference-counted); a socket that never listened just reports ENOTCONN. Not for a lent
    /// socket: that would stop the sibling rings too.
    /// </summary>
    private void StopListening()
    {
        if (!_ownsListenSocket)
            return;

        try { _listenSocket.Shutdown(SocketShutdown.Both); }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Resumes receiving on connections whose paused flush has completed.</summary>
    private void DrainRecvResubmitQueue()
    {
        while (_recvResubmitQueue.TryDequeue(out var request))
        {
            var conn = GetConnection(request.ConnectionId);
            if (conn == null || conn.Generation != request.Generation)
                continue;

            switch (conn.ResumeReceiveAfterFlush())
            {
                case IoUringConnection.RecvOutcome.Continue:
                    ArmReceive(conn);
                    break;
                case IoUringConnection.RecvOutcome.Ended:
                    OnReceiveEnded(conn);
                    break;
                case IoUringConnection.RecvOutcome.Shutdown:
                    ApplyShutdown(conn);
                    break;
            }
        }
    }

    private void DrainShutdownRequests()
    {
        while (_shutdownRequestQueue.TryDequeue(out var request))
        {
            var conn = GetConnection(request.ConnectionId);
            if (conn != null && conn.Generation == request.Generation)
                ApplyShutdown(conn);
        }
    }

    private void ShutDown(IoUringConnection conn, Exception reason)
    {
        conn.RecordShutdown(reason);
        ApplyShutdown(conn);
    }

    /// <summary>Carries out a recorded shutdown: ends the TCP connection, sending and receiving.</summary>
    private void ApplyShutdown(IoUringConnection conn)
    {
        conn.ApplyShutdown();
        conn.EndReceive(null);
        OnReceiveEnded(conn);
    }

    /// <summary>
    /// Receiving has ended or is ending: forgets retries, cancels a receive the kernel still has armed, and finalizes the
    /// connection if nothing else is left. The cancel is needed after a shutdown too: a receive prepared before the socket was
    /// shut down and submitted afterwards can stay armed, because the wake-up the shutdown caused is already over.
    /// </summary>
    private void OnReceiveEnded(IoUringConnection conn)
    {
        _recvRetryState.OnConnectionClosing(conn.NumericConnectionId);
        if (conn.HasRecvInFlight)
            CancelReceive(conn);
        TryFinalize(conn);
    }

    private void CancelReceive(IoUringConnection conn)
    {
        if (conn.RecvCancelPending || conn.SubmitRecvCancel())
        {
            _recvRetryState.RemoveRecvCancelRetry(conn.NumericConnectionId);
            return;
        }

        _recvRetryState.AddRecvCancelRetry(conn.NumericConnectionId, new(conn.Generation, conn.RecvEpoch));
        _recvRetryState.MarkBlockedOnSq();
    }

    /// <summary>Arms a receive if the connection may have one; retried later if the submission queue is full.</summary>
    private void ArmReceive(IoUringConnection conn)
    {
        if (!conn.CanArmReceive)
            return;

        if (_bufferRing != null ? conn.SubmitBufferRingRecv(RECV_BUF_GROUP_ID) : conn.SubmitRecv())
            return;

        _recvRetryState.AddRecvRetry(conn.NumericConnectionId);
        _recvRetryState.MarkBlockedOnSq();
        ReportRecvRetryDepth();
    }

    /// <summary>Retries RECV submissions that previously failed (SQ full, or the buffer pool ran dry).</summary>
    private void RetryFailedRecvs()
    {
        long now = Stopwatch.GetTimestamp();
        long notBefore = Volatile.Read(ref _recvRetryNotBeforeTimestamp);
        bool early = now < notBefore;
        if (early)
            RearmIfFiredEarly(ref _recvRetryTimerFired, _recvRetryTimer, notBefore, now);

        // Re-arming more sockets than there are free provided buffers only produces another round of
        // ENOBUFS. All buffers are free right after the CQ drains, so half the ring bounds the number of
        // sockets that can complete before their buffers are recycled even if every one of them has data.
        int maxArms = early ? 0 // cancels only
            : _bufferRing != null ? Math.Max(1, _bufferRing.Count / 2)
            : int.MaxValue;
        _recvRetryState.RetryFailedRecvs(_connectionSlots, _bufferRing, RECV_BUF_GROUP_ID, maxArms);
    }

    /// <summary>
    /// Provided-buffer exhaustion is resolved by progress, not time: the completions that hold buffers are
    /// processed and recycled, then the retry pass at the end of the same CQ drain re-arms the victims.
    /// Only a long streak with no successful receive in between means buffers are not coming back
    /// (or the peer is flooding faster than we can drain), and then we back off instead of spinning.
    /// Before that, the kernel gets more buffers, once per pass: everybody who found none in it counts as one shortage.
    /// </summary>
    private void OnBufferExhausted()
    {
        if (!_buffersAddedInPass && _bufferRing!.Grow())
            _buffersAddedInPass = true;
        if (_buffersAddedInPass)
            return;

        int streakLimit = Math.Max(1024, _bufferRing!.Count * 8);
        if (++_enobufsStreak > streakLimit)
            ScheduleRecvRetry();
    }

    private void ScheduleRecvRetry()
    {
        _recvErrorBackoffMs = Math.Min(
            _recvErrorBackoffMs == 0 ? 10 : _recvErrorBackoffMs * 2,
            1000);
        Volatile.Write(
            ref _recvRetryNotBeforeTimestamp,
            Stopwatch.GetTimestamp() +
            (long)(_recvErrorBackoffMs * (double)Stopwatch.Frequency / 1000));
        Volatile.Write(ref _recvRetryTimerFired, 0);
        _recvRetryTimer.Change(_recvErrorBackoffMs, Timeout.Infinite);
    }

    private static void RearmIfFiredEarly(ref int fired, Timer timer, long notBeforeTimestamp, long now)
    {
        if (Interlocked.Exchange(ref fired, 0) == 0)
            return;

        long remainingMs = (notBeforeTimestamp - now) * 1000 / Stopwatch.Frequency + 1;
        timer.Change(remainingMs, Timeout.Infinite);
    }

    private void RetryControlOperations()
    {
        long now = Stopwatch.GetTimestamp();
        long acceptNotBefore = Volatile.Read(ref _acceptRetryNotBeforeTimestamp);
        if (ListenerAcceptRetryState.IsDueNow(
            _acceptRetryRequired,
            _acceptInFlight,
            _stopping || _acceptPaused || _acceptCancelInFlight,
            _cts.IsCancellationRequested,
            now,
            acceptNotBefore))
        {
            SubmitAccept();
        }
        else if (_acceptRetryRequired && !_acceptInFlight && now < acceptNotBefore)
        {
            RearmIfFiredEarly(ref _acceptRetryTimerFired, _acceptRetryTimer, acceptNotBefore, now);
        }
        if (_eventFdReadState.RetryRequired && !_cts.IsCancellationRequested)
        {
            var eventFdReadAdapter = new EventFdReadSubmitAdapter(this);
            _eventFdReadState.RetryPendingEventFdRead(ref eventFdReadAdapter);
        }
        RetryFailedFixedFileUnregisters();
    }

    private void RetryFailedFixedFileUnregisters()
    {
        if (_ring.FailedUnregisterCount == 0)
            return;

        long now = Stopwatch.GetTimestamp();
        long notBefore = Volatile.Read(ref _unregisterRetryNotBeforeTimestamp);
        if (now < notBefore)
        {
            RearmIfFiredEarly(ref _unregisterRetryTimerFired, _unregisterRetryTimer, notBefore, now);
            return;
        }

        if (_ring.RetryFailedUnregisters() == 0)
        {
            _unregisterRetryAttempts = 0;
            return;
        }

        // The slots stay reserved (never reused) and their sockets were shut down when they closed, so the cost of
        // failing for good is only the kernel's reference until the ring closes. Keep retrying, slowly.
        if (++_unregisterRetryAttempts == UnregisterRetryWarnAttempts)
        {
            _logger.LogError(
                "{Count} fixed-file slot(s) could not be unregistered after {Attempts} attempts; retrying every second.",
                _ring.FailedUnregisterCount,
                _unregisterRetryAttempts);
        }

        int delayMs = Math.Min(10 << Math.Min(_unregisterRetryAttempts, 7), 1000);
        Volatile.Write(
            ref _unregisterRetryNotBeforeTimestamp,
            now + (long)(delayMs * (double)Stopwatch.Frequency / 1000));
        Volatile.Write(ref _unregisterRetryTimerFired, 0);
        _unregisterRetryTimer.Change(delayMs, Timeout.Infinite);
    }

    private void ResumeSendRetries()
    {
        _sendRetryState.ResumeSendRetries(_connectionSlots);
    }

    private void ScheduleAcceptRetry(int errno)
    {
        bool resourceExhausted =
            errno is IoUringConstants.EMFILE or
                IoUringConstants.ENFILE or
                IoUringConstants.ENOMEM or
                IoUringConstants.ENOBUFS;
        _acceptErrorBackoffMs = resourceExhausted
            ? Math.Min(_acceptErrorBackoffMs == 0 ? 10 : _acceptErrorBackoffMs * 2, 1000)
            : 10;
        _acceptRetryRequired = true;
        Volatile.Write(
            ref _acceptRetryNotBeforeTimestamp,
            Stopwatch.GetTimestamp() +
            (long)(_acceptErrorBackoffMs * (double)Stopwatch.Frequency / 1000));
        Volatile.Write(ref _acceptRetryTimerFired, 0);
        _acceptRetryTimer.Change(_acceptErrorBackoffMs, Timeout.Infinite);
    }

    private void FailRing(Exception error)
    {
        // Not _stopping: unbind sets that while the loop keeps serving app-owned connections, and a fatal ring
        // error during that drain must still abort them and stop the loop.
        if (Interlocked.Exchange(ref _ringFailed, 1) != 0)
            return;

        _stopping = true;
        _logger.LogCritical(error, "The io_uring listener is stopping after a fatal ring error.");
        _acceptChannel.Writer.TryComplete(error);
        foreach (var conn in _connectionSlots)
        {
            if (conn != null)
                ShutDown(conn, new ConnectionAbortedException("The io_uring completion queue lost an event.", error));
        }
        _connectionsDrained.TrySetResult();
        _cts.Cancel();
    }


    // An accept or accept-cancel request was staged and may not have reached the kernel yet (IO loop only). Cleared at
    // a fairness point once nothing is left unsubmitted.
    private bool _acceptControlUnsubmitted;

    // Test seams: a smaller per-pass completion limit, and the number of completions each pass handled.
    private bool _buffersAddedInPass; // IO loop only
    // IO loop only. An exception ended the pass before it repeated receives that had failed, and nothing else announces those.
    private bool _passUnfinished;

    internal int ReceiveBuffersForTests => _bufferRing?.Count ?? 0;

    internal int? CompletionPassLimitForTests { get; set; }

    internal Action<int>? CompletionPassEndedForTests { get; set; }

    private void ProcessCompletions()
    {
        const int CompletionFairnessBatch = 32;
        int processedCompletions = 0;
        _buffersAddedInPass = false;
        _passUnfinished = true;
        // One pass handles at most a full completion queue, then returns to the loop, which submits everything staged
        // and runs the retry passes: completions that keep arriving must not hold back other connections' requests.
        int passLimit = CompletionPassLimitForTests ?? (int)_ring.CqEntries;

        // The listener treats any overflow delta as fail-safe evidence that CQ
        // ownership may now be ambiguous, so it stops instead of guessing.
        uint overflow = _ring.CqOverflowCount;
        if (overflow != _lastOverflowCount)
        {
            uint lost = overflow - _lastOverflowCount;
            _lastOverflowCount = overflow;
            FailRing(new InvalidOperationException(
                $"io_uring dropped {lost} completion queue event(s)."));
            return;
        }

        while (processedCompletions < passLimit && _ring.TryPeekCompletion(out var cqe))
        {
            try
            {
                DispatchCompletion(cqe);
            }
            catch (Exception ex)
            {
                HandleCompletionError(cqe, ex);
            }
            finally
            {
                _ring.AdvanceCompletion();
            }

            if (++processedCompletions % CompletionFairnessBatch == 0)
            {
                DrainShutdownRequests();
                _pipeScheduler?.DrainWorkItems();
                DrainRecvResubmitQueue();
                // A CQ that is never empty must not starve an unbind or dispose waiting for the loop, nor parked
                // accepts waiting for room in the accept channel.
                ProcessLifecycleCommands();
                FlushPendingAccepts();
                _applicationBatches?.Flush();
                // Send continuations this batch produced reach the kernel now rather than after the pass, and so do
                // accept and accept-cancel requests (pause/resume, unbind), including one an earlier short or EAGAIN
                // enter left unconsumed. Everything else staged (re-arms, cancels) goes with the loop's submit after
                // the pass, which the pass limit guarantees. Submitting on every staged request here instead made
                // requests at 4,000 connections on one ring wait over 2 s several times as often (measured).
                if (_pipeScheduler?.LastDrainedCount > 0 ||
                    _acceptStopBegun && !_acceptStopped.Task.IsCompleted ||
                    _acceptControlUnsubmitted)
                {
                    _ring.Submit();
                    if (!_ring.HasUnsubmittedSqes)
                        _acceptControlUnsubmitted = false;
                }
            }
        }

        _applicationBatches?.Flush();
        RetryFailedRecvs();
        RetryControlOperations();
        ResumeSendRetries();
        FlushPendingAccepts();
        // Retry passes and closes remove entries; keep the process-wide gauge live.
        ReportRecvRetryDepth();
        _passUnfinished = false;
        CompletionPassEndedForTests?.Invoke(processedCompletions);
    }

    private int _reportedRecvRetryDepth; // IO loop only

    /// <summary>Publishes this listener's change in receive-retry entries to the process-wide gauge (NEW-13).</summary>
    private void ReportRecvRetryDepth(bool loopEnded = false)
    {
        int depth = loopEnded ? 0 : _recvRetryState.RecvRetryCount;
        int delta = depth - _reportedRecvRetryDepth;
        if (delta == 0)
            return;

        _reportedRecvRetryDepth = depth;
        Diagnostics.TransportMetrics.OnReceiveRetriesChanged(delta);
    }

    private void DispatchCompletion(IoUringCqe cqe)
    {
        if (cqe.UserData == IoUringConstants.TEARDOWN_CANCEL_USER_DATA)
        {
            // Result is informational: the cancelled requests' own final completions are what end them.
            _teardownCancelsInFlight--;
            return;
        }

        if (cqe.UserData == IoUringConstants.EVENTFD_USER_DATA)
        {
            _eventFdReadState.OnEventFdReadCompletion();
            if (cqe.Res < 0 && !_cts.IsCancellationRequested)
                _logger.LogWarning("eventfd read failed with errno {Errno}; rearming.", -cqe.Res);
            DrainShutdownRequests();
            _pipeScheduler?.DrainWorkItems();
            DrainRecvResubmitQueue();
            // AcceptAsync wakes the loop through the eventfd when it makes room for parked accepts.
            FlushPendingAccepts();
            if (!_cts.IsCancellationRequested)
            {
                var eventFdReadAdapter = new EventFdReadSubmitAdapter(this);
                _eventFdReadState.TrySubmitEventFdRead(ref eventFdReadAdapter);
            }
            return;
        }

        if (cqe.UserData == IoUringConstants.ACCEPT_USER_DATA)
        {
            HandleAccept(cqe.Res, cqe.Flags);
            return;
        }

        if (cqe.UserData == IoUringConstants.ACCEPT_CANCEL_USER_DATA)
        {
            // Result is informational (0 cancelled, -ENOENT/-EALREADY raced the accept's own completion).
            // The accept request's terminal CQE is what ends it; ProcessLifecycleCommands re-issues the
            // cancel if the accept is somehow still live.
            _acceptCancelInFlight = false;
            TryCompleteAcceptStop();
            ResumeAcceptIfIdle();
            return;
        }

        var (connectionId, wireGeneration, opType) =
            IoUringConnection.DecodeUserData(cqe.UserData);
        var conn = GetConnection(connectionId);
        // user_data carries only the low 16 bits of the generation; see IoUringConnection.Generation.
        if (conn == null || (ushort)conn.Generation != wireGeneration)
        {
            if (opType == IoUringConnection.OpType.Recv &&
                (cqe.Flags & IoUringConstants.IORING_CQE_F_BUFFER) != 0 &&
                _bufferRing != null)
            {
                ushort staleBufferId =
                    (ushort)(cqe.Flags >> IoUringConstants.IORING_CQE_BUFFER_SHIFT);
                _bufferRing.RecycleBuffer(staleBufferId);
            }
            return;
        }

        switch (opType)
        {
            case IoUringConnection.OpType.Recv:
                HandleRecv(conn, cqe);
                break;
            case IoUringConnection.OpType.Send:
                conn.CompleteSend(cqe.Res);
                TryFinalize(conn);
                break;
            case IoUringConnection.OpType.Cancel:
                conn.RecvCancelPending = false;
                // Not found, yet not finished either: it was not cancellable at that moment. (Other errors are permanent.)
                if (cqe.Res is -IoUringConstants.ENOENT or -IoUringConstants.EALREADY && conn.HasRecvInFlight && !conn.WantsReceive)
                    CancelReceive(conn);
                ArmReceive(conn);
                TryFinalize(conn);
                break;
            default:
                _logger.LogWarning(
                    "Ignoring CQE with unknown operation type {OperationType}.",
                    (byte)opType);
                break;
        }
    }

    private void HandleCompletionError(IoUringCqe cqe, Exception error)
    {
        _logger.LogError(
            error,
            "Failed to dispatch io_uring completion 0x{UserData:x}.",
            cqe.UserData);

        if (cqe.UserData is IoUringConstants.EVENTFD_USER_DATA or
            IoUringConstants.ACCEPT_USER_DATA or
            IoUringConstants.ACCEPT_CANCEL_USER_DATA)
        {
            if (cqe.UserData == IoUringConstants.EVENTFD_USER_DATA)
            {
                _eventFdReadState.OnEventFdReadCompletionDispatchError();
            }
            else if (cqe.UserData == IoUringConstants.ACCEPT_CANCEL_USER_DATA)
            {
                _acceptCancelInFlight = false;
                TryCompleteAcceptStop();
                ResumeAcceptIfIdle();
            }
            else
            {
                // A multishot accept that posted F_MORE is still armed; only a final completion ends it.
                bool stillArmed = (cqe.Flags & IoUringConstants.IORING_CQE_F_MORE) != 0;
                _acceptInFlight = stillArmed;
                _acceptRetryRequired = !stillArmed;
            }
            return;
        }

        var (connectionId, wireGeneration, _) =
            IoUringConnection.DecodeUserData(cqe.UserData);
        var conn = GetConnection(connectionId);
        if (conn == null || (ushort)conn.Generation != wireGeneration)
            return;

        ShutDown(conn, new ConnectionAbortedException("The transport failed to process an io_uring completion.", error));
    }

    private void HandleAccept(int result, uint cqeFlags)
    {
        bool more = (cqeFlags & IoUringConstants.IORING_CQE_F_MORE) != 0;
        _acceptInFlight = more;
        bool delayedRetry = false;

        if (_stopping)
        {
            // Accept is shutting down (unbind or fatal error): reclaim any connection that raced the
            // cancel instead of surfacing it, and finish accept shutdown if nothing else is outstanding.
            if (result >= 0)
                Libc.close(result);
            TryCompleteAcceptStop();
            return;
        }

        if (result < 0)
        {
            int errno = -result;
            _acceptMultishotActive = more;

            // EINVAL means multishot accept is not supported — fall back to single-shot.
            if (errno == IoUringConstants.EINVAL && _useMultishotAccept)
            {
                _useMultishotAccept = false;
                _acceptMultishotActive = false;
                _logger.LogInformation("Multishot accept not supported; using single-shot accept.");
                if (!_cts.IsCancellationRequested)
                    SubmitAccept();
                return;
            }

            if (errno == IoUringConstants.ECANCELED && _acceptCancelRequested)
            {
                // Our own cancel (accept paused because the accept channel is full). It is re-armed when the
                // backlog is delivered (FlushPendingAccepts) or when the cancel completes, whichever is last.
            }
            else
            {
                if (!_cts.IsCancellationRequested && _acceptWarning.ShouldLog(out long suppressed))
                    _logger.LogWarning("Accept failed with errno {Errno} ({Suppressed} more failures since the last warning).", errno, suppressed);
                if (errno is not IoUringConstants.EAGAIN and
                    not IoUringConstants.EINTR and
                    not IoUringConstants.ECONNABORTED)
                {
                    ScheduleAcceptRetry(errno);
                    delayedRetry = true;
                }
            }
        }
        else
        {
            int socketFd = result;
            _acceptErrorBackoffMs = 0;
            Volatile.Write(ref _acceptRetryNotBeforeTimestamp, 0);

            if (_stopping)
            {
                Libc.close(socketFd);
                return;
            }

            _acceptMultishotActive = more;
            AdmitConnection(socketFd);
        }

        // If the accept request ended (F_MORE not set), rearm, unless it is paused or a cancel of it is still
        // outstanding (ResumeAcceptIfIdle runs when that completes).
        if (!more && !delayedRetry)
            ResumeAcceptIfIdle();
    }

    /// <summary>
    /// Decides what happens to a connection the kernel accepted for this ring. From here on it has a place within
    /// <see cref="IoUringTransportOptions.MaxConnections"/>, which every ring of the listener shares and which stays with it whichever
    /// ring serves it: whoever closes the descriptor gives the place back.
    /// </summary>
    private void AdmitConnection(int socketFd)
    {
        if (!_admission.TryReserve())
        {
            Libc.close(socketFd);
            Diagnostics.TransportMetrics.OnConnectionRejected();
            if (_rejectionWarning.ShouldLog(out long suppressed))
            {
                _logger.LogWarning(
                    "Connection limit ({Limit}) reached; rejecting new connections ({Suppressed} more since the last warning).",
                    _admission.Limit,
                    suppressed);
            }
        }
        else if (!TryHandOver(socketFd))
        {
            AcceptConnection(socketFd);
        }
    }

    // The rings of a multi-ring listener, once all of them exist. Each may give the others connections it accepted.
    private IoUringConnectionListener[]? _rings;
    private int _ringIndex;
    private int[] _ringLoads = [];

    // Connections other rings accepted for this one. Whoever takes a descriptor out owns it.
    private readonly ConcurrentQueue<int> _handedOver = new();
    private int _handedOverCount;
    private int _handOverClosed;

    // A ring that does not get around to them must not collect connections the others could serve, nor most of MaxConnections.
    private int _maxHandedOver = 32;

    /// <summary>Any thread, once: from now on accepted connections are distributed evenly over <paramref name="rings"/>.</summary>
    internal void JoinRings(IoUringConnectionListener[] rings, int index)
    {
        _ringIndex = index;
        _ringLoads = new int[rings.Length];
        _maxHandedOver = Math.Clamp(_maxConnections / (2 * rings.Length), 1, 32);
        Volatile.Write(ref _rings, rings);
    }

    internal int HandedOverForTests => Volatile.Read(ref _handedOverCount);

    internal int AdmittedForTests => _admission.Count;

    private int Load => Volatile.Read(ref _activeConnectionCount) + Volatile.Read(ref _handedOverCount);

    private bool CanTakeOver =>
        !_stopping &&
        Volatile.Read(ref _rings) != null &&
        Volatile.Read(ref _acceptPausedSignal) == 0 &&
        Volatile.Read(ref _handOverClosed) == 0 &&
        Volatile.Read(ref _handedOverCount) < _maxHandedOver;

    /// <summary>Gives an accepted connection to another ring if that one should serve it.</summary>
    private bool TryHandOver(int socketFd)
    {
        if (Volatile.Read(ref _rings) is not { } rings)
            return false;

        for (int i = 0; i < rings.Length; i++)
            _ringLoads[i] = i == _ringIndex || rings[i].CanTakeOver ? rings[i].Load : -1;
        int chosen = ConnectionBalancer.Choose(_ringLoads, _ringIndex);
        return chosen != _ringIndex && rings[chosen].TryTakeOver(socketFd);
    }

    /// <summary>Called by another ring's thread. False: this ring takes no connections, the caller keeps it.</summary>
    private bool TryTakeOver(int socketFd)
    {
        if (!CanTakeOver)
            return false;

        if (Interlocked.Increment(ref _handedOverCount) > _maxHandedOver)
        {
            Interlocked.Decrement(ref _handedOverCount);
            return false;
        }

        try
        {
            _handedOver.Enqueue(socketFd);
        }
        catch (OutOfMemoryException)
        {
            Interlocked.Decrement(ref _handedOverCount);
            return false;
        }

        // If this ring stopped taking over in between, it may not have seen this one.
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref _handOverClosed) != 0)
            CloseHandedOver();
        else
            WakeIoLoop();
        return true;
    }

    /// <summary>
    /// Loop thread: accepts what other rings handed over. Not more than can wait at once: they may add connections faster than they
    /// are accepted here, and the ring has others to serve.
    /// </summary>
    private void AcceptHandedOver()
    {
        for (int i = 0; i < _maxHandedOver && _handedOver.TryDequeue(out int socketFd); i++)
        {
            Interlocked.Decrement(ref _handedOverCount);
            AcceptConnection(socketFd);
        }
    }

    /// <summary>
    /// Any thread: this ring stops accepting, or its loop has ended or is stuck. Nothing is taken over any more, and what is waiting is
    /// closed.
    /// </summary>
    private void StopTakingOver()
    {
        Interlocked.Exchange(ref _handOverClosed, 1);
        CloseHandedOver();
    }

    private void CloseHandedOver()
    {
        while (_handedOver.TryDequeue(out int socketFd))
        {
            Interlocked.Decrement(ref _handedOverCount);
            Libc.close(socketFd);
            _admission.Release();
        }
    }

    /// <summary>
    /// Turns an accepted descriptor, which has its place within the connection limit, into a connection and hands it over. Whatever
    /// fails, everything acquired so far is given back before anything is logged.
    /// </summary>
    private void AcceptConnection(int socketFd)
    {
        int slot = -1;
        int fileIndex = -1;
        IoUringConnection? conn = null;
        try
        {
            if (_stopping)
                throw new ConnectionAbortedException("The listener is stopping.");
            if (_freeSlots.Count == 0 && !AddSlots())
                throw new InvalidOperationException("There is no free connection slot.");
            slot = _freeSlots.Pop();

            // Usually ENOTCONN: the client reset the connection while it waited to be accepted.
            IPEndPoint remoteEndPoint = Libc.GetPeerEndPoint(socketFd) ??
                throw IoUringConnection.ToException(Marshal.GetLastPInvokeError());
            if (_ring.HasRegisteredFiles)
                fileIndex = _ring.RegisterFd(socketFd);
            var created = new IoUringConnection(
                slot,
                socketFd,
                fileIndex,
                _ring,
                remoteEndPoint,
                Libc.GetLocalEndPoint(socketFd) ?? EndPoint,
                _receiveBufferSize,
                _pipeScheduler!,
                _applicationScheduler,
                _logger,
                useBufferRing: _bufferRing != null,
                maxReadBufferSize: _options.MaxReadBufferSize,
                maxWriteBufferSize: _options.MaxWriteBufferSize,
                memoryPool: _memoryPool,
                receiveBudget: _options.ReceiveBudget,
                finOnError: _options.FinOnError,
                directSends: _directSends);
            // First, because ending the connection needs them.
            created.InitializeIoCallbacks(RequestRecvResubmit, RequestSendRetry, RequestShutdown, sendLoopEnded: OnReceiveEnded);
            SetConnection(slot, created);
            conn = created;
            conn.StartSendLoop();
            DeliverAccepted(conn);
        }
        catch (Exception ex)
        {
            if (conn != null)
            {
                // It is in its slot, so it ends like any other connection.
                conn.Discard("The connection could not be set up.");
            }
            else
            {
                if (fileIndex >= 0)
                    _ring.UnregisterFd(fileIndex);
                if (slot >= 0)
                    _freeSlots.Push(slot);
                Libc.close(socketFd);
                _admission.Release();
            }

            // A peer that is gone already is routine; anything else is worth knowing about.
            bool routine = ex is ConnectionResetException or ConnectionAbortedException or
                SocketException { SocketErrorCode: SocketError.NotConnected or SocketError.ConnectionReset };
            _logger.Log(routine ? LogLevel.Debug : LogLevel.Error, ex, "Setting up an accepted connection failed.");
        }
    }

    /// <summary>Aborts and disposes connections that wait for room in the accept channel: nobody will accept them now.</summary>
    private void DiscardParkedAccepts()
    {
        while (_pendingAccepts.TryDequeue(out IoUringConnection? conn))
            conn.Discard("The listener stopped before the connection was accepted.");
        _acceptPaused = false;
        Volatile.Write(ref _acceptPausedSignal, 0);
    }

    /// <summary>
    /// Waits in the kernel, unless something is due that no completion announces: queued work, handed-over connections, receives to
    /// resume, a pass that failed before its end, an eventfd read that could not be armed, an accept retry, or receive work that found
    /// the submission queue full.
    /// </summary>
    private void WaitForCompletions()
    {
        bool workLeft = !_pipeScheduler!.TryPark() || !_handedOver.IsEmpty || !_recvResubmitQueue.IsEmpty || _passUnfinished;
        long now = Stopwatch.GetTimestamp();
        bool acceptRetryDueNow = ListenerAcceptRetryState.IsDueNow(
            _acceptRetryRequired,
            _acceptInFlight,
            _stopping || _acceptPaused || _acceptCancelInFlight,
            _cts.IsCancellationRequested,
            now,
            Volatile.Read(ref _acceptRetryNotBeforeTimestamp));
        bool receivesDueNow = now >= Volatile.Read(ref _recvRetryNotBeforeTimestamp);
        bool recvRetryPassDueNow =
            _recvRetryState.HasPendingRetryPassWork && (receivesDueNow || _recvRetryState.HasRecvCancelRetries);
        if (!recvRetryPassDueNow)
            _recvRetryState.ClearBlockedOnSq();
        _ring.SubmitAndWait(
            ListenerIoLoopWaitPolicy.GetMinComplete(
                workLeft,
                _eventFdReadState.RetryPendingWithoutReadInFlight,
                acceptRetryDueNow,
                recvRetryPassDueNow &&
                    (_recvRetryState.BlockedOnSq || receivesDueNow && _recvRetryState.BudgetLimited)));
        _pipeScheduler.Unpark();
    }

    /// <summary>
    /// H-03: hands an accepted connection to <see cref="AcceptAsync"/>. When the accept channel is full the
    /// connection is parked (IO-loop owned, in arrival order) and accepting pauses: the multishot accept is
    /// cancelled, so further clients wait in the kernel's listen backlog (TCP backpressure, like SocketTransport
    /// when Kestrel stops calling AcceptAsync) instead of being accepted and then aborted. Connections the kernel
    /// accepted before the cancel landed are parked too. The admission limit bounds the parked set.
    /// </summary>
    private void DeliverAccepted(IoUringConnection conn)
    {
        if (_pendingAccepts.Count == 0 && TryDeliver(conn))
            return;
        if (_stopping)
        {
            // Unbind completed the channel after this accept was dispatched: it is closed, not full.
            conn.Discard("The listener stopped before the connection was accepted.");
            return;
        }

        _pendingAccepts.Enqueue(conn);
        if (_acceptPaused)
            return;

        _acceptPaused = true;
        Volatile.Write(ref _acceptPausedSignal, 1);
        Diagnostics.TransportMetrics.OnAcceptPaused(); // with a full fence: AcceptAsync looks at the signal after making room
        if (_acceptInFlight && _acceptMultishotActive)
            TrySubmitAcceptCancel();
    }

    /// <summary>
    /// A connection receives once it is in the accept channel, whose capacity therefore bounds the memory of connections Kestrel does not
    /// know about yet. Parked ones, which can be as many as fit into the listen backlog, wait in the kernel's buffers.
    /// </summary>
    private bool TryDeliver(IoUringConnection conn)
    {
        if (!_acceptChannel.Writer.TryWrite(conn))
            return false;

        // From here on it is the application's: whatever fails ends it like any other connection in use.
        try
        {
            ReceiveArmingForTests?.Invoke();
            ArmReceive(conn);
        }
        catch (Exception ex)
        {
            try { ShutDown(conn, new ConnectionAbortedException("Receiving from the connection could not be started.", ex)); }
            catch (Exception shutdownError) { _logger.LogError(shutdownError, "Ending a connection that cannot receive failed."); }
        }
        return true;
    }

    /// <summary>Moves parked connections into the accept channel as it drains; resumes accepting once all are delivered.</summary>
    private void FlushPendingAccepts()
    {
        if (!_acceptPaused)
            return;

        while (_pendingAccepts.Count > 0)
        {
            if (!TryDeliver(_pendingAccepts.Peek()))
            {
                // Still full. A pause cancel that raced the accept's start (ENOENT) leaves it accepting: re-issue.
                if (_acceptInFlight && _acceptMultishotActive && !_acceptCancelInFlight)
                    TrySubmitAcceptCancel();
                return;
            }
            _pendingAccepts.Dequeue();
        }

        _acceptPaused = false;
        Volatile.Write(ref _acceptPausedSignal, 0);
        ResumeAcceptIfIdle();
    }

    /// <summary>Re-arms accepting once nothing is paused and neither the accept nor a cancel of it is outstanding.</summary>
    private void ResumeAcceptIfIdle()
    {
        if (_acceptPaused || _acceptInFlight || _acceptCancelInFlight || _stopping || _cts.IsCancellationRequested)
            return;

        SubmitAccept();
    }

    private void HandleRecv(IoUringConnection conn, in IoUringCqe cqe)
    {
        int result = cqe.Res;
        uint cqeFlags = cqe.Flags;
        bool more = (cqeFlags & IoUringConstants.IORING_CQE_F_MORE) != 0;
        bool hasBuffer = (cqeFlags & IoUringConstants.IORING_CQE_F_BUFFER) != 0;
        if (!more)
            conn.HasRecvInFlight = false;

        if (result <= 0 || (conn.UsingBufferRing && !hasBuffer))
        {
            if (hasBuffer)
                _bufferRing?.RecycleBuffer((ushort)(cqeFlags >> IoUringConstants.IORING_CQE_BUFFER_SHIFT));
            HandleRecvWithoutData(conn, result);
            return;
        }

        IoUringConnection.RecvOutcome outcome;
        if (conn.UsingBufferRing)
        {
            ushort bufferId = (ushort)(cqeFlags >> IoUringConstants.IORING_CQE_BUFFER_SHIFT);
            _recvErrorBackoffMs = 0;
            _enobufsStreak = 0;
            Volatile.Write(ref _recvRetryNotBeforeTimestamp, 0);
            try
            {
                outcome = conn.OnReceived(
                    _bufferRing!.GetBuffer(bufferId)[..result],
                    moreFollows: more && _ring.NextCompletionHasDataFor(cqe.UserData));
            }
            finally
            {
                _bufferRing!.RecycleBuffer(bufferId);
            }
        }
        else
        {
            outcome = conn.OnReceived(result);
        }

        switch (outcome)
        {
            case IoUringConnection.RecvOutcome.Continue:
                ArmReceive(conn);
                break;
            case IoUringConnection.RecvOutcome.Deferred:
                if (more)
                    CancelReceive(conn);
                break;
            case IoUringConnection.RecvOutcome.Ended:
                OnReceiveEnded(conn);
                break;
            case IoUringConnection.RecvOutcome.Shutdown:
                ApplyShutdown(conn);
                break;
        }
    }

    private void HandleRecvWithoutData(IoUringConnection conn, int result)
    {
        switch (result)
        {
            // The buffer pool was empty when this socket became readable, which terminated its multishot receive.
            // Retried by progress once the CQ drains and buffers are recycled.
            case -IoUringConstants.ENOBUFS when _bufferRing != null && !conn.ReceiveEnded:
                Diagnostics.TransportMetrics.OnBuffersExhausted();
                _recvRetryState.AddRecvRetry(conn.NumericConnectionId);
                OnBufferExhausted();
                ReportRecvRetryDepth();
                return;
            case -IoUringConstants.ENOBUFS or -IoUringConstants.ECANCELED or -IoUringConstants.EINTR or -IoUringConstants.EAGAIN:
                ArmReceive(conn);
                TryFinalize(conn);
                return;
            case 0:
                conn.OnReceiveEof();
                break;
            case -IoUringConstants.EPIPE or -IoUringConstants.ECONNRESET:
            case < 0:
                conn.EndReceive(IoUringConnection.ToException(-result));
                break;
            default:
                // Data without a buffer: the bytes are lost, so the stream is broken.
                _logger.LogError("Connection {ConnectionId} received data without a valid buffer.", conn.ConnectionId);
                ShutDown(conn, new ConnectionAbortedException("Received data without a valid buffer."));
                return;
        }

        // A deferred EOF has not ended receiving; the paused flush brings it back here.
        if (conn.ReceiveEnded)
            OnReceiveEnded(conn);
        else
            TryFinalize(conn);
    }

    /// <summary>
    /// Reclaims a connection once receiving and sending have ended and the kernel has completed every request on it. Until
    /// then it stays in its slot, so completions find it and the slot cannot be reused.
    /// </summary>
    private void TryFinalize(IoUringConnection conn)
    {
        if (!conn.ReceiveEnded ||
            !conn.SendLoopCompleted ||
            conn.HasRecvInFlight ||
            conn.HasSendInFlight ||
            conn.RecvCancelPending ||
            _connectionSlots[conn.NumericConnectionId] != conn)
        {
            return;
        }

        try
        {
            conn.CloseSocketFd();
        }
        catch (Exception ex)
        {
            RunDisposeCleanupStep("close failure log", () => _logger.LogWarning(
                ex, "Closing the socket of connection {ConnectionId} failed; continuing.", conn.ConnectionId));
        }
        finally
        {
            RemoveConnection(conn.NumericConnectionId);
            // The socket is closed and the slot released: DisposeAsync on this connection may complete.
            conn.MarkFinalized();
        }
    }

    public async ValueTask<ConnectionContext?> AcceptAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var connection = await _acceptChannel.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            // Room was made in the accept channel: let the loop deliver what it parked and resume accepting.
            if (Volatile.Read(ref _acceptPausedSignal) != 0)
                WakeIoLoop();
            return connection;
        }
        catch (ChannelClosedException)
        {
            // The listener stopped. The caller cancelling its own accept is not that: it throws, as SocketTransport does.
            return null;
        }
    }

    /// <summary>
    /// Stops accepting new connections. Established connections are untouched: Kestrel closes them gracefully
    /// (and aborts stragglers) before disposing the listener, so the IO loop keeps running until
    /// <see cref="DisposeAsync"/>. Never throws for a cancelled token; accept shutdown continues on the IO loop.
    /// </summary>
    public async ValueTask UnbindAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _unbindStarted, 1) == 0)
        {
            _stopping = true;
            _acceptChannel.Writer.TryComplete();

            if (_ioLoopStarted)
            {
                Volatile.Write(ref _acceptStopRequested, 1);
                WakeIoLoop();
            }
            else
            {
                ReleaseListenSocket(unregisterFixedFile: false);
                _acceptStopped.TrySetResult();
            }
        }

        try
        {
            await _acceptStopped.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Best effort: the caller stopped waiting, accept shutdown still completes on the IO loop.
        }
    }

    /// <summary>Disposes the listener. Every caller waits for the same disposal.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_disposeLock)
            return new ValueTask(_disposeTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        // The lock is only held for the synchronous part of the first call: get out of it before doing anything. Not back to
        // the caller's synchronization context, which may be waiting for this (rollback of a failed bind).
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        // Every wait below is bounded: an accept shutdown or a drain that cannot finish must not hang the host.
        using (var unbindTimeout = new CancellationTokenSource(ShutdownStepTimeout))
            await UnbindAsync(unbindTimeout.Token).ConfigureAwait(false);

        // Nobody will accept these any more. Taking them out of the channel is what makes them ours.
        while (_acceptChannel.Reader.TryRead(out var undelivered))
            ((IoUringConnection)undelivered).Discard("The listener was disposed before the connection was accepted.");

        bool loopStopped;
        if (_ioLoopStarted)
        {
            // Anything still open here was not closed by Kestrel (direct disposal or a fatal error).
            // Abort it so disposal cannot leak sockets or hang.
            Volatile.Write(ref _forceCloseRequested, 1);
            WakeIoLoop();
            try
            {
                await _connectionsDrained.Task
                    .WaitAsync(ShutdownStepTimeout)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("Connections did not drain within the timeout period.");
            }
            finally
            {
                // The IO loop exits and drains the ring (DrainKernelOperations) before it reports stopping.
                _cts.Cancel();
                WakeIoLoop();
            }

            try
            {
                await _ioLoopStopped.Task
                    .WaitAsync(TeardownDrainTimeout + ShutdownStepTimeout)
                    .ConfigureAwait(false);
                loopStopped = true;
            }
            catch (TimeoutException)
            {
                // The loop is wedged and still owns the ring: nothing it references may be touched.
                _logger.LogError("The io_uring loop did not stop; its ring is quarantined.");
                loopStopped = false;
            }
        }
        else
        {
            // Only the loop submits, so the kernel has seen no request.
            _cts.Cancel();
            _connectionsDrained.TrySetResult();
            Volatile.Write(ref _teardownOutcome, (int)TeardownOutcome.Quiesced);
            _ioLoopStopped.TrySetResult();
            loopStopped = true;
        }

        if (!loopStopped)
        {
            // The owner still runs: its collections, pipes and sockets are not ours to touch.
            QuarantineWedgedLoop();
            return;
        }

        List<IoUringConnection> connections = LiveConnections();
        if (Teardown != TeardownOutcome.Quiesced)
        {
            Quarantine(connections);
            return;
        }

        ListenerDisposeCleanup.RunIsolatedPerItem(
            connections,
            "connection close",
            RunDisposeCleanupStep,
            static conn => conn.CloseSocketFd());

        // Every request has posted its final completion (DrainKernelOperations), so the kernel references none of
        // the memory released from here on and closing the ring cannot race a request.
        RunDisposeCleanupStep("ring dispose", _ring.Dispose);

        ListenerDisposeCleanup.RunIsolatedPerItem(
            connections,
            "connection force cleanup",
            RunDisposeCleanupStep,
            static conn => conn.ForceCleanupAfterRingClosed());

        Array.Clear(_connectionSlots);
        // Connections still counted were never released through the normal close path (only reachable here when no
        // IO loop ever ran; a loop returns its residue when it ends).
        ReleaseResidualAccounting();

        // Like the retry timers below, its callback writes the eventfd, so it must be gone before that closes.
        await RunDisposeCleanupStepAsync(
            "unregister retry timer dispose",
            () => _unregisterRetryTimer.DisposeAsync()).ConfigureAwait(false);

        await ListenerDisposeCleanup.DisposeRetryTimersThenRunEventFdTeardownAsync(
            _acceptRetryTimer,
            _recvRetryTimer,
            RunDisposeCleanupStepAsync,
            EventFdTeardownAsync).ConfigureAwait(false);

        // Normally released on the IO loop during unbind; this covers a loop that never ran or failed.
        ReleaseListenSocket(unregisterFixedFile: false);

        // Every connection is closed (CloseSocketFd and ForceCleanupAfterRingClosed above), as the socket transport
        // has it when it disposes its pool.
        RunDisposeCleanupStep("memory pool dispose", _memoryPool.Dispose);

        RunDisposeCleanupStep("listener cancellation source dispose", _cts.Dispose);

        async ValueTask EventFdTeardownAsync()
        {
            RunDisposeCleanupStep("eventfd read handle dispose", _eventFdReadHandle.Dispose);
            RunDisposeCleanupStep("eventfd write handle dispose", _eventFdWriteHandle.Dispose);
            RunDisposeCleanupStep("buffer ring cleanup", () => _bufferRing?.DisposeAfterRingClosed());
            await RunDisposeCleanupStepAsync("eventfd close", CloseEventFdAsync).ConfigureAwait(false);
        }

        ValueTask CloseEventFdAsync()
        {
            var adapter = new EventFdWakeAdapter(this);
            return _eventFdWakeState.CloseAsync(ref adapter);
        }
    }

    /// <summary>
    /// The IO loop did not stop in time: it still owns the ring, its collections, the connections' pipes and their
    /// sockets, so none of them is touched here. Root everything for the rest of the process and only complete the
    /// thread-safe finalization signals (their continuations run asynchronously) so Kestrel's connection disposal
    /// cannot hang.
    /// </summary>
    private void QuarantineWedgedLoop()
    {
        IoUringQuarantine.Add(this, 0, 0);
        _logger.LogError(
            "io_uring listener {EndPoint}: the IO loop did not stop; the listener, its ring and every buffer it may " +
            "still use are quarantined for the rest of the process.",
            EndPoint);

        StopTakingOver();
        Volatile.Write(ref _rings, null); // or the others would be kept as well
        // Continuations the loop had taken out of their pipes, but not handed over yet.
        _applicationBatches?.DetachLoop();
        // Array element reads are safe while the owner runs, and this only wakes the application's own waits.
        foreach (var conn in Volatile.Read(ref _connectionSlots))
            conn?.AbandonWhileLoopIsWedged();

        // The loop cannot serve anyone: stop the kernel from accepting (a multishot accept keeps taking connections)
        // and refuse new clients. Shutdown goes through the socket's reference-counted handle, so it is safe beside
        // the owner; the socket itself stays the owner's to release. (A lent socket is stopped by its lender.)
        StopListening();
        // That is as far as unbinding gets. Whoever waits for it would keep the other rings of a multi-ring listener as well.
        _acceptStopped.TrySetResult();

        RunDisposeCleanupStep("accept retry timer dispose", _acceptRetryTimer.Dispose);
        RunDisposeCleanupStep("recv retry timer dispose", _recvRetryTimer.Dispose);
        RunDisposeCleanupStep("unregister retry timer dispose", _unregisterRetryTimer.Dispose);
    }

    /// <summary>
    /// The loop has stopped but could not prove the ring idle (<see cref="DrainKernelOperations"/> timed out or a
    /// completion was lost). Releases only what the kernel cannot be using and parks the listener, and with it the
    /// ring, its mappings, the provided buffers and every connection's receive buffer and send pins, in
    /// <see cref="IoUringQuarantine"/> for the rest of the process.
    /// </summary>
    private void Quarantine(List<IoUringConnection> connections)
    {
        long outstanding = _ring.OutstandingOperations;
        IoUringQuarantine.Add(this, connections.Count, outstanding);
        _logger.LogError(
            "io_uring listener {EndPoint} could not prove its ring idle during shutdown ({Outstanding} request(s) " +
            "outstanding); the ring and the memory of {Connections} connection(s) are quarantined for the rest of " +
            "the process.",
            EndPoint,
            outstanding,
            connections.Count);

        Volatile.Write(ref _rings, null); // or the others would be kept as well
        // Normally done by the loop when it ended.
        ListenerDisposeCleanup.RunIsolatedPerItem(
            connections,
            "connection abandon",
            RunDisposeCleanupStep,
            static conn => conn.AbandonAfterFailedTeardown());

        // A request the kernel has taken holds its own reference to the socket, so closing our descriptor is safe. A poll thread
        // may still take one, and would look the descriptor's number up only then, and a thread that sends directly uses it too:
        // those stay open. The connections are reset already.
        if (_ring.UsesSqPollThread)
        {
            StopListening();
        }
        else
        {
            ListenerDisposeCleanup.RunIsolatedPerItem(
                connections,
                "connection close",
                RunDisposeCleanupStep,
                static conn =>
                {
                    if (!conn.SendNeedsDescriptor)
                        conn.CloseSocketFd();
                });
            ReleaseListenSocket(unregisterFixedFile: false);
        }

        // Normally already returned by the loop when it ended.
        ReleaseResidualAccounting();

        RunDisposeCleanupStep("accept retry timer dispose", _acceptRetryTimer.Dispose);
        RunDisposeCleanupStep("recv retry timer dispose", _recvRetryTimer.Dispose);
        RunDisposeCleanupStep("unregister retry timer dispose", _unregisterRetryTimer.Dispose);
    }

    private void RunDisposeCleanupStep(string stepName, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "DisposeAsync cleanup step '{StepName}' failed; continuing cleanup.", stepName);
        }
    }

    private async ValueTask RunDisposeCleanupStepAsync(string stepName, Func<ValueTask> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "DisposeAsync cleanup step '{StepName}' failed; continuing cleanup.", stepName);
        }
    }
}
