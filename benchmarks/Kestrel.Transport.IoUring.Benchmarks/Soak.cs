using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Connections;

namespace Kestrel.Transport.IoUring.Benchmarks;

/// <summary>
/// Hours of mixed traffic against a real server process: HTTP/1.1, HTTP/2, TLS and WebSockets with every byte checked, beside clients
/// that reset, stall and send halves of requests. Every exchange has its own content, so bytes of another one are noticed. After
/// every round all clients leave, and the server has to be back where it started: no connection, no additional descriptor, nothing
/// waiting in the transport, no growing memory. Every tenth round (<c>--restart-every</c>; 0: never, to find slow leaks) stops the
/// server under load.
/// </summary>
public static class Soak
{
    private sealed record Stats(
        int Connections, int Descriptors, int Threads, long WorkingSetMb, long HeapMb, long Requests, Dictionary<string, long> Transport,
        string[] Open)
    {
        /// <summary>What the transport still holds, apart from the connection that asks, and what must not happen at all.</summary>
        public string? TransportResidue
        {
            get
            {
                string[] watched =
                [
                    "iouring.connections", "iouring.receive.waiting", "iouring.receive.retries", "iouring.receive.aborts",
                    "iouring.connections.rejected", "iouring.rings.quarantined",
                ];
                if (Transport.Count > 0 && watched.FirstOrDefault(name => !Transport.ContainsKey(name)) is { } missing)
                    return $"{missing} is not reported";
                string[] residue = [.. watched.Where(name => Transport.GetValueOrDefault(name) > (name == "iouring.connections" ? 1 : 0))
                    .Select(name => $"{name}={Transport[name]}")];
                return residue.Length == 0 ? null : string.Join(", ", residue);
            }
        }
    }

    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(60);

    // Larger than any response over HTTP/2: with a smaller one Kestrel 11.0.1 sometimes never finishes a stream, with SocketTransport too (see
    // docs/KNOWN-ISSUES.md).
    private static int s_http2Window = 16 * 1024 * 1024;
    private static readonly ConcurrentQueue<string> s_failures = new();
    private static readonly long[] s_checkedByKind = new long[Kinds];
    private const int Kinds = 6; // whose exchanges are checked; the others misbehave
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
        int restartEvery = int.Parse(Get("--restart-every", "10"));
        int port = int.Parse(Get("--port", "19000"));
        int only = int.Parse(Get("--only", "-1")); // all clients of this one kind
        string host = Get("--host", "127.0.0.1");
        string? cpus = Get("--server-cpus", "") is { Length: > 0 } list ? list : null;
        string? serverHost = Get("--server-host", "") is { Length: > 0 } name ? name : null; // reached with ssh, has the same build

        s_http2Window = int.Parse(Get("--h2-window", $"{s_http2Window}"));
        if (only is < -1 or > 7)
            throw new ArgumentException("--only takes 0 to 7, the kind of client.");
        if (roundSeconds < 4 || clients < 8 || duration <= TimeSpan.Zero || restartEvery is 1 or 2)
            throw new ArgumentException("At least 8 clients, one of each kind, rounds of 4 seconds, and two rounds between restarts.");

