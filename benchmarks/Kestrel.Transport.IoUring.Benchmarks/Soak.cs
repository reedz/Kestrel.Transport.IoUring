using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kestrel.Transport.IoUring.Benchmarks;

/// <summary>
/// Hours of mixed traffic against a real server process: HTTP/1.1, HTTP/2, TLS and WebSockets with every byte checked, beside clients
/// that reset, stall and send halves of requests. After every round all clients leave, and the server has to be back where it
/// started: no connection, no additional descriptor, no growing memory. Every tenth round stops the server under load.
/// </summary>
public static class Soak
{
    private sealed record Stats(int Connections, int Descriptors, int Threads, long WorkingSetMb, long HeapMb, long Requests);

    private static readonly ConcurrentQueue<string> s_failures = new();
    private static long s_checked;
    private static volatile bool s_stopping;

    public static async Task<int> RunAsync(string[] args)
    {
        string Get(string name, string fallback)
        {
            int i = Array.IndexOf(args, name);
            return i < 0 ? fallback : args[i + 1];
        }

        string arm = Get("--arm", "iouring");
        var duration = TimeSpan.FromMinutes(double.Parse(Get("--minutes", "60"), CultureInfo.InvariantCulture));
        int roundSeconds = int.Parse(Get("--round", "60"));
        int clients = int.Parse(Get("--clients", "24"));
        int port = int.Parse(Get("--port", "19000"));
        string host = Get("--host", "127.0.0.1");
        string? cpus = Get("--server-cpus", "") is { Length: > 0 } list ? list : null;

        Process server = await StartServerAsync(arm, port, cpus);
        long started = Stopwatch.GetTimestamp();
        Stats? baseline = null;
        int round = 0;
        try
        {
            while (Stopwatch.GetElapsedTime(started) < duration && s_failures.IsEmpty)
            {
                round++;
                s_stopping = false;
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(roundSeconds));
                Task[] load = [.. Enumerable.Range(0, clients).Select(i => Task.Run(() => ClientAsync(i, round, host, port, stop.Token)))];
                if (round % 10 == 0)
                {
                    // A rolling restart: requests may fail from here on, but the server has to stop, in time and without a complaint.
                    await Task.Delay(TimeSpan.FromSeconds(roundSeconds / 4));
                    s_stopping = true;
                    long stopped = Stopwatch.GetTimestamp();
                    using (Process kill = Process.Start("kill", ["-TERM", $"{server.Id}"]))
                        await kill.WaitForExitAsync();
                    await stop.CancelAsync();
                    try { await server.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60)); }
                    catch (TimeoutException) { Fail("the server did not stop within 60 s"); }
                    if (server.HasExited && server.ExitCode != 0)
                        Fail($"the server ended with exit code {server.ExitCode}");
                    await Task.WhenAll(load);
                    Console.WriteLine($"{Elapsed()} round {round}: stopped under load in {Stopwatch.GetElapsedTime(stopped).TotalSeconds:F1} s");
                    server.Dispose();
                    server = await StartServerAsync(arm, port, cpus);
                    baseline = null;
                    continue;
                }

