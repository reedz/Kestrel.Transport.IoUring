using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Kestrel.Transport.IoUring.Transport;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Kestrel.Transport.IoUring.Tests.Unit;

/// <summary>
/// By default (EnableReusePort) each ring of a multi-ring listener binds its own SO_REUSEPORT socket, which any
/// process of the same user can join at any time. With EnableReusePort=false the rings accept from one exclusively
/// bound socket, so no other process can join the port; each ring keeps one single-shot accept queued on it, which
/// spreads connections over the rings.
/// </summary>
[Collection(Integration.ProcessWideResourcesCollection.Name)] // WorkerCreatedForTests is process-wide
public class MultiRingPortSharingTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task Shared_RingsShareOneExclusiveSocket_SoNoOtherSocketCanJoinThePort()
    {
        if (!Ring.IsSupported) return;

        var listener = await BindAsync(reusePort: false);
        try
        {
            foreach (var worker in Workers(listener))
            {
                worker.OwnsListenSocket.Should().BeFalse();
                worker.UsesMultishotAcceptForTests.Should().BeFalse(
                    "a multishot accept stays first in the socket's exclusive wait queue and takes every connection");
            }

            using var intruder = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            // On Linux .NET sets SO_REUSEPORT together with SO_REUSEADDR.
            intruder.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            Action join = () => intruder.Bind(listener.EndPoint);
            join.Should().Throw<SocketException>()
                .Which.SocketErrorCode.Should().Be(SocketError.AddressAlreadyInUse);
        }
        finally
        {
            await listener.DisposeAsync().AsTask().WaitAsync(Limit);
        }
    }

    [Fact]
    public async Task Shared_SpreadsConnectionsOverTheRings()
    {
        if (!Ring.IsSupported) return;

        const int total = 128;
        var listener = await BindAsync(reusePort: false, maxConnections: 512);
        var clients = new List<TcpClient>();
        var accepted = new List<ConnectionContext>();
        try
        {
            var acceptAll = Task.Run(async () =>
            {
                for (int i = 0; i < total; i++)
                    accepted.Add((await listener.AcceptAsync())!);
            });
            await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
            {
                for (int i = 0; i < total / 8; i++)
                {
                    var client = new TcpClient();
                    lock (clients)
                        clients.Add(client);
                    await client.ConnectAsync((IPEndPoint)listener.EndPoint);
                }
            }));
            await acceptAll.WaitAsync(Limit);

            int[] perRing = Workers(listener).Select(static w => w.ActiveConnectionCountForTests).ToArray();
            perRing.Sum().Should().Be(total);
            // How evenly depends on scheduling (a ring whose thread runs less re-arms less often: 121/7 was seen on a
            // loaded 2-CPU machine). What must hold is that no ring is starved, as a multishot accept on the shared
            // socket starved the others (256/0): a queued accept reaches the head once a sibling requeues behind it.
            perRing.Should().OnlyContain(
                count => count > 0,
                $"every ring must get connections (got {string.Join("/", perRing)})");
        }
        finally
        {
            foreach (var connection in accepted)
                await connection.DisposeAsync().AsTask().WaitAsync(Limit);
            await listener.DisposeAsync().AsTask().WaitAsync(Limit);
            foreach (var client in clients)
                client.Dispose();
        }
    }

    [Fact]
    public async Task Shared_UnbindStopsListening_AndDisposeFreesThePort()
    {
        if (!Ring.IsSupported) return;

        var listener = await BindAsync(reusePort: false);
        var endPoint = (IPEndPoint)listener.EndPoint;

        await listener.UnbindAsync().AsTask().WaitAsync(Limit);
        using (var late = new TcpClient())
        {
            Func<Task> connect = () => late.ConnectAsync(endPoint);
            (await connect.Should().ThrowAsync<SocketException>())
                .Which.SocketErrorCode.Should().Be(SocketError.ConnectionRefused);
        }

        await listener.DisposeAsync().AsTask().WaitAsync(Limit);
        using var rebind = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        rebind.Bind(endPoint);
    }

    [Fact]
    public async Task Shared_ARingWhoseLoopDies_LeavesTheSharedSocketToItsSibling()
    {
        if (!Ring.IsSupported) return;

        var listener = await BindAsync(reusePort: false);
        var clients = new List<TcpClient>();
        try
        {
            var dying = Workers(listener)[0];
            var survivor = Workers(listener)[1];
            dying.IoLoopIterationHook = static () => throw new InvalidOperationException("injected loop failure");
            dying.WakeIoLoopForTests();
            await dying.IoLoopStopped.WaitAsync(Limit);

            for (int i = 0; i < 8; i++)
            {
                var client = new TcpClient();
                clients.Add(client);
                await client.ConnectAsync((IPEndPoint)listener.EndPoint).WaitAsync(Limit);
                var connection = await listener.AcceptAsync().AsTask().WaitAsync(Limit);
                connection.Should().NotBeNull("the surviving ring still accepts from the shared socket");
                await connection!.DisposeAsync().AsTask().WaitAsync(Limit);
            }
            survivor.Teardown.Should().Be(IoUringConnectionListener.TeardownOutcome.NotRun);
        }
        finally
        {
            // The dead ring's failure is reported by unbind and disposal.
            try { await listener.DisposeAsync().AsTask().WaitAsync(Limit); }
            catch (Exception ex) when (ex is not TimeoutException) { }
            foreach (var client in clients)
                client.Dispose();
        }
    }

    [Fact]
    public async Task Shared_DisposeWithAWedgedRing_DoesNotHang_AndStopsListening()
    {
        if (!Ring.IsSupported) return;

        var listener = await BindAsync(reusePort: false);
        listener.ShutdownStepTimeout = TimeSpan.FromMilliseconds(200);
        var endPoint = (IPEndPoint)listener.EndPoint;
        var wedgedRing = Workers(listener)[0];
        wedgedRing.ShutdownStepTimeout = TimeSpan.FromMilliseconds(200);
        wedgedRing.TeardownDrainTimeout = TimeSpan.FromMilliseconds(200);
        using var wedge = new ManualResetEventSlim(false);
        using var wedged = new ManualResetEventSlim(false);
        wedgedRing.IoLoopIterationHook = () =>
        {
            wedged.Set();
            wedge.Wait();
        };
        try
        {
            wedgedRing.WakeIoLoopForTests();
            wedged.Wait(Limit).Should().BeTrue();

            // Closing the shared socket would wait for the wedged ring's handle reference forever.
            await listener.DisposeAsync().AsTask().WaitAsync(Limit);

            IoUringQuarantine.Contains(wedgedRing).Should().BeTrue();
            wedgedRing.HoldsListenSocketReference.Should().BeTrue();
            using var late = new TcpClient();
            Func<Task> connect = () => late.ConnectAsync(endPoint);
            (await connect.Should().ThrowAsync<SocketException>())
                .Which.SocketErrorCode.Should().Be(SocketError.ConnectionRefused);
        }
        finally
        {
            wedge.Set();
        }
    }

    [Fact]
    public async Task Shared_WhenEveryRingDies_ThePortStopsListening()
    {
        if (!Ring.IsSupported) return;

        var listener = await BindAsync(reusePort: false);
        var endPoint = (IPEndPoint)listener.EndPoint;
        try
        {
            foreach (var ring in Workers(listener))
            {
                ring.IoLoopIterationHook = static () => throw new InvalidOperationException("injected loop failure");
                ring.WakeIoLoopForTests();
            }
            foreach (var ring in Workers(listener))
                await ring.IoLoopStopped.WaitAsync(Limit);
            (await listener.AcceptAsync().AsTask().WaitAsync(Limit)).Should().BeNull();

            using var late = new TcpClient();
            Func<Task> connect = () => late.ConnectAsync(endPoint);
            (await connect.Should().ThrowAsync<SocketException>())
                .Which.SocketErrorCode.Should().Be(
                    SocketError.ConnectionRefused,
                    "no ring accepts any more, so clients must not queue up on the socket");
        }
        finally
        {
            try { await listener.DisposeAsync().AsTask().WaitAsync(Limit); }
            catch (Exception ex) when (ex is not TimeoutException) { }
        }
    }

    [Fact]
    public async Task Shared_BuildRollbackWithAWedgedRingWhoseBindFailed_DoesNotHang_AndStopsListening()
    {
        if (!Ring.IsSupported) return;

        using var wedge = new ManualResetEventSlim(false);
        using var wedged = new ManualResetEventSlim(false);
        IoUringConnectionListener? failedRing = null;
        IPEndPoint? endPoint = null;
        IoUringMultiListener.WorkerCreatedForTests = ring =>
        {
            if (Interlocked.CompareExchange(ref failedRing, ring, null) != null)
                return;
            ring.ShutdownStepTimeout = TimeSpan.FromMilliseconds(200);
            ring.TeardownDrainTimeout = TimeSpan.FromMilliseconds(200);
            int wedging = 0;
            ring.IoLoopIterationHook = () =>
            {
                if (Volatile.Read(ref wedging) == 1)
                {
                    wedged.Set();
                    wedge.Wait();
                }
            };
            // Bind fails after the ring took its reference to the shared socket, with the loop wedged, so its
            // disposal quarantines it with that reference still held.
            ring.LoopActivatedInBindForTests = () =>
            {
                endPoint = (IPEndPoint)ring.EndPoint;
                Volatile.Write(ref wedging, 1);
                ring.WakeIoLoopForTests();
                wedged.Wait(Limit).Should().BeTrue();
                throw new InvalidOperationException("injected bind failure");
            };
        };
        try
        {
            // Off the test thread: the rollback used to spin forever closing a socket the failed ring referenced.
            Func<Task> bind = () => Task.Run(() => BindAsync(reusePort: false)).WaitAsync(Limit);
            (await bind.Should().ThrowAsync<Exception>()).Which.Should().NotBeOfType<TimeoutException>();

            failedRing!.HoldsListenSocketReference.Should().BeTrue();
            IoUringQuarantine.Contains(failedRing).Should().BeTrue();
            using var late = new TcpClient();
            Func<Task> connect = () => late.ConnectAsync(endPoint!);
            (await connect.Should().ThrowAsync<SocketException>())
                .Which.SocketErrorCode.Should().Be(SocketError.ConnectionRefused, "a failed bind leaves nothing listening");
        }
        finally
        {
            IoUringMultiListener.WorkerCreatedForTests = null;
            wedge.Set();
        }
    }

    [Fact]
    public async Task BuildRollback_DoesNotNeedTheCallersSynchronizationContext()
    {
        if (!Ring.IsSupported) return;

        int created = 0;
        IoUringMultiListener.WorkerCreatedForTests = ring =>
        {
            if (++created == 2)
                ring.LoopActivatedInBindForTests = () => throw new InvalidOperationException("injected bind failure");
        };
        try
        {
            Func<Task> bind = () => Task.Run(() =>
            {
                // Like a UI thread that waits for the bind: what is posted to it does not run.
                SynchronizationContext.SetSynchronizationContext(new BlockedContext());
                try { return BindAsync(reusePort: true); }
                finally { SynchronizationContext.SetSynchronizationContext(null); }
            }).WaitAsync(Limit);
            (await bind.Should().ThrowAsync<Exception>()).Which.Should().NotBeOfType<TimeoutException>();
        }
        finally
        {
            IoUringMultiListener.WorkerCreatedForTests = null;
        }
    }

    private sealed class BlockedContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) { }
    }

    [Fact]
    public async Task ReusePortDefault_GivesEachRingItsOwnSocket_WhichOtherSocketsOfTheUserCanJoin()
    {
        if (!Ring.IsSupported) return;

        new IoUringTransportOptions().EnableReusePort.Should().BeTrue();
        var listener = await BindAsync(reusePort: null);
        try
        {
            foreach (var worker in Workers(listener))
            {
                worker.OwnsListenSocket.Should().BeTrue();
                worker.UsesMultishotAcceptForTests.Should().BeTrue();
            }

            using var joiner = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            joiner.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            joiner.Bind(listener.EndPoint); // what the option documents: the group admits same-user sockets
        }
        finally
        {
            await listener.DisposeAsync().AsTask().WaitAsync(Limit);
        }
    }

    [Theory]
    [InlineData(new[] { 0, 0, 0, 0 }, 2, 0)] // the first ones share a ring, whoever accepts them
    [InlineData(new[] { 3, 0, 0, 0 }, 0, 0)]
    [InlineData(new[] { 4, 0, 0, 0 }, 0, 1)]
    [InlineData(new[] { 8, 7, 0, 0 }, 3, 1)]
    [InlineData(new[] { 8, 8, 0, 0 }, 3, 2)]
    [InlineData(new[] { 8, 8, 8, 0 }, 0, 3)]
    [InlineData(new[] { 20, 10, 20, 20 }, 0, 1)]
    [InlineData(new[] { 17, 16, 17, 18 }, 3, 3)] // not worth a wake-up
    [InlineData(new[] { 17, 16, 17, 19 }, 3, 1)]
    public void Balancer_FillsRingsInTurn_ThenKeepsThemEven(int[] loads, int accepting, int expected) =>
        ConnectionBalancer.Choose(loads, accepting).Should().Be(expected);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Connections_AreSpreadEvenly_AndAllServed(bool reusePort)
    {
        if (!Ring.IsSupported) return;

        await using IoUringMultiListener listener = await BindAsync(reusePort, maxConnections: 64, rings: 4);
        var clients = new List<Socket>();
        var servers = new List<ConnectionContext>();
        try
        {
            for (int i = 0; i < 40; i++)
            {
                var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                clients.Add(client);
                await client.ConnectAsync(listener.EndPoint);
                servers.Add((await listener.AcceptAsync().AsTask().WaitAsync(Limit))!);
                if (i == 3)
                    Loads().Should().Equal(4, 0, 0, 0);
                // While one is handed over it counts twice for a moment, so another ring may start one early.
                if (i == 15)
                    Loads().Should().Match(loads => loads.ElementAt(0) >= 7 && loads.ElementAt(1) >= 7 && loads.ElementAt(3) == 0);
            }

            Loads().Should().OnlyContain(load => load >= 9 && load <= 11);
            foreach (Socket client in clients)
                await client.SendAsync(new byte[] { 1 });
            foreach (ConnectionContext server in servers)
                (await server.Transport.Input.ReadAsync().AsTask().WaitAsync(Limit)).Buffer.Length.Should().Be(1);
        }
        finally
        {
            foreach (ConnectionContext server in servers)
                await server.DisposeAsync().AsTask().WaitAsync(Limit);
            foreach (Socket client in clients)
                client.Dispose();
        }

        int[] Loads() => [.. Workers(listener).Select(ring => ring.ActiveConnectionCountForTests)];
    }

    [Fact]
    public async Task StoppingWhileRingsHandConnectionsOver_LeavesNoneOpen()
    {
        if (!Ring.IsSupported) return;

        for (int round = 0; round < 20; round++)
        {
            IoUringMultiListener listener = await BindAsync(reusePort: true, maxConnections: 256, rings: 4);
            using var stop = new CancellationTokenSource();
            Task accept = Task.Run(async () =>
            {
                while (await listener.AcceptAsync() is { } connection)
                    _ = connection.DisposeAsync();
            });
            Task[] connecting = [.. Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    try
                    {
                        await client.ConnectAsync(listener.EndPoint, stop.Token);
                        // Whatever happens to the connection, the client must notice.
                        await client.ReceiveAsync(new byte[1], stop.Token).AsTask().WaitAsync(Limit);
                    }
                    catch (Exception ex) when (ex is SocketException or OperationCanceledException) { }
                }
            }))];
            await Task.Delay(30);

            await listener.UnbindAsync();
            await accept.WaitAsync(Limit);
            await listener.DisposeAsync().AsTask().WaitAsync(Limit);
            await Task.Delay(20);
            stop.Cancel();
            await Task.WhenAll(connecting).WaitAsync(Limit);

            Workers(listener).Should().OnlyContain(ring => ring.HandedOverForTests == 0 && ring.ActiveConnectionCountForTests == 0);
        }
    }

    private static async Task<IoUringMultiListener> BindAsync(bool? reusePort, int maxConnections = 64, int rings = 2)
    {
        var options = new IoUringTransportOptions
        {
            RequireIoUring = true,
            ThreadCount = rings,
            MaxConnections = maxConnections,
        };
        if (reusePort is { } value)
            options.EnableReusePort = value;
        var factory = new IoUringTransportFactory(
            Options.Create(TestTransport.Apply(options)),
            Options.Create(new SocketTransportOptions()),
            NullLoggerFactory.Instance);
        return (IoUringMultiListener)await factory.BindAsync(new IPEndPoint(IPAddress.Loopback, 0));
    }

    private static IoUringConnectionListener[] Workers(IoUringMultiListener listener) =>
        listener.WorkersForTests.Cast<IoUringConnectionListener>().ToArray();
}
