using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Xunit;
using Xunit.Abstractions;
using static Kestrel.Transport.IoUring.Tests.Integration.TestHost;

namespace Kestrel.Transport.IoUring.Tests.Integration;

/// <summary>
/// With multishot receive and a provided buffer ring, a burst of readable connections can consume buffers
/// faster than the IO loop recycles them. Exhaustion must delay a connection, never strand it.
/// </summary>
public class BufferExhaustionTests(ITestOutputHelper output)
{
    [Fact]
    public async Task MoreBusyConnectionsThanBuffers_AddsBuffers()
    {
        if (!Ring.IsSupported || !TestTransport.HasSharedReceiveBuffers) return;

        const int Connections = 700;
        using var hold = new ManualResetEventSlim(true);
        using var held = new ManualResetEventSlim(false);
        // With DEFER_TASKRUN the kernel completes receives in small portions, and buffers come back in between.
        var options = new Transport.IoUringTransportOptions { ThreadCount = 1, EnableSingleIssuer = false, EnableDeferTaskRun = false };
        var ring = new Ring((uint)options.EffectiveRingSize, options.SetupFlags);
        var listener = new Transport.IoUringConnectionListener(
            new IPEndPoint(IPAddress.Loopback, 0),
            ring,
            options,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
        {
            IoLoopIterationHook = () =>
            {
                if (hold.IsSet) return;
                held.Set();
                hold.Wait();
            },
        };
        listener.Bind(options.ListenBacklog);
        var clients = new List<Socket>();
        var servers = new List<Microsoft.AspNetCore.Connections.ConnectionContext>();
        try
        {
            for (int i = 0; i < Connections; i++)
            {
                clients.Add(await ConnectAsync((IPEndPoint)listener.EndPoint));
                servers.Add((await listener.AcceptAsync().AsTask().WaitAsync(Short))!);
            }
            await Conformance.TransportHarness.ReceivesAreArmedAsync(clients[^1], servers[^1]);
            listener.ReceiveBuffersForTests.Should().Be(64);

            // Everybody has data before the loop looks again.
            hold.Reset();
            listener.WakeIoLoopForTests();
            held.Wait(Short).Should().BeTrue();
            await Task.WhenAll(clients.Select(client => client.SendAsync(new byte[100], SocketFlags.None)));
            await Conformance.TransportHarness.WaitUntilAsync(() => ring.AvailableCompletions > 64, "more receives have finished than there are buffers");
            hold.Set();

            foreach (var server in servers)
                (await server.Transport.Input.ReadAsync().AsTask().WaitAsync(Short)).Buffer.Length.Should().Be(100);
            listener.ReceiveBuffersForTests.Should().BeInRange(128, 1024);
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
    public async Task PausedConnections_DoNotAddToTheWaitingData_OnceMuchOfTheLimitIsUsed()
    {
        if (!Ring.IsSupported || !TestTransport.HasSharedReceiveBuffers) return;

        const int Limit = 1024 * 1024, Others = Limit / 2 + 1, Length = 2 * 1024 * 1024;
        var budget = new Transport.ReceiveBudget(Limit);
        budget.TryReserve(Others).Should().BeTrue();
        var options = new Transport.IoUringTransportOptions { ThreadCount = 1, ReceiveBudget = budget, MaxReadBufferSize = 1 };
        var listener = new Transport.IoUringConnectionListener(
            new IPEndPoint(IPAddress.Loopback, 0),
            new Ring((uint)options.EffectiveRingSize, options.SetupFlags),
            options,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        listener.Bind(options.ListenBacklog);
        using Socket client = await ConnectAsync((IPEndPoint)listener.EndPoint);
        try
        {
            var server = (await listener.AcceptAsync().AsTask().WaitAsync(Short))!;
            Task<int> sending = client.SendAsync(new byte[Length], SocketFlags.None);

            for (long received = 0; received < Length;)
            {
                var data = (await server.Transport.Input.ReadAsync().AsTask().WaitAsync(Short)).Buffer;
                budget.Used.Should().Be(Others, "each receive waits until the application has taken the last one");
                received += data.Length;
                server.Transport.Input.AdvanceTo(data.End);
            }
            await sending.WaitAsync(Short);
        }
        finally
        {
            await listener.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task Connection_ReceivesOneBufferAtATimeOrMany_AsTheLimitAllows_WithoutLosingAByte()
    {
        if (!Ring.IsSupported || !TestTransport.HasSharedReceiveBuffers) return;

        const int Limit = 64 * 1024 * 1024, Others = Limit / 2 + 1, Length = 16 * 1024 * 1024;
        var budget = new Transport.ReceiveBudget(Limit);
        var options = new Transport.IoUringTransportOptions { ThreadCount = 1, ReceiveBudget = budget, MaxReadBufferSize = 64 * 1024 };
        var listener = new Transport.IoUringConnectionListener(
            new IPEndPoint(IPAddress.Loopback, 0),
            new Ring((uint)options.EffectiveRingSize, options.SetupFlags),
            options,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        listener.Bind(options.ListenBacklog);
        listener.UsesBufferRing.Should().BeTrue();
        Socket client = await ConnectAsync((IPEndPoint)listener.EndPoint);
        try
        {
            var server = (await listener.AcceptAsync().AsTask().WaitAsync(Short))!;
            var content = new byte[Length];
            new Random(1).NextBytes(content);
            Task sending = Task.Run(async () =>
            {
                for (int sent = 0; sent < Length;)
                    sent += await client.SendAsync(content.AsMemory(sent), SocketFlags.None);
                client.Shutdown(SocketShutdown.Send);
            });

            bool scarce = false;
            int received = 0, reads = 0;
            while (true)
            {
                var result = await server.Transport.Input.ReadAsync().AsTask().WaitAsync(Short);
                foreach (ReadOnlyMemory<byte> segment in result.Buffer)
                {
                    segment.Span.SequenceEqual(content.AsSpan(received, segment.Length)).Should().BeTrue();
                    received += segment.Length;
                }
                server.Transport.Input.AdvanceTo(result.Buffer.End);
                if (result.IsCompleted)
                    break;
                if (++reads % 7 == 0)
                {
                    if (scarce) budget.Release(Others);
                    else budget.TryReserve(Others).Should().BeTrue();
                    scarce = !scarce;
                }
            }

            received.Should().Be(Length);
            reads.Should().BeGreaterThan(50);
            await sending.WaitAsync(Short);
            await server.DisposeAsync().AsTask().WaitAsync(Short);
            budget.Used.Should().Be(scarce ? Others : 0);
        }
        finally
        {
            client.Dispose();
            await listener.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task ManyLargeResponsesAtOnce_AreSharedWithWorkers_AndArriveUnchanged()
    {
        if (!Ring.IsSupported) return;

        const int Connections = 24, Responses = 20, Length = 100_000;
        var options = TestTransport.Apply(new Transport.IoUringTransportOptions { ThreadCount = 1, MaxWriteBufferSize = null });
        using var hold = new ManualResetEventSlim(true);
        var ring = new Ring((uint)options.EffectiveRingSize, options.SetupFlags);
        var listener = new Transport.IoUringConnectionListener(
            new IPEndPoint(IPAddress.Loopback, 0), ring, options, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
        {
            IoLoopIterationHook = hold.Wait,
        };
        listener.Bind(options.ListenBacklog);
        var clients = new List<Socket>();
        try
        {
            var servers = new List<Microsoft.AspNetCore.Connections.ConnectionContext>();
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

            if (ring.HasWorkers)
                ring.WorkerSendsForTests.Should().BeGreaterThan(0);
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
    public async Task PassThatFailsAtItsLastCompletion_StillRepeatsTheReceivesThatFoundNoBuffer()
    {
        if (!Ring.IsSupported || !TestTransport.HasSharedReceiveBuffers) return;

        const int PassBatch = 32; // after so many completions the loop runs queued work, which can fail
        using var hold = new ManualResetEventSlim(true);
        using var held = new ManualResetEventSlim(false);
        var pool = new CallbackPool();
        // Without DEFER_TASKRUN, so that receives finish while the loop is held.
        var options = new Transport.IoUringTransportOptions
        {
            ThreadCount = 1, BufferRingSize = 4, EnableSingleIssuer = false, EnableDeferTaskRun = false, MemoryPoolFactory = () => pool,
        };
        var ring = new Ring((uint)options.EffectiveRingSize, options.SetupFlags);
        var listener = new Transport.IoUringConnectionListener(
            new IPEndPoint(IPAddress.Loopback, 0), ring, options, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
        {
            IoLoopIterationHook = () =>
            {
                if (hold.IsSet) return;
                held.Set();
                hold.Wait();
            },
        };
        listener.Bind(options.ListenBacklog);
        var clients = new List<Socket>();
        var reads = new List<Task<System.IO.Pipelines.ReadResult>>();
        try
        {
            for (int i = 0; i < PassBatch; i++)
            {
                clients.Add(await ConnectAsync((IPEndPoint)listener.EndPoint));
                var server = (await listener.AcceptAsync().AsTask().WaitAsync(Short))!;
                if (i == PassBatch - 1)
                    await Conformance.TransportHarness.ReceivesAreArmedAsync(clients[i], server);
                reads.Add(server.Transport.Input.ReadAsync().AsTask());
            }
            hold.Reset();
            listener.WakeIoLoopForTests();
            held.Wait(Short).Should().BeTrue();

            int sent = 0;
            while (ring.AvailableCompletions < PassBatch)
            {
                uint before = ring.AvailableCompletions;
                await clients[sent++].SendAsync(new byte[10], SocketFlags.None);
                await Conformance.TransportHarness.WaitUntilAsync(() => ring.AvailableCompletions > before, "the receive has finished");
            }
            int failures = 0;
            pool.OnRent = () => listener.LoopSchedulerForTests!.Schedule(
                _ =>
                {
                    failures++;
                    throw new InvalidOperationException("injected");
                },
                null);
            hold.Set();

            // Nothing else happens on this ring that would wake the loop.
            foreach (var read in reads.Take(sent))
                (await read.WaitAsync(Short)).Buffer.Length.Should().Be(10);
            failures.Should().Be(1);
        }
        finally
        {
            hold.Set();
            foreach (Socket client in clients)
                client.Dispose();
            await listener.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private sealed class CallbackPool : System.Buffers.MemoryPool<byte>
    {
        /// <summary>Called once, by the next rent.</summary>
        public Action? OnRent;

        public override int MaxBufferSize => 4096;

        public override System.Buffers.IMemoryOwner<byte> Rent(int minBufferSize = -1)
        {
            Interlocked.Exchange(ref OnRent, null)?.Invoke();
            return System.Buffers.MemoryPool<byte>.Shared.Rent(4096);
        }

        protected override void Dispose(bool disposing) { }
    }

    [Theory]
    [InlineData(300, 8)]
    public async Task ManyConcurrentConnections_TinyBufferRing_AllRequestsComplete(int connections, int bufferRingSize)
    {
        await using var app = BuildApp(
            o =>
            {
                o.BufferRingSize = bufferRingSize;
                o.RingSize = 64;
                o.MaxConnections = connections + 16;
            },
            a => a.MapGet("/", () => "Hello"));
        await app.StartAsync();
        IPEndPoint endpoint = EndpointOf(app);

        var sockets = new List<Socket>(connections);
        for (int i = 0; i < connections; i++)
            sockets.Add(await ConnectAsync(endpoint));
        byte[] request = Encoding.ASCII.GetBytes(
            "GET / HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");

        var watch = System.Diagnostics.Stopwatch.StartNew();
        // Send from all connections at once so completions pile up faster than buffers are recycled.
        await Task.WhenAll(sockets.Select(s => s.SendAsync(request, SocketFlags.None)));
        string[] responses = await Task.WhenAll(
            sockets.Select(s => ReadToEndAsync(s, TimeSpan.FromSeconds(15))));
        watch.Stop();
        output.WriteLine($"{connections} connections, bufferRing={bufferRingSize}: {watch.ElapsedMilliseconds} ms");

        responses.Should().OnlyContain(r => r.StartsWith("HTTP/1.1 200"));
        foreach (Socket s in sockets)
            s.Dispose();
    }
}
