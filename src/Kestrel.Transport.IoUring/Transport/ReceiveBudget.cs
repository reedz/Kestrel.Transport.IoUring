using System.Threading;

namespace Kestrel.Transport.IoUring.Transport;

/// <summary>
/// Bounds, across the whole process, the received data that waits for applications that are not reading. Per connection there
/// is a much larger allowance, because data the kernel has already delivered cannot be refused.
/// <para>
/// A multishot receive that is under way when the input pauses can deliver half a megabyte more. That is little next to the megabyte
/// in the pipe, so the limit only depends on how much memory there is. From half of it on, connections receive one buffer at a time
/// and add nothing.
/// </para>
/// </summary>
internal sealed class ReceiveBudget(long limit)
{
    private const long Minimum = 16L * 1024 * 1024;

    public static ReceiveBudget Shared { get; } =
        new(Math.Max(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 4, Minimum));

    private long _used;

    public long Limit { get; } = limit;

    public long Used => Volatile.Read(ref _used);

    public bool IsScarce => Used > Limit / 2;

    public bool TryReserve(int bytes)
    {
        // Never above the limit, not even for a moment: that would make a request of another ring fail that fits.
        long used = Volatile.Read(ref _used);
        while (used + bytes <= Limit)
        {
            long seen = Interlocked.CompareExchange(ref _used, used + bytes, used);
            if (seen == used)
                return true;
            used = seen;
        }
        return false;
    }

    public void Release(int bytes) => Interlocked.Add(ref _used, -bytes);
}
