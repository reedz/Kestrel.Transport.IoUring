using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace Kestrel.Transport.IoUring.Benchmarks;

/// <summary>
/// Thousands of clients that connect at the same moment, with TLS, as after the restart of a server: how long until each has its first
/// answer, and does each get one? Several waves against one server; the first finds it cold.
/// </summary>
public static class Storm
{
    private static readonly byte[] s_request = Encoding.ASCII.GetBytes("GET /json HTTP/1.1\r\nHost: x\r\n\r\n");
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(30);

    public static async Task<int> RunAsync(string[] args)
    {
        string Get(string name, string fallback)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        }

        string[] arms = Get("--arms", "sockets,iouring").Split(',');
        int pairs = int.Parse(Get("--pairs", "5")), connections = int.Parse(Get("--connections", "2000")), waves = int.Parse(Get("--waves", "5"));
        string? serverHost = Get("--server-host", "") is { Length: > 0 } name ? name : null;
        var address = IPAddress.Parse(Get("--address", "127.0.0.1"));
        int port = int.Parse(Get("--port", "19500"));
        bool failed = false;
        var results = arms.ToDictionary(static arm => arm, static _ => new List<(double P50, double P99, double Max, bool Cold)>());
        for (int pair = 0; pair < pairs; pair++)
        {
            foreach (string arm in Random.Shared.Next(2) == 0 ? arms : [.. arms.Reverse()])
            {
                using ServerProcess server = ServerProcess.Start(serverHost, Get("--server-cpus", "0"), directory: null, ["server", arm, $"{port}", "True", "0.0.0.0"]);
                try
                {
                    await server.ReadyAsync();
                    for (int wave = 0; wave < waves; wave++)
                    {
                        (double[] times, string[] failures) = await WaveAsync(new IPEndPoint(address, port), connections);
                        if (failures.Length > 0)
                        {
                            failed = true;
                            Console.WriteLine($"{arm} wave {wave}: {failures.Length} of {connections} FAILED: " +
                                string.Join("; ", failures.GroupBy(static f => f).OrderByDescending(static g => g.Count()).Take(3).Select(static g => $"{g.Count()}x {g.Key}")));
                        }
                        if (times.Length > 0)
                            results[arm].Add((At(times, 0.5), At(times, 0.99), times[^1], wave == 0));
                        await Task.Delay(1000);
                    }
                }
                finally
                {
                    await server.SignalAsync("KILL");
                    await server.WaitForExitAsync();
                }
            }
        }

        foreach (bool cold in (bool[])[true, false])
        {
            foreach (string arm in arms)
            {
                var chosen = results[arm].Where(r => r.Cold == cold).ToArray();
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{(cold ? "first wave" : "later waves"),-12} {arm,-10} {connections} connections, {chosen.Length} waves; time to the first answer, medians of the waves: " +
                    $"p50 {Median(chosen.Select(static r => r.P50)):F0} ms, p99 {Median(chosen.Select(static r => r.P99)):F0} ms, last {Median(chosen.Select(static r => r.Max)):F0} ms; " +
                    $"slowest of all {chosen.Select(static r => r.Max).DefaultIfEmpty(double.NaN).Max():F0} ms"));
            }
        }
        Console.WriteLine(failed ? "RESULT: FAIL" : "RESULT: every connection was answered");
        return failed ? 2 : 0;
    }

    private static double At(double[] sorted, double share) => sorted[(int)Math.Ceiling(share * sorted.Length) - 1];

    private static double Median(IEnumerable<double> values)
    {
        double[] sorted = [.. values.Order()];
        return sorted.Length == 0 ? double.NaN : At(sorted, 0.5);
    }

    private static async Task<(double[] Milliseconds, string[] Failures)> WaveAsync(IPEndPoint server, int connections)
    {
        var times = new ConcurrentBag<double>();
        var failures = new ConcurrentBag<string>();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // All stay connected until the last has its answer.
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int waiting = connections;
        Task[] clients = [.. Enumerable.Range(0, connections).Select(async _ =>
        {
            await start.Task;
            long started = Stopwatch.GetTimestamp();
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            using var limit = new CancellationTokenSource(s_limit);
            try
            {
                await socket.ConnectAsync(server, limit.Token);
                await using var tls = new SslStream(new NetworkStream(socket));
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    RemoteCertificateValidationCallback = static delegate { return true; },
                }, limit.Token);
                await tls.WriteAsync(s_request, limit.Token);
                var answer = new byte[1024];
                int read = await tls.ReadAsync(answer, limit.Token);
                if (!answer.AsSpan(0, read).StartsWith("HTTP/1.1 200"u8))
                    throw new IOException($"unexpected answer of {read} bytes");
                times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                Leave();
                await end.Task;
            }
            catch (Exception ex)
            {
                failures.Add($"{ex.GetType().Name}: {ex.Message}");
                Leave();
            }

            void Leave()
            {
                if (Interlocked.Decrement(ref waiting) == 0)
                    end.TrySetResult();
            }
        })];
        start.SetResult();
        await Task.WhenAll(clients);
        return ([.. times.Order()], [.. failures]);
    }
}
