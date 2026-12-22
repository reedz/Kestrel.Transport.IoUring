namespace Kestrel.Transport.IoUring.Transport;

/// <summary>
/// Lets one warning through per interval and counts the rest: a peer can cause these at any rate. Single-threaded.
/// </summary>
internal struct ThrottledWarning(TimeSpan interval)
{
    private readonly long _intervalMs = (long)interval.TotalMilliseconds;
    private long? _nextAt;
    private long _suppressed;

    public bool ShouldLog(out long suppressed)
    {
        long now = Environment.TickCount64;
        suppressed = _suppressed;
        if (now < _nextAt)
        {
            _suppressed++;
            return false;
        }

        _nextAt = now + _intervalMs;
        _suppressed = 0;
        return true;
    }
}
