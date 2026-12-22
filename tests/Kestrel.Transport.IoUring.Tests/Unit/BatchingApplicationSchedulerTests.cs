using FluentAssertions;
using Kestrel.Transport.IoUring.Transport;
using Xunit;

namespace Kestrel.Transport.IoUring.Tests.Unit;

public class BatchingApplicationSchedulerTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task ItemThatBlocks_DoesNotHoldBackTheRestOfItsBatch()
    {
        var scheduler = new BatchingApplicationScheduler();
        using var release = new ManualResetEventSlim();
        var others = new CountdownEvent(50);
        await OnLoopThread(scheduler, () =>
        {
            scheduler.Schedule(_ => release.Wait(Limit), null);
            for (int i = 0; i < 50; i++)
                scheduler.Schedule(_ => others.Signal(), null);
            scheduler.Flush();
        });

        others.Wait(Limit).Should().BeTrue("another worker takes over before an item runs");
        release.Set();
    }

    [Fact]
    public async Task LoopThread_HandsOverAtFlush_OthersAtOnce()
    {
        var scheduler = new BatchingApplicationScheduler();
        using var fromLoop = new ManualResetEventSlim();
        await OnLoopThread(scheduler, () =>
        {
            scheduler.Schedule(_ => fromLoop.Set(), null);
            fromLoop.Wait(200).Should().BeFalse("the loop has not flushed yet");
            scheduler.Flush();
            fromLoop.Wait(Limit).Should().BeTrue();
        });

        using var fromElsewhere = new ManualResetEventSlim();
        scheduler.Schedule(_ => fromElsewhere.Set(), null);
        fromElsewhere.Wait(Limit).Should().BeTrue();
    }

    [Fact]
    public void WakeUpPolicy_IsChangedOnlyForNormalThreads()
    {
        bool first = false, second = true;
        var thread = new Thread(() =>
        {
            first = Native.Libc.TryStopPreemptingOnWakeUp();
            second = Native.Libc.TryStopPreemptingOnWakeUp();
        });
        thread.Start();
        thread.Join();

        first.Should().BeTrue();
        second.Should().BeFalse("a thread whose policy is not the default keeps it");
    }

    [Fact]
    public async Task ItemsLeftWhenTheLoopEnds_StillRun()
    {
        var scheduler = new BatchingApplicationScheduler();
        using var ran = new ManualResetEventSlim();
        await OnLoopThread(scheduler, () =>
        {
            scheduler.Schedule(_ => ran.Set(), null);
            scheduler.DetachLoop();
        });
        ran.Wait(Limit).Should().BeTrue();
    }

    [Fact]
    public async Task ItemsHeldBackByAStuckLoop_AreHandedOverByAnotherThread()
    {
        var scheduler = new BatchingApplicationScheduler();
        using var scheduled = new ManualResetEventSlim();
        using var ran = new ManualResetEventSlim();
        Task loop = OnLoopThread(scheduler, () =>
        {
            scheduler.Schedule(_ => ran.Set(), null);
            scheduled.Set();
            ran.Wait(Limit); // stuck before its flush
        });
        scheduled.Wait(Limit);

        scheduler.DetachLoop();

        ran.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
        await loop;
    }

    [Fact]
    public void ContextChangedByAnAsyncLocalHandler_DoesNotReachTheNextItem()
    {
        var scheduler = new BatchingApplicationScheduler();
        var second = new AsyncLocal<int>();
        var first = new AsyncLocal<int>(change =>
        {
            if (change.ThreadContextChanged && change.CurrentValue == 0)
                second.Value = 1;
        });
        int leaks = 0;
        using var done = new CountdownEvent(200);
        for (int i = 0; i < 200; i++)
        {
            scheduler.Schedule(
                _ =>
                {
                    if (second.Value != 0)
                        Interlocked.Increment(ref leaks);
                    first.Value = 1;
                    done.Signal();
                },
                null);
        }

        done.Wait(Limit).Should().BeTrue();
        leaks.Should().Be(0);
    }

    [Fact]
    public void ContextOfOneItem_DoesNotReachTheNext()
    {
        var scheduler = new BatchingApplicationScheduler();
        var local = new AsyncLocal<int>();
        var leaked = new List<string>();
        using var done = new CountdownEvent(200);
        for (int i = 0; i < 200; i++)
        {
            scheduler.Schedule(
                _ =>
                {
                    if (local.Value != 0 || SynchronizationContext.Current != null)
                    {
                        lock (leaked)
                            leaked.Add($"{local.Value} {SynchronizationContext.Current}");
                    }
                    local.Value = 1;
                    SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
                    done.Signal();
                },
                null);
        }

        done.Wait(Limit).Should().BeTrue();
        leaked.Should().BeEmpty();
    }

    [Fact]
    public void ManyProducers_NoItemIsLostOrRunTwice()
    {
        var scheduler = new BatchingApplicationScheduler();
        const int Producers = 4, Items = 50_000;
        var runs = new int[Producers * Items];
        using var done = new CountdownEvent(runs.Length);
        Thread[] threads = Enumerable.Range(0, Producers).Select(p => new Thread(() =>
        {
            for (int i = 0; i < Items; i++)
            {
                scheduler.Schedule(
                    state =>
                    {
                        Interlocked.Increment(ref runs[(int)state!]);
                        done.Signal();
                    },
                    p * Items + i);
                // Pauses let the workers run dry, where a wake-up could be lost.
                if (i % 97 == 0)
                    Thread.SpinWait(500);
            }
        })).ToArray();
        foreach (Thread thread in threads)
            thread.Start();

        done.Wait(TimeSpan.FromSeconds(60)).Should().BeTrue("every item runs without anything else being scheduled");
        runs.Should().OnlyContain(count => count == 1);
    }

    private static Task OnLoopThread(BatchingApplicationScheduler scheduler, Action action)
    {
        var completion = new TaskCompletionSource();
        new Thread(() =>
        {
            try
            {
                scheduler.AttachLoop();
                action();
                completion.SetResult();
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        }).Start();
        return completion.Task;
    }
}
