using System;

namespace Kestrel.Transport.IoUring.Transport;

/// <summary>
/// Decides which ring of a listener serves a new connection. The kernel distributes connections by a hash, which gives some rings
/// twice as many as others when there are only a few dozen, and spreads very few over all rings, where each has too little to do to
/// handle requests in batches.
/// </summary>
internal static class ConnectionBalancer
{
    /// <summary>
    /// How many rings share <paramref name="connections"/>: one for up to 4, two for up to 16, then another for every 8. Measured
    /// on 4 cores; with more rings, each finds fewer requests to handle at once.
    /// </summary>
    internal static int RingsInUse(int connections, int rings) =>
        Math.Min(rings, connections < 4 ? 1 : Math.Max(2, 1 + connections / 8));

    /// <param name="loads">The number of connections of each ring.</param>
    /// <param name="acceptingRing">The ring that accepted the connection. It keeps it if that is about as good.</param>
    internal static int Choose(ReadOnlySpan<int> loads, int acceptingRing)
    {
        int total = 0;
        foreach (int load in loads)
            total += load;

        int inUse = RingsInUse(total, loads.Length);
        int least = 0;
        for (int i = 1; i < inUse; i++)
        {
            if (loads[i] < loads[least])
                least = i;
        }

        // Handing a connection over costs a wake-up, which matters if connections are short.
        return acceptingRing < inUse && loads[acceptingRing] <= loads[least] + loads[least] / 8 ? acceptingRing : least;
    }
}
