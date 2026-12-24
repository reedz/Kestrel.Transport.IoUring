using System.Net;
using System.Net.Sockets;
using Kestrel.Transport.IoUring.Native;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;

namespace Kestrel.Transport.IoUring.Transport;

/// <summary>Configuration options for the io_uring transport.</summary>
public sealed class IoUringTransportOptions
{
    internal const int MaxRingEntries = 32768;

    /// <summary>Depth of the io_uring submission and completion queues (must be a power of two).</summary>
    public int RingSize { get; set; } = 1024;

    /// <summary>
    /// Maximum number of simultaneous connections of a listener; excess connections are closed at once. Unlimited by default, as with
    /// SocketTransport. Kestrel's <c>Limits.MaxConcurrentConnections</c> is the better limit for an application.
    /// </summary>
    public int MaxConnections { get; set; } = int.MaxValue;

    private const int DefaultListenBacklog = 512;
    private int? _listenBacklog;

    /// <summary>
    /// TCP listen backlog passed to <c>listen(2)</c>. When not set, <c>SocketTransportOptions.Backlog</c> applies
    /// (512 by default), as it would for Kestrel's socket transport.
    /// </summary>
    public int ListenBacklog
    {
        get => _listenBacklog ?? DefaultListenBacklog;
        set => _listenBacklog = value;
    }

    internal bool IsListenBacklogSet => _listenBacklog.HasValue;

    // Taken from SocketTransportOptions by ResolveWith; the defaults are SocketTransportOptions' defaults.
    internal bool NoDelay { get; set; } = true;
    internal Func<EndPoint, Socket>? CreateListenSocket { get; set; } // null: the default
    internal long? MaxReadBufferSize { get; set; } = 1024 * 1024;
    internal long? MaxWriteBufferSize { get; set; } = DefaultMaxWriteBufferSize;

    // An application that waits for room is resumed by another thread here, where SocketTransport often goes on in the same one.
    // With twice its default, half as many responses that are larger than that have to wait.
    private const long DefaultMaxWriteBufferSize = 2 * SocketTransportMaxWriteBufferSize;
    private const long SocketTransportMaxWriteBufferSize = 64 * 1024;

    private static readonly bool s_finOnError =
        AppContext.TryGetSwitch("Microsoft.AspNetCore.Server.Kestrel.FinOnError", out bool enabled) && enabled;

    /// <summary>Kestrel's compatibility switch: end failed connections with FIN instead of RST.</summary>
    internal bool FinOnError { get; set; } = s_finOnError;

    // What a ring sends itself in one submission; the rest is offered to ThreadPool threads, if there is a processor for them.
    internal int DirectSendLimit { get; set; } = Environment.ProcessorCount == 1 ? int.MaxValue : DirectSends.DefaultLimit;

    // Process-wide unless a test sets its own.
    internal ReceiveBudget ReceiveBudget { get; set; } = ReceiveBudget.Shared;

    internal IoUringTransportOptions Clone() => (IoUringTransportOptions)MemberwiseClone();

    /// <summary>
    /// Creates the memory pool a listener (each multi-ring worker) gives its connections' pipes. Set by the factory to
    /// Kestrel's pool when the host registers one (<c>IMemoryPoolFactory&lt;byte&gt;</c>, the pool the socket transport
    /// uses); when unset, listeners use <see cref="PinnedBlockMemoryPool"/>.
    /// </summary>
    internal Func<System.Buffers.MemoryPool<byte>>? MemoryPoolFactory { get; set; }

    /// <summary>
    /// Multi-ring workers: the ring's even share of <see cref="MaxConnections"/>. Every worker can hold the full
    /// limit (admission is shared), but buffers are sized for the share, as the kernel spreads connections evenly.
    /// </summary>
    internal int? BufferRingConnectionShare { get; set; }

