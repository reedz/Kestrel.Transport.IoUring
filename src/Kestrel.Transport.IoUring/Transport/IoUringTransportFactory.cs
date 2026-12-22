using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Kestrel.Transport.IoUring.Native;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kestrel.Transport.IoUring.Transport;

/// <summary>Kestrel connection listener factory backed by io_uring, with automatic socket fallback.</summary>
public sealed class IoUringTransportFactory :
    IConnectionListenerFactory,
    IConnectionListenerFactorySelector
{
    private readonly IoUringTransportOptions _options;
    // NoDelay, Backlog and the read/write buffer limits apply to this transport too (IoUringTransportOptions.ResolveWith).
    private readonly SocketTransportOptions _socketOptions;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<IoUringTransportFactory> _logger;
    private readonly Func<bool> _isSupported;
    private readonly Func<uint, uint, Ring> _createRing;
    // Lazily-created socket fallback — only used when io_uring is unavailable.
    private readonly Lazy<SocketTransportFactory> _socketFallback;
    private readonly object _bindingsLock = new();
    private IoUringBindingInfo[] _bindings = [];
    private readonly Func<System.Buffers.MemoryPool<byte>>? _memoryPoolFactory;

    /// <summary>Initializes a new instance of the <see cref="IoUringTransportFactory"/> class.</summary>
    public IoUringTransportFactory(
        IOptions<IoUringTransportOptions> options,
        IOptions<SocketTransportOptions> socketOptions,
        ILoggerFactory loggerFactory)
        : this(options, socketOptions, loggerFactory, isSupported: null, createRing: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="IoUringTransportFactory"/> class whose connections use pipe
    /// memory from <paramref name="memoryPoolFactory"/> (Kestrel registers one; the socket transport uses it too).
    /// </summary>
    public IoUringTransportFactory(
        IOptions<IoUringTransportOptions> options,
        IOptions<SocketTransportOptions> socketOptions,
        ILoggerFactory loggerFactory,
        IMemoryPoolFactory<byte> memoryPoolFactory)
        : this(options, socketOptions, loggerFactory, isSupported: null, createRing: null)
    {
        ArgumentNullException.ThrowIfNull(memoryPoolFactory);
        _memoryPoolFactory = () => memoryPoolFactory.Create(new MemoryPoolOptions { Owner = "iouring" });
    }

    // Test seam: lets unit tests simulate an unsupported host or a failing ring setup.
    internal IoUringTransportFactory(
        IOptions<IoUringTransportOptions> options,
        IOptions<SocketTransportOptions> socketOptions,
        ILoggerFactory loggerFactory,
        Func<bool>? isSupported,
        Func<uint, uint, Ring>? createRing)
    {
        _options = options.Value;
        _socketOptions = socketOptions.Value;
        _loggerFactory = loggerFactory;
        Diagnostics.TransportMetrics.Initialize();
        _logger = loggerFactory.CreateLogger<IoUringTransportFactory>();
        _isSupported = isSupported ?? (() => Ring.IsSupported);
        _createRing = createRing ?? ((entries, flags) => new Ring(entries, flags));
        _socketFallback = new Lazy<SocketTransportFactory>(
            () => new SocketTransportFactory(socketOptions, loggerFactory));
    }

    /// <summary>
    /// <see langword="true"/> when this host supports io_uring (a kernel capability probe).
    /// This does <b>not</b> mean any listener is using io_uring: an endpoint type io_uring does not serve,
    /// a failed ring setup, or an explicit socket-transport configuration still uses SocketTransport.
    /// Use <see cref="Bindings"/> to see what actually served each bind.
    /// </summary>
    public static bool IsUsingIoUring => Ring.IsSupported;

    /// <summary>
    /// What actually served each successful <see cref="BindAsync"/> call on this factory, in bind order.
    /// A refused bind (see <see cref="IoUringTransportOptions.RequireIoUring"/>) is not listed.
    /// </summary>
    public IReadOnlyList<IoUringBindingInfo> Bindings => Volatile.Read(ref _bindings);

    /// <inheritdoc />
    public async ValueTask<IConnectionListener> BindAsync(
        EndPoint endpoint,
        CancellationToken cancellationToken = default)
    {
        var listenerOptions = _options.ResolveWith(_socketOptions);
        listenerOptions.MemoryPoolFactory = _memoryPoolFactory;
        // Validate what listeners will actually use, including values taken from SocketTransportOptions.
        listenerOptions.Validate();

        if (!CanBind(endpoint))
        {
            return await BindSocketTransportAsync(
                endpoint,
                $"endpoint type {endpoint.GetType().Name} is not served by io_uring",
                cancellationToken).ConfigureAwait(false);
        }

        if (!_isSupported())
        {
            return await FallbackOrThrowAsync(
                endpoint,
                "io_uring is not supported on this host (kernel too old, disabled via " +
                "kernel.io_uring_disabled/seccomp, or IOURING_FORCE_FALLBACK=1)",
                inner: null,
                cancellationToken).ConfigureAwait(false);
        }

        _logger.LogInformation("Starting io_uring transport with {ThreadCount} rings.", listenerOptions.ThreadCount);

        // An application's own listening socket is lent to however many rings there are. It may exist only once, so find out before asking
        // for it whether a ring works here at all.
        Socket? ownListenSocket = null;
        if (listenerOptions.CreateListenSocket is { } createListenSocket)
        {
            try
            {
                using Ring ring = _createRing((uint)_options.EffectiveRingSize, GetSetupFlags());
                ring.EnableRings();
                if (ring.CheckEnter() is not 0 and var errno)
                    throw new InvalidOperationException($"io_uring_enter failed with errno {errno}");
            }
            catch (InvalidOperationException ex)
            {
                return await FallbackOrThrowAsync(
                    endpoint,
                    $"io_uring ring setup failed: {ex.Message}",
                    ex,
                    cancellationToken).ConfigureAwait(false);
            }

            try
            {
                ownListenSocket = createListenSocket(endpoint);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                throw new AddressInUseException(ex.Message, ex);
            }
        }

        if (listenerOptions.ThreadCount > 1 || ownListenSocket != null)
        {
            try
            {
                var multiListener = new IoUringMultiListener(endpoint, listenerOptions, _loggerFactory, ownListenSocket);
                RecordIoUringBinding(multiListener);
                return multiListener;
            }
            catch (Exception ex) when (IsRingSetupFailure(ex) && ownListenSocket == null) // it is closed, and there may be no other
            {
                return await FallbackOrThrowAsync(
                    endpoint,
                    $"io_uring ring setup failed: {ex.Message}",
                    ex,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        // Before the ring, which has to be disposed if anything after it throws.
        var logger = _loggerFactory.CreateLogger<IoUringConnectionListener>();
        Ring listenerRing;
        try
        {
            listenerRing = _createRing((uint)_options.EffectiveRingSize, GetSetupFlags());
        }
        catch (InvalidOperationException ex)
        {
            return await FallbackOrThrowAsync(
                endpoint,
                $"io_uring ring setup failed: {ex.Message}",
                ex,
                cancellationToken).ConfigureAwait(false);
        }
        IoUringConnectionListener? listener = null;
        try
        {
            listener = new IoUringConnectionListener(endpoint, listenerRing, listenerOptions, logger);
            listener.Bind(listenerOptions.ListenBacklog);
        }
        catch (Exception ex)
        {
            if (listener == null)
                listenerRing.Dispose();
            else
                await listener.DisposeAsync().ConfigureAwait(false);
            if (!IsRingSetupFailure(ex))
                throw;
            return await FallbackOrThrowAsync(
                endpoint,
                $"io_uring ring setup failed: {ex.Message}",
                ex,
                cancellationToken).ConfigureAwait(false);
        }

        RecordIoUringBinding(listener);
        return listener;
    }

    // AddressInUseException derives from InvalidOperationException but is not a ring setup problem: SocketTransport would only fail
    // again, with a misleading reason. Several rings need more descriptors than SocketTransport does.
    private static bool IsRingSetupFailure(Exception ex) =>
        ex is InvalidOperationException and not AddressInUseException or
            SocketException { SocketErrorCode: SocketError.TooManyOpenSockets };

    private bool IsIoUringRequired =>
        _options.RequireIoUring ||
        Environment.GetEnvironmentVariable("IOURING_REQUIRE") == "1";

    private async ValueTask<IConnectionListener> FallbackOrThrowAsync(
        EndPoint endpoint,
        string reason,
        Exception? inner,
        CancellationToken cancellationToken)
    {
        if (IsIoUringRequired)
        {
            throw new NotSupportedException(
                $"The io_uring transport is required (IoUringTransportOptions.RequireIoUring or IOURING_REQUIRE=1) " +
                $"but cannot serve {endpoint}: {reason}.",
                inner);
        }

        if (inner is null)
        {
            _logger.LogWarning(
                "{Reason}. Falling back to the default socket transport.",
                reason);
        }
        else
        {
            _logger.LogWarning(
                inner,
                "Failed to initialize io_uring; falling back to the default socket transport.");
        }

        return await BindSocketTransportAsync(endpoint, reason, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<IConnectionListener> BindSocketTransportAsync(
        EndPoint endpoint,
        string reason,
        CancellationToken cancellationToken)
    {
        IConnectionListener listener =
            await _socketFallback.Value.BindAsync(endpoint, cancellationToken).ConfigureAwait(false);
        AddBinding(new IoUringBindingInfo(
            listener.EndPoint,
            IoUringBindingMode.SocketFallback,
            RingCount: 0,
            SetupFlags: 0,
            UsesProvidedBufferRing: false,
            FallbackReason: reason));
        return listener;
    }

    private void RecordIoUringBinding(IConnectionListener listener)
    {
        var info = (IIoUringListenerInfo)listener;
        AddBinding(new IoUringBindingInfo(
            listener.EndPoint,
            IoUringBindingMode.IoUring,
            info.RingCount,
            info.SetupFlags,
            info.UsesProvidedBufferRing,
            FallbackReason: null));
    }

    private void AddBinding(IoUringBindingInfo binding)
    {
        lock (_bindingsLock)
            _bindings = [.. _bindings, binding];
    }

    /// <inheritdoc />
    public bool CanBind(EndPoint endpoint) => endpoint is IPEndPoint;

    internal uint GetSetupFlags() => _options.SetupFlags;
}
