using System.Buffers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using FluentAssertions;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Logging;
using Xunit;
using static Kestrel.Transport.IoUring.Tests.Conformance.TransportHarness;

namespace Kestrel.Transport.IoUring.Tests.Conformance;

/// <summary>
/// Code the transport calls but does not own fails: loggers, ConnectionClosed callbacks and the memory pool. At most the
/// connection concerned may suffer; the ring and its other connections go on.
/// </summary>
public class FaultInjectionTests
{
    private static readonly byte[] Data = new byte[1000];

    [Theory, MemberData(nameof(IoUring), MemberType = typeof(TransportHarness))]
    public async Task ThrowingLogger_DoesNotStopTheRing(TransportKind kind)
    {
        if (Skips(kind)) return;
        var logger = new ThrowingLoggerFactory();
        await using var t = await StartAsync(kind, o => o.MaxConnections = 4, loggerFactory: logger);
        logger.Armed = true;

        for (int round = 0; round < 3; round++)
        {
            // Rejected at the limit, reset by the peer, aborted by the application, a failing callback.
            var pairs = new List<(Socket Client, ConnectionContext Server)>();
            for (int i = 0; i < 4; i++)
                pairs.Add(await t.ConnectPairAsync());
            Socket rejected = await t.ConnectAsync();
            await PeerDrainAsync(rejected);

            Reset(pairs[0].Client);
            pairs[1].Server.Abort(new ConnectionAbortedException("test"));
            pairs[2].Server.Transport.Output.Complete(new InvalidOperationException("application failure"));
            await EchoAsync(pairs[3].Client, pairs[3].Server);
            foreach (var (_, server) in pairs)
                await server.DisposeAsync().AsTask().WaitAsync(Limit);
        }

        logger.Thrown.Should().BePositive("otherwise this tests nothing");
        logger.Armed = false;
        t.Pool!.Outstanding.Should().Be(0);
        t.Pool.Verify().Should().BeEmpty();
    }

    [Theory, MemberData(nameof(All), MemberType = typeof(TransportHarness))]
    public async Task ThrowingConnectionClosedCallback_AffectsNothing(TransportKind kind)
    {
        if (Skips(kind)) return;
        await using var t = await StartAsync(kind);
        var (otherClient, other) = await t.ConnectPairAsync();
        var (client, server) = await t.ConnectPairAsync();
        Task closed = Closed(server);
        server.ConnectionClosed.Register(() => throw new InvalidOperationException("callback"));

        client.Shutdown(SocketShutdown.Send);

        await closed.WaitAsync(Limit);
        await server.DisposeAsync().AsTask().WaitAsync(Limit);
        (await PeerDrainAsync(client)).Should().Be((0, false));
        await EchoAsync(otherClient, other);
        await other.DisposeAsync().AsTask().WaitAsync(Limit);
    }

    [Theory, MemberData(nameof(IoUring), MemberType = typeof(TransportHarness))]
    public async Task PoolThatFailsToRent_EndsOnlyTheConnectionConcerned(TransportKind kind)
    {
        if (Skips(kind)) return;
        var pool = new FaultyPool();
        await using var t = await StartAsync(kind, customPool: pool);
        var (otherClient, other) = await t.ConnectPairAsync();
        var (client, server) = await t.ConnectPairAsync();
        await EchoAsync(client, server);
        await EchoAsync(otherClient, other);

        pool.FailRent = true;
        await client.SendAsync(Data);
        (_, Exception? error) = await DrainAsync(server);
        pool.FailRent = false;

        error.Should().NotBeNull("losing data must not look like the end of the stream");
        await server.Transport.Output.WriteAsync(Data);
        await server.DisposeAsync().AsTask().WaitAsync(Limit);
        (await PeerDrainAsync(client)).Should().Be((Data.Length, false), "sending goes on, as with sockets");
        await EchoAsync(otherClient, other);
        await other.DisposeAsync().AsTask().WaitAsync(Limit);
        pool.Outstanding.Should().Be(0);
    }

    [Theory, MemberData(nameof(IoUring), MemberType = typeof(TransportHarness))]
    public async Task PinThatFails_EndsOnlyTheConnectionConcerned(TransportKind kind)
    {
        if (Skips(kind)) return;
        var pool = new FaultyPool();
        await using var t = await StartAsync(kind, customPool: pool);
        var (otherClient, other) = await t.ConnectPairAsync();
        var (client, server) = await t.ConnectPairAsync();
        Task closed = Closed(server);

        // The third of several segments fails, so earlier pins have to be released.
        pool.PinsUntilFailure = 3;
        for (int i = 0; i < 6; i++)
        {
            server.Transport.Output.GetSpan(4096)[..4096].Clear();
            server.Transport.Output.Advance(4096);
        }
        await server.Transport.Output.FlushAsync().AsTask().WaitAsync(Limit);

        await closed.WaitAsync(Limit);
        (await PeerDrainAsync(client)).Should().Be((0, true));
        await server.DisposeAsync().AsTask().WaitAsync(Limit);
        pool.PinsUntilFailure = 0;
        await EchoAsync(otherClient, other);
        await other.DisposeAsync().AsTask().WaitAsync(Limit);
        pool.Pinned.Should().Be(0);
        pool.Outstanding.Should().Be(0);
    }