    /// <summary>
    /// The options listeners actually use: these options plus the <see cref="SocketTransportOptions"/> settings
    /// that mean the same thing for this transport (<c>NoDelay</c>, <c>Backlog</c>, <c>MaxReadBufferSize</c>,
    /// <c>MaxWriteBufferSize</c>). An explicitly set <see cref="ListenBacklog"/> wins over <c>Backlog</c>. An automatic
    /// <see cref="ThreadCount"/> becomes a number.
    /// </summary>
    internal IoUringTransportOptions ResolveWith(SocketTransportOptions socketOptions)
    {
        var resolved = Clone();
        if (!IsListenBacklogSet)
            resolved._listenBacklog = socketOptions.Backlog;
        resolved.NoDelay = socketOptions.NoDelay;
        if (socketOptions.CreateBoundListenSocket != SocketTransportOptions.CreateDefaultBoundListenSocket)
            resolved.CreateListenSocket = socketOptions.CreateBoundListenSocket;
        resolved.MaxReadBufferSize = socketOptions.MaxReadBufferSize;
        resolved.MaxWriteBufferSize = socketOptions.MaxWriteBufferSize == SocketTransportMaxWriteBufferSize
            ? DefaultMaxWriteBufferSize
            : socketOptions.MaxWriteBufferSize;
        if (ThreadCount == 0)
            resolved.ThreadCount = GetAutomaticThreadCount(Environment.ProcessorCount, MaxConnections);
        resolved._acceptQueueCapacity ??=
            GetAutomaticAcceptQueueCapacity(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, Math.Max(1, resolved.ThreadCount));
        return resolved;
    }

    private const int DefaultAcceptQueueCapacity = 1024;
    private int? _acceptQueueCapacity;

    /// <summary>
    /// How many accepted connections of a ring can wait for Kestrel; then the ring stops accepting until there is room. 1024 by default,
    /// or fewer if there is little memory: these connections receive already, but Kestrel's connection limit does not count them yet.
    /// </summary>
    public int AcceptQueueCapacity
    {
        get => _acceptQueueCapacity ?? DefaultAcceptQueueCapacity;
        set => _acceptQueueCapacity = value;
    }

    /// <summary>What waits in the queues of the rings and in the common one can fill a quarter of the memory, at a megabyte each.</summary>
    internal static int GetAutomaticAcceptQueueCapacity(long availableMemory, int rings) =>
        (int)Math.Clamp(availableMemory / 4 / (1024 * 1024) / (2 * rings), 1, DefaultAcceptQueueCapacity);

    /// <summary>
    /// Size in bytes of a receive buffer, which is what one receive can deliver at most. <c>0</c>, the default, means 16 KB if a ring's
    /// connections share its buffers (<see cref="EnableBufferRing"/>), and 2 KB if every connection has its own. Large buffers make
    /// uploads much faster.
    /// </summary>
    public int ReceiveBufferSize { get; set; }

    internal int GetReceiveBufferSize(bool shared) =>
        ReceiveBufferSize != 0 ? ReceiveBufferSize : shared ? 16 * 1024 : 2 * 1024;

    /// <summary>
    /// Number of rings, each with its own IO thread. <c>0</c>, the default, chooses three rings for every four processors, at
    /// most 16: fewer cannot keep up with small requests, and more compete with the application for the processors. Connections are
    /// spread evenly over the rings, but only a few connections use only a few of them. Every endpoint has its own rings. See <see cref="EnableReusePort"/> for how
    /// rings share the port.
    /// </summary>
    public int ThreadCount { get; set; }

    internal static int GetAutomaticThreadCount(int processorCount, int maxConnections) =>
        Math.Min((3 * processorCount + 3) / 4, Math.Min(16, maxConnections));

    /// <summary>
    /// Enable SQPOLL mode: the kernel polls the SQ ring in a dedicated kernel thread,
    /// eliminating io_uring_enter syscalls for submission. Requires CAP_SYS_NICE or root.
    /// Each ring consumes one kernel CPU thread.
    /// </summary>
    public bool EnableSqPoll { get; set; }

    /// <summary>
    /// IORING_SETUP_COOP_TASKRUN (Linux 5.19+): the kernel finishes requests when the IO thread enters it anyway instead of
    /// interrupting that thread. <see cref="EnableDeferTaskRun"/> goes further, so this only matters without it. Ignored with
    /// <see cref="EnableSqPoll"/>.
    /// </summary>
    public bool EnableCoopTaskRun { get; set; }

    /// <summary>
    /// IORING_SETUP_SINGLE_ISSUER (Linux 6.0+): only the ring's IO thread submits requests, which spares the kernel some work and is
    /// required for <see cref="EnableDeferTaskRun"/>. On by default; older kernels run without it. The flags in use are in
    /// <see cref="IoUringTransportFactory.Bindings"/>.
    /// </summary>
    public bool EnableSingleIssuer { get; set; } = true;

