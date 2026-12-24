using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Xunit;
using static Kestrel.Transport.IoUring.Tests.Conformance.TransportHarness;

namespace Kestrel.Transport.IoUring.Tests.Conformance;

/// <summary>
/// The connection contract of docs/LIFECYCLE.md. Every case that has an equivalent there also runs on Kestrel's
/// SocketTransport, so an expectation that is not Kestrel's behaviour fails on the oracle.
/// </summary>
public class ConnectionLifecycleTests
{
    private static readonly byte[] Data = new byte[1000];

    [Theory, MemberData(nameof(All), MemberType = typeof(TransportHarness))]
    public async Task EndPoints_AreThoseOfTheConnection(TransportKind kind)
    {
        if (Skips(kind)) return;
        IPAddress mapped = IPAddress.Loopback.MapToIPv6();
        foreach (var (bound, target, expected) in new[]
        {
            (IPAddress.Loopback, IPAddress.Loopback, IPAddress.Loopback),
            (IPAddress.Any, IPAddress.Loopback, IPAddress.Loopback),
            (IPAddress.IPv6Loopback, IPAddress.IPv6Loopback, IPAddress.IPv6Loopback),
            (IPAddress.IPv6Any, IPAddress.IPv6Loopback, IPAddress.IPv6Loopback),
            (IPAddress.IPv6Any, IPAddress.Loopback, mapped),
        })
        {
            await using var t = await StartAsync(kind, address: bound);
            int port = ((IPEndPoint)t.Listener.EndPoint).Port;
            using var client = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            await client.ConnectAsync(target, port);
            await using ConnectionContext server = await t.AcceptAsync();

            server.LocalEndPoint.Should().Be(new IPEndPoint(expected, port));
            server.RemoteEndPoint.Should().Be(new IPEndPoint(expected, ((IPEndPoint)client.LocalEndPoint!).Port));
            server.Features.Get<IConnectionSocketFeature>()!.Socket.NoDelay.Should().BeTrue();
        }
    }

    // ── Receiving ──

    [Theory, MemberData(nameof(All), MemberType = typeof(TransportHarness))]
    public async Task PeerFin_EndsInputWithoutError_AndSendingContinues(TransportKind kind)
    {
        if (Skips(kind)) return;
        await using var t = await StartAsync(kind);
        var (client, server) = await t.ConnectPairAsync();
        Task closed = Closed(server);

        await client.SendAsync(Data);
        client.Shutdown(SocketShutdown.Send);

        var (bytes, error) = await DrainAsync(server);
        bytes.Should().Be(Data.Length);
        error.Should().BeNull();
        await closed.WaitAsync(Limit);

        await server.Transport.Output.WriteAsync(Data);
        await server.DisposeAsync().AsTask().WaitAsync(Limit);
        (await PeerDrainAsync(client)).Should().Be((Data.Length, false), "the response is delivered after the peer half-closed");
    }

    [Fact]
    public async Task NoDataIsDeliveredAfterAbort()
    {
        // Inline, so that the application aborts while further completions with data are waiting behind the current one.
        if (Skips(TransportKind.Inline)) return;
        await using var t = await StartAsync(TransportKind.Inline);
        for (int round = 0; round < 50; round++)
        {
            var (client, server) = await t.ConnectPairAsync();
            Task<(long Bytes, Exception? Error)> app = ReadAndAbortAsync(server); // its read is waiting when this returns
            // More than the application is given at once.
            await client.SendAsync(new byte[160 * 1024]);

            var (bytes, error) = await app.WaitAsync(Limit);
            bytes.Should().Be(0);
            error.Should().BeOfType<ConnectionAbortedException>();
            await server.DisposeAsync().AsTask().WaitAsync(Limit);
        }

        static async Task<(long, Exception?)> ReadAndAbortAsync(ConnectionContext server)
        {
            var first = await server.Transport.Input.ReadAsync().ConfigureAwait(false);
            server.Transport.Input.AdvanceTo(first.Buffer.End);
            server.Abort(new ConnectionAbortedException("test"));
            return await DrainAsync(server).ConfigureAwait(false);
        }
    }

