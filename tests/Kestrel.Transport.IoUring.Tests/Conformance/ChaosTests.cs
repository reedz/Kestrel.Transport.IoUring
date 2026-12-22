using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net.Sockets;
using FluentAssertions;
using Kestrel.Transport.IoUring.Tests.Integration;
using Kestrel.Transport.IoUring.Transport;
using Microsoft.AspNetCore.Connections;
using Xunit;
using static Kestrel.Transport.IoUring.Tests.Conformance.TransportHarness;

namespace Kestrel.Transport.IoUring.Tests.Conformance;

/// <summary>
/// Many connections, each following a random script: resets, aborts, half-closes, slow and early-stopping readers, odd
/// chunk sizes, over random ring and buffer sizes. Every byte is a function of its connection, direction and position, so
/// bytes that are lost, repeated or belong to another connection are found. Afterwards nothing may be left behind.
/// <para>
/// <c>CHAOS_SECONDS</c> sets the length (default 2 per case), <c>CHAOS_SEED</c> repeats a run; a failure reports its seed.
/// </para>
/// </summary>
[Collection(ProcessWideResourcesCollection.Name)]
public class ChaosTests
{
    private static readonly double Seconds =
        double.TryParse(Environment.GetEnvironmentVariable("CHAOS_SECONDS"), out double s) ? s : 2;
    private static readonly int Seed =
        int.TryParse(Environment.GetEnvironmentVariable("CHAOS_SEED"), out int s) ? s : Random.Shared.Next();

