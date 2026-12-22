using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Kestrel.Transport.IoUring.Transport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using static Kestrel.Transport.IoUring.Tests.Conformance.TransportHarness;

namespace Kestrel.Transport.IoUring.Tests.Conformance;

/// <summary>How a shutdown looks from outside, whatever else references the socket, and what must not depend on it.</summary>
public class ConnectionShutdownMatrixTests
{
    private static readonly byte[] Data = new byte[1000];

    public enum Reference { None, RegisteredFile, SocketFeature }

    public static TheoryData<TransportKind, Reference, bool> References()
    {
        var data = new TheoryData<TransportKind, Reference, bool>();
        foreach (TransportKind kind in IoUringOnly())
        {
            foreach (Reference reference in Enum.GetValues<Reference>())
            {
                data.Add(kind, reference, false);
                data.Add(kind, reference, true);
            }
        }
        return data;
    }

    [Theory, MemberData(nameof(References))]
    public async Task Abort_WireAction_DoesNotDependOnWhoReferencesTheSocket(TransportKind kind, Reference reference, bool finOnError)
    {
        if (Skips(kind)) return;
        await using var t = await StartAsync(kind, o =>
        {
            o.EnableRegisteredFiles = reference == Reference.RegisteredFile;
            o.MaxConnections = 64;
            o.FinOnError = finOnError;
        });
        var (client, server) = await t.ConnectPairAsync();
        if (reference == Reference.SocketFeature)
            server.Features.Get<IConnectionSocketFeature>()!.Socket.NoDelay.Should().BeTrue();
        await server.Transport.Output.WriteAsync(Data);
        (await client.ReceiveAsync(new byte[Data.Length])).Should().BeGreaterThan(0);

        server.Abort(new ConnectionAbortedException("test"));

        (await PeerDrainAsync(client)).Reset.Should().Be(!finOnError);
        await server.DisposeAsync().AsTask().WaitAsync(Limit);
    }

    public enum Trigger { PeerFin, PeerReset, Abort, OutputCompleted }

    public static TheoryData<TransportKind, Trigger> Triggers()
    {
        var data = new TheoryData<TransportKind, Trigger>();
        foreach (TransportKind kind in Enum.GetValues<TransportKind>())
        {
            foreach (Trigger trigger in Enum.GetValues<Trigger>())
                data.Add(kind, trigger);
        }
        return data;
    }

    [Theory, MemberData(nameof(Triggers))]
    public async Task ConnectionClosedCallback_MayBlock_AndDisposalWaitsForIt(TransportKind kind, Trigger trigger)
    {
        if (Skips(kind)) return;
        await using var t = await StartAsync(kind);
        var (victimClient, victim) = await t.ConnectPairAsync();
        var (client, other) = await t.ConnectPairAsync();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        victim.ConnectionClosed.Register(() =>
        {
            entered.SetResult();
            release.Wait(TimeSpan.FromSeconds(20));
        });

        switch (trigger)
        {
            case Trigger.PeerFin: victimClient.Shutdown(SocketShutdown.Send); break;
            case Trigger.PeerReset: Reset(victimClient); break;
            case Trigger.Abort: victim.Abort(new ConnectionAbortedException("test")); break;
            case Trigger.OutputCompleted: victim.Transport.Output.Complete(); break;
        }
        await entered.Task.WaitAsync(Limit);
        Task disposal = victim.DisposeAsync().AsTask();
        try
        {
            await client.SendAsync(Data);
            var read = await other.Transport.Input.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            other.Transport.Input.AdvanceTo(read.Buffer.End);
            disposal.IsCompleted.Should().BeFalse("its callback is still running");
        }
        finally
        {
            release.Set();
        }

        await disposal.WaitAsync(Limit);
        await other.DisposeAsync().AsTask().WaitAsync(Limit);
    }

    [Theory, MemberData(nameof(All), MemberType = typeof(TransportHarness))]
    public async Task TransportFeatures_AreKestrels(TransportKind kind)
    {
        if (Skips(kind)) return;
        await using var t = await StartAsync(kind);
        var (_, server) = await t.ConnectPairAsync();
        var features = server.Features;

        features.Get<IConnectionIdFeature>()!.ConnectionId.Should().Be(server.ConnectionId);
        features.Get<IConnectionTransportFeature>()!.Transport.Should().BeSameAs(server.Transport);
        features.Get<IConnectionItemsFeature>()!.Items.Should().BeSameAs(server.Items);
        features.Get<IConnectionLifetimeFeature>()!.ConnectionClosed.Should().Be(server.ConnectionClosed);
        features.Get<IMemoryPoolFeature>()!.MemoryPool.Should().NotBeNull();
        if (t.Pool != null)
            features.Get<IMemoryPoolFeature>()!.MemoryPool.Should().BeSameAs(t.Pool, "TLS and HTTP/2 take their memory from it");
        Socket socket = features.Get<IConnectionSocketFeature>()!.Socket;
        socket.RemoteEndPoint.Should().Be(server.RemoteEndPoint);
        features.Get<IConnectionSocketFeature>()!.Socket.Should().BeSameAs(socket);

        // Middleware such as TLS replaces the transport and puts it back.
        var original = server.Transport;
        features.Get<IConnectionTransportFeature>()!.Transport = null!;
        server.Transport.Should().BeNull();
        await server.DisposeAsync().AsTask().WaitAsync(Limit);
        original.Input.Invoking(input => input.TryRead(out _)).Should().Throw<InvalidOperationException>("disposal completes the original pair");
        await WaitUntilAsync(() => socket.SafeHandle.IsClosed, "the feature's socket is disposed with the connection");
        if (kind != TransportKind.Sockets)
        {
            server.Features.Get<IConnectionSocketFeature>()!.Socket.Should().BeSameAs(
                socket, "a closed connection must never give out a descriptor that now belongs to another one");
        }
    }