    [Theory, MemberData(nameof(All), MemberType = typeof(TransportHarness))]
    public async Task PeerReset_EndsInputWithConnectionResetException(TransportKind kind)
    {
        if (Skips(kind)) return;
        await using var t = await StartAsync(kind);
        var (client, server) = await t.ConnectPairAsync();
        Task closed = Closed(server);
        var read = server.Transport.Input.ReadAsync().AsTask();

        Reset(client);

        await FluentActions.Awaiting(() => read.WaitAsync(Limit)).Should().ThrowAsync<ConnectionResetException>();
        await closed.WaitAsync(Limit);
        await server.DisposeAsync().AsTask().WaitAsync(Limit);
    }

    [Theory, MemberData(nameof(All), MemberType = typeof(TransportHarness))]
    public async Task AppCompletesInput_WhenThePeerSendsMore_SignalsClosed_AndOutputStillWorks(TransportKind kind)
    {
        if (Skips(kind)) return;
        await using var t = await StartAsync(kind);
        var (client, server) = await t.ConnectPairAsync();
        Task closed = Closed(server);

        server.Transport.Input.Complete();
        await client.SendAsync(Data);

        await closed.WaitAsync(Limit);
        await server.Transport.Output.WriteAsync(Data);
        var received = new byte[Data.Length];
        int n = 0;
        while (n < received.Length)
            n += await client.ReceiveAsync(received.AsMemory(n)).AsTask().WaitAsync(Limit);
        await server.DisposeAsync().AsTask().WaitAsync(Limit);
    }

    // ── What ends the other side ──

    [Theory, MemberData(nameof(All), MemberType = typeof(TransportHarness))]
    public async Task OutputCompleted_EndsAPendingRead_WhenThePeerIsSilent(TransportKind kind)
    {
        if (Skips(kind)) return;
        await using var t = await StartAsync(kind);
        var (client, server) = await t.ConnectPairAsync();
        Task closed = Closed(server);
        var read = server.Transport.Input.ReadAsync().AsTask();

        await server.Transport.Output.WriteAsync(Data);
        server.Transport.Output.Complete();

        await FluentActions.Awaiting(() => read.WaitAsync(Limit)).Should().ThrowAsync<ConnectionAbortedException>();
        await closed.WaitAsync(Limit);
        (await PeerDrainAsync(client)).Should().Be((Data.Length, false));
        await server.DisposeAsync().AsTask().WaitAsync(Limit);
    }

    [Theory, MemberData(nameof(All), MemberType = typeof(TransportHarness))]
    public async Task OutputCompleted_WithTheInputPaused_EndsTheInput(TransportKind kind)
    {
        if (Skips(kind)) return;
        await using var t = await StartAsync(kind, configureSockets: o => o.MaxReadBufferSize = 32 * 1024);
        var (client, server) = await t.ConnectPairAsync();
        Task closed = Closed(server);
        using var stop = new CancellationTokenSource();
        var sent = new StrongBox<long>();
        Task upload = UploadAsync(client, sent, stop.Token);
        await StalledAsync(sent);

        server.Transport.Output.Complete();
        await closed.WaitAsync(Limit);

        // The bytes already in the pipe are not readable any more either: that is what a completed-with-error pipe does.
        var (bytes, error) = await DrainAsync(server);
        bytes.Should().Be(0);
        error.Should().BeOfType<ConnectionAbortedException>();
        await server.DisposeAsync().AsTask().WaitAsync(Limit);
        stop.Cancel();
        await upload.WaitAsync(Limit);
    }

    // ── What the peer sees ──

