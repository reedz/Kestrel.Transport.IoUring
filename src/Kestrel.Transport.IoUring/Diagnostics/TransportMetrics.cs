using System.Diagnostics.Metrics;
using System.Threading;
using Kestrel.Transport.IoUring.Transport;

namespace Kestrel.Transport.IoUring.Diagnostics;

/// <summary>
/// What an operator can watch: the meter <c>Kestrel.Transport.IoUring</c>, for all listeners of the process. Kestrel's own meter has the
/// connections and requests. The counters change only when something is scarce or fails, never for an ordinary request.
/// </summary>
internal static class TransportMetrics
{
    internal const string MeterName = "Kestrel.Transport.IoUring";

    private static long s_rejected;
    private static long s_acceptPauses;
    private static long s_buffersExhausted;
    private static long s_receiveLimitAborts;
    private static long s_receiveRetries;
    private static long s_receiveRetriesHighWater;

    /// <summary>Creates the instruments, if this is the first listener. Never throws: subscribers are called from here, and may.</summary>
    public static void Initialize()
    {
        try { _ = Instruments.Meter; }
        catch (TypeInitializationException) { }
    }

    // Separate from the counters, which have to work even if this fails.
    private static class Instruments
    {
        public static readonly Meter Meter = CreateMeter();
    }

    private static Meter CreateMeter()
    {
        var meter = new Meter(MeterName);
        meter.CreateObservableUpDownCounter("iouring.connections", static () => Volatile.Read(ref IoUringConnectionListener.s_activeConnections),
            "{connection}", "Connections the rings hold.");
        meter.CreateObservableCounter("iouring.connections.rejected", static () => Volatile.Read(ref s_rejected),
            "{connection}", "Connections closed because MaxConnections was reached.");
        meter.CreateObservableCounter("iouring.accept.pauses", static () => Volatile.Read(ref s_acceptPauses),
            "{pause}", "How often a ring stopped accepting because Kestrel had not taken the connections it had accepted.");
        meter.CreateObservableUpDownCounter("iouring.receive.buffers", static () => ReceiveBufferMemory.Shared.Used,
            "By", "Memory of the receive buffers in use.");
        meter.CreateObservableCounter("iouring.receive.buffers.exhausted", static () => Volatile.Read(ref s_buffersExhausted),
            "{receive}", "Receives that found no free buffer and had to be repeated.");
        meter.CreateObservableUpDownCounter("iouring.receive.waiting", static () => ReceiveBudget.Shared.Used,
            "By", "Received data waiting for applications that are not reading.");
        meter.CreateObservableCounter("iouring.receive.aborts", static () => Volatile.Read(ref s_receiveLimitAborts),
            "{connection}", "Connections aborted because too much received data was waiting.");
        meter.CreateObservableUpDownCounter("iouring.receive.retries", static () => Volatile.Read(ref s_receiveRetries),
            "{receive}", "Receives waiting to be repeated.");
        meter.CreateObservableCounter("iouring.rings.quarantined", static () => IoUringQuarantine.QuarantinedRings,
            "{ring}", "Rings that did not become idle at shutdown and are kept with their memory.");
        return meter;
    }

    public static void OnConnectionRejected() => Interlocked.Increment(ref s_rejected);

    public static void OnAcceptPaused() => Interlocked.Increment(ref s_acceptPauses);

    public static void OnBuffersExhausted() => Interlocked.Increment(ref s_buffersExhausted);

    public static void OnReceiveLimitExceeded() => Interlocked.Increment(ref s_receiveLimitAborts);

    /// <summary>A listener has <paramref name="delta"/> more receives to repeat than before.</summary>
    public static void OnReceiveRetriesChanged(int delta)
    {
        long retries = Interlocked.Add(ref s_receiveRetries, delta);
        long seen;
        do { seen = Volatile.Read(ref s_receiveRetriesHighWater); }
        while (retries > seen && Interlocked.CompareExchange(ref s_receiveRetriesHighWater, retries, seen) != seen);
    }

    internal static long AcceptPausesForTests => Volatile.Read(ref s_acceptPauses);

    internal static long ReceiveRetriesForTests => Volatile.Read(ref s_receiveRetries);

    internal static long ReceiveRetriesHighWaterForTests => Volatile.Read(ref s_receiveRetriesHighWater);

    internal static void ResetReceiveRetriesHighWaterForTests() =>
        Volatile.Write(ref s_receiveRetriesHighWater, Volatile.Read(ref s_receiveRetries));
}