    [Theory, MemberData(nameof(IoUring), MemberType = typeof(TransportHarness))]
    public async Task SocketFeature_FirstUsedAfterTheEnd_Throws(TransportKind kind)
    {
        if (Skips(kind)) return;
        await using var t = await StartAsync(kind);
        var (_, server) = await t.ConnectPairAsync();
        await server.DisposeAsync().AsTask().WaitAsync(Limit);

        server.Features.Get<IConnectionSocketFeature>()!
            .Invoking(feature => feature.Socket).Should().Throw<ObjectDisposedException>();
    }

    [Theory, MemberData(nameof(IoUring), MemberType = typeof(TransportHarness))]
    public async Task ReceiveBuffersLargerThanABlock_StillUseThePool(TransportKind kind)
    {
        if (Skips(kind)) return;
        await using var t = await StartAsync(kind, o => o.ReceiveBufferSize = 16 * 1024);
        var (client, server) = await t.ConnectPairAsync();

        await client.SendAsync(new byte[16 * 1024]);
        await WaitUntilAsync(() => t.Pool!.Rented >= 4, "16 KB were copied into 4 KB blocks of the configured pool");

        await server.DisposeAsync().AsTask().WaitAsync(Limit);
        t.Pool!.Outstanding.Should().Be(0);
    }

    [Theory, MemberData(nameof(IoUring), MemberType = typeof(TransportHarness))]
    public async Task TinySubmissionQueue_ManyConnections_AbortsAndResponsesStillFinish(TransportKind kind)
    {
        if (Skips(kind)) return;
        // Two entries: sends, receives and cancels constantly find the queue full and take the retry paths.
        await using var t = await StartAsync(kind, o => o.RingSize = 2);
        // Connected first: a reset can otherwise reach a client whose own connect has not returned yet.
        var pairs = new List<(Socket Client, ConnectionContext Server)>();
        for (int i = 0; i < 40; i++)
            pairs.Add(await t.ConnectPairAsync(receiveBuffer: 4096));
        await Task.WhenAll(pairs.Select(async (pair, i) =>
        {
            var (client, server) = pair;
            Task writer = Task.Run(async () =>
            {
                for (int n = 0; n < 20; n++)
                {
                    if ((await server.Transport.Output.WriteAsync(new byte[20_000])).IsCompleted)
                        return;
                }
            });
            if (i % 2 == 0)
            {
                await Task.Delay(i);
                server.Abort(new ConnectionAbortedException("test"));
            }
            else
            {
                _ = writer.ContinueWith(_ => server.Transport.Output.Complete(), TaskScheduler.Default);
            }

            await PeerDrainAsync(client);
            await writer.WaitAsync(Limit);
            await server.DisposeAsync().AsTask().WaitAsync(Limit);
        }));
        t.Pool!.Outstanding.Should().Be(0);
        t.Pool.Verify().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Http1_ClientHalfClosesDuringTheResponse_NoResponseMemoryIsShared(bool inline, bool finOnError)
    {
        if (!Ring.IsSupported) return;
        var pool = new PoisoningMemoryPool();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(System.Net.IPAddress.Loopback, 0));
        builder.WebHost.UseIoUring(o =>
        {
            o.RequireIoUring = true;
            o.UnsafeInlineScheduling = inline;
            o.FinOnError = finOnError;
            TestTransport.ApplyLane(o);
        });
        builder.Services.AddSingleton<IMemoryPoolFactory<byte>>(new Factory(pool));
        await using var app = builder.Build();
        app.MapGet("/", () => "ok");
        app.MapGet("/slow", async (HttpContext context) =>
        {
            context.Response.ContentLength = 100_000;
            await context.Response.StartAsync();
            Memory<byte> memory = context.Response.BodyWriter.GetMemory(2000);
            started.SetResult();
            await release.Task;
            memory.Span[..2000].Fill(0xAA);
            context.Response.BodyWriter.Advance(2000);
            await context.Response.BodyWriter.FlushAsync();
            finished.SetResult();
        });
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(System.Net.IPAddress.Loopback, http.BaseAddress.Port);
        await client.SendAsync(Encoding.ASCII.GetBytes("GET /slow HTTP/1.1\r\nHost: x\r\n\r\n"));
        await started.Task.WaitAsync(Limit);

        client.Shutdown(SocketShutdown.Send);
        await PeerDrainAsync(client); // Kestrel ends the connection when its client half-closes
        for (int i = 0; i < 20; i++)
            (await http.GetStringAsync("/")).Should().Be("ok");
        release.SetResult();
        await finished.Task.WaitAsync(Limit);
        for (int i = 0; i < 20; i++)
            (await http.GetStringAsync("/")).Should().Be("ok");

        pool.Verify().Should().BeEmpty();
    }

    private sealed class Factory(PoisoningMemoryPool pool) : IMemoryPoolFactory<byte>
    {
        public System.Buffers.MemoryPool<byte> Create(MemoryPoolOptions? options = null) => pool;
    }
}