    [Theory, MemberData(nameof(All), MemberType = typeof(TransportHarness))]
    public async Task Abort_ResetsThePeer_AndEndsBothSides(TransportKind kind)
    {
        if (Skips(kind)) return;
        await using var t = await StartAsync(kind);
        var (client, server) = await t.ConnectPairAsync();
        Task closed = Closed(server);
        var read = server.Transport.Input.ReadAsync().AsTask();
        var reason = new ConnectionAbortedException("test");

        server.Abort(reason);

        (await PeerDrainAsync(client)).Reset.Should().BeTrue("an aborted response must not look complete");
        (await FluentActions.Awaiting(() => read.WaitAsync(Limit)).Should().ThrowAsync<ConnectionAbortedException>())
            .Which.Should().BeSameAs(reason);
        await closed.WaitAsync(Limit);
        await server.DisposeAsync().AsTask().WaitAsync(Limit);
    }

    [Theory, MemberData(nameof(All), MemberType = typeof(TransportHarness))]
    public async Task AbortWithoutReason_EndsTheConnectionGracefully(TransportKind kind)
    {
        if (Skips(kind)) return;
        await using var t = await StartAsync(kind);
        var (client, server) = await t.ConnectPairAsync();
        Task closed = Closed(server);

        // What Kestrel's HTTP/1 connection does when the transport side has completed.
        server.Abort(null!);

        (await PeerDrainAsync(client)).Reset.Should().BeFalse();
        await closed.WaitAsync(Limit);
        await server.DisposeAsync().AsTask().WaitAsync(Limit);
    }

    [Theory, MemberData(nameof(All), MemberType = typeof(TransportHarness))]
    public async Task Abort_WhileASendIsStalled_ResetsThePeer_AndDisposeCompletes(TransportKind kind)
    {
        if (Skips(kind)) return;
        await using var t = await StartAsync(kind);
        var (client, server) = await t.ConnectPairAsync(receiveBuffer: 4096);
        Task writer = WriteUntilTheEndAsync(server);
        await Task.Delay(200);

        server.Abort(new ConnectionAbortedException("test"));

        await writer.WaitAsync(Limit);
        await server.DisposeAsync().AsTask().WaitAsync(Limit);
        (await PeerDrainAsync(client)).Reset.Should().BeTrue();
    }

    // ── Callbacks ──

    [Theory, MemberData(nameof(All), MemberType = typeof(TransportHarness))]
    public async Task BlockingConnectionClosedCallback_DoesNotDelayOtherConnections(TransportKind kind)
    {
        if (Skips(kind)) return;
        await using var t = await StartAsync(kind);
        var (_, victim) = await t.ConnectPairAsync();
        var (client, other) = await t.ConnectPairAsync();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        victim.ConnectionClosed.Register(() =>
        {
            entered.SetResult();
            release.Wait(TimeSpan.FromSeconds(20));
        });

        victim.Abort(new ConnectionAbortedException("test"));
        await entered.Task.WaitAsync(Limit);
        try
        {
            await client.SendAsync(Data);
            var read = await other.Transport.Input.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            read.Buffer.Length.Should().BeGreaterThan(0);
            other.Transport.Input.AdvanceTo(read.Buffer.End);
        }
        finally
        {
            release.Set();
        }

        await victim.DisposeAsync().AsTask().WaitAsync(Limit);
        await other.DisposeAsync().AsTask().WaitAsync(Limit);
    }

    // ── Memory ownership (O1, O2) ──

    public enum Ending { AbortWithoutReason, Abort, PeerReset, PeerFin, AppCompletedInput, ListenerDisposed }

    public static TheoryData<TransportKind, Ending> Endings()
    {
        var data = new TheoryData<TransportKind, Ending>();
        foreach (TransportKind kind in IoUringOnly())
        {
            foreach (Ending ending in Enum.GetValues<Ending>())
                data.Add(kind, ending);
        }
        return data;
    }

