using System.IO.Pipelines;
using FluentAssertions;
using Kestrel.Transport.IoUring.Transport;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Kestrel.Transport.IoUring.Tests.Unit;

/// <summary>
/// When the application reads slowly, the input pipe pauses its writer and the multishot receive is cancelled.
/// Completions already posted before the cancel takes effect must still be accepted: a fast peer can have
/// several MiB queued in the completion queue by then, and aborting would kill a perfectly valid upload.
/// </summary>
public class ReceiveBackpressureTests
{
    private const int ReceiveBufferSize = 2048;
    private const int PauseThreshold = 1024 * 1024 + 1;

    internal static IoUringConnection CreateConnection(
        Ring ring,
        Action<long, long>? requestRecvResubmit = null,
        IoUringPipeScheduler? scheduler = null,
        ReceiveBudget? budget = null,
        PipeScheduler? applicationScheduler = null,
        System.Buffers.MemoryPool<byte>? memoryPool = null,
        long maxReadBufferSize = PauseThreshold)
    {
        var connection = new IoUringConnection(
            connectionId: 0,
            socketFd: -1, // an abort really disconnects it
            fileIndex: -1,
            ring,
            remoteEndPoint: null,
            localEndPoint: null,
            receiveBufferSize: ReceiveBufferSize,
            transportScheduler: scheduler ?? new IoUringPipeScheduler(static () => { }),
            applicationScheduler: applicationScheduler ?? PipeScheduler.ThreadPool,
            logger: NullLogger.Instance,
            useBufferRing: true,
            memoryPool: memoryPool,
            maxReadBufferSize: maxReadBufferSize,
            receiveBudget: budget)
        {
            Generation = 1,
        };
        connection.InitializeIoCallbacks(
            requestRecvResubmit ?? (static (_, _) => { }),
            static (_, _) => { },
            static (_, _) => { },
            static _ => { });
        return connection;
    }

    private static void DriveIntoBackpressure(IoUringConnection connection)
    {
        // The application has not read anything, so the first chunk over the pause threshold leaves the flush pending.
        connection.OnReceived(new byte[PauseThreshold])
            .Should().Be(IoUringConnection.RecvOutcome.Deferred);
        connection.RecvRearmPending.Should().BeTrue();
    }

    [Fact]
    public void DataThatArrivedTogether_WakesTheApplicationOnce_ButNotForMoreThan64KB()
    {
        if (!Ring.IsSupported) return;
        using var ring = new Ring(64);
        var connection = CreateConnection(ring);
        PipeReader input = connection.Transport.Input;
        var chunk = new byte[ReceiveBufferSize];

        connection.OnReceived(chunk, moreFollows: true).Should().Be(IoUringConnection.RecvOutcome.Continue);
        connection.OnReceived(chunk, moreFollows: true);
        input.TryRead(out _).Should().BeFalse("more is on its way");
        connection.OnReceived(chunk);
        input.TryRead(out ReadResult result).Should().BeTrue();
        result.Buffer.Length.Should().Be(3 * chunk.Length);
        input.AdvanceTo(result.Buffer.End);

        for (int received = 0; received < 64 * 1024; received += chunk.Length)
        {
            input.TryRead(out _).Should().BeFalse();
            connection.OnReceived(chunk, moreFollows: true);
        }
        input.TryRead(out result).Should().BeTrue();
        result.Buffer.Length.Should().Be(64 * 1024);
    }

    [Fact]
    public void DataThatArrivedTogether_StillPausesAtTheConfiguredLimit()
    {
        if (!Ring.IsSupported) return;
        using var ring = new Ring(64);
        var connection = CreateConnection(ring, maxReadBufferSize: 2 * ReceiveBufferSize);
        var chunk = new byte[ReceiveBufferSize];

        connection.OnReceived(chunk, moreFollows: true).Should().Be(IoUringConnection.RecvOutcome.Continue);
        connection.OnReceived(chunk, moreFollows: true).Should().Be(IoUringConnection.RecvOutcome.Deferred, "the application does not read");
        connection.RecvRearmPending.Should().BeTrue();
    }

    [Fact]
    public void DataThatArrivedTogether_PausesAtASmallLimit_AlsoIfSomeIsWaitingAlready()
    {
        if (!Ring.IsSupported) return;
        using var ring = new Ring(64);
        var connection = CreateConnection(ring, maxReadBufferSize: 2 * ReceiveBufferSize);
        var chunk = new byte[ReceiveBufferSize];

        connection.OnReceived(chunk).Should().Be(IoUringConnection.RecvOutcome.Continue);
        connection.OnReceived(chunk, moreFollows: true).Should().Be(IoUringConnection.RecvOutcome.Deferred);
    }

