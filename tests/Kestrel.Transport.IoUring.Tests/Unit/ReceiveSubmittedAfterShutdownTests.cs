using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Kestrel.Transport.IoUring.Transport;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Kestrel.Transport.IoUring.Tests.Unit;

/// <summary>
/// A receive can be prepared, and the connection shut down, before the loop submits what it prepared. With enough data
/// queued on the socket the kernel then leaves a multishot receive armed (seen on Linux 7.0 with small buffers): the
/// shutdown has already happened, and nothing wakes it again until the peer goes away.
/// </summary>
public class ReceiveSubmittedAfterShutdownTests
{
    [Fact]
    public async Task ShutdownBetweenPreparingAndSubmittingTheReceive_StillFinishesTheConnection()
    {
        if (!Ring.IsSupported) return;

        var options = TestTransport.Apply(new IoUringTransportOptions { ThreadCount = 1, ReceiveBufferSize = 61 });
        using var dataQueued = new ManualResetEventSlim();
        ConnectionContext? connection = null;
        IoUringConnectionListener listener = null!;
        listener = new IoUringConnectionListener(
            new IPEndPoint(IPAddress.Loopback, 0), new Ring((uint)options.EffectiveRingSize, options.SetupFlags), options, NullLogger.Instance)
        {
            // Runs on the loop, before it applies shutdowns and before it submits what the last pass prepared.
            IoLoopIterationHook = () =>
            {
                dataQueued.Wait();
                if (connection == null && listener.ActiveConnectionCountForTests == 1)
                {
                    connection = listener.AcceptAsync().AsTask().GetAwaiter().GetResult();
                    connection!.Abort(null!);
                }
            },
        };
        Task bind = Task.Run(() => listener.Bind(options.ListenBacklog));
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await bind;
            await client.ConnectAsync(listener.EndPoint);
            for (int sent = 0; sent < 60_000;)
                sent += await client.SendAsync(new byte[1500]);
            dataQueued.Set();

            while (Volatile.Read(ref connection) == null)
                await Task.Delay(5);
            // The peer keeps its side open, so only the transport can end this.
            await connection!.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            dataQueued.Set();
            await listener.DisposeAsync();
        }
    }
}
