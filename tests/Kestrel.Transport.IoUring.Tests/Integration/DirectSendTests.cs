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
        options.DirectSendLimit = Math.Min(options.DirectSendLimit, DirectSends.DefaultLimit); // also on one processor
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
                listener.DirectSendsForTests.Should().BeGreaterThan(0);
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
        var (listener, _) = CreateListener();
        using Socket client = await ConnectAsync((IPEndPoint)listener.EndPoint);
        try
        {
            ConnectionContext server = (await listener.AcceptAsync().AsTask().WaitAsync(Short))!;
            var response = new byte[Length];
            new Random(1).NextBytes(response);
            await server.Transport.Output.WriteAsync(response).AsTask().WaitAsync(Short);
            await Task.Delay(200);
            long tries = listener.DirectSendsForTests;
            tries.Should().BePositive();
            await Task.Delay(200);
            listener.DirectSendsForTests.Should().Be(tries, "nobody tries again before there is room");
            ((IoUringConnection)server).HasSendInFlight.Should().BeTrue();
            ((IoUringConnection)server).SendNeedsDescriptor.Should().BeFalse("the ring waits for room");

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

    public enum Queue { FailsAndNobodyRuns, FailsButSomebodyRunsLater, FailsAfterSomebodyRan, NobodyRuns }

    [Theory]
    [InlineData(Queue.FailsAndNobodyRuns)]
    [InlineData(Queue.FailsButSomebodyRunsLater)] // the ThreadPool queues first and then fails to start a thread
    [InlineData(Queue.FailsAfterSomebodyRan)]
    [InlineData(Queue.NobodyRuns)] // every thread is blocked
    public async Task WhateverTheThreadPoolDoes_EveryByteIsSentOnce(Queue queue)
    {
        if (!Ring.IsSupported || TestTransport.RingLane == "sqpoll") return;

        const int Rounds = 30, Length = 50_000;
        var queued = new System.Collections.Concurrent.ConcurrentQueue<IThreadPoolWorkItem>();
        DirectSend.QueueForTests = item =>
        {
            if (queue == Queue.FailsAfterSomebodyRan)
                item.Execute();
            queued.Enqueue(item);
            if (queue != Queue.NobodyRuns)
                throw new OutOfMemoryException("injected");
        };
        var pool = new Conformance.PoisoningMemoryPool();
        var (listener, ring) = CreateListener(pool);
        using Socket client = await ConnectAsync((IPEndPoint)listener.EndPoint);
        try
        {
            ConnectionContext server = (await listener.AcceptAsync().AsTask().WaitAsync(Short))!;
            for (int round = 0; round < Rounds; round++)
            {
                var response = new byte[Length];
                new Random(round).NextBytes(response);
                await server.Transport.Output.WriteAsync(response).AsTask().WaitAsync(Short);
                var received = new byte[Length];
                for (int count = 0; count < Length;)
                {
                    if (queue == Queue.FailsButSomebodyRunsLater && queued.TryDequeue(out var late))
                        late.Execute();
                    if (queue == Queue.NobodyRuns)
                        listener.WakeIoLoopForTests(); // it takes them back every other time
                    using var patience = new CancellationTokenSource(queue == Queue.NobodyRuns ? 50 : 10_000);
                    try
                    {
                        int read = await client.ReceiveAsync(received.AsMemory(count), SocketFlags.None, patience.Token);
                        read.Should().BePositive();
                        count += read;
                    }
                    catch (OperationCanceledException) when (queue == Queue.NobodyRuns) { }
                }
                received.AsSpan().SequenceEqual(response).Should().BeTrue($"round {round}");
            }

            queued.Should().NotBeEmpty();
            if (queue == Queue.NobodyRuns)
                queued.Count.Should().BeLessThanOrEqualTo(DirectSends.Capacity, "they would pile up while the ThreadPool is blocked");
            await server.DisposeAsync().AsTask().WaitAsync(Short);
            await listener.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
            listener.Teardown.Should().Be(IoUringConnectionListener.TeardownOutcome.Quiesced);
            ring.DirectSends.Should().Be(0);
            // Whatever is still queued finds nothing to do, although descriptor and memory are gone.
            foreach (IThreadPoolWorkItem item in queued)
                item.Execute();
            pool.Verify().Should().BeEmpty();
        }
        finally
        {
            DirectSend.QueueForTests = null;
            await listener.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public unsafe void RingThatIsAlwaysBusy_TakesBackWhatNobodyBegins_AndASealedOneOffersNothing()
    {
        if (!Ring.IsSupported) return;

        using var ring = new Ring(8);
        var scheduler = new IoUringPipeScheduler(static () => { });
        var sends = new DirectSends(ring, scheduler, limit: 100_000);
        var send = new DirectSend(Unit.ReceiveBackpressureTests.CreateConnection(ring, scheduler: scheduler), socketFd: -1, sends);
        DirectSend.QueueForTests = static _ => { };
        try
        {
            sends.ShouldOffer(100_000).Should().BeFalse();
            sends.ShouldOffer(100_001).Should().BeTrue();
            send.TryOffer(null, 0).Should().BeTrue();
        }
        finally
        {
            DirectSend.QueueForTests = null;
        }

        int passes = 1;
        while (!sends.TakeBack(idle: false))
            (++passes).Should().BeLessThan(1000);

        passes.Should().BeGreaterThan(10, "another thread needs a moment");
        send.IsOpen.Should().BeFalse();
        ring.SealSubmissions();
        sends.ShouldOffer(1_000_000).Should().BeFalse();
    }

    [Fact]
    public unsafe void SendsThatFinishedTogether_DoNotKeepEachOtherInMemory()
    {
        if (!Ring.IsSupported) return;

        using var ring = new Ring(8);
        var scheduler = new IoUringPipeScheduler(static () => { });
        var sends = new DirectSends(ring, scheduler, limit: 0);
        DirectSend[] finished = [.. Enumerable.Range(0, 3).Select(_ =>
            new DirectSend(Unit.ReceiveBackpressureTests.CreateConnection(ring, scheduler: scheduler), socketFd: -1, sends))];
        DirectSend.QueueForTests = static item => item.Execute();
        try
        {
            foreach (DirectSend send in finished)
                send.TryOffer(null, 0).Should().BeTrue();
        }
        finally
        {
            DirectSend.QueueForTests = null;
        }
        finished[2].NextFinished.Should().Be(finished[1]);

        scheduler.DrainWorkItems();

        ring.DirectSends.Should().Be(0);
        finished.Should().OnlyContain(static send => send.NextFinished == null && !send.IsOpen);
    }

    [Fact]
    public async Task Abort_DoesNotWaitForAThreadThatHasNotBegun()
    {
        if (!Ring.IsSupported || TestTransport.RingLane == "sqpoll") return;

        int offered = 0;
        DirectSend.QueueForTests = _ => Interlocked.Increment(ref offered); // and nobody runs it
        var (listener, _) = CreateListener();
        using Socket client = await ConnectAsync((IPEndPoint)listener.EndPoint);
        try
        {
            ConnectionContext server = (await listener.AcceptAsync().AsTask().WaitAsync(Short))!;
            await server.Transport.Output.WriteAsync(new byte[50_000]).AsTask().WaitAsync(Short);
            await Conformance.TransportHarness.WaitUntilAsync(() => Volatile.Read(ref offered) > 0, "the send is offered");

            server.Abort(new ConnectionAbortedException("test"));

            await server.DisposeAsync().AsTask().WaitAsync(Short);
            listener.ActiveConnectionCountForTests.Should().Be(0);
        }
        finally
        {
            DirectSend.QueueForTests = null;
            await listener.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }
        listener.Teardown.Should().Be(IoUringConnectionListener.TeardownOutcome.Quiesced);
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
        DirectSend.SendingForTests = () =>
        {
            held.Set();
            hold.Wait();
        };
        DirectSend.QueueForTests = item =>
        {
            new Thread(item.Execute) { IsBackground = true }.Start();
            held.Wait(Short); // or the ring could take it back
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
                pool.Outstanding.Should().BePositive();
                server.SendNeedsDescriptor.Should().BeTrue();
                hold.Set();
            }
            await disposal.WaitAsync(TimeSpan.FromSeconds(30));

            listener.Teardown.Should().Be(inTime
                ? IoUringConnectionListener.TeardownOutcome.Quiesced
                : IoUringConnectionListener.TeardownOutcome.Quarantined);
            server.SendNeedsDescriptor.Should().Be(!inTime);
            await server.DisposeAsync().AsTask().WaitAsync(Short);
            if (inTime)
                pool.Outstanding.Should().Be(0);
            else
                pool.Outstanding.Should().BePositive("the other thread still reads from it");
            hold.Set();
            pool.Verify().Should().BeEmpty();
        }
        finally
        {
            hold.Set();
            DirectSend.SendingForTests = null;
            DirectSend.QueueForTests = null;
            await listener.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private static (IoUringConnectionListener Listener, Ring Ring) CreateListener(System.Buffers.MemoryPool<byte>? pool = null)
    {
        var options = TestTransport.Apply(new IoUringTransportOptions { ThreadCount = 1, MaxWriteBufferSize = null });
        options.DirectSendLimit = 0;
        if (pool != null)
            options.MemoryPoolFactory = () => pool;
        var ring = new Ring((uint)options.EffectiveRingSize, options.SetupFlags);
        var listener = new IoUringConnectionListener(new IPEndPoint(IPAddress.Loopback, 0), ring, options, NullLogger.Instance);
        listener.Bind(options.ListenBacklog);
        return (listener, ring);
    }
}