    /// <summary>
    /// IORING_SETUP_DEFER_TASKRUN (Linux 6.1+): the kernel finishes requests in batches, when the IO thread asks for completions.
    /// On by default, because it was faster for every kind of request that was measured (2-5%); older kernels run without it.
    /// Needs <see cref="EnableSingleIssuer"/>. Ignored with <see cref="EnableSqPoll"/>.
    /// </summary>
    public bool EnableDeferTaskRun { get; set; } = true;

    /// <summary>
    /// Enable provided buffer rings for multishot recv. Eliminates per-recv memory pinning
    /// and SQE resubmission. Requires kernel 6.0+. Defaults to true.
    /// </summary>
    public bool EnableBufferRing { get; set; } = true;

    /// <summary>
    /// Enables multishot accept when supported by the kernel, with automatic fallback
    /// to single-shot accept on <c>EINVAL</c>.
    /// </summary>
    public bool EnableMultishotAccept { get; set; } = true;

    /// <summary>
    /// How the rings of a multi-ring listener (<see cref="ThreadCount"/> &gt; 1) share the port. When
    /// <see langword="true"/> (the default), each ring binds its own <c>SO_REUSEPORT</c> socket with a multishot
    /// accept and the kernel spreads new connections across them by hash; Linux then also lets any process running
    /// as the same user join the group later and receive a share of the connections. When <see langword="false"/>,
    /// one listening socket is bound exclusively, like Kestrel's socket transport, and every ring accepts from it
    /// with single-shot accepts: nothing else can bind the port, but bursts of new connections are accepted more
    /// slowly (see docs/KNOWN-ISSUES.md). Ignored with a single ring, whose socket is always exclusive.
    /// </summary>
    public bool EnableReusePort { get; set; } = true;

    /// <summary>
    /// When <see langword="true"/>, binding an IP endpoint throws <see cref="NotSupportedException"/> instead of
    /// silently falling back to the socket transport when io_uring is unavailable (unsupported kernel, seccomp,
    /// <c>kernel.io_uring_disabled</c>, <c>IOURING_FORCE_FALLBACK=1</c>) or ring setup fails. Intended for
    /// benchmarks and tests that must not report socket-transport results as io_uring results.
    /// The <c>IOURING_REQUIRE=1</c> environment variable has the same effect. Endpoint types io_uring never serves
    /// (for example Unix domain sockets) still use the socket transport; see
    /// <see cref="Transport.IoUringTransportFactory.Bindings"/> to inspect what actually served each bind.
    /// </summary>
    public bool RequireIoUring { get; set; }

    /// <summary>
    /// Enables registered file descriptors. This requires a synchronous kernel table update
    /// for every accepted and closed connection, so it is disabled by default for balanced
    /// persistent-connection and connection-churn performance.
    /// </summary>
    public bool EnableRegisteredFiles { get; set; }

    /// <summary>
    /// Number of receive buffers per ring (a power of two), or <c>0</c>, the default: 64 at first, and more whenever all of them are
    /// in use, up to 4096 (fewer with a small <see cref="MaxConnections"/>) and an eighth of the memory available to the process. Every connection that has data
    /// needs a buffer; if there are too few, receives fail and are repeated, which costs throughput with thousands of busy
    /// connections.
    /// </summary>
    public int BufferRingSize { get; set; }

    /// <summary>How many of <see cref="EffectiveBufferRingSize"/> buffers a ring starts with.</summary>
    internal int InitialReceiveBuffers => BufferRingSize != 0 ? BufferRingSize : 64;

    /// <summary>
    /// Runs the application on the ring's IO thread instead of the ThreadPool. This saves a thread switch per request, but
    /// while one request computes or blocks, every other connection of that ring waits, and a request that blocks on another
    /// connection of the same ring never finishes. Defaults to <c>false</c>, as for Kestrel's socket transport
    /// (<c>UnsafePreferInlineScheduling</c>).
    /// </summary>
    public bool UnsafeInlineScheduling { get; set; }

    /// <summary>
    /// Returns the configured ring size.
    /// In-flight operations do not consume submission-ring entries after the kernel has
    /// accepted them, so queue depth must not scale with <see cref="MaxConnections"/>.
    /// </summary>
    internal int EffectiveRingSize => RingSize;