    [Fact]
    public void CompletionsPostedBeforeTheCancelTakesEffect_AreQueuedNotAborted()
    {
        if (!Ring.IsSupported) return;
        using var ring = new Ring(64);
        var budget = new ReceiveBudget(1L << 30);
        var connection = CreateConnection(ring, budget: budget);
        try
        {
            DriveIntoBackpressure(connection);

            // 3 MiB already sitting in the CQ: more than the old 1 MiB limit.
            var chunk = new byte[ReceiveBufferSize];
            for (int i = 0; i < 1536; i++)
            {
                connection.OnReceived(chunk)
                    .Should().Be(IoUringConnection.RecvOutcome.Deferred);
            }

            connection.ReceiveEnded.Should().BeFalse("the data was already received from the peer and must not be thrown away");
            budget.Used.Should().Be(1536 * ReceiveBufferSize);
        }
        finally
        {
            connection.ForceCleanupAfterRingClosed();
        }
    }

    [Fact]
    public void RunawayPeer_IsStillAbortedOnceTheQueueLimitIsExceeded()
    {
        if (!Ring.IsSupported) return;
        using var ring = new Ring(64);
        var budget = new ReceiveBudget(1L << 30);
        var connection = CreateConnection(ring, budget: budget);
        try
        {
            DriveIntoBackpressure(connection);

            var chunk = new byte[ReceiveBufferSize];
            IoUringConnection.RecvOutcome outcome = IoUringConnection.RecvOutcome.Deferred;
            for (int i = 0; i < 64 * 1024 && outcome == IoUringConnection.RecvOutcome.Deferred; i++)
                outcome = connection.OnReceived(chunk);

            outcome.Should().Be(IoUringConnection.RecvOutcome.Shutdown);
        }
        finally
        {
            connection.ForceCleanupAfterRingClosed();
        }
    }

    [Fact]
    public async Task AbortWhileTheFullSubmissionQueueIsEmptied_PreventsTheSendThatWaitsForRoom()
    {
        if (!Ring.IsSupported) return;
        IoUringConnection? connection = null;
        int enters = 0;
        using var ring = new Ring(2, 0, (fd, toSubmit, minComplete, flags) =>
        {
            enters++;
            int submitted = Native.IoUringNative.IoUringEnter(fd, toSubmit, minComplete, flags);
            connection!.Abort(new ConnectionAbortedException("test"));
            return Ring.EnterInvocationResult.Success(submitted);
        });
        var scheduler = new IoUringPipeScheduler(static () => { });
        connection = CreateConnection(ring, scheduler: scheduler);
        try
        {
            connection.StartSendLoop();
            RingEnterBudgetTests.StageNops(ring, 2);
            await connection.Transport.Output.WriteAsync(new byte[10]);

            scheduler.DrainWorkItems();

            enters.Should().Be(1);
            connection.HasSendInFlight.Should().BeFalse();
        }
        finally
        {
            connection.ForceCleanupAfterRingClosed();
        }
    }

    [Fact]
    public async Task SendForWhichNoWorkerCouldBeStarted_IsSentByTheRing()
    {
        if (!Ring.IsSupported) return;
        using var ring = new Ring(8, Native.IoUringConstants.IORING_SETUP_SINGLE_ISSUER | Native.IoUringConstants.IORING_SETUP_DEFER_TASKRUN);
        ring.EnableWorkers(sendThreshold: 0);
        if (!ring.HasWorkers) return;
        var scheduler = new IoUringPipeScheduler(static () => { });
        var connection = CreateConnection(ring, scheduler: scheduler);
        try
        {
            connection.StartSendLoop();
            await connection.Transport.Output.WriteAsync(new byte[100]);
            scheduler.DrainWorkItems();
            ring.WorkerSendsForTests.Should().Be(1);

            connection.CompleteSend(-Native.IoUringConstants.ECANCELED); // what the kernel reports if it is out of threads
            scheduler.DrainWorkItems();

            connection.HasSendInFlight.Should().BeTrue();
            connection.SendNeedsDescriptor.Should().BeFalse("the ring sends it itself");
            ring.HasWorkers.Should().BeFalse();
            ring.WorkerSendsForTests.Should().Be(1);

            connection.CompleteSend(100);
            scheduler.DrainWorkItems();
            connection.SendLoopCompleted.Should().BeFalse("the connection goes on");
        }
        finally
        {
            connection.ForceCleanupAfterRingClosed();
        }
    }

    [Fact]
    public void ProcessBudget_IsSharedByConnections_AndReturnedWhenTheirDataIsDropped()
    {
        if (!Ring.IsSupported) return;
        using var ring = new Ring(64);
        var budget = new ReceiveBudget(3 * ReceiveBufferSize);
        var first = CreateConnection(ring, budget: budget);
        var second = CreateConnection(ring, budget: budget);
        var chunk = new byte[ReceiveBufferSize];
        try
        {
            DriveIntoBackpressure(first);
            DriveIntoBackpressure(second);
            first.OnReceived(chunk).Should().Be(IoUringConnection.RecvOutcome.Deferred);
            first.OnReceived(chunk).Should().Be(IoUringConnection.RecvOutcome.Deferred);
            second.OnReceived(chunk).Should().Be(IoUringConnection.RecvOutcome.Deferred);
            second.OnReceived(chunk).Should().Be(IoUringConnection.RecvOutcome.Shutdown, "the budget is used up");
            budget.Used.Should().Be(3 * ReceiveBufferSize, "a refused reservation is not kept");

            first.EndReceive(null);
            budget.Used.Should().Be(ReceiveBufferSize);
        }
        finally
        {
            first.ForceCleanupAfterRingClosed();
            second.ForceCleanupAfterRingClosed();
        }

        budget.Used.Should().Be(0);
    }