        Server? server = await StartServerAsync(arm, port, cpus, serverHost, duration + TimeSpan.FromMinutes(10));
        long started = Stopwatch.GetTimestamp();
        Stats? baseline = null;
        long baselineChecked = 0;
        int round = 0, roundsSinceStart = 0;
        try
        {
            while (Stopwatch.GetElapsedTime(started) < duration && s_failures.IsEmpty)
            {
                round++;
                roundsSinceStart++;
                s_stopping = false;
                Array.Clear(s_checkedByKind);
                long checkedBefore = Volatile.Read(ref s_checked);
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(roundSeconds));
                Task[] load = [.. Enumerable.Range(0, clients).Select(i => Task.Run(() => ClientAsync(i, only >= 0 ? only : i % 8, round, host, port, stop.Token)))];
                if (restartEvery > 0 && round % restartEvery == 0)
                {
                    // A rolling restart: requests may fail from here on, but the server has to stop, in time and without a complaint.
                    await Task.Delay(TimeSpan.FromSeconds(roundSeconds / 4));
                    s_stopping = true;
                    long stopped = Stopwatch.GetTimestamp();
                    await server.Process.SignalAsync("TERM");
                    await stop.CancelAsync();
                    Server ending = server;
                    server = null;
                    await ending.EndAsync(s_patience, "the server did not stop within 60 s");
                    await Task.WhenAll(load).WaitAsync(2 * s_patience);
                    Console.WriteLine($"{Elapsed()} round {round}: stopped under load in {Stopwatch.GetElapsedTime(stopped).TotalSeconds:F1} s");
                    server = await StartServerAsync(arm, port, cpus, serverHost, duration + TimeSpan.FromMinutes(10));
                    baseline = null;
                    roundsSinceStart = 0;
                    continue;
                }

                // The end of a round starts nothing new; what is under way has to succeed.
                await Task.WhenAll(load).WaitAsync(TimeSpan.FromSeconds(roundSeconds) + 2 * s_patience);
                for (int kind = 0; kind < Kinds; kind++)
                {
                    if (s_checkedByKind[kind] == 0 && (only < 0 || only == kind))
                        Fail($"round {round}: no exchange of kind {kind} succeeded");
                }
                Stats stats = await SettleAsync(host, port, baseline);
                if (stats.Transport.Count > 0 != arm.StartsWith("iouring", StringComparison.Ordinal))
                    Fail("the server does not run on the transport that was asked for");
                long checkedNow = Volatile.Read(ref s_checked), inThisRound = checkedNow - checkedBefore;
                Console.WriteLine($"{Elapsed()} round {round}: {checkedNow:N0} checked; connections {stats.Connections}, descriptors " +
                    $"{stats.Descriptors}, threads {stats.Threads}, working set {stats.WorkingSetMb} MB, heap {stats.HeapMb} MB");
                // The second round is the reference: by then pools and caches are filled.
                if (roundsSinceStart == 2)
                {
                    baseline = stats;
                    baselineChecked = inThisRound;
                }
                else if (baseline != null && inThisRound < baselineChecked / 2)
                    Fail($"only {inThisRound:N0} exchanges in round {round} after {baselineChecked:N0} in the second");
                else if (baseline != null && (stats.WorkingSetMb > baseline.WorkingSetMb * 1.5 + 100 || stats.HeapMb > baseline.HeapMb * 1.5 + 50))
                    Fail($"memory grew from {baseline.WorkingSetMb} ({baseline.HeapMb} on the heap) to {stats.WorkingSetMb} ({stats.HeapMb}) MB");
                else if (baseline != null && stats.Threads > baseline.Threads + 50)
                    Fail($"there were {baseline.Threads} threads and are {stats.Threads}");
            }