    [Theory, MemberData(nameof(All), MemberType = typeof(TransportHarness))]
    public async Task RandomConnections_NeverMixBytes_AndLeaveNothingBehind(TransportKind kind)
    {
        if (Skips(kind)) return;
        long deadline = Environment.TickCount64 + (long)(Seconds * 1000);
        for (int round = 0; round == 0 || Environment.TickCount64 < deadline; round++)
        {
            int seed = unchecked(Seed + round * 7919);
            try
            {
                await RunAsync(kind, new Random(seed), Math.Min(deadline, Environment.TickCount64 + 2000));
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"CHAOS_SEED={seed} ({kind}): {ex.Message}", ex);
            }
        }
    }

    private static async Task RunAsync(TransportKind kind, Random random, long deadline)
    {
        var budget = new ReceiveBudget(64 * 1024 * 1024);
        string setup = "";
        string[] descriptorsBefore = Descriptors();
        var t = await StartAsync(
            kind,
            o =>
            {
                o.RingSize = Pick(random, 2, 8, 1024);
                o.BufferRingSize = Pick(random, 2, 16, 1024);
                o.ReceiveBufferSize = Pick(random, 61, 2048, 10_000);
                o.EnableRegisteredFiles = random.Next(4) == 0;
                o.AcceptQueueCapacity = Pick(random, 1, 1024);
                o.MaxConnections = 256;
                o.ReceiveBudget = budget;
                setup = $"ring={o.RingSize} buffers={o.BufferRingSize}x{o.ReceiveBufferSize} files={o.EnableRegisteredFiles} queue={o.AcceptQueueCapacity}";
            },
            o =>
            {
                o.MaxReadBufferSize = Pick(random, 4096, 64 * 1024, 1024 * 1024);
                o.MaxWriteBufferSize = Pick(random, 4096, 64 * 1024);
            });
        var failures = new ConcurrentQueue<string>();
        var active = new ConcurrentDictionary<object, Func<string>>();
        try
        {
            var servers = new ConcurrentBag<Task>();
            int serverSeed = random.Next();
            using var stopAccepting = new CancellationTokenSource();
            Task acceptLoop = Task.Run(async () =>
            {
                try
                {
                    while (await t.Listener.AcceptAsync(stopAccepting.Token) is { } connection)
                    {
                        var script = new Random(Interlocked.Increment(ref serverSeed));
                        servers.Add(Task.Run(() => ServeAsync(connection, script, failures, active)));
                    }
                }
                catch (OperationCanceledException)
                {
                }
            });
            int nextId = 0;
            int clientSeed = random.Next();
            Task[] clients = Enumerable.Range(0, 24).Select(worker => Task.Run(async () =>
            {
                do
                {
                    int id = Interlocked.Increment(ref nextId);
                    await RunClientAsync(t, id, new Random(unchecked(clientSeed + id)), failures, active);
                }
                while (Environment.TickCount64 < deadline);
            })).ToArray();
            await Task.WhenAll(clients).WaitAsync(TimeSpan.FromSeconds(60));
            await Task.WhenAll(servers).WaitAsync(TimeSpan.FromSeconds(60));
            stopAccepting.Cancel();
            await acceptLoop.WaitAsync(Limit);
            // And the ones accepted while waiting.
            await Task.WhenAll(servers).WaitAsync(TimeSpan.FromSeconds(60));
        }
        catch (Exception ex)
        {
            failures.Enqueue($"{ex.GetType().Name}: {ex.Message} Still active: {string.Join(" | ", active.Values.Take(4).Select(static describe => describe()))}");
        }

        await t.DisposeAsync();
        failures.Take(5).Should().BeEmpty(setup);
        if (t.Pool is { } pool)
        {
            pool.Verify().Take(5).Should().BeEmpty(setup);
            pool.Outstanding.Should().Be(0, setup);
            budget.Used.Should().Be(0, setup);
        }
        try
        {
            await WaitUntilAsync(() => Descriptors().Length <= descriptorsBefore.Length + 2, "descriptors are back");
        }
        catch (TimeoutException)
        {
            var added = Descriptors().CountBy(static target => target).ToDictionary();
            foreach (string target in descriptorsBefore)
                added[target] = added.GetValueOrDefault(target) - 1;
            throw new InvalidOperationException($"descriptors left behind ({setup}): " +
                string.Join(", ", added.Where(static pair => pair.Value > 0).Select(static pair => $"{pair.Key} x{pair.Value}")));
        }
    }

    private static string TcpState(IoUringConnection connection) => TcpState((System.Net.IPEndPoint)connection.RemoteEndPoint!);

    /// <summary>Both ends of a loopback connection, as the kernel sees them.</summary>
    private static string TcpState(System.Net.IPEndPoint clientEndPoint)
    {
        string port = clientEndPoint.Port.ToString("X4");
        return string.Join(" / ", File.ReadLines("/proc/net/tcp").Where(line => line.Contains($":{port} ", StringComparison.Ordinal)).Select(line => line[..60].Trim()));
    }

    private static string Describe(ConnectionContext connection) => connection is IoUringConnection c
        ? $"shutdown={c.ShutdownApplied} receive(ended={c.ReceiveEnded} inFlight={c.HasRecvInFlight} cancel={c.RecvCancelPending} " +
          $"paused={c.RecvRearmPending} eof={c.ReceiveEofPending} canArm={c.CanArmReceive}) send(done={c.SendLoopCompleted} inFlight={c.HasSendInFlight}) arms={c.RecvEpoch} reset={c.ShutdownResets}"
        : "";

    private static T Pick<T>(Random random, params T[] values) => values[random.Next(values.Length)];

    private static string[] Descriptors() => Directory.GetFileSystemEntries("/proc/self/fd")
        .Select(static fd =>
        {
            try { return System.Text.RegularExpressions.Regex.Replace(new FileInfo(fd).LinkTarget ?? "?", @"\d+", "N"); }
            catch (IOException) { return "?"; }
        })
        // Loading an assembly opens files as well; only what a transport opens counts.
        .Where(static target => target.StartsWith("socket:", StringComparison.Ordinal) || target.StartsWith("anon_inode:", StringComparison.Ordinal))
        .ToArray();

    private static byte Pattern(int id, bool fromServer, long position) =>
        (byte)(position * 31 + position / 251 + id * 17 + (fromServer ? 101 : 0));

    private static void Fill(Span<byte> span, int id, bool fromServer, long position)
    {
        for (int i = 0; i < span.Length; i++)
            span[i] = Pattern(id, fromServer, position + i);
    }

    private static string? Check(ReadOnlySpan<byte> span, int id, bool fromServer, long position)
    {
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] != Pattern(id, fromServer, position + i))
                return $"connection {id}, {(fromServer ? "response" : "request")} byte {position + i} is wrong";
        }
        return null;
    }

    // ── Server side: the application ──

    private static async Task ServeAsync(
        ConnectionContext connection, Random random, ConcurrentQueue<string> failures, ConcurrentDictionary<object, Func<string>> active)
    {
        string stage = "waiting for the id";
        active[connection] = () => $"server {stage}; {Describe(connection)}";
        int readerSeed = random.Next();
        long writeLimit = Pick(random, 0L, 100L, 30_000L, 400_000L);
        int ending = random.Next(10);
        bool stopReadingEarly = random.Next(6) == 0;
        Task reader = Task.CompletedTask;
        try
        {
            var idKnown = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            reader = ReadRequestAsync(connection.Transport.Input, new Random(readerSeed), stopReadingEarly, idKnown, failures);
            int id = await idKnown.Task;
            stage = "writing";
            if (id != 0)
                await WriteResponseAsync(connection.Transport.Output, random, id, writeLimit);
            stage = $"ending {ending}";
            switch (ending)
            {
                case 0: connection.Abort(new ConnectionAbortedException("chaos")); break;
                case 1: connection.Abort(null!); break;
                case 2: connection.Transport.Output.Complete(); break;
                // The client may be waiting for us to end the connection, so not for ever.
                case 3: await Task.WhenAny(reader, Task.Delay(100)); break;
            }
        }
        catch (Exception ex) when (IsExpected(ex))
        {
        }
        catch (Exception ex)
        {
            failures.Enqueue($"server: {ex}");
        }

        // Disposal returns the input's blocks to the pool, so the application must have stopped looking at them.
        stage = "stopping the reader";
        for (int i = 0; await Task.WhenAny(reader, Task.Delay(5)) != reader; i++)
        {
            connection.Transport.Input.CancelPendingRead();
            if (i == 800)
                failures.Enqueue($"server: the reader did not stop; {Describe(connection)}");
        }
        stage = "disposing";
        Task disposal = connection.DisposeAsync().AsTask();
        if (await Task.WhenAny(disposal, Task.Delay(TimeSpan.FromSeconds(8))) != disposal)
        {
            string state = Describe(connection);
            // Which nudge helps tells where it is stuck: the loop asleep with work pending, or the request in the kernel.
            connection.Abort(new ConnectionAbortedException("chaos timeout"));
            string cure = await Task.WhenAny(disposal, Task.Delay(2000)) == disposal ? "waking the loop finished it" : "waking the loop did not help";
            if (!disposal.IsCompleted && connection is IoUringConnection stuck)
            {
                Native.Libc.shutdown(stuck.SocketFd, Native.IoUringConstants.SHUT_RDWR);
                cure += await Task.WhenAny(disposal, Task.Delay(2000)) == disposal ? ", shutdown() did" : ", shutdown() neither";
                if (!disposal.IsCompleted)
                    cure += $"; tcp state: {TcpState(stuck)}";
            }
            failures.Enqueue($"server: DisposeAsync did not complete; {state}; {cure}");
        }
        active.TryRemove(connection, out _);
    }

    private static async Task ReadRequestAsync(
        PipeReader input, Random random, bool stopEarly, TaskCompletionSource<int> idKnown, ConcurrentQueue<string> failures)
    {
        long position = 0;
        int id = 0;
        try
        {
            while (true)
            {
                ReadResult result = await input.ReadAsync();
                var buffer = result.Buffer;
                if (id == 0)
                {
                    if (buffer.Length < 4)
                    {
                        input.AdvanceTo(buffer.Start, buffer.End);
                        if (result.IsCompleted || result.IsCanceled)
                            return;
                        continue;
                    }
                    var header = new byte[4];
                    System.Buffers.BuffersExtensions.CopyTo(buffer.Slice(0, 4), header);
                    id = BinaryPrimitives.ReadInt32LittleEndian(header);
                    buffer = buffer.Slice(4);
                    idKnown.TrySetResult(id);
                }

                if (random.Next(8) == 0)
                    await Task.Delay(random.Next(8));
                foreach (ReadOnlyMemory<byte> segment in buffer)
                {
                    if (Check(segment.Span, id, fromServer: false, position) is { } wrong)
                    {
                        failures.Enqueue(wrong);
                        return;
                    }
                    position += segment.Length;
                }
                input.AdvanceTo(buffer.End);
                if (result.IsCompleted || result.IsCanceled)
                    return;
                if (stopEarly && position > 5000)
                {
                    input.Complete();
                    return;
                }
            }
        }
        catch (Exception ex) when (IsExpected(ex))
        {
        }
        finally
        {
            idKnown.TrySetResult(0);
        }
    }

    private static async Task WriteResponseAsync(PipeWriter output, Random random, int id, long limit)
    {
        for (long position = 0; position < limit;)
        {
            int length = (int)Math.Min(limit - position, Pick(random, 1, 700, 4096, 4097, 50_000));
            // Fill the lease in two steps, with a pause: another owner of the same block would show.
            for (int done = 0; done < length;)
            {
                Memory<byte> memory = output.GetMemory();
                int part = Math.Min(memory.Length, length - done);
                Fill(memory.Span[..(part / 2)], id, fromServer: true, position + done);
                if (random.Next(16) == 0)
                    await Task.Yield();
                Fill(memory.Span[(part / 2)..part], id, fromServer: true, position + done + part / 2);
                output.Advance(part);
                done += part;
            }
            position += length;
            FlushResult flush = await output.FlushAsync();
            if (flush.IsCompleted || flush.IsCanceled)
                return;
        }
    }

    private static bool IsExpected(Exception ex) =>
        ex is ConnectionResetException or ConnectionAbortedException or SocketException or OperationCanceledException;

    // ── Client side: the peer ──

    private static async Task RunClientAsync(
        TransportHarness t, int id, Random random, ConcurrentQueue<string> failures, ConcurrentDictionary<object, Func<string>> active)
    {
        string stage = "connecting";
        active[id] = () => $"client {id} {stage}";
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        if (random.Next(3) == 0)
            client.ReceiveBufferSize = 4096;
        try
        {
            using (var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                try
                {
                    await client.ConnectAsync((System.Net.IPEndPoint)t.Listener.EndPoint, connectTimeout.Token);
                }
                catch (OperationCanceledException)
                {
                    // The listen queue overflowed and the kernel is retrying the handshake ever more slowly.
                    active.TryRemove(id, out _);
                    return;
                }
            }
            long requestLimit = Pick(random, 0L, 10L, 20_000L, 300_000L);
            int ending = random.Next(6);
            int senderSeed = random.Next();
            stage = "receiving";
            Task sender = SendRequestAsync(client, new Random(senderSeed), id, requestLimit, ending);
            var buffer = new byte[Pick(random, 100, 9000, 70_000)];
            long position = 0;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (true)
            {
                int received = await client.ReceiveAsync(buffer, timeout.Token);
                if (received == 0)
                    break;
                if (Check(buffer.AsSpan(0, received), id, fromServer: true, position) is { } wrong)
                {
                    failures.Enqueue(wrong);
                    break;
                }
                position += received;
                if (random.Next(10) == 0)
                    await Task.Delay(random.Next(5), timeout.Token);
            }
            stage = "waiting for its sender";
            client.Close();
            await sender;
        }
        catch (OperationCanceledException)
        {
            string server = active.Where(pair => pair.Key is ConnectionContext c && Equals(c.RemoteEndPoint, client.LocalEndPoint)).Select(static pair => pair.Value()).FirstOrDefault()
                ?? "is not serving it";
            failures.Enqueue($"client {id}: the server never ended the connection; {stage}, tcp {TcpState((System.Net.IPEndPoint)client.LocalEndPoint!)}; the server {server}");
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
        }
        active.TryRemove(id, out _);
    }

    private static async Task SendRequestAsync(Socket client, Random random, int id, long limit, int ending)
    {
        try
        {
            var header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, id);
            await client.SendAsync(header);
            for (long position = 0; position < limit;)
            {
                var chunk = new byte[Math.Min(limit - position, Pick(random, 1, 1500, 2048, 60_000))];
                Fill(chunk, id, fromServer: false, position);
                for (int sent = 0; sent < chunk.Length;)
                    sent += await client.SendAsync(chunk.AsMemory(sent));
                position += chunk.Length;
                if (random.Next(10) == 0)
                    await Task.Delay(random.Next(4));
            }

            if (ending == 0)
            {
                await Task.Delay(random.Next(10));
                client.LingerState = new LingerOption(true, 0);
                client.Close();
            }
            else if (ending <= 3)
            {
                client.Shutdown(SocketShutdown.Send);
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
        }
    }
}
