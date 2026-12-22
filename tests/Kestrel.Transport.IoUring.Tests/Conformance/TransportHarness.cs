using System.Buffers;
using System.Net;
using System.Net.Sockets;
using Kestrel.Transport.IoUring.Transport;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Kestrel.Transport.IoUring.Tests.Conformance;

public enum TransportKind
{
    /// <summary>Kestrel's own transport: the oracle.</summary>
    Sockets,
    ThreadPool,
    Inline,
    TwoRings,
}

/// <summary>One bound listener of either transport. The test plays Kestrel's part: it accepts and owns connections.</summary>
internal sealed class TransportHarness : IAsyncDisposable
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private readonly List<Socket> _clients = [];

    private TransportHarness(TransportKind kind, IConnectionListener listener, PoisoningMemoryPool? pool)
    {
        Kind = kind;
        Listener = listener;
        Pool = pool;
    }

    public TransportKind Kind { get; }

    public IConnectionListener Listener { get; }

    /// <summary>The connections' pipe pool (io_uring without a custom pool only).</summary>
    public PoisoningMemoryPool? Pool { get; }

    /// <summary>Every transport the running host and lane support; the socket oracle always runs.</summary>
    public static TheoryData<TransportKind> All()
    {
        var data = new TheoryData<TransportKind> { TransportKind.Sockets };
        foreach (TransportKind kind in IoUringOnly())
            data.Add(kind);
        return data;
    }

    // Kinds are listed even without io_uring, where the tests return early: xunit fails a theory without data.
    public static IEnumerable<TransportKind> IoUringOnly() =>
        [TransportKind.ThreadPool, TransportKind.Inline, TransportKind.TwoRings];

    public static TheoryData<TransportKind> IoUring() => [.. IoUringOnly()];

    public static bool Skips(TransportKind kind) => kind != TransportKind.Sockets && !Ring.IsSupported;

    public static async Task<TransportHarness> StartAsync(
        TransportKind kind,
        Action<IoUringTransportOptions>? configure = null,
        Action<SocketTransportOptions>? configureSockets = null,
        ILoggerFactory? loggerFactory = null,
        MemoryPool<byte>? customPool = null,
        IPAddress? address = null)
    {
        var socketOptions = new SocketTransportOptions();
        configureSockets?.Invoke(socketOptions);
        loggerFactory ??= NullLoggerFactory.Instance;
        PoisoningMemoryPool? pool = null;
        IConnectionListenerFactory factory;
        if (kind == TransportKind.Sockets)
        {
            factory = new SocketTransportFactory(Options.Create(socketOptions), loggerFactory);
        }
        else
        {
            var options = new IoUringTransportOptions
            {
                RequireIoUring = true,
                UnsafeInlineScheduling = kind == TransportKind.Inline,
                ThreadCount = kind == TransportKind.TwoRings ? 2 : 1,
            };
            configure?.Invoke(options);
            TestTransport.ApplyLane(options);
            if (customPool == null)
                customPool = pool = new PoisoningMemoryPool();
            factory = new IoUringTransportFactory(
                Options.Create(options), Options.Create(socketOptions), loggerFactory, new SinglePool(customPool));
        }

        return new TransportHarness(kind, await factory.BindAsync(new IPEndPoint(address ?? IPAddress.Loopback, 0)), pool);
    }

    /// <summary>Connects a client. <paramref name="receiveBuffer"/> must be small before connecting to stall a sender early.</summary>
    public async Task<Socket> ConnectAsync(int? receiveBuffer = null)
    {
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        lock (_clients)
            _clients.Add(client);
        if (receiveBuffer is { } size)
            client.ReceiveBufferSize = size;
        await client.ConnectAsync((IPEndPoint)Listener.EndPoint);
        return client;
    }

    public async Task<ConnectionContext> AcceptAsync() =>
        await Listener.AcceptAsync().AsTask().WaitAsync(Limit) ??
        throw new InvalidOperationException("The listener stopped.");

    public async Task<(Socket Client, ConnectionContext Server)> ConnectPairAsync(int? receiveBuffer = null)
    {
        Socket client = await ConnectAsync(receiveBuffer);
        return (client, await AcceptAsync());
    }

    /// <summary>Reads until the input ends. Returns what was read and the exception it ended with, if any.</summary>
    public static async Task<(long Bytes, Exception? Error)> DrainAsync(ConnectionContext connection)
    {
        long total = 0;
        try
        {
            while (true)
            {
                var result = await connection.Transport.Input.ReadAsync().AsTask().WaitAsync(Limit);
                total += result.Buffer.Length;
                connection.Transport.Input.AdvanceTo(result.Buffer.End);
                if (result.IsCompleted)
                    return (total, null);
            }
        }
        catch (Exception ex) when (ex is not TimeoutException)
        {
            return (total, ex);
        }
    }

    /// <summary>Reads until the server's side of the connection ends. True means it ended with a reset.</summary>
    public static async Task<(long Bytes, bool Reset)> PeerDrainAsync(Socket client)
    {
        var buffer = new byte[64 * 1024];
        long total = 0;
        using var timeout = new CancellationTokenSource(Limit);
        while (true)
        {
            try
            {
                int received = await client.ReceiveAsync(buffer, timeout.Token);
                if (received == 0)
                    return (total, false);
                total += received;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                return (total, true);
            }
        }
    }

    public static void Reset(Socket client)
    {
        client.LingerState = new LingerOption(true, 0);
        client.Close();
    }

    public static Task Closed(ConnectionContext connection)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.ConnectionClosed.Register(closed.SetResult);
        return closed.Task;
    }

    /// <summary>
    /// A connection is delivered before its first receive is submitted. If the last one has received something, so can all before it.
    /// </summary>
    public static async Task ReceivesAreArmedAsync(Socket lastClient, ConnectionContext last)
    {
        await lastClient.SendAsync(new byte[1], SocketFlags.None);
        var read = await last.Transport.Input.ReadAsync().AsTask().WaitAsync(Limit);
        last.Transport.Input.AdvanceTo(read.Buffer.End);
    }

    public static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        long deadline = Environment.TickCount64 + (long)Limit.TotalMilliseconds;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException($"Timed out waiting until {what}.");
            await Task.Delay(5);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_clients)
        {
            foreach (Socket client in _clients)
                client.Dispose();
        }

        await Listener.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
    }

    internal sealed class SinglePool(MemoryPool<byte> pool) : IMemoryPoolFactory<byte>
    {
        public MemoryPool<byte> Create(MemoryPoolOptions? options = null) => pool;
    }
}