    [Theory, MemberData(nameof(Endings))]
    public async Task OutputMemoryTheAppHolds_StaysItsOwn_HoweverTheConnectionEnds(TransportKind kind, Ending ending)
    {
        if (Skips(kind)) return;
        await using var t = await StartAsync(kind, configureSockets: o => o.MaxReadBufferSize = 32 * 1024);
        var (client, server) = await t.ConnectPairAsync();
        Memory<byte> lease = server.Transport.Output.GetMemory(2000);

        Task? disposal = null;
        switch (ending)
        {
            case Ending.AbortWithoutReason: server.Abort(null!); break;
            case Ending.Abort: server.Abort(new ConnectionAbortedException("test")); break;
            case Ending.PeerReset: Reset(client); break;
            case Ending.PeerFin: client.Shutdown(SocketShutdown.Send); break;
            case Ending.AppCompletedInput:
                server.Transport.Input.Complete();
                await client.SendAsync(Data);
                break;
            case Ending.ListenerDisposed: disposal = t.Listener.DisposeAsync().AsTask(); break;
        }
        await Closed(server).WaitAsync(Limit);
        if (disposal != null)
            await disposal.WaitAsync(TimeSpan.FromSeconds(30));
        else
            await ChurnAsync(t, 20);

        // The app never completed its writer: the block is still its own, and writing to it is legal.
        lease.Span[..2000].Fill(0xAA);
        server.Transport.Output.Advance(2000);
        await server.Transport.Output.FlushAsync().AsTask().WaitAsync(Limit);

        await server.DisposeAsync().AsTask().WaitAsync(Limit);
        t.Pool!.Verify().Should().BeEmpty();
    }

    public enum Residue { UnreadInput, UnreadInputPeerGone, HeldReadResult, UnsentOutput }

    public static TheoryData<TransportKind, Residue> Residues()
    {
        var data = new TheoryData<TransportKind, Residue>();
        foreach (TransportKind kind in IoUringOnly())
        {
            foreach (Residue residue in Enum.GetValues<Residue>())
                data.Add(kind, residue);
        }
        return data;
    }

    [Theory, MemberData(nameof(Residues))]
    public async Task Dispose_ReturnsEveryBlock(TransportKind kind, Residue residue)
    {
        if (Skips(kind)) return;
        await using var t = await StartAsync(kind);
        var (client, server) = await t.ConnectPairAsync(receiveBuffer: 4096);
        Task closed = Closed(server);
        await client.SendAsync(new byte[20_000]);
        await WaitUntilAsync(() => t.Pool!.Outstanding > 0, "the upload has reached the input pipe");
        switch (residue)
        {
            case Residue.UnreadInputPeerGone:
                Reset(client);
                await closed.WaitAsync(Limit);
                break;
            case Residue.HeldReadResult:
                await server.Transport.Input.ReadAsync();
                break;
            case Residue.UnsentOutput:
                Task writer = WriteUntilTheEndAsync(server);
                await Task.Delay(100);
                server.Abort(new ConnectionAbortedException("test"));
                await writer.WaitAsync(Limit);
                break;
        }

        await server.DisposeAsync().AsTask().WaitAsync(Limit);

        t.Pool!.Outstanding.Should().Be(0);
        t.Pool.Verify().Should().BeEmpty();
    }

    // ── Accepting ──

    [Theory, MemberData(nameof(All), MemberType = typeof(TransportHarness))]
    public async Task AcceptCancelledByTheCaller_Throws_AndTheListenerKeepsWorking(TransportKind kind)
    {
        if (Skips(kind)) return;
        await using var t = await StartAsync(kind);
        using var cts = new CancellationTokenSource(50);

        await FluentActions.Awaiting(() => t.Listener.AcceptAsync(cts.Token).AsTask().WaitAsync(Limit))
            .Should().ThrowAsync<OperationCanceledException>();

        var (_, server) = await t.ConnectPairAsync();
        await server.DisposeAsync().AsTask().WaitAsync(Limit);
    }

