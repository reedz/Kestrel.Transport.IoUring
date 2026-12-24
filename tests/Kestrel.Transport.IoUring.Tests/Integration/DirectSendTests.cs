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
        // The ring may be faster than the ThreadPool every time, so it waits for some of them; for the rest it is a race.
        int offers = 0, ringThread = 0, sentByRingThread = 0, sentByOthers = 0;
        DirectSend.QueueForTests = item =>
        {
            Volatile.Write(ref ringThread, Environment.CurrentManagedThreadId);
            if (++offers % 2 == 0)
            {
                var other = new Thread(item.Execute);
                other.Start();
                other.Join();
            }
            else
            {
                ThreadPool.UnsafeQueueUserWorkItem(item, preferLocal: false);
            }
        };
        DirectSend.SendingForTests = () =>
        {
            if (Environment.CurrentManagedThreadId == Volatile.Read(ref ringThread))
                Interlocked.Increment(ref sentByRingThread);
            else
                Interlocked.Increment(ref sentByOthers);
        };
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
            {
                listener.DirectSendsForTests.SentElsewhereForTests.Should().BeGreaterThan(0);
                Volatile.Read(ref sentByOthers).Should().BeGreaterThan(0);
            }
            Volatile.Read(ref sentByRingThread).Should().Be(0);
            foreach (var server in servers)
                await server.DisposeAsync().AsTask().WaitAsync(Short);
        }
        finally
        {
            DirectSend.QueueForTests = null;
            DirectSend.SendingForTests = null;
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
            long tries = listener.DirectSendsForTests.OfferedForTests;
            tries.Should().BePositive();
            await Task.Delay(200);
            listener.DirectSendsForTests.OfferedForTests.Should().Be(tries, "nobody tries again before there is room");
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
        int offers = 0;
        DirectSend.QueueForTests = item =>
        {
            offers++;
            if (queue == Queue.FailsAfterSomebodyRan)
                item.Execute();
            queued.Enqueue(item);
            if (queue != Queue.NobodyRuns)
                throw new OutOfMemoryException("injected");
        };
        var pool = new Conformance.PoisoningMemoryPool();
        // With a limit, a ring that has nothing else to do takes back every time.
        var (listener, ring) = CreateListener(pool, limit: 1);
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
                    int read = await client.ReceiveAsync(received.AsMemory(count), SocketFlags.None).AsTask().WaitAsync(Short);
                    read.Should().BePositive();
                    count += read;
                }
                received.AsSpan().SequenceEqual(response).Should().BeTrue($"round {round}");
            }

            offers.Should().BePositive();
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
            send.TryOffer(null, 0, isMessage: false).Should().BeTrue();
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
    public unsafe void IdleRing_StopsTakingBackAtItsLimit_AndBeginsWithTheNewest()
    {
        if (!Ring.IsSupported) return;

        using var ring = new Ring(8);
        var scheduler = new IoUringPipeScheduler(static () => { });
        var sends = new DirectSends(ring, scheduler, limit: 500_000);
        DirectSend[] offered = [.. Enumerable.Range(0, 5).Select(_ =>
            new DirectSend(Unit.ReceiveBackpressureTests.CreateConnection(ring, scheduler: scheduler), socketFd: -1, sends))];
        DirectSend.QueueForTests = static _ => { };
        try
        {
            foreach (DirectSend send in offered)
                send.TryOffer(null, 250_000, isMessage: false).Should().BeTrue();
        }
        finally
        {
            DirectSend.QueueForTests = null;
        }

        sends.TakeBack(idle: true).Should().BeTrue();
        offered.Select(static send => send.IsOpen).Should().Equal(true, true, true, false, false);
        sends.TakeBack(idle: true).Should().BeTrue();
        offered.Select(static send => send.IsOpen).Should().Equal(true, false, false, false, false);
        sends.TakeBack(idle: true).Should().BeTrue();
        sends.TakeBack(idle: true).Should().BeFalse("nothing is left");
        ring.DirectSends.Should().Be(0);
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
                send.TryOffer(null, 0, isMessage: false).Should().BeTrue();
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
    public unsafe void OldWorkItem_MayTakeTheNewerOffer_ButEachIsSentOnce()
    {
        if (!Ring.IsSupported) return;

        using var listening = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listening.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listening.Listen();
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(listening.LocalEndPoint!);
        using Socket server = listening.Accept();
        using var ring = new Ring(8);
        var scheduler = new IoUringPipeScheduler(static () => { });
        var sends = new DirectSends(ring, scheduler, limit: 1);
        var send = new DirectSend(Unit.ReceiveBackpressureTests.CreateConnection(ring, scheduler: scheduler), (int)server.Handle, sends);
        var items = new List<IThreadPoolWorkItem>();
        DirectSend.QueueForTests = items.Add;
        try
        {
            fixed (byte* first = "first"u8, second = "second"u8)
            {
                send.TryOffer(first, 5, isMessage: false).Should().BeTrue();
                sends.TakeBack(idle: true).Should().BeTrue();
                send.TryOffer(second, 6, isMessage: false).Should().BeTrue();
                items.Should().HaveCount(2);

                items[0].Execute(); // was queued for the first
                items[1].Execute();
                scheduler.DrainWorkItems();
            }
        }
        finally
        {
            DirectSend.QueueForTests = null;
        }

        server.Shutdown(SocketShutdown.Send);
        var received = new byte[100];
        int count = 0, read;
        while ((read = client.Receive(received, count, received.Length - count, SocketFlags.None)) > 0)
            count += read;
        System.Text.Encoding.ASCII.GetString(received, 0, count).Should().Be("second");
        sends.SentElsewhereForTests.Should().Be(1);
        ring.DirectSends.Should().Be(0);
        sends.ShouldOffer(100_000).Should().BeTrue("nothing is queued or open any more");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AbortWhileTheSendIsOffered_LetsNothingBeSentAfterIt(bool queueFails)
    {
        if (!Ring.IsSupported || TestTransport.RingLane == "sqpoll") return;

        IThreadPoolWorkItem? offered = null;
        IoUringConnection? server = null;
        DirectSend.QueueForTests = item =>
        {
            offered = item;
            server!.RecordShutdown(new ConnectionAbortedException("test")); // by another thread; the ring does not know yet
            if (queueFails)
                throw new OutOfMemoryException("injected");
            item.Execute();
        };
        var (listener, _) = CreateListener();
        using Socket client = await ConnectAsync((IPEndPoint)listener.EndPoint);
        try
        {
            server = (IoUringConnection)(await listener.AcceptAsync().AsTask().WaitAsync(Short))!;
            await server.Transport.Output.WriteAsync(new byte[50_000]).AsTask().WaitAsync(Short);

            Func<Task<int>> receive = () => client.ReceiveAsync(new byte[1]).WaitAsync(Short);
            (await receive.Should().ThrowAsync<SocketException>("not a byte is sent")).Which.SocketErrorCode.Should().Be(SocketError.ConnectionReset);
            offered.Should().NotBeNull();
        }
        finally
        {
            DirectSend.QueueForTests = null;
            await listener.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task StuckRingThatIsDisposed_LetsNobodyBeginItsSends()
    {
        if (!Ring.IsSupported || TestTransport.RingLane == "sqpoll") return;

        using var release = new ManualResetEventSlim(false);
        using var stuck = new ManualResetEventSlim(false);
        IThreadPoolWorkItem? offered = null;
        DirectSend.QueueForTests = item =>
        {
            offered = item;
            stuck.Set();
            release.Wait();
        };
        var (listener, _) = CreateListener();
        listener.TeardownDrainTimeout = listener.ShutdownStepTimeout = TimeSpan.FromMilliseconds(200);
        using Socket client = await ConnectAsync((IPEndPoint)listener.EndPoint);
        try
        {
            ConnectionContext server = (await listener.AcceptAsync().AsTask().WaitAsync(Short))!;
            await server.Transport.Output.WriteAsync(new byte[50_000]).AsTask().WaitAsync(Short);
            stuck.Wait(Short).Should().BeTrue();
            await listener.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
            IoUringQuarantine.Contains(listener).Should().BeTrue();

            offered!.Execute();

            await Task.Delay(50);
            client.Available.Should().Be(0);
        }
        finally
        {
            DirectSend.QueueForTests = null;
            release.Set();
        }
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

    private static (IoUringConnectionListener Listener, Ring Ring) CreateListener(System.Buffers.MemoryPool<byte>? pool = null, int limit = 0)
    {
        var options = TestTransport.Apply(new IoUringTransportOptions { ThreadCount = 1, MaxWriteBufferSize = null });
        options.DirectSendLimit = limit;
        if (pool != null)
            options.MemoryPoolFactory = () => pool;
        var ring = new Ring((uint)options.EffectiveRingSize, options.SetupFlags);
        var listener = new IoUringConnectionListener(new IPEndPoint(IPAddress.Loopback, 0), ring, options, NullLogger.Instance);
        listener.Bind(options.ListenBacklog);
        return (listener, ring);
    }
}