            // The last one has to stop properly as well.
            if (server is { } last)
            {
                await last.Process.SignalAsync("TERM");
                server = null;
                await last.EndAsync(s_patience, "the server did not stop within 60 s");
            }
        }
        catch (Exception ex)
        {
            Fail($"round {round}: {ex}");
        }
        finally
        {
            if (server != null)
            {
                await server.Process.SignalAsync("KILL");
                await server.EndAsync(s_patience, "the server cannot be killed", killed: true);
            }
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

    private sealed record Server(ServerProcess Process, Task Log)
    {
        /// <summary>Waits for the end and for the last line the server wrote: errors often come with the shutdown.</summary>
        public async Task EndAsync(TimeSpan limit, string complaint, bool killed = false)
        {
            try
            {
                await Process.WaitForExitAsync().WaitAsync(limit);
            }
            catch (TimeoutException)
            {
                Fail(complaint);
                await Process.SignalAsync("KILL");
                await Process.WaitForExitAsync();
                killed = true;
            }
            await Log;
            if (!killed && Process.ExitCode != 0)
                Fail($"the server ended with exit code {Process.ExitCode}");
            Process.Dispose();
        }
    }

    private static async Task<Server> StartServerAsync(string arm, int port, string? cpus, string? host, TimeSpan lifetime)
    {
        ServerProcess server = await ServerProcess.StartAsync(host, cpus, directory: null, lifetime, ["soak-server", arm, $"{port}"]);
        try
        {
            Console.WriteLine(await server.ReadyAsync());
        }
        catch
        {
            await server.EndAsync();
            server.Dispose();
            throw;
        }
        return new(server, Task.Run(async () =>
        {
            while (await server.Output.ReadLineAsync() is { } text)
                Fail("server: " + text);
        }));
    }

    // ── What the server's connections are doing ──

    /// <summary>Knows nothing of the connection: that nobody refers to one that is stuck is how Kestrel notices it.</summary>
    private sealed class Tracked(string id, EndPoint? endPoint) : IDisposable
    {
        private readonly long _started = Stopwatch.GetTimestamp();
        internal string? Closed;
        internal readonly ConcurrentDictionary<string, TrackedRequest> Requests = new();

        internal string At => $"{Stopwatch.GetElapsedTime(_started).TotalSeconds:F3} s";

        public override string ToString() =>
            $"{id} at {endPoint}, open for {At}, transport closed after {Closed ?? "-"}: " +
            string.Join("; ", Requests.ToArray().OrderBy(static request => request.Key).Select(static request => $"{request.Key} {request.Value}"));

        public void Dispose() => s_tracked.TryRemove(id, out _);
    }

    private sealed class TrackedRequest(string name)
    {
        internal volatile string Stage = "", Aborted = "";

        public override string ToString() => $"{name}: {Stage}{Aborted}";
    }

    private static readonly ConcurrentDictionary<string, Tracked> s_tracked = new();

    internal static IDisposable Track(ConnectionContext connection)
    {
        var tracked = new Tracked(connection.ConnectionId, connection.LocalEndPoint);
        connection.ConnectionClosed.Register(static state => ((Tracked)state!).Closed = ((Tracked)state).At, tracked);
        try { s_tracked[connection.ConnectionId] = tracked; }
        catch
        {
            tracked.Dispose();
            throw;
        }
        return tracked;
    }

    /// <summary>Records what a request is waiting for.</summary>
    private static Action<string> TrackRequest(HttpContext context)
    {
        if (!s_tracked.TryGetValue(context.Connection.Id, out Tracked? tracked))
            return static _ => { };
        string id = context.TraceIdentifier;
        var request = new TrackedRequest($"{context.Request.Protocol} {context.Request.Path}{context.Request.QueryString}");
        context.Response.OnCompleted(() =>
        {
            tracked.Requests.TryRemove(id, out _);
            return Task.CompletedTask;
        });
        context.RequestAborted.Register(() => request.Aborted = $" [aborted after {tracked.At}]");
        tracked.Requests[id] = request;
        return stage => request.Stage = $"{stage} since {tracked.At}";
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
            bool settled = stats.Connections <= 1 && stats.TransportResidue == null && (baseline == null || stats.Descriptors <= baseline.Descriptors + 5);
            if (settled)
                return stats;
            if (Environment.TickCount64 > deadline)
            {
                Fail($"30 s after the last client left: {stats.Connections - 1} connections and {stats.Descriptors} descriptors (reference: {baseline?.Descriptors}); {stats.TransportResidue}\n  {string.Join("\n  ", stats.Open)}");
                return stats;
            }
            await Task.Delay(200);
        }
    }

    // ── Clients ──

    private static async Task ClientAsync(int index, int kind, int round, string host, int port, CancellationToken stop)
    {
        var random = new Random(HashCode.Combine(index, round));
        Func<Random, string, int, CancellationToken, Task> play = kind switch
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
                if (kind < Kinds)
                    Interlocked.Increment(ref s_checkedByKind[kind]);
            }
            catch (Exception ex)
            {
                if (s_stopping)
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
        if (version == HttpVersion.Version20)
            handler.InitialHttp2StreamWindowSize = s_http2Window;
        return new HttpClient(handler)
        {
            BaseAddress = new Uri($"{(tls ? "https" : "http")}://{host}:{port}"),
            DefaultRequestVersion = version,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Timeout = Timeout.InfiniteTimeSpan, // each exchange has its own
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
        using var patience = new CancellationTokenSource(s_patience);
        CancellationToken limit = patience.Token;
        int size = random.Next(4) switch { 0 => random.Next(200), 1 => random.Next(20_000), 2 => random.Next(200_000), _ => random.Next(2_000_000) };
        int content = random.Next();
        switch (random.Next(5))
        {
            case 0:
                if (await http.GetStringAsync("/plaintext", limit) != "Hello, World!")
                    Fail("plaintext differs");
                break;
            case 1:
            case 2:
                await CheckBytesAsync(
                    await http.GetStreamAsync($"/bytes?n={size}&c={content}{(random.Next(3) == 0 ? "&slow=1" : "")}", limit), content, size, limit);
                break;
            case 3:
                byte[] body = Content(content, 0, size);
                using (HttpResponseMessage response = await http.PostAsync("/hash", new ByteArrayContent(body), limit))
                {
                    if (await response.Content.ReadAsStringAsync(limit) != Convert.ToHexString(SHA256.HashData(body)))
                        Fail($"the hash of an upload of {size} bytes differs");
                }
                break;
            default:
                // Gives up in the middle of the response.
                using (HttpResponseMessage response = await http.GetAsync($"/bytes?n=3000000&c={content}", HttpCompletionOption.ResponseHeadersRead, limit))
                {
                    var some = new byte[random.Next(1, 100_000)];
                    await (await response.Content.ReadAsStreamAsync(limit)).ReadExactlyAsync(some, limit);
                    if (!some.AsSpan().SequenceEqual(Content(content, 0, some.Length)))
                        Fail("the beginning of an abandoned response differs");
                }
                break;
        }
        Interlocked.Increment(ref s_checked);
    }

    private static async Task CheckBytesAsync(Stream stream, int content, int size, CancellationToken limit)
    {
        await using (stream)
        {
            var buffer = new byte[16 * 1024];
            int position = 0, read;
            while ((read = await stream.ReadAsync(buffer, limit)) > 0)
            {
                int same = buffer.AsSpan(0, read).CommonPrefixLength(Content(content, position, read));
                if (same != read)
                {
                    Fail($"byte {position + same} of {size} differs");
                    return;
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
        using var patience = new CancellationTokenSource(s_patience);
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://{host}:{port}/ws"), patience.Token);
        for (int i = random.Next(1, 200); i > 0 && !stop.IsCancellationRequested; i--)
        {
            patience.CancelAfter(s_patience);
            byte[] message = Content(random.Next(), 0, random.Next(1, 40_000));
            // Sends and receives at the same time: a large message does not fit into the buffers on the way.
            Task send = socket.SendAsync(message, WebSocketMessageType.Binary, endOfMessage: true, patience.Token);
            var echo = new byte[message.Length + 1];
            int received = 0;
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(new ArraySegment<byte>(echo, received, echo.Length - received), patience.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                    throw new IOException("closed by the server");
                received += result.Count;
            }
            while (!result.EndOfMessage && received < echo.Length);
            await send;
            if (result.MessageType != WebSocketMessageType.Binary || !echo.AsSpan(0, received).SequenceEqual(message))
                Fail("a WebSocket echo differs");
            Interlocked.Increment(ref s_checked);
        }
        if (random.Next(3) == 0)
            socket.Abort();
        else
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, patience.Token);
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

    /// <summary>Bytes that say which content they belong to and where they are in it.</summary>
    private static byte[] Content(int content, int position, int length)
    {
        var bytes = new byte[length];
        FillContent(bytes, content, position);
        return bytes;
    }

    private static void FillContent(Span<byte> bytes, int content, int position)
    {
        ulong word = 0;
        for (int i = 0; i < bytes.Length; i++, position++)
        {
            if (i == 0 || position % 8 == 0)
            {
                // SplitMix64
                word = ((ulong)(uint)content << 32 | (uint)(position / 8)) * 0x9E3779B97F4A7C15;
                word = (word ^ word >> 30) * 0xBF58476D1CE4E5B9;
                word ^= word >> 27;
            }
            bytes[i] = (byte)(word >> position % 8 * 8);
        }
    }

    private static readonly ConcurrentDictionary<string, long> s_transport = new();
    private static readonly MeterListener s_transportMeter = ListenToTransport();

    private static MeterListener ListenToTransport()
    {
        var listener = new MeterListener
        {
            InstrumentPublished = static (instrument, self) =>
            {
                if (instrument.Meter.Name == "Kestrel.Transport.IoUring")
                    self.EnableMeasurementEvents(instrument);
            },
        };
        listener.SetMeasurementEventCallback<long>(static (instrument, value, _, _) => s_transport[instrument.Name] = value);
        listener.SetMeasurementEventCallback<int>(static (instrument, value, _, _) => s_transport[instrument.Name] = value);
        listener.Start();
        return listener;
    }

    private static long s_requests;

    internal static async Task HandleAsync(HttpContext context, Func<int> connections)
    {
        Interlocked.Increment(ref s_requests);
        Action<string> at = TrackRequest(context);
        at("started");
        try { await HandleAsync(context, context.Response, connections, at); }
        catch (Exception ex) { at($"failed with {ex.GetType().Name}"); throw; }
        at("handled");
    }

    private static async Task HandleAsync(HttpContext context, HttpResponse response, Func<int> connections, Action<string> at)
    {
        switch (context.Request.Path.Value)
        {
            case "/plaintext":
                await response.WriteAsync("Hello, World!");
                break;
            case "/bytes":
                int size = int.Parse(context.Request.Query["n"]!), content = int.Parse(context.Request.Query["c"].FirstOrDefault() ?? "0");
                bool slow = context.Request.Query.ContainsKey("slow");
                response.ContentLength = size;
                // Clients that leave early must not cost more than others: writing goes on without an error, and 20 MB take a while to compute.
                for (int sent = 0; sent < size && !context.RequestAborted.IsCancellationRequested;)
                {
                    int piece = Math.Min(size - sent, slow ? 1 + Random.Shared.Next(60_000) : 400_000);
                    byte[] bytes = ArrayPool<byte>.Shared.Rent(piece);
                    try
                    {
                        FillContent(bytes.AsSpan(0, piece), content, sent);
                        at($"write at {sent} of {size}");
                        await response.Body.WriteAsync(bytes.AsMemory(0, piece), context.RequestAborted);
                    }
                    finally
                    {
                        // At once, so that memory the transport still sends from would show up as wrong bytes.
                        ArrayPool<byte>.Shared.Return(bytes);
                    }
                    sent += piece;
                    if (!slow)
                        continue;
                    at($"flush at {sent} of {size}");
                    await response.Body.FlushAsync(context.RequestAborted);
                    if (Random.Shared.Next(4) == 0)
                        await Task.Delay(1, context.RequestAborted);
                }
                break;
            case "/hash":
                using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    var buffer = new byte[10_000];
                    int read;
                    at("read");
                    while ((read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
                        hash.AppendData(buffer, 0, read);
                    at("answer");
                    await response.WriteAsync(Convert.ToHexString(hash.GetHashAndReset()));
                }
                break;
            case "/ws" when context.WebSockets.IsWebSocketRequest:
                using (WebSocket socket = await context.WebSockets.AcceptWebSocketAsync())
                {
                    var buffer = new byte[4096];
                    while (true)
                    {
                        at("receive");
                        WebSocketReceiveResult result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), context.RequestAborted);
                        if (result.MessageType == WebSocketMessageType.Close)
                            break;
                        at("send");
                        await socket.SendAsync(buffer.AsMemory(0, result.Count), result.MessageType, result.EndOfMessage, context.RequestAborted);
                    }
                    at("close");
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                }
                break;
            case "/stats":
                GC.Collect();
                s_transportMeter.RecordObservableInstruments();
                using (Process self = Process.GetCurrentProcess())
                {
                    await response.WriteAsync(JsonSerializer.Serialize(new Stats(
                        connections(),
                        Directory.GetFiles("/proc/self/fd").Length,
                        self.Threads.Count,
                        self.WorkingSet64 >> 20,
                        GC.GetTotalMemory(false) >> 20,
                        Volatile.Read(ref s_requests),
                        new(s_transport),
                        [.. s_tracked.Values.Select(static tracked => tracked.ToString()).Take(20)])));
                }
                break;
            default:
                response.StatusCode = StatusCodes.Status404NotFound;
                break;
        }
    }
}
