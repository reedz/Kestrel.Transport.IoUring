using Kestrel.Transport.IoUring.Transport;

namespace Kestrel.Transport.IoUring.Tests;

/// <summary>
/// Test lanes: the whole suite runs again with a transport variant applied, last, to every listener and host the
/// tests build (each construction site goes through <see cref="Apply"/> or <see cref="ApplyLane"/>).
/// </summary>
internal static class TestTransport
{
    /// <summary>
    /// <c>TEST_IOURING_SINGLESHOT=1</c>: no provided-buffer ring, so receives take the single-shot path that
    /// kernels 5.10-5.19 use. This covers that code path on the running kernel, not those kernels' semantics, and
    /// multishot accept stays on.
    /// </summary>
    public static bool SingleShotLane => Environment.GetEnvironmentVariable("TEST_IOURING_SINGLESHOT") == "1";

    /// <summary>False in the single-shot lane and on kernels before 6.0: every connection has its own receive buffer.</summary>
    public static bool HasSharedReceiveBuffers => !SingleShotLane &&
        Native.IoUringKernelFeatures.ShouldUseBufferRing(true, Native.IoUringKernelFeatures.CurrentKernel());

    /// <summary>
    /// <c>TEST_IOURING_RING=plain|files|sqpoll|directsend</c>: every ring runs with that optional kernel feature, or with none of them, as on
    /// kernels before 6.0; <c>directsend</c> means that all sends are offered to ThreadPool threads. A guard test fails the lane if the ring is not what it should be.
    /// </summary>
    public static string? RingLane => Environment.GetEnvironmentVariable("TEST_IOURING_RING") is { Length: > 0 } lane ? lane : null;

    public static IoUringTransportOptions Apply(IoUringTransportOptions options)
    {
        ApplyLane(options);
        return options;
    }

    public static void ApplyLane(IoUringTransportOptions options)
    {
        if (SingleShotLane)
            options.EnableBufferRing = false;
        switch (RingLane)
        {
            case "plain":
                options.EnableSingleIssuer = options.EnableDeferTaskRun = false;
                break;
            case "files":
                options.EnableRegisteredFiles = true;
                break;
            case "sqpoll":
                options.EnableSqPoll = true;
                break;
            case "directsend":
                options.DirectSendLimit = 0;
                break;
        }
    }
}
