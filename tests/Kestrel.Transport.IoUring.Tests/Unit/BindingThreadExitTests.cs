using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Kestrel.Transport.IoUring.Transport;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Kestrel.Transport.IoUring.Tests.Unit;

/// <summary>
/// The kernel cancels a thread's io_uring requests when the thread exits. Kestrel binds on whichever ThreadPool thread is
/// running startup, and that one goes away when it has been idle for a while.
/// </summary>
public class BindingThreadExitTests
{
    [Fact]
    public async Task RequestsOfTheListener_SurviveTheThreadThatBoundIt()
    {
        if (!Ring.IsSupported) return;

        var logger = new WarningLogger();
        var options = TestTransport.Apply(new IoUringTransportOptions { ThreadCount = 1 });
        var listener = new IoUringConnectionListener(
            new IPEndPoint(IPAddress.Loopback, 0), new Ring((uint)options.EffectiveRingSize, options.SetupFlags), options, logger);
        var binder = new Thread(() => listener.Bind(options.ListenBacklog));
        binder.Start();
        binder.Join();
        try
        {
            await Task.Delay(200);
            using var client = new TcpClient();
            await client.ConnectAsync((IPEndPoint)listener.EndPoint);
            var connection = await listener.AcceptAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            await connection!.DisposeAsync();
        }
        finally
        {
            await listener.DisposeAsync();
        }

        logger.Warnings.Should().BeEmpty();
    }

    private sealed class WarningLogger : ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;
            lock (Warnings)
                Warnings.Add(formatter(state, exception));
        }
    }
}
