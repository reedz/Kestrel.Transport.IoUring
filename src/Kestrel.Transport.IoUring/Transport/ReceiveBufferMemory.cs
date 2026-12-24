using System;
using System.Threading;

namespace Kestrel.Transport.IoUring.Transport;

/// <summary>
/// Bounds, across the whole process, the memory of the receive buffers that rings choose to have. It is outside the .NET heap, so the
/// garbage collector's limits do not include it.
/// </summary>
internal sealed class ReceiveBufferMemory(long limit)
{
    /// <summary>An eighth of what the process may use: of the container's limit if there is one.</summary>
    public static ReceiveBufferMemory Shared { get; } = new(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 8);

    private long _used;

    public long Used => Volatile.Read(ref _used);

    /// <summary>For the buffers a ring cannot do without, or was told to have.</summary>
    public void Add(long bytes) => Interlocked.Add(ref _used, bytes);

    public bool TryAdd(long bytes)
    {
        // Never above the limit, not even for a moment: that would refuse another ring what there is room for.
        long used = Volatile.Read(ref _used);
        while (used + bytes <= limit)
        {
            long seen = Interlocked.CompareExchange(ref _used, used + bytes, used);
            if (seen == used)
                return true;
            used = seen;
        }
        return false;
    }

    public void Release(long bytes) => Interlocked.Add(ref _used, -bytes);
}
