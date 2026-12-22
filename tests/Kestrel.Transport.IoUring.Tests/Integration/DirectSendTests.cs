using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Kestrel.Transport.IoUring.Transport;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Kestrel.Transport.IoUring.Tests.Integration.TestHost;

namespace Kestrel.Transport.IoUring.Tests.Integration;

/// <summary>What a ring has no time to send itself is sent by ThreadPool threads. The lane <c>directsend</c> runs all tests like that.</summary>
[Collection(ProcessWideResourcesCollection.Name)] // the test seam is process-wide
public class DirectSendTests
{
    [Fact]
    public async Task ManyLargeResponsesAtOnce_AreSharedWithTheThreadPool_AndArriveUnchanged()
    {
        if (!Ring.IsSupported) return;

        const int Connections = 24, Responses = 20, Length = 100_000;
        var options = TestTransport.Apply(new IoUringTransportOptions { ThreadCount = 1, MaxWriteBufferSize = null });
        options.SendLimit = Math.Min(options.SendLimit, Ring.DefaultSendLimit); // also on one processor
        using var hold = new ManualResetEventSlim(true);
        var ring = new Ring((uint)options.EffectiveRingSize, options.SetupFlags);
        var listener = new IoUringConnectionListener(
            new IPEndPoint(IPAddress.Loopback, 0), ring, options, NullLogger.Instance)
        {
            IoLoopIterationHook = hold.Wait,
        };
        listener.Bind(options.ListenBacklog);
        var clients = new List<Socket>();
        try
        {
            var servers = new List<ConnectionContext>();
            for (int i = 0; i < Connections; i++)
            {
                clients.Add(await ConnectAsync((IPEndPoint)listener.EndPoint));
                servers.Add((await listener.AcceptAsync().AsTask().WaitAsync(Short))!);
            }

            for (int round = 0; round < Responses; round++)
            {
                // Everybody answers before the loop looks again, so that it has 2.4 MB to send at once.
                hold.Reset();
                for (int i = 0; i < Connections; i++)
                {
                    var response = new byte[Length];
                    new Random(round * Connections + i).NextBytes(response);
                    await servers[i].Transport.Output.WriteAsync(response).AsTask().WaitAsync(Short);
                }
                hold.Set();

                await Task.WhenAll(clients.Select(async (client, i) =>
                {
                    var expected = new byte[Length];
                    new Random(round * Connections + i).NextBytes(expected);
                    var received = new byte[Length];
                    for (int count = 0; count < Length;)
                    {
                        int read = await client.ReceiveAsync(received.AsMemory(count), SocketFlags.None).AsTask().WaitAsync(Short);
                        read.Should().BePositive();
                        count += read;
                    }
                    received.AsSpan().SequenceEqual(expected).Should().BeTrue();
                }));
            }

            if (!ring.UsesSqPollThread)
                ring.DirectSendsForTests.Should().BeGreaterThan(0);
            foreach (var server in servers)
                await server.DisposeAsync().AsTask().WaitAsync(Short);
        }
        finally
        {
            hold.Set();
            foreach (Socket client in clients)
                client.Dispose();
            await listener.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task ClientThatDoesNotRead_IsWaitedForByTheRing_NotByTrying()
    {
        if (!Ring.IsSupported || TestTransport.RingLane == "sqpoll") return;

        const int Length = 20_000_000;
        var (listener, ring) = CreateListener();
        using Socket client = await ConnectAsync((IPEndPoint)listener.EndPoint);
        try
        {
            ConnectionContext server = (await listener.AcceptAsync().AsTask().WaitAsync(Short))!;
            var response = new byte[Length];
            new Random(1).NextBytes(response);
            await server.Transport.Output.WriteAsync(response).AsTask().WaitAsync(Short);
            await Task.Delay(200);
            long tries = ring.DirectSendsForTests;
            tries.Should().BePositive();
            await Task.Delay(200);
            ring.DirectSendsForTests.Should().Be(tries, "nobody tries again before there is room");

            var received = new byte[Length];
            for (int count = 0; count < Length;)
            {
                int read = await client.ReceiveAsync(received.AsMemory(count), SocketFlags.None).AsTask().WaitAsync(Short);
                read.Should().BePositive();
                count += read;
            }
            received.AsSpan().SequenceEqual(response).Should().BeTrue();
            await server.DisposeAsync().AsTask().WaitAsync(Short);
        }
        finally
        {
            await listener.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Disposal_WaitsForTheOtherThread_WhichStillUsesTheDescriptorAndTheMemory(bool inTime)
    {
        if (!Ring.IsSupported || TestTransport.RingLane == "sqpoll") return;

        using var hold = new ManualResetEventSlim(false);
        using var held = new ManualResetEventSlim(false);
        var pool = new Conformance.PoisoningMemoryPool();
        var (listener, _) = CreateListener(pool);
        listener.TeardownDrainTimeout = listener.ShutdownStepTimeout = TimeSpan.FromMilliseconds(inTime ? 10_000 : 200);
        IoUringConnection.DirectSendStartingForTests = () =>
        {
            held.Set();
            hold.Wait();
        };
        using Socket client = await ConnectAsync((IPEndPoint)listener.EndPoint);
        try
        {
            var server = (IoUringConnection)(await listener.AcceptAsync().AsTask().WaitAsync(Short))!;
            await server.Transport.Output.WriteAsync(new byte[100_000]).AsTask().WaitAsync(Short);
            held.Wait(Short).Should().BeTrue();

            server.Abort(new ConnectionAbortedException("test"));
            Task disposal = listener.DisposeAsync().AsTask();
            await Task.Delay(100);
            if (inTime)
            {
                disposal.IsCompleted.Should().BeFalse();
                server.SendNeedsDescriptor.Should().BeTrue();
                hold.Set();
            }
            await disposal.WaitAsync(TimeSpan.FromSeconds(30));

            listener.Teardown.Should().Be(inTime
                ? IoUringConnectionListener.TeardownOutcome.Quiesced
                : IoUringConnectionListener.TeardownOutcome.Quarantined);
            server.SendNeedsDescriptor.Should().Be(!inTime);
            hold.Set();
            pool.Verify().Should().BeEmpty();
        }
        finally
        {
            hold.Set();
            IoUringConnection.DirectSendStartingForTests = null;
            await listener.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private static (IoUringConnectionListener Listener, Ring Ring) CreateListener(System.Buffers.MemoryPool<byte>? pool = null)
    {
        var options = TestTransport.Apply(new IoUringTransportOptions { ThreadCount = 1, MaxWriteBufferSize = null });
        options.SendLimit = 0;
        if (pool != null)
            options.MemoryPoolFactory = () => pool;
        var ring = new Ring((uint)options.EffectiveRingSize, options.SetupFlags);
        var listener = new IoUringConnectionListener(new IPEndPoint(IPAddress.Loopback, 0), ring, options, NullLogger.Instance);
        listener.Bind(options.ListenBacklog);
        return (listener, ring);
    }
}