    [Theory, MemberData(nameof(IoUring), MemberType = typeof(TransportHarness))]
    public async Task UnpinThatFails_ReleasesEveryPinOnce(TransportKind kind)
    {
        if (Skips(kind)) return;
        var pool = new FaultyPool();
        await using var t = await StartAsync(kind, customPool: pool);
        var (client, server) = await t.ConnectPairAsync();

        pool.UnpinFailures = 3; // of a gather of four
        for (int round = 0; round < 3; round++)
        {
            for (int i = 0; i < 4; i++)
            {
                server.Transport.Output.GetSpan(4096)[..4096].Clear();
                server.Transport.Output.Advance(4096);
            }
            await server.Transport.Output.FlushAsync().AsTask().WaitAsync(Limit);
        }

        await server.DisposeAsync().AsTask().WaitAsync(Limit);
        (await PeerDrainAsync(client)).Should().Be((3 * 4 * 4096, false));
        pool.Pinned.Should().Be(0);
        pool.Outstanding.Should().Be(0);
    }

    [Theory, MemberData(nameof(IoUring), MemberType = typeof(TransportHarness))]
    public async Task ShutdownReasonThatCannotBeLogged_StillShutsDown(TransportKind kind)
    {
        if (Skips(kind)) return;
        await using var t = await StartAsync(kind, loggerFactory: new ThrowingLoggerFactory());
        var (client, server) = await t.ConnectPairAsync();

        server.Transport.Output.Complete(new UnprintableException());

        (await PeerDrainAsync(client)).Reset.Should().BeTrue();
        await server.DisposeAsync().AsTask().WaitAsync(Limit);
    }

    private sealed class UnprintableException : Exception
    {
        public override string Message => throw new InvalidOperationException("no message");
    }

    private static async Task EchoAsync(Socket client, ConnectionContext server)
    {
        await client.SendAsync(Data);
        int read = 0;
        while (read < Data.Length)
        {
            var result = await server.Transport.Input.ReadAsync().AsTask().WaitAsync(Limit);
            result.IsCompleted.Should().BeFalse();
            read += (int)result.Buffer.Length;
            server.Transport.Input.AdvanceTo(result.Buffer.End);
        }
        await server.Transport.Output.WriteAsync(Data).AsTask().WaitAsync(Limit);
        var received = new byte[Data.Length];
        for (int n = 0; n < received.Length;)
        {
            int count = await client.ReceiveAsync(received.AsMemory(n)).AsTask().WaitAsync(Limit);
            count.Should().BePositive();
            n += count;
        }
    }

    private sealed class ThrowingLoggerFactory : ILoggerFactory, ILogger
    {
        private int _thrown;

        public bool Armed { get; set; }

        public int Thrown => Volatile.Read(ref _thrown);

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider) { }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!Armed)
                return;
            Interlocked.Increment(ref _thrown);
            throw new InvalidOperationException("the log sink failed");
        }

        public void Dispose() { }
    }

    private sealed class FaultyPool : MemoryPool<byte>
    {
        private int _outstanding;
        private int _pinned;
        private int _pinsUntilFailure;
        private int _unpinFailures;

        public bool FailRent { get; set; }

        /// <summary>The n-th pin from now on fails, and so does every later one. 0: none.</summary>
        public int PinsUntilFailure { set => Volatile.Write(ref _pinsUntilFailure, value); }

        /// <summary>So many releases of a pin throw, after having released it.</summary>
        public int UnpinFailures { set => Volatile.Write(ref _unpinFailures, value); }

        public int Outstanding => Volatile.Read(ref _outstanding);

        public int Pinned => Volatile.Read(ref _pinned);

        public override int MaxBufferSize => 4096;

        public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
        {
            if (FailRent)
                throw new OutOfMemoryException("injected");
            Interlocked.Increment(ref _outstanding);
            return new Block(this);
        }

        protected override void Dispose(bool disposing) { }

        private sealed unsafe class Block(FaultyPool pool) : MemoryManager<byte>
        {
            private readonly byte[] _data = GC.AllocateUninitializedArray<byte>(4096, pinned: true);

            public override Span<byte> GetSpan() => _data;

            public override MemoryHandle Pin(int elementIndex = 0)
            {
                int left = Volatile.Read(ref pool._pinsUntilFailure);
                if (left == 1)
                    throw new InvalidOperationException("injected pin failure");
                if (left > 1)
                    Volatile.Write(ref pool._pinsUntilFailure, left - 1);
                Interlocked.Increment(ref pool._pinned);
                return new MemoryHandle((void*)Marshal.UnsafeAddrOfPinnedArrayElement(_data, elementIndex), pinnable: this);
            }

            public override void Unpin()
            {
                Interlocked.Decrement(ref pool._pinned);
                if (Interlocked.Decrement(ref pool._unpinFailures) >= 0)
                    throw new InvalidOperationException("injected unpin failure");
            }

            protected override void Dispose(bool disposing) => Interlocked.Decrement(ref pool._outstanding);
        }
    }
}