    [Theory, MemberData(nameof(IoUring), MemberType = typeof(TransportHarness))]
    public async Task ConnectionsNeverAccepted_AreClosedAndReleased(TransportKind kind)
    {
        if (Skips(kind)) return;
        await using var t = await StartAsync(kind, o => o.AcceptQueueCapacity = 1);
        var clients = new List<Socket>();
        for (int i = 0; i < 8; i++)
        {
            Socket client = await t.ConnectAsync();
            await client.SendAsync(Data);
            clients.Add(client);
        }
        await WaitUntilAsync(() => t.Pool!.Outstanding > 0, "some connections were accepted by a ring");
        await Task.Delay(200);

        await t.Listener.UnbindAsync().AsTask().WaitAsync(Limit);
        while (await t.Listener.AcceptAsync().AsTask().WaitAsync(Limit) is { } residue)
            await residue.DisposeAsync().AsTask().WaitAsync(Limit);

        // Nobody will ever serve the others: they must not be left hanging while the listener drains.
        foreach (Socket client in clients)
            await PeerDrainAsync(client);
        await t.Listener.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        t.Pool!.Outstanding.Should().Be(0);
        t.Pool.Verify().Should().BeEmpty();
    }

    [Theory, MemberData(nameof(IoUring), MemberType = typeof(TransportHarness))]
    public async Task ListenerDisposedWithoutAnyAccept_ReleasesEveryConnection(TransportKind kind)
    {
        if (Skips(kind)) return;
        // Parked queue, accept channel, forwarder and merged channel all hold connections, with data in their pipes.
        await using var t = await StartAsync(kind, o => o.AcceptQueueCapacity = 1);
        var clients = new List<Socket>();
        for (int i = 0; i < 12; i++)
        {
            Socket client = await t.ConnectAsync();
            await client.SendAsync(Data);
            clients.Add(client);
        }
        await WaitUntilAsync(() => t.Pool!.Outstanding > 0, "some connections were accepted by a ring");
        await Task.Delay(200);

        await t.Listener.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        foreach (Socket client in clients)
            await PeerDrainAsync(client);
        t.Pool!.Outstanding.Should().Be(0);
        t.Pool.Verify().Should().BeEmpty();
    }

    [Theory, MemberData(nameof(IoUring), MemberType = typeof(TransportHarness))]
    public async Task ConcurrentListenerDisposals_AllWaitForTheEnd(TransportKind kind)
    {
        if (Skips(kind)) return;
        await using var t = await StartAsync(kind);
        await t.ConnectPairAsync();

        Task first = t.Listener.DisposeAsync().AsTask();
        await t.Listener.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        first.IsCompleted.Should().BeTrue();
        t.Pool!.IsDisposed.Should().BeTrue();
    }

    private static async Task WriteUntilTheEndAsync(ConnectionContext connection)
    {
        while (true)
        {
            var flush = await connection.Transport.Output.WriteAsync(new byte[16 * 1024]);
            if (flush.IsCompleted || flush.IsCanceled)
                return;
        }
    }

    private static async Task UploadAsync(Socket client, StrongBox<long> sent, CancellationToken token)
    {
        try
        {
            while (true)
                Interlocked.Add(ref sent.Value, await client.SendAsync(new byte[64 * 1024], token));
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
        }
    }

    /// <summary>Waits until the peer cannot send any more: the server's pipe is paused and TCP flow control has set in.</summary>
    private static async Task StalledAsync(StrongBox<long> sent)
    {
        long last = -1;
        for (int quiet = 0; quiet < 10;)
        {
            await Task.Delay(20);
            long now = Interlocked.Read(ref sent.Value);
            quiet = now == last && now > 0 ? quiet + 1 : 0;
            last = now;
        }
    }

    /// <summary>Other connections that take blocks from the pool and write to them.</summary>
    private static async Task ChurnAsync(TransportHarness t, int count)
    {
        for (int i = 0; i < count; i++)
        {
            var (client, server) = await t.ConnectPairAsync();
            await client.SendAsync(Data);
            var read = await server.Transport.Input.ReadAsync().AsTask().WaitAsync(Limit);
            server.Transport.Input.AdvanceTo(read.Buffer.End);
            await server.Transport.Output.WriteAsync(Data);
            await server.DisposeAsync().AsTask().WaitAsync(Limit);
        }
    }
}
