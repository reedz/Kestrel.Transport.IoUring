using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Kestrel.Transport.IoUring.Benchmarks;

/// <summary>
/// Thousands of clients that connect at the same moment, with TLS, as after the restart of a server: how long until each has its first
/// answer, and does each get one? Several waves against one server; the first finds it cold.
/// </summary>
public static class Storm
{
    private static readonly byte[] s_request = Encoding.ASCII.GetBytes("GET /plaintext HTTP/1.1\r\nHost: x\r\n\r\n");
    private static readonly byte[] s_end = "\r\n\r\nHello, World!"u8.ToArray();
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
                port++; // the client's ports of the last one are not free yet
                using ServerProcess server = await ServerProcess.StartAsync(
                    serverHost, Get("--server-cpus", "0"), directory: null, TimeSpan.FromSeconds(60 + waves * 65), ["server", arm, $"{port}", "True", "0.0.0.0"]);
                try
                {
                    ServerInfo info = JsonSerializer.Deserialize<ServerInfo>(await server.ReadyAsync())!;
                    if (info.Transport != arm.Split('+')[0])
                        throw new InvalidOperationException($"the server is not what was asked for: {info}");
                    for (int wave = 0; wave < waves; wave++)
                    {
                        (double[] times, string[] failures) = await WaveAsync(new IPEndPoint(address, port), connections);
                        if (failures.Length > 0)
                        {
                            failed = true;
                            Console.WriteLine($"{arm} wave {wave}: {failures.Length} of {connections} FAILED: " +
                                string.Join("; ", failures.GroupBy(static f => f).OrderByDescending(static g => g.Count()).Take(3).Select(static g => $"{g.Count()}x {g.Key}")));
                        }
                        else
                            results[arm].Add((At(times, 0.5), At(times, 0.99), times[^1], wave == 0));
                        await Task.Delay(1000);
                    }
                }
                finally
                {
                    await server.EndAsync();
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
        long started = 0;
        Task[] clients = [.. Enumerable.Range(0, connections).Select(async _ =>
        {
            await start.Task;
            try
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                using var limit = new CancellationTokenSource(s_limit);
                await using var tls = await AskAsync(socket, server, limit.Token);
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
        // One moment for all: what a client waits for a thread of this process counts for both transports.
        started = Stopwatch.GetTimestamp();
        start.SetResult();
        await Task.WhenAll(clients).WaitAsync(2 * s_limit);
        return ([.. times.Order()], [.. failures]);
    }

    private static async Task<SslStream> AskAsync(Socket socket, IPEndPoint server, CancellationToken limit)
    {
        await socket.ConnectAsync(server, limit);
        var tls = new SslStream(new NetworkStream(socket));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            RemoteCertificateValidationCallback = static delegate { return true; },
        }, limit);
        await tls.WriteAsync(s_request, limit);
        var answer = new byte[1024];
        int length = 0, read;
        while ((read = await tls.ReadAsync(answer.AsMemory(length), limit)) > 0)
        {
            length += read;
            if (answer.AsSpan(0, length).EndsWith(s_end))
                return answer.AsSpan().StartsWith("HTTP/1.1 200"u8) ? tls : throw new IOException("not the right answer");
        }
        throw new IOException($"the answer ended after {length} bytes");
    }
}