                await Task.WhenAll(load).WaitAsync(TimeSpan.FromSeconds(roundSeconds + 120));
                Stats stats = await SettleAsync(host, port, baseline);
                Console.WriteLine($"{Elapsed()} round {round}: {Volatile.Read(ref s_checked):N0} checked; connections {stats.Connections}, descriptors " +
                    $"{stats.Descriptors}, threads {stats.Threads}, working set {stats.WorkingSetMb} MB, heap {stats.HeapMb} MB");
                // The second round is the reference: by then pools and caches are filled.
                if (round % 10 == 2)
                    baseline = stats;
                else if (baseline != null && stats.WorkingSetMb > baseline.WorkingSetMb * 2 + 100)
                    Fail($"the working set grew from {baseline.WorkingSetMb} to {stats.WorkingSetMb} MB");
            }
        }
        catch (Exception ex)
        {
            Fail($"round {round}: {ex}");
        }
        finally
        {
            if (!server.HasExited)
                server.Kill();
            server.Dispose();
        }

        foreach (string failure in s_failures.Take(20))
            Console.WriteLine("FAILURE " + failure);
        Console.WriteLine($"{Elapsed()} SOAK {(s_failures.IsEmpty ? "PASS" : "FAIL")}: {round} rounds, {s_checked:N0} exchanges checked, {s_failures.Count} failures");
        return s_failures.IsEmpty ? 0 : 1;

        string Elapsed() => Stopwatch.GetElapsedTime(started).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
    }

    private static void Fail(string message)
    {
        if (s_failures.Count < 1000)
            s_failures.Enqueue($"{DateTime.UtcNow:HH:mm:ss} {message}");
    }

    private static async Task<Process> StartServerAsync(string arm, int port, string? cpus)
    {
        string[] self = [Environment.ProcessPath!, .. Compare.EntryPoint(), "soak-server", arm, $"{port}"];
        string[] command = cpus == null ? self : ["taskset", "-c", cpus, .. self];
        var start = new ProcessStartInfo(command[0], command[1..]) { RedirectStandardOutput = true };
        Process server = Process.Start(start)!;
        string? line = await server.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60));
        if (line?.StartsWith(BenchServer.ReadyPrefix, StringComparison.Ordinal) != true)
            throw new InvalidOperationException($"The server did not start: {line}");
        Console.WriteLine(line);
        _ = Task.Run(async () =>
        {
            while (await server.StandardOutput.ReadLineAsync() is { } text)
                Fail("server: " + text);
        });
        return server;
    }

    // ── After a round ──

    private static async Task<Stats> SettleAsync(string host, int port, Stats? baseline)
    {
        using var http = new HttpClient { BaseAddress = new Uri($"http://{host}:{port}"), Timeout = TimeSpan.FromSeconds(20) };
        long deadline = Environment.TickCount64 + 30_000;
        while (true)
        {
            Stats stats = JsonSerializer.Deserialize<Stats>(await http.GetStringAsync("/stats"))!;
            // One connection is this one.
            bool settled = stats.Connections <= 1 && (baseline == null || stats.Descriptors <= baseline.Descriptors + 5);
            if (settled)
                return stats;
            if (Environment.TickCount64 > deadline)
            {
                Fail($"30 s after the last client left: {stats.Connections - 1} connections and {stats.Descriptors} descriptors (reference: {baseline?.Descriptors})");
                return stats;
            }
            await Task.Delay(200);
        }
    }

    // ── Clients ──

    private static async Task ClientAsync(int index, int round, string host, int port, CancellationToken stop)
    {
        var random = new Random(HashCode.Combine(index, round));
        Func<Random, string, int, CancellationToken, Task> play = (index % 8) switch
        {
            0 or 1 => (r, h, p, ct) => HttpAsync(r, h, p, HttpVersion.Version11, tls: false, ct),
            2 => (r, h, p, ct) => HttpAsync(r, h, p + 1, HttpVersion.Version11, tls: true, ct),
            3 => (r, h, p, ct) => HttpAsync(r, h, p + 1, HttpVersion.Version20, tls: true, ct),
            4 => WebSocketAsync,
            5 => ChurnAsync,
            _ => MisbehaveAsync,
        };
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await play(random, host, port, stop);
            }
            catch (Exception ex)
            {
                if (s_stopping || stop.IsCancellationRequested && ex is OperationCanceledException or HttpRequestException or IOException or WebSocketException)
                    return;
                Fail($"client {index} ({play.Method.Name}): {ex.GetType().Name}: {ex.Message} {ex.InnerException?.Message}");
                return;
            }
        }
    }

    private static HttpClient CreateClient(string host, int port, Version version, bool tls)
    {
        var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = delegate { return true; } },
            EnableMultipleHttp2Connections = true,
        };
        return new HttpClient(handler)
        {
            BaseAddress = new Uri($"{(tls ? "https" : "http")}://{host}:{port}"),
            DefaultRequestVersion = version,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Timeout = TimeSpan.FromSeconds(60),
        };
    }

    /// <summary>One client's visit: some parallel requests of random kinds on its connections, then it leaves.</summary>
    private static async Task HttpAsync(Random random, string host, int port, Version version, bool tls, CancellationToken stop)
    {
        using HttpClient http = CreateClient(host, port, version, tls);
        for (int i = random.Next(5, 60); i > 0 && !stop.IsCancellationRequested; i--)
        {
            int[] seeds = [.. Enumerable.Range(0, random.Next(1, 9)).Select(_ => random.Next())];
            await Task.WhenAll(seeds.Select(seed => ExchangeAsync(http, new Random(seed))));
        }
    }

    private static async Task ExchangeAsync(HttpClient http, Random random)
    {
        int size = random.Next(4) switch { 0 => random.Next(200), 1 => random.Next(20_000), 2 => random.Next(200_000), _ => random.Next(2_000_000) };
        switch (random.Next(5))
        {
            case 0:
                if (await http.GetStringAsync("/plaintext") != "Hello, World!")
                    Fail("plaintext differs");
                break;
            case 1:
            case 2:
                await CheckBytesAsync(await http.GetStreamAsync($"/bytes?n={size}{(random.Next(3) == 0 ? "&slow=1" : "")}"), size);
                break;
            case 3:
                byte[] body = Pattern(size);
                using (HttpResponseMessage response = await http.PostAsync("/hash", new ByteArrayContent(body)))
                {
                    if (await response.Content.ReadAsStringAsync() != Convert.ToHexString(SHA256.HashData(body)))
                        Fail($"the hash of an upload of {size} bytes differs");
                }
                break;
            default:
                // Gives up in the middle of the response.
                using (HttpResponseMessage response = await http.GetAsync("/bytes?n=3000000", HttpCompletionOption.ResponseHeadersRead))
                {
                    var some = new byte[random.Next(1, 100_000)];
                    await (await response.Content.ReadAsStreamAsync()).ReadExactlyAsync(some);
                    if (!some.AsSpan().SequenceEqual(Pattern(some.Length)))
                        Fail("the beginning of an abandoned response differs");
                }
                break;
        }
        Interlocked.Increment(ref s_checked);
    }

    private static async Task CheckBytesAsync(Stream stream, int size)
    {
        await using (stream)
        {
            var buffer = new byte[16 * 1024];
            int position = 0, read;
            while ((read = await stream.ReadAsync(buffer)) > 0)
            {
                for (int i = 0; i < read; i++)
                {
                    if (buffer[i] != PatternAt(position + i))
                    {
                        Fail($"byte {position + i} of {size} differs");
                        return;
                    }
                }
                position += read;
            }
            if (position != size)
                Fail($"a response of {size} bytes ended after {position}");
        }
    }

    private static async Task ChurnAsync(Random random, string host, int port, CancellationToken stop)
    {
        using HttpClient http = CreateClient(host, port + random.Next(2) is var chosen && chosen == port ? port : port + 1, HttpVersion.Version11, tls: chosen != port);
        http.DefaultRequestHeaders.ConnectionClose = true;
        for (int i = 0; i < 50 && !stop.IsCancellationRequested; i++)
            await ExchangeAsync(http, random);
    }

    private static async Task WebSocketAsync(Random random, string host, int port, CancellationToken stop)
    {
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://{host}:{port}/ws"), CancellationToken.None);
        for (int i = random.Next(1, 200); i > 0 && !stop.IsCancellationRequested; i--)
        {
            byte[] message = Pattern(random.Next(1, 40_000));
            // Sends and receives at the same time: a large message does not fit into the buffers on the way.
            Task send = socket.SendAsync(message, WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None);
            var echo = new byte[message.Length];
            for (int received = 0; received < echo.Length;)
            {
                WebSocketReceiveResult result = await socket.ReceiveAsync(new ArraySegment<byte>(echo, received, echo.Length - received), CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close)
                    throw new IOException("closed by the server");
                received += result.Count;
            }
            await send;
            if (!echo.AsSpan().SequenceEqual(message))
                Fail("a WebSocket echo differs");
            Interlocked.Increment(ref s_checked);
        }
        if (random.Next(3) == 0)
            socket.Abort();
        else
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
    }

    /// <summary>Clients nobody wants. Whatever happens to them is fine; the others and the server must not notice.</summary>
    private static async Task MisbehaveAsync(Random random, string host, int port, CancellationToken stop)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            int target = port + random.Next(2);
            if (random.Next(2) == 0)
                socket.ReceiveBufferSize = 4096;
            await socket.ConnectAsync(IPAddress.Parse(host), target, stop);
            string request = random.Next(8) switch
            {
                0 => "",
                1 => "GET /bytes?n=100",
                2 => "\u0016\u0003\u0001nonsense\r\n\r\n",
                3 => "POST /hash HTTP/1.1\r\nHost: x\r\nContent-Length: 5000000\r\n\r\n" + new string('x', random.Next(300_000)),
                4 => "POST /hash HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\n\r\nZZ\r\n",
                _ => "GET /bytes?n=20000000 HTTP/1.1\r\nHost: x\r\n\r\n",
            };
            await socket.SendAsync(Encoding.Latin1.GetBytes(request), SocketFlags.None, stop);
            if (random.Next(3) == 0)
                socket.Shutdown(SocketShutdown.Send);
            var buffer = new byte[random.Next(1, 8192)];
            for (int i = random.Next(20); i > 0; i--)
            {
                using var patience = CancellationTokenSource.CreateLinkedTokenSource(stop);
                patience.CancelAfter(50);
                if (await socket.ReceiveAsync(buffer, SocketFlags.None, patience.Token) == 0)
                    break;
                await Task.Delay(random.Next(10), stop);
            }
            if (random.Next(2) == 0)
                socket.LingerState = new LingerOption(true, 0);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException) { }
    }

    // ── Server ──

    internal static byte PatternAt(int i) => (byte)(i * 31 + (i >> 8) * 7 + (i >> 16));

    internal static byte[] Pattern(int length)
    {
        var bytes = new byte[length];
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = PatternAt(i);
        return bytes;
    }

    private static readonly byte[] s_pattern = Pattern(20_000_000);
    private static long s_requests;

    internal static async Task HandleAsync(HttpContext context, Func<int> connections)
    {
        Interlocked.Increment(ref s_requests);
        HttpResponse response = context.Response;
        switch (context.Request.Path.Value)
        {
            case "/plaintext":
                await response.WriteAsync("Hello, World!");
                break;
            case "/bytes":
                int size = int.Parse(context.Request.Query["n"]!);
                response.ContentLength = size;
                if (!context.Request.Query.ContainsKey("slow"))
                {
                    await response.Body.WriteAsync(s_pattern.AsMemory(0, size));
                    break;
                }
                for (int sent = 0; sent < size;)
                {
                    int piece = Math.Min(size - sent, 1 + Random.Shared.Next(60_000));
                    await response.Body.WriteAsync(s_pattern.AsMemory(sent, piece));
                    await response.Body.FlushAsync();
                    sent += piece;
                    if (Random.Shared.Next(4) == 0)
                        await Task.Delay(1);
                }
                break;
            case "/hash":
                using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    var buffer = new byte[10_000];
                    int read;
                    while ((read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
                        hash.AppendData(buffer, 0, read);
                    await response.WriteAsync(Convert.ToHexString(hash.GetHashAndReset()));
                }
                break;
            case "/ws" when context.WebSockets.IsWebSocketRequest:
                using (WebSocket socket = await context.WebSockets.AcceptWebSocketAsync())
                {
                    var buffer = new byte[4096];
                    while (true)
                    {
                        WebSocketReceiveResult result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), context.RequestAborted);
                        if (result.MessageType == WebSocketMessageType.Close)
                            break;
                        await socket.SendAsync(buffer.AsMemory(0, result.Count), result.MessageType, result.EndOfMessage, context.RequestAborted);
                    }
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                }
                break;
            case "/stats":
                GC.Collect();
                using (Process self = Process.GetCurrentProcess())
                {
                    await response.WriteAsync(JsonSerializer.Serialize(new Stats(
                        connections(),
                        Directory.GetFiles("/proc/self/fd").Length,
                        self.Threads.Count,
                        self.WorkingSet64 >> 20,
                        GC.GetTotalMemory(false) >> 20,
                        Volatile.Read(ref s_requests))));
                }
                break;
            default:
                response.StatusCode = StatusCodes.Status404NotFound;
                break;
        }
    }
}
