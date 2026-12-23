using FluentAssertions;
using Kestrel.Transport.IoUring.Transport;
using Xunit;

namespace Kestrel.Transport.IoUring.Tests.Unit;

/// <summary>The wake-up protocol between the ring's thread and those that schedule work for it (specs/tla/SchedulerWake.tla).</summary>
public class PipeSchedulerTests
{
    [Fact]
    public void OnlyAParkedLoopIsWoken_AndOnce()
    {
        int wakes = 0;
        var scheduler = new IoUringPipeScheduler(() => wakes++);

        scheduler.Schedule(static _ => { }, null);
        wakes.Should().Be(0, "the loop looks at the queue before it waits");
        scheduler.TryPark().Should().BeFalse("there is work");
        scheduler.DrainWorkItems();

        scheduler.TryPark().Should().BeTrue();
        scheduler.Schedule(static _ => { }, null);
        scheduler.Schedule(static _ => { }, null);
        wakes.Should().Be(1);

        scheduler.Unpark();
        scheduler.Schedule(static _ => { }, null);
        wakes.Should().Be(1);
        scheduler.DrainWorkItems();
        scheduler.LastDrainedCount.Should().Be(3);
    }

    [Fact]
    public void LoopIsAboutToRun_FromBeingWokenUntilItRuns()
    {
        var scheduler = new IoUringPipeScheduler(static () => { });
        scheduler.IsLoopAboutToRun.Should().BeFalse();
        scheduler.TryPark().Should().BeTrue();
        scheduler.IsLoopAboutToRun.Should().BeFalse("nobody has woken it");
        scheduler.Schedule(static _ => { }, null);
        scheduler.IsLoopAboutToRun.Should().BeTrue();
        scheduler.Unpark();
        scheduler.IsLoopAboutToRun.Should().BeFalse();
    }

    [Fact]
    public async Task NoItemIsLeftBehindInFrontOfAWaitingLoop()
    {
        const int Producers = 3, Items = 60_000;
        using var wake = new SemaphoreSlim(0);
        var scheduler = new IoUringPipeScheduler(() => wake.Release());
        int executed = 0, scheduled = 0;
        bool lost = false;
        var loop = new Thread(() =>
        {
            scheduler.MarkIoThread();
            while (!lost)
            {
                scheduler.DrainWorkItems();
                if (executed == Producers * Items)
                    return;
                if (!scheduler.TryPark())
                    continue;
                // Whoever scheduled something after this point has to wake us.
                lost = !wake.Wait(TimeSpan.FromSeconds(10));
                scheduler.Unpark();
            }
        });
        loop.Start();

        await Task.WhenAll(Enumerable.Range(0, Producers).Select(producer => Task.Run(() =>
        {
            for (int i = 0; i < Items; i++)
            {
                scheduler.Schedule(_ => executed++, null);
                Interlocked.Increment(ref scheduled);
                // Often lets the loop run dry, which is when it parks.
                if (i % 3 == producer)
                    Thread.SpinWait(40);
            }
        })));

        loop.Join(TimeSpan.FromSeconds(60)).Should().BeTrue();
        lost.Should().BeFalse($"{scheduled} were scheduled and {executed} ran");
        executed.Should().Be(Producers * Items);
    }
}
