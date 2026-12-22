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
        if (!Ring.IsSupported || TestTransport.SingleShotLane) return;

        const int Connections = 700;
        using var hold = new ManualResetEventSlim(true);
        // With DEFER_TASKRUN the kernel completes receives in small portions, and buffers come back in between.
        var options = new Transport.IoUringTransportOptions { ThreadCount = 1, EnableSingleIssuer = false, EnableDeferTaskRun = false };
        var listener = new Transport.IoUringConnectionListener(
            new IPEndPoint(IPAddress.Loopback, 0),
            new Ring((uint)options.EffectiveRingSize, options.SetupFlags),
            options,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
        {
            IoLoopIterationHook = hold.Wait,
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
            listener.ReceiveBuffersForTests.Should().Be(256);

            // Everybody has data before the loop looks again.
            hold.Reset();
            listener.WakeIoLoopForTests();
            await Task.WhenAll(clients.Select(client => client.SendAsync(new byte[100], SocketFlags.None)));
            hold.Set();

            foreach (var server in servers)
                (await server.Transport.Input.ReadAsync().AsTask().WaitAsync(Short)).Buffer.Length.Should().Be(100);
            listener.ReceiveBuffersForTests.Should().BeInRange(512, 1024);
        }
        finally
        {
            hold.Set();
            foreach (Socket client in clients)
                client.Dispose();
            await listener.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }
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