    /// <summary>
    /// io_uring_setup flags requested by these options. SINGLE_ISSUER rings are created disabled
    /// (IORING_SETUP_R_DISABLED) so the IO loop thread, which enables them, becomes the issuer; the constructing
    /// thread could not submit anything else.
    /// </summary>
    internal uint SetupFlags
    {
        get
        {
            uint flags = 0;
            if (EnableSqPoll)
                flags |= IoUringConstants.IORING_SETUP_SQPOLL;
            // The kernel rejects a poll thread together with cooperative or deferred task work.
            if (EnableCoopTaskRun && !EnableSqPoll)
                flags |= IoUringConstants.IORING_SETUP_COOP_TASKRUN;
            if (EnableSingleIssuer)
                flags |= IoUringConstants.IORING_SETUP_SINGLE_ISSUER | IoUringConstants.IORING_SETUP_R_DISABLED;
            // DEFER_TASKRUN requires SINGLE_ISSUER; the kernel will EINVAL otherwise (and Ring will retry).
            if (EnableDeferTaskRun && EnableSingleIssuer && !EnableSqPoll)
                flags |= IoUringConstants.IORING_SETUP_DEFER_TASKRUN;
            return flags;
        }
    }

    internal const int AutoBufferRingMin = 1024;
    internal const int AutoBufferRingMax = 4096;

    /// <summary>
    /// The provided buffer ring size actually used: <see cref="BufferRingSize"/>, or when that is 0 a power of
    /// two derived from the connections this ring is expected to serve (<see cref="BufferRingConnectionShare"/>
    /// for a worker of a multi-ring listener, else <see cref="MaxConnections"/>). Also drives the receive-retry
    /// budget and ENOBUFS backoff, so allocation and retry control always agree.
    /// </summary>
    internal int EffectiveBufferRingSize
    {
        get
        {
            if (BufferRingSize != 0)
                return BufferRingSize;

            long wanted = Math.Clamp(
                (long)(BufferRingConnectionShare ?? MaxConnections),
                AutoBufferRingMin,
                AutoBufferRingMax);
            int size = AutoBufferRingMin;
            while (size < wanted)
                size <<= 1;

            while (size > 1 && (long)size * GetReceiveBufferSize(shared: true) > int.MaxValue)
                size >>= 1;
            return size;
        }
    }

    internal void Validate()
    {
        if (RingSize < 2 || RingSize > MaxRingEntries || !IsPowerOfTwo(RingSize))
            throw new ArgumentOutOfRangeException(nameof(RingSize),
                $"RingSize must be a power of two between 2 and {MaxRingEntries}.");
        if (MaxConnections < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxConnections), "MaxConnections must be positive.");
        if (ListenBacklog < 1)
            throw new ArgumentOutOfRangeException(nameof(ListenBacklog), "ListenBacklog must be positive.");
        if (MaxReadBufferSize < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxReadBufferSize),
                "SocketTransportOptions.MaxReadBufferSize cannot be negative (null or 0 means unlimited).");
        if (MaxWriteBufferSize < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxWriteBufferSize),
                "SocketTransportOptions.MaxWriteBufferSize cannot be negative (null or 0 means unlimited).");
        if (AcceptQueueCapacity < 1)
            throw new ArgumentOutOfRangeException(nameof(AcceptQueueCapacity), "AcceptQueueCapacity must be positive.");
        if (ReceiveBufferSize < 0 || ReceiveBufferSize > Array.MaxLength)
            throw new ArgumentOutOfRangeException(nameof(ReceiveBufferSize), "ReceiveBufferSize must be 0 (automatic) or a possible array length.");
        if (ThreadCount < 0 || ThreadCount > MaxConnections)
            throw new ArgumentOutOfRangeException(nameof(ThreadCount),
                "ThreadCount must be 0 (automatic) or a positive number no greater than MaxConnections.");
        if (BufferRingSize < 0 ||
            (BufferRingSize != 0 && (BufferRingSize > MaxRingEntries || !IsPowerOfTwo(BufferRingSize))))
            throw new ArgumentOutOfRangeException(nameof(BufferRingSize),
                $"BufferRingSize must be 0 (auto) or a power of two between 1 and {MaxRingEntries}.");
        if ((long)EffectiveBufferRingSize * GetReceiveBufferSize(shared: true) > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(BufferRingSize),
                "BufferRingSize multiplied by ReceiveBufferSize must be less than 2 GB.");
        if ((long)AcceptQueueCapacity * ThreadCount > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(AcceptQueueCapacity),
                "AcceptQueueCapacity multiplied by ThreadCount is too large.");
    }

    private static bool IsPowerOfTwo(int value) => (value & (value - 1)) == 0;
}
