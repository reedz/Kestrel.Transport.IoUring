using System.IO.Pipelines;
using Microsoft.Extensions.Logging;

namespace Kestrel.Transport.IoUring.Transport;

/// <summary>
/// Runs application continuations on the ring's thread (<see cref="IoUringTransportOptions.UnsafeInlineScheduling"/>). A pipe
/// runs completion callbacks before it wakes a waiting reader, so a callback that throws must not get out of here.
/// </summary>
internal sealed class InlineApplicationScheduler(ILogger logger) : PipeScheduler
{
    public override void Schedule(Action<object?> action, object? state)
    {
        ExecutionContext? context = ExecutionContext.Capture();
        SynchronizationContext? synchronizationContext = SynchronizationContext.Current;
        try
        {
            action(state);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An application callback failed on the io_uring thread.");
        }

        // The next callback may belong to another connection. (Capture returns null while flow is suppressed.)
        // Restoring runs handlers for AsyncLocal changes, which can change the context again.
        for (int i = 0; i < 3 && context != null && !ReferenceEquals(ExecutionContext.Capture(), context); i++)
        {
            try { ExecutionContext.Restore(context); }
            catch (Exception ex) { logger.LogError(ex, "A handler for AsyncLocal changes failed on the io_uring thread."); }
        }
        if (SynchronizationContext.Current != synchronizationContext)
            SynchronizationContext.SetSynchronizationContext(synchronizationContext);
    }
}
