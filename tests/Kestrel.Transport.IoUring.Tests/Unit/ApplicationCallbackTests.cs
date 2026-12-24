using System.IO.Pipelines;
using FluentAssertions;
using Kestrel.Transport.IoUring.Tests.Conformance;
using Kestrel.Transport.IoUring.Transport;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Kestrel.Transport.IoUring.Tests.Unit;

/// <summary>Application code that runs on the thread that woke it.</summary>
public class ApplicationCallbackTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public void Inline_ContextOfOneCallback_DoesNotReachTheNext()
    {
        var scheduler = new InlineApplicationScheduler(NullLogger.Instance);
        var local = new AsyncLocal<int>();
        SynchronizationContext? before = SynchronizationContext.Current;
        var callers = new SynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(callers);
        try
        {
            scheduler.Schedule(
                _ =>
                {
                    local.Value = 1;
                    SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
                },
                null);

            local.Value.Should().Be(0);
            SynchronizationContext.Current.Should().BeSameAs(callers, "a pipe also runs callbacks on the application's own threads");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Quarantine_WithTheLoopStopped_WakesEveryWait_AndKeepsTheOutput(bool inline)
    {
        if (!Ring.IsSupported) return;
        using var ring = new Ring(64);
        var pool = new PoisoningMemoryPool();
        var connection = ReceiveBackpressureTests.CreateConnection(
            ring,
            applicationScheduler: inline ? new InlineApplicationScheduler(NullLogger.Instance) : PipeScheduler.ThreadPool,
            memoryPool: pool);
        // No send loop reads the output, as if a send never completed.
        Task<FlushResult> flush = connection.Transport.Output.WriteAsync(new byte[128 * 1024]).AsTask();
        flush.IsCompleted.Should().BeFalse();
        int held = pool.Outstanding;
        Task read = ReadAsync(); // waiting when this returns
        async Task ReadAsync()
        {
            try
            {
                await connection.Transport.Input.ReadAsync().ConfigureAwait(false);
                throw new InvalidOperationException("The read should have failed.");
            }
            catch (ConnectionAbortedException) { }
        }
        // Runs on whichever thread ends the read, and waits for everything else.
        Task all = read.ContinueWith(
            _ =>
            {
                connection.ConnectionClosed.WaitHandle.WaitOne(Limit).Should().BeTrue();
                flush.Wait(Limit).Should().BeTrue();
            },
            TaskContinuationOptions.ExecuteSynchronously);

        connection.AbandonAfterFailedTeardown();

        await all.WaitAsync(Limit + Limit);
        await read;
        (await flush).IsCanceled.Should().BeTrue();
        await connection.DisposeAsync().AsTask().WaitAsync(Limit);
        pool.Outstanding.Should().Be(held, "the kernel may still read what was being sent");
        pool.Verify().Should().BeEmpty();
    }
}
