using System.Diagnostics;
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
/// H-08: the <see cref="SocketTransportOptions"/> settings that mean the same thing for this transport (NoDelay,
/// Backlog, MaxReadBufferSize, MaxWriteBufferSize) are honoured; an explicitly set io_uring ListenBacklog wins.
/// Checked against real socket and pipe state, not timing.
/// </summary>
public class SocketTransportOptionsTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    [Fact]
    public void ExplicitListenBacklog_WinsOverSocketBacklog_EvenWhenItEqualsTheDefault()
    {
        var socketOptions = new SocketTransportOptions { Backlog = 1024 };

        new IoUringTransportOptions { ListenBacklog = 512 }.ResolveWith(socketOptions)
            .ListenBacklog.Should().Be(512, "an explicit value is kept even if it equals the default");
        new IoUringTransportOptions().ResolveWith(socketOptions)
            .ListenBacklog.Should().Be(1024, "an unset backlog takes SocketTransportOptions.Backlog");
    }

    [Fact]
    public void Resolve_TakesNoDelayAndBufferLimits_AndWorkersInheritThem()
    {
        var resolved = new IoUringTransportOptions { ThreadCount = 2, MaxConnections = 8 }.ResolveWith(
            new SocketTransportOptions { NoDelay = false, MaxReadBufferSize = 4096, MaxWriteBufferSize = null });

        resolved.NoDelay.Should().BeFalse();
        resolved.MaxReadBufferSize.Should().Be(4096);
        resolved.MaxWriteBufferSize.Should().BeNull();

        var worker = IoUringMultiListener.CreateWorkerOptions(resolved, connectionShare: 4);
        worker.NoDelay.Should().BeFalse();
        worker.MaxReadBufferSize.Should().Be(4096);
        worker.MaxWriteBufferSize.Should().BeNull();
        worker.ListenBacklog.Should().Be(resolved.ListenBacklog);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Defaults_MatchSocketTransport(int threadCount)
    {
        if (!Ring.IsSupported) return;

        var (connection, listener, client) = await AcceptOneAsync(new SocketTransportOptions(), threadCount);
        try
        {
            ServerSideNoDelay(connection).Should().BeTrue();
            connection.InputPauseThreshold.Should().Be(1024 * 1024);
            connection.OutputPauseThreshold.Should().Be(128 * 1024, "SocketTransport's default is replaced by our own");
        }
        finally
        {
            await CleanupAsync(connection, listener, client);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task NoDelayFalseAndBufferLimits_AreApplied(int threadCount)
    {
        if (!Ring.IsSupported) return;

        var (connection, listener, client) = await AcceptOneAsync(
            new SocketTransportOptions { NoDelay = false, MaxReadBufferSize = 4096, MaxWriteBufferSize = 8192 },
            threadCount);
        try
        {
            ServerSideNoDelay(connection).Should().BeFalse("SocketTransportOptions.NoDelay = false");
            connection.InputPauseThreshold.Should().Be(4096);
            connection.OutputPauseThreshold.Should().Be(8192);
        }
        finally
        {
            await CleanupAsync(connection, listener, client);
        }
    }

    [Theory]
    [InlineData(-4L, null, 512)]
    [InlineData(null, -1L, 512)]
    [InlineData(null, null, 0)]
    public async Task InvalidSocketTransportOptions_AreRejectedAtBind(long? maxRead, long? maxWrite, int backlog)
    {
        if (!Ring.IsSupported) return;

        var factory = CreateFactory(
            new SocketTransportOptions { MaxReadBufferSize = maxRead, MaxWriteBufferSize = maxWrite, Backlog = backlog },
            threadCount: 1);

        Func<Task> bind = async () => await factory.BindAsync(new IPEndPoint(IPAddress.Loopback, 0));
        await bind.Should().ThrowAsync<ArgumentOutOfRangeException>(
            "an invalid limit must fail at startup, not make every accepted connection fail");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CreateBoundListenSocket_IsUsed_AndItsSocketServesEveryRing(int threadCount)
    {
        if (!Ring.IsSupported) return;

        Socket? created = null;
        var socketOptions = new SocketTransportOptions
        {
            CreateBoundListenSocket = endPoint =>
            {
                created = SocketTransportOptions.CreateDefaultBoundListenSocket(endPoint);
                created.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                return created;
            },
        };
        var (connection, listener, client) = await AcceptOneAsync(socketOptions, threadCount);
        try
        {
            created.Should().NotBeNull();
            listener.EndPoint.Should().Be(created!.LocalEndPoint);
            connection.Features.Get<Microsoft.AspNetCore.Connections.Features.IConnectionSocketFeature>()!.Socket
                .GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive).Should().NotBe(0, "accepted sockets inherit it");
        }
        finally
        {
            await CleanupAsync(connection, listener, client);
        }
        created.SafeHandle.IsClosed.Should().BeTrue();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CreateBoundListenSocket_WhoeverElseHasTheSocket_GoesOnAccepting(int threadCount)
    {
        if (!Ring.IsSupported) return;

        // What a supervisor does that keeps the listening socket over restarts of the application.
        using Socket original = SocketTransportOptions.CreateDefaultBoundListenSocket(new IPEndPoint(IPAddress.Loopback, 0));
        original.Listen();
        var borrowed = new SafeSocketHandle(original.Handle, ownsHandle: false);
        var factory = CreateFactory(new SocketTransportOptions { CreateBoundListenSocket = _ => new Socket(borrowed) }, threadCount);
        IConnectionListener listener = await factory.BindAsync(original.LocalEndPoint!);
        await listener.UnbindAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await listener.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)original.LocalEndPoint!);
        using Socket accepted = await original.AcceptAsync().WaitAsync(TimeSpan.FromSeconds(10));
        ((IPEndPoint)accepted.RemoteEndPoint!).Port.Should().Be(((IPEndPoint)client.Client.LocalEndPoint!).Port);
    }

    [Theory]
    [InlineData(192, 1, 24)] // a container with 256 MB
    [InlineData(192, 16, 1)] // the same on a large host
    [InlineData(8 * 1024, 2, 512)]
    [InlineData(64 * 1024, 4, 1024)]
    public void AcceptQueue_IsShorterWithLittleMemory_UnlessItIsSet(int megabytes, int rings, int expected)
    {
        IoUringTransportOptions.GetAutomaticAcceptQueueCapacity(megabytes * 1024L * 1024, rings).Should().Be(expected);
        new IoUringTransportOptions { AcceptQueueCapacity = 3000 }.ResolveWith(new SocketTransportOptions()).AcceptQueueCapacity.Should().Be(3000);
    }

    [Fact]
    public async Task SocketBacklog_ReachesListen()
    {
        if (!Ring.IsSupported || !CanRunSs()) return;

        var factory = CreateFactory(new SocketTransportOptions { Backlog = 77 }, threadCount: 1);
        var listener = await factory.BindAsync(new IPEndPoint(IPAddress.Loopback, 0));
        try
        {
            int port = ((IPEndPoint)listener.EndPoint).Port;
            // For a listening TCP socket, ss reports the backlog as Send-Q.
            string line = RunSs($"-Hltn sport = :{port}").Trim();
            line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[2].Should().Be("77");
        }
        finally
        {
            await listener.DisposeAsync();
        }
    }

    private static IoUringTransportFactory CreateFactory(SocketTransportOptions socketOptions, int threadCount) =>
        new(
            Options.Create(TestTransport.Apply(new IoUringTransportOptions
            {
                RequireIoUring = true,
                ThreadCount = threadCount,
                MaxConnections = 16,
            })),
            Options.Create(socketOptions),
            NullLoggerFactory.Instance);

    private static async Task<(IoUringConnection Connection, IConnectionListener Listener, TcpClient Client)>
        AcceptOneAsync(SocketTransportOptions socketOptions, int threadCount)
    {
        var listener = await CreateFactory(socketOptions, threadCount).BindAsync(new IPEndPoint(IPAddress.Loopback, 0));
        var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.EndPoint);
        var connection = await listener.AcceptAsync().AsTask().WaitAsync(Limit);
        return ((IoUringConnection)connection!, listener, client);
    }

    private static bool ServerSideNoDelay(IoUringConnection connection)
    {
        using var handle = new SafeSocketHandle(connection.SocketFd, ownsHandle: false);
        using var socket = new Socket(handle);
        return socket.NoDelay;
    }

    private static async Task CleanupAsync(IoUringConnection connection, IConnectionListener listener, TcpClient client)
    {
        client.Dispose();
        await connection.DisposeAsync().AsTask().WaitAsync(Limit);
        await listener.DisposeAsync().AsTask().WaitAsync(Limit);
    }

    private static bool CanRunSs()
    {
        try
        {
            RunSs("-V");
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static string RunSs(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("ss", arguments)
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return output;
    }
}
