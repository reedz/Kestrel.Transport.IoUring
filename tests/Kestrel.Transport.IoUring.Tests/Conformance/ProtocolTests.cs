using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Kestrel.Transport.IoUring.Tests.Conformance;

/// <summary>
/// What sits on top of the transport in a real server: TLS 1.2 and 1.3, HTTP/2 and WebSockets, on every transport kind.
/// All of it takes its memory from the transport's pool, which here reports any use after return.
/// </summary>
public class ProtocolTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private static readonly X509Certificate2 Certificate = CreateCertificate();

    public static TheoryData<TransportKind, SslProtocols> TlsVersions()
    {
        var data = new TheoryData<TransportKind, SslProtocols>();
        foreach (TransportKind kind in Enum.GetValues<TransportKind>())
        {
            data.Add(kind, SslProtocols.Tls12);
            data.Add(kind, SslProtocols.Tls13);
        }
        return data;
    }

    [Theory, MemberData(nameof(TlsVersions))]
    public async Task Tls_BodiesSurviveBothWays_OnKeepAliveAndOnNewConnections(TransportKind kind, SslProtocols protocol)
    {
        if (TransportHarness.Skips(kind)) return;
        await using var server = await Server.StartAsync(kind);
        byte[] upload = Bytes(700_001);
        using (var client = server.Client(HttpVersion.Version11, protocol))
        {
            for (int i = 0; i < 3; i++)
                (await PostAsync(client, "/hash", upload)).Should().Be(Hash(upload));
            (await client.GetByteArrayAsync("/large").WaitAsync(Limit)).Should().Equal(Server.Large);
        }

        // Handshake churn: a new connection for every request.
        await Parallel.ForEachAsync(Enumerable.Range(0, 48), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (_, _) =>
        {
            using var client = server.Client(HttpVersion.Version11, protocol);
            client.DefaultRequestHeaders.ConnectionClose = true;
            (await client.GetStringAsync("/tls").WaitAsync(Limit)).Should().Be(protocol.ToString());
        });
    }

    [Theory, MemberData(nameof(TransportHarness.All), MemberType = typeof(TransportHarness))]
    public async Task Http2_ManyStreamsOnOneConnection_KeepTheirBodies_AndAResetStreamHarmsNoOther(TransportKind kind)
    {
        if (TransportHarness.Skips(kind)) return;
        await using var server = await Server.StartAsync(kind);
        using var client = server.Client(HttpVersion.Version20, SslProtocols.None);

        Task[] streams = Enumerable.Range(0, 40).Select(async i =>
        {
            switch (i % 4)
            {
                case 0:
                    (await client.GetByteArrayAsync("/large").WaitAsync(Limit)).Should().Equal(Server.Large);
                    break;
                case 1:
                    byte[] upload = Bytes(120_000 + i);
                    (await PostAsync(client, "/hash", upload)).Should().Be(Hash(upload));
                    break;
                case 2:
                    // Disposing an unfinished response resets its stream.
                    using (var response = await client.GetAsync("/large", HttpCompletionOption.ResponseHeadersRead).WaitAsync(Limit))
                        (await (await response.Content.ReadAsStreamAsync()).ReadAsync(new byte[100])).Should().BeGreaterThan(0);
                    break;
                default:
                    (await client.GetStringAsync("/connection").WaitAsync(Limit)).Should().NotBeEmpty();
                    break;
            }
        }).ToArray();
        await Task.WhenAll(streams);

        string first = await client.GetStringAsync("/connection").WaitAsync(Limit);
        (await client.GetStringAsync("/connection").WaitAsync(Limit)).Should().Be(first, "the connection is still in use");
    }

    [Theory, MemberData(nameof(TransportHarness.All), MemberType = typeof(TransportHarness))]
    public async Task WebSocket_EchoesMessagesOfEverySize_AndClosesCleanly(TransportKind kind)
    {
        if (TransportHarness.Skips(kind)) return;
        await using var server = await Server.StartAsync(kind);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using var socket = new ClientWebSocket();
            socket.Options.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
            using var timeout = new CancellationTokenSource(Limit);
            await socket.ConnectAsync(new Uri($"wss://127.0.0.1:{server.Port}/ws"), timeout.Token);
            foreach (int size in new[] { 0, 1, 125, 126, 4096, 65_535, 65_536, 200_000 })
            {
                byte[] message = Bytes(size);
                await socket.SendAsync(message, WebSocketMessageType.Binary, endOfMessage: true, timeout.Token);
                var received = new byte[size + 1];
                int count = 0;
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(received.AsMemory(count), timeout.Token);
                    count += result.Count;
                }
                while (!result.EndOfMessage);
                received.AsSpan(0, count).SequenceEqual(message).Should().BeTrue($"the {size}-byte message comes back unchanged");
            }
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
            socket.State.Should().Be(WebSocketState.Closed);
        }));
    }

    [Theory, MemberData(nameof(TransportHarness.All), MemberType = typeof(TransportHarness))]
    public async Task ClientsThatBreakOffTheHandshake_DoNotHarmTheListener(TransportKind kind)
    {
        if (TransportHarness.Skips(kind)) return;
        await using var server = await Server.StartAsync(kind);
        for (int i = 0; i < 24; i++)
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, server.Port);
            if (i % 3 != 0)
                await socket.SendAsync("not a TLS client"u8.ToArray());
            if (i % 2 == 0)
                socket.LingerState = new LingerOption(true, 0);
        }

        using var client = server.Client(HttpVersion.Version11, SslProtocols.None);
        (await client.GetByteArrayAsync("/large").WaitAsync(Limit)).Should().Equal(Server.Large);
    }

    [Theory, MemberData(nameof(TransportHarness.All), MemberType = typeof(TransportHarness))]
    public async Task GracefulStop_LetsAResponseInProgressFinish(TransportKind kind)
    {
        if (TransportHarness.Skips(kind)) return;
        await using var server = await Server.StartAsync(kind);
        // HTTP/1.1: unlike HTTP/2 it has no way to tell the client in advance.
        using var client = server.Client(HttpVersion.Version11, SslProtocols.None);
        using var response = await client.GetAsync("/slow", HttpCompletionOption.ResponseHeadersRead).WaitAsync(Limit);
        Task stop = server.StopAsync();
        await Task.Delay(100);
        stop.IsCompleted.Should().BeFalse("a request is still running");
        server.ReleaseSlow();
        (await response.Content.ReadAsStringAsync().WaitAsync(Limit)).Should().Be("first second");
        await stop.WaitAsync(Limit);
    }

    private static async Task<string> PostAsync(HttpClient client, string path, byte[] body)
    {
        using var response = await client.PostAsync(path, new ByteArrayContent(body)).WaitAsync(Limit);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadAsStringAsync();
    }

    private static byte[] Bytes(int length)
    {
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        return bytes;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
    }

    private sealed class Server : IAsyncDisposable
    {
        public static readonly byte[] Large = Bytes(1_500_000);

        private readonly WebApplication _app;
        private readonly PoisoningMemoryPool? _pool;
        private readonly TaskCompletionSource _releaseSlow;

        private Server(WebApplication app, PoisoningMemoryPool? pool, TaskCompletionSource releaseSlow)
        {
            _app = app;
            _pool = pool;
            _releaseSlow = releaseSlow;
        }

        public int Port => new Uri(_app.Urls.Single()).Port;

        public Task StopAsync() => _app.StopAsync();

        public void ReleaseSlow() => _releaseSlow.TrySetResult();

        public HttpClient Client(Version version, SslProtocols protocols) => new(new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 1,
            SslOptions =
            {
                EnabledSslProtocols = protocols,
                RemoteCertificateValidationCallback = static (_, _, _, _) => true,
            },
        })
        {
            BaseAddress = new Uri($"https://127.0.0.1:{Port}"),
            DefaultRequestVersion = version,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };

        public static async Task<Server> StartAsync(TransportKind kind)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrelHttpsConfiguration();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen =>
            {
                listen.Protocols = HttpProtocols.Http1AndHttp2;
                listen.UseHttps(Certificate);
            }));
            PoisoningMemoryPool? pool = null;
            if (kind != TransportKind.Sockets)
            {
                builder.WebHost.UseIoUring(options =>
                {
                    options.RequireIoUring = true;
                    options.UnsafeInlineScheduling = kind == TransportKind.Inline;
                    options.ThreadCount = kind == TransportKind.TwoRings ? 2 : 1;
                    TestTransport.ApplyLane(options);
                });
                pool = new PoisoningMemoryPool();
                builder.Services.AddSingleton<IMemoryPoolFactory<byte>>(new TransportHarness.SinglePool(pool));
            }

            var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            WebApplication app = builder.Build();
            app.UseWebSockets();
            app.MapGet("/large", () => Results.Bytes(Large));
            app.MapGet("/tls", (HttpContext context) =>
                context.Features.Get<Microsoft.AspNetCore.Connections.Features.ITlsHandshakeFeature>()!.Protocol.ToString());
            app.MapGet("/connection", (HttpContext context) => context.Connection.Id);
            app.MapPost("/hash", async (HttpContext context) =>
                await context.Response.WriteAsync(Convert.ToHexString(await SHA256.HashDataAsync(context.Request.Body))));
            app.MapGet("/slow", async (HttpContext context) =>
            {
                await context.Response.WriteAsync("first ");
                await context.Response.Body.FlushAsync();
                await releaseSlow.Task;
                await context.Response.WriteAsync("second");
            });
            app.Map("/ws", async (HttpContext context) =>
            {
                using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
                var buffer = new byte[10_000];
                while (true)
                {
                    var result = await socket.ReceiveAsync(buffer.AsMemory(), CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                        return;
                    }
                    await socket.SendAsync(buffer.AsMemory(0, result.Count), result.MessageType, result.EndOfMessage, CancellationToken.None);
                }
            });
            await app.StartAsync();
            return new Server(app, pool, releaseSlow);
        }

        public async ValueTask DisposeAsync()
        {
            _releaseSlow.TrySetResult();
            await _app.DisposeAsync().AsTask().WaitAsync(Limit);
            if (_pool is { } pool)
            {
                pool.Verify().Take(3).Should().BeEmpty();
                await TransportHarness.WaitUntilAsync(() => pool.Outstanding == 0, "TLS, HTTP and the transport returned every block");
            }
        }
    }
}
