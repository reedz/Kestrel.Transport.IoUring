using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Kestrel.Transport.IoUring.Native;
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

            // The socket stops right after the last ring has reported its end.
            await Conformance.TransportHarness.WaitUntilAsync(() => IsRefused(endPoint), "clients are refused, and do not queue up on the socket");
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
                worker.UsesMultishotAcceptForTests.Should().Be(IoUringKernelFeatures.ShouldUseMultishotAccept(true, IoUringKernelFeatures.CurrentKernel()));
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
    [InlineData(new[] { -1, 30, 5, 6 }, 1, 2)] // the first one is out of order
    [InlineData(new[] { -1, 0, 0, 0 }, 3, 1)]
    [InlineData(new[] { 40, -1, -1, -1 }, 0, 0)]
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
                if (i == 15)
                    Loads().Should().Equal(8, 8, 0, 0);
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

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task AtTheConnectionLimit_WhicheverRingAccepts_NoMoreAreServedAndTheRestAreClosed(int rings)
    {
        if (!Ring.IsSupported) return;

        const int MaxConnections = 6;
        await using IConnectionListener listener = rings == 1
            ? await CreateFactory(null, MaxConnections, rings).BindAsync(new IPEndPoint(IPAddress.Loopback, 0))
            : await BindAsync(reusePort: true, MaxConnections, rings);
        for (int round = 0; round < 3; round++)
        {
            var clients = Enumerable.Range(0, 60).Select(_ => new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)).ToArray();
            await Task.WhenAll(clients.Select(client => client.ConnectAsync(listener.EndPoint)));
            var served = new List<ConnectionContext>();
            for (int i = 0; i < MaxConnections; i++)
                served.Add((await listener.AcceptAsync().AsTask().WaitAsync(Limit))!);

            Task<int>[] ends = [.. clients.Select(async client =>
            {
                try { return await client.ReceiveAsync(new byte[1]); }
                catch (SocketException) { return 0; }
            })];
            await Conformance.TransportHarness.WaitUntilAsync(() => ends.Count(static end => end.IsCompleted) == 60 - MaxConnections, "all others are closed");
            Task<ConnectionContext?> next = listener.AcceptAsync().AsTask();
            await Task.Delay(50);
            next.IsCompleted.Should().BeFalse("nobody beyond the limit is served");

            // Every place is given back.
            foreach (ConnectionContext server in served)
                await server.DisposeAsync().AsTask().WaitAsync(Limit);
            foreach (Socket client in clients)
                client.Dispose();
            using var last = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await last.ConnectAsync(listener.EndPoint);
            await (await next.WaitAsync(Limit))!.DisposeAsync();
        }
    }

    [Fact]
    public async Task RingThatFailed_IsLeftOut_AndTheOthersStillShareTheConnections()
    {
        if (!Ring.IsSupported) return;

        IoUringConnectionListener? first = null;
        int failing = 0;
        IoUringMultiListener.WorkerCreatedForTests = ring =>
        {
            if (Interlocked.CompareExchange(ref first, ring, null) == null)
                ring.IoLoopIterationHook = () => { if (Volatile.Read(ref failing) != 0) throw new InvalidOperationException("injected"); };
        };
        IoUringMultiListener listener;
        try { listener = await BindAsync(reusePort: true, maxConnections: 256, rings: 4); }
        finally { IoUringMultiListener.WorkerCreatedForTests = null; }
        var clients = new List<Socket>();
        try
        {
            Volatile.Write(ref failing, 1);
            first!.WakeIoLoopForTests();
            await first.IoLoopStopped.WaitAsync(Limit);

            // The first four belong together on the first ring that works, whoever accepts them.
            for (int i = 0; i < 4; i++)
            {
                var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                clients.Add(client);
                await client.ConnectAsync(listener.EndPoint);
                (await listener.AcceptAsync().AsTask().WaitAsync(Limit)).Should().NotBeNull();
            }

            Workers(listener).Select(static ring => ring.ActiveConnectionCountForTests).Should().Equal(0, 4, 0, 0);
        }
        finally
        {
            foreach (Socket client in clients)
                client.Dispose();
            await listener.DisposeAsync().AsTask().WaitAsync(Limit);
        }
    }

    [Fact]
    public async Task UnbindWhileConnectionsWaitForABusyRing_ClosesThem_AndGivesTheirPlacesBack()
    {
        if (!Ring.IsSupported) return;

        using var hold = new ManualResetEventSlim(true);
        using var held = new ManualResetEventSlim(false);
        IoUringConnectionListener? first = null;
        IoUringMultiListener.WorkerCreatedForTests = ring =>
        {
            if (Interlocked.CompareExchange(ref first, ring, null) == null)
            {
                ring.IoLoopIterationHook = () =>
                {
                    if (hold.IsSet) return;
                    held.Set();
                    hold.Wait();
                };
            }
        };
        IoUringMultiListener listener;
        try { listener = await BindAsync(reusePort: true, maxConnections: 256, rings: 2); }
        finally { IoUringMultiListener.WorkerCreatedForTests = null; }
        var clients = new List<Socket>();
        try
        {
            hold.Reset();
            first!.WakeIoLoopForTests();
            held.Wait(Limit).Should().BeTrue();
            // The other ring hands over what it accepts, because the first ring looks idle. (Half of them go to the first directly.)
            while (first.HandedOverForTests < 2)
            {
                clients.Count.Should().BeLessThan(200);
                var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                clients.Add(client);
                await client.ConnectAsync(listener.EndPoint);
                await Task.Delay(5);
            }

            Task unbind = listener.UnbindAsync().AsTask();
            hold.Set();
            await unbind.WaitAsync(Limit);

            first.HandedOverForTests.Should().Be(0);
            foreach (Socket client in clients)
            {
                try { (await client.ReceiveAsync(new byte[1]).WaitAsync(Limit)).Should().Be(0); }
                catch (SocketException) { }
            }
            await Conformance.TransportHarness.WaitUntilAsync(() => first.AdmittedForTests == 0, "every place is given back");
        }
        finally
        {
            hold.Set();
            foreach (Socket client in clients)
                client.Dispose();
            await listener.DisposeAsync().AsTask().WaitAsync(Limit);
        }
    }

    [Fact]
    public async Task RingThatIsStuck_GetsOnlyAFewConnections_AndTheOtherServesTheRest()
    {
        if (!Ring.IsSupported) return;

        const int MaxConnections = 12, Cap = MaxConnections / (2 * 2);
        using var hold = new ManualResetEventSlim(true);
        using var held = new ManualResetEventSlim(false);
        IoUringMultiListener listener = await BindAsync(reusePort: false, MaxConnections, rings: 2);
        IoUringConnectionListener stuck = Workers(listener)[0], other = Workers(listener)[1];
        stuck.IoLoopIterationHook = () =>
        {
            if (hold.IsSet) return;
            held.Set();
            hold.Wait();
        };
        var clients = new List<Socket>();
        try
        {
            hold.Reset();
            stuck.WakeIoLoopForTests();
            held.Wait(Limit).Should().BeTrue();

            // One of them can end up with the accept request of the ring that is stuck.
            int served = MaxConnections - Cap - 1;
            for (int i = 0; i < MaxConnections; i++)
            {
                var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                clients.Add(client);
                await client.ConnectAsync(listener.EndPoint);
            }
            for (int i = 0; i < served; i++)
                (await listener.AcceptAsync().AsTask().WaitAsync(Limit)).Should().NotBeNull();

            stuck.HandedOverForTests.Should().BeInRange(1, Cap);
            other.ActiveConnectionCountForTests.Should().BeGreaterThanOrEqualTo(served);
        }
        finally
        {
            hold.Set();
            foreach (Socket client in clients)
                client.Dispose();
            await listener.DisposeAsync().AsTask().WaitAsync(Limit);
        }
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
                    }
                    catch (Exception ex) when (ex is SocketException or OperationCanceledException) { continue; }
                    // Not without a limit: Linux can forget a connection whose handshake ends while its listener closes, so that the
                    // client never hears about it. (The same happens to a C program with accept(2).)
                    try { await client.ReceiveAsync(new byte[1], stop.Token); }
                    catch (Exception ex) when (ex is SocketException or OperationCanceledException) { }
                }
            }))];
            await Task.Delay(30);

            await listener.UnbindAsync();
            await accept.WaitAsync(Limit);
            await listener.DisposeAsync().AsTask().WaitAsync(Limit);
            string local = $":{((IPEndPoint)listener.EndPoint).Port:X4}";
            File.ReadLines("/proc/net/tcp").Select(static line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Where(row => row[1].EndsWith(local, StringComparison.Ordinal) && row[3] is "01" or "08")
                .Should().BeEmpty("the server has closed every connection it accepted");
            stop.Cancel();
            await Task.WhenAll(connecting).WaitAsync(Limit);

            Workers(listener).Should().OnlyContain(ring => ring.HandedOverForTests == 0 && ring.ActiveConnectionCountForTests == 0 && ring.AdmittedForTests == 0);
        }
    }

    private static async Task<IoUringMultiListener> BindAsync(bool? reusePort, int maxConnections = 64, int rings = 2) =>
        (IoUringMultiListener)await CreateFactory(reusePort, maxConnections, rings).BindAsync(new IPEndPoint(IPAddress.Loopback, 0));

    private static IoUringTransportFactory CreateFactory(bool? reusePort, int maxConnections, int rings)
    {
        var options = new IoUringTransportOptions
        {
            RequireIoUring = true,
            ThreadCount = rings,
            MaxConnections = maxConnections,
        };
        if (reusePort is { } value)
            options.EnableReusePort = value;
        return new IoUringTransportFactory(
            Options.Create(TestTransport.Apply(options)),
            Options.Create(new SocketTransportOptions()),
            NullLoggerFactory.Instance);
    }

    internal static bool IsRefused(IPEndPoint endPoint)
    {
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            client.Connect(endPoint);
            return false;
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionRefused or SocketError.ConnectionReset)
        {
            return ex.SocketErrorCode == SocketError.ConnectionRefused;
        }
    }

    private static IoUringConnectionListener[] Workers(IoUringMultiListener listener) =>
        listener.WorkersForTests.Cast<IoUringConnectionListener>().ToArray();
}