    [Fact]
    public void EofWithNoBackpressure_EndsTheInputAtOnce()
    {
        if (!Ring.IsSupported) return;
        using var ring = new Ring(64);
        var connection = CreateConnection(ring);
        connection.OnReceiveEof();
        connection.ReceiveEnded.Should().BeTrue();
        connection.ForceCleanupAfterRingClosed();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EofBehindQueuedData_IsPublishedAfterTheData_UnlessAShutdownComesFirst(bool shutDownFirst)
    {
        if (!Ring.IsSupported) return;
        using var ring = new Ring(64);
        var resubmit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = new IoUringPipeScheduler(static () => { });
        var connection = CreateConnection(ring, (_, _) => resubmit.TrySetResult(), scheduler);
        try
        {
            DriveIntoBackpressure(connection);
            const int QueuedTail = 3 * ReceiveBufferSize;
            for (int i = 0; i < 3; i++)
                connection.OnReceived(new byte[ReceiveBufferSize]).Should().Be(IoUringConnection.RecvOutcome.Deferred);

            connection.OnReceiveEof();
            connection.ReceiveEofPending.Should().BeTrue("data is still queued behind the paused pipe");
            connection.ReceiveEnded.Should().BeFalse();

            PipeReader input = connection.Transport.Input;
            if (shutDownFirst)
            {
                var reason = new ConnectionAbortedException("test");
                connection.RecordShutdown(reason);
                connection.EndReceive(null);
                scheduler.DrainWorkItems();
                await resubmit.Task.WaitAsync(TimeSpan.FromSeconds(10));
                connection.ResumeReceiveAfterFlush().Should().Be(IoUringConnection.RecvOutcome.Ended);
                (await FluentActions.Awaiting(() => input.ReadAsync().AsTask()).Should().ThrowAsync<ConnectionAbortedException>())
                    .Which.Should().BeSameAs(reason);
                return;
            }

            // The application drains the pipe, which completes the pending flush and requests the resubmit.
            var first = await input.ReadAsync();
            long delivered = first.Buffer.Length;
            input.AdvanceTo(first.Buffer.End);
            // Stands in for the IO loop, which runs the pipe's continuations through the scheduler.
            scheduler.DrainWorkItems();
            await resubmit.Task.WaitAsync(TimeSpan.FromSeconds(10));

            connection.ResumeReceiveAfterFlush().Should().Be(IoUringConnection.RecvOutcome.Ended);

            var second = await input.ReadAsync();
            delivered += second.Buffer.Length;
            second.IsCompleted.Should().BeTrue();
            input.AdvanceTo(second.Buffer.End);
            delivered.Should().Be(PauseThreshold + QueuedTail, "everything received before the EOF must reach the application");
        }
        finally
        {
            connection.ForceCleanupAfterRingClosed();
        }
    }

    [Fact]
    public void ConnectionIds_AreUniqueEvenWhenSlotAndGenerationRepeat()
    {
        if (!Ring.IsSupported) return;
        using var ring = new Ring(64);
        var first = CreateConnection(ring);
        var second = CreateConnection(ring);
        try
        {
            // Both use connectionId 0 / generation 1, as two workers (or listeners) do for their first connection.
            first.ConnectionId.Should().NotBe(second.ConnectionId);
            first.ConnectionId.Should().StartWith("iouring:");
        }
        finally
        {
            first.ForceCleanupAfterRingClosed();
            second.ForceCleanupAfterRingClosed();
        }
    }

    [Fact]
    public void PendingLimit_DoesNotWrapNearIntMaxValue()
    {
        IoUringConnection.ExceedsPendingRecvLimit(0, 1024, 8 * 1024 * 1024).Should().BeFalse();
        IoUringConnection.ExceedsPendingRecvLimit(8 * 1024 * 1024 - 1024, 1024, 8 * 1024 * 1024).Should().BeFalse();
        IoUringConnection.ExceedsPendingRecvLimit(8 * 1024 * 1024, 1, 8 * 1024 * 1024).Should().BeTrue();

        // An int sum would wrap negative here and be accepted even though it exceeds the cap.
        IoUringConnection.ExceedsPendingRecvLimit(int.MaxValue - 10, 100, int.MaxValue).Should().BeTrue();
    }

    [Fact]
    public void Ring_ReportsItsCompletionQueueSize()
    {
        if (!Ring.IsSupported) return;
        using var ring = new Ring(64);

        // The kernel sizes the CQ at twice the SQ by default; it must never be smaller.
        ring.CqEntries.Should().BeGreaterThanOrEqualTo(64u);
    }
}
