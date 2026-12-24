using System.Net;
using System.Runtime;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Kestrel.Transport.IoUring.Transport;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Kestrel.Transport.IoUring.Benchmarks;

/// <summary>What a server process reports about itself once it is ready, so that a run can prove what it measured.</summary>
public sealed record ServerInfo(
    string Transport, int Rings, uint SetupFlags, bool BufferRing, bool RegisteredFiles, string Runtime, bool ServerGc, int Processors);

/// <summary>The server under test: one endpoint, one transport, the same application for all of them.</summary>
public static class BenchServer
{
    internal const string ReadyPrefix = "READY ";

    /// <summary>
    /// Transport arms: <c>sockets</c>, <c>iouring</c> (the library's defaults) and variants separated by '+', for example
    /// <c>iouring+inline+defer+rings2</c>.
    /// </summary>
    public static Task RunAsync(string arm, int port, bool tls, IPAddress address) =>
        RunAsync(
            arm,
            options => Listen(options, address, port, tls),
            HandleAsync);

    /// <summary>The server of <see cref="Soak"/>: HTTP on one port and TLS on the next, and warnings go to standard output.</summary>
    public static Task RunSoakAsync(string arm, int port)
    {
        int connections = 0;
        return RunAsync(
            arm,
            options =>
            {
                options.ConfigureEndpointDefaults(listen => listen.Use(next => async connection =>
                {
                    Interlocked.Increment(ref connections);
                    try
                    {
                        using IDisposable tracked = Soak.Track(connection);
                        await next(connection);
                    }
                    finally { Interlocked.Decrement(ref connections); }
                }));
                Listen(options, IPAddress.Any, port, tls: false);
                Listen(options, IPAddress.Any, port + 1, tls: true);
            },
            context => Soak.HandleAsync(context, () => Volatile.Read(ref connections)),
            soak: true);
    }

    private static void Listen(KestrelServerOptions options, IPAddress address, int port, bool tls) =>
        options.Listen(address, port, listen =>
        {
            listen.Protocols = tls ? HttpProtocols.Http1AndHttp2 : HttpProtocols.Http1;
            if (tls)
                listen.UseHttps(CreateCertificate());
        });

    private static async Task RunAsync(string arm, Action<KestrelServerOptions> listen, RequestDelegate handle, bool soak = false)
    {
        string[] parts = arm.Split('+');
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        if (soak)
        {
            // What a request handler throws because its client left is not the transport's fault.
            builder.Logging.AddSimpleConsole(options => options.SingleLine = true).SetMinimumLevel(LogLevel.Warning)
                .AddFilter("Microsoft.AspNetCore.Server.Kestrel", LogLevel.Critical);
        }
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = null;
            listen(options);
        });
        switch (parts[0])
        {
            case "sockets":
                if (parts.Skip(1).Any(static variant => variant != "again"))
                    throw new ArgumentException($"Sockets have no variants but 'again', which only names a second arm: '{arm}'.");
                break;
            case "iouring":
                builder.WebHost.UseIoUring(options =>
                {
                    options.RequireIoUring = true;
                    foreach (string variant in parts.Skip(1))
                        Apply(options, variant);
                });
                break;
            default:
                throw new ArgumentException($"Unknown transport '{arm}'.");
        }

        WebApplication app = builder.Build();
        if (soak)
            app.UseWebSockets();
        app.Run(handle);
        await app.StartAsync();
        IoUringBindingInfo? binding = app.Services.GetServices<IConnectionListenerFactory>()
            .OfType<IoUringTransportFactory>().SingleOrDefault()?.Bindings[0];
        var info = new ServerInfo(
            binding is { Mode: IoUringBindingMode.IoUring } ? "iouring" : "sockets",
            binding?.RingCount ?? 0,
            binding?.SetupFlags ?? 0,
            binding?.UsesProvidedBufferRing ?? false,
            parts.Contains("files") && RingsHaveFiles(),
            Environment.Version.ToString(),
            GCSettings.IsServerGC,
            Environment.ProcessorCount);
        Console.WriteLine(ReadyPrefix + JsonSerializer.Serialize(info));
        await app.WaitForShutdownAsync();
    }

    /// <summary>Whether every ring has a table of registered files. The transport goes on without if the kernel refuses it.</summary>
    private static bool RingsHaveFiles()
    {
        string[] rings = [.. Directory.GetFiles("/proc/self/fd").Where(static fd =>
        {
            try { return File.ResolveLinkTarget(fd, false)?.Name.Contains("[io_uring]") == true; }
            catch (IOException) { return false; } // closed in the meantime
        })];
        return rings.Length > 0 && rings.All(static fd => File.ReadLines($"/proc/self/fdinfo/{Path.GetFileName(fd)}")
            .Any(static line => line.StartsWith("UserFiles:", StringComparison.Ordinal) && line.Split('\t', ':')[^1].Trim() != "0"));
    }

    private static void Apply(IoUringTransportOptions options, string variant)
    {
        switch (variant)
        {
            case "inline": options.UnsafeInlineScheduling = true; break;
            case "threadpool": options.UnsafeInlineScheduling = false; break;
            case "defer": options.EnableSingleIssuer = options.EnableDeferTaskRun = true; break;
            case "plain": options.EnableSingleIssuer = options.EnableDeferTaskRun = false; break;
            case "files": options.EnableRegisteredFiles = true; break;
            case "singleaccept": options.EnableMultishotAccept = false; break;
            case "sqpoll": options.EnableSqPoll = true; break;
            case var _ when variant.StartsWith("rings", StringComparison.Ordinal): options.ThreadCount = int.Parse(variant[5..]); break;
            case var _ when variant.StartsWith("recv", StringComparison.Ordinal): options.ReceiveBufferSize = int.Parse(variant[4..]); break;
            default: throw new ArgumentException($"Unknown variant '{variant}'.");
        }
    }

    private static readonly byte[] s_plaintext = "Hello, World!"u8.ToArray();
    private static readonly byte[] s_large = new byte[118_047];
    private static readonly byte[] s_huge = new byte[1_000_000];
    private static readonly byte[] s_hashed = new byte[2 * 1024 * 1024];

    private static async Task HandleAsync(HttpContext context)
    {
        HttpResponse response = context.Response;
        switch (context.Request.Path.Value)
        {
            case "/plaintext":
                response.ContentType = "text/plain";
                response.ContentLength = s_plaintext.Length;
                await response.Body.WriteAsync(s_plaintext);
                break;
            case "/json":
                response.ContentType = "application/json";
                await using (var writer = new Utf8JsonWriter(response.BodyWriter))
                {
                    writer.WriteStartObject();
                    writer.WriteString("message", "Hello, World!");
                    writer.WriteEndObject();
                }
                break;
            case "/async":
                // Leaves the thread that read the request, as a handler waiting for a database does.
                await Task.Yield();
                response.ContentLength = s_plaintext.Length;
                await response.Body.WriteAsync(s_plaintext);
                break;
            case "/page":
                response.ContentLength = 10_000;
                await response.Body.WriteAsync(s_large.AsMemory(0, 10_000));
                break;
            case "/wait":
                await Task.Delay(5);
                response.ContentLength = s_plaintext.Length;
                await response.Body.WriteAsync(s_plaintext);
                break;
            case "/api":
                await HandleApiAsync(context, wait: true);
                break;
            case "/chat":
                await HandleApiAsync(context, wait: false);
                break;
            case "/large":
                response.ContentLength = s_large.Length;
                await response.Body.WriteAsync(s_large);
                break;
            case "/huge":
                // More than either transport lets wait in its output buffer.
                response.ContentLength = s_huge.Length;
                await response.Body.WriteAsync(s_huge);
                break;
            case "/compute":
                // About a millisecond of work per request: the transport has to compete for the processor.
                response.ContentLength = SHA256.HashSizeInBytes;
                await response.Body.WriteAsync(SHA256.HashData(s_hashed));
                break;
            case "/upload":
                while (true)
                {
                    var read = await context.Request.BodyReader.ReadAsync();
                    context.Request.BodyReader.AdvanceTo(read.Buffer.End);
                    if (read.IsCompleted)
                        break;
                }
                response.ContentLength = 0;
                break;
            default:
                response.StatusCode = StatusCodes.Status404NotFound;
                break;
        }
    }

    private sealed record Message(string Id, string Author, DateTimeOffset Sent, string Text, string[] Reactions, bool Edited);

    private sealed record Thread(string Id, string Channel, Message[] Messages);

    private sealed record NewMessage(string Channel, string Text);

    /// <summary>
    /// A typical backend of a chat: reads JSON if there is any, may wait for other services (median 15 ms, 99th percentile 200 ms) and
    /// answers with about 1.5 KB of JSON. The wait hides what the transport adds.
    /// </summary>
    private static async Task HandleApiAsync(HttpContext context, bool wait)
    {
        NewMessage? sent = context.Request.Method == HttpMethods.Post ? await context.Request.ReadFromJsonAsync<NewMessage>() : null;
        if (wait)
        {
            double normal = Math.Sqrt(-2 * Math.Log(1 - Random.Shared.NextDouble())) * Math.Cos(2 * Math.PI * Random.Shared.NextDouble());
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(15 * Math.Exp(1.113 * normal), 1000)));
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await context.Response.WriteAsJsonAsync(new Thread(Guid.NewGuid().ToString(), sent?.Channel ?? "general",
            [.. Enumerable.Range(0, 6).Select(i => new Message(
                Guid.NewGuid().ToString(), $"user{i}@example.com", now.AddMinutes(-i), sent?.Text[..Math.Min(sent.Text.Length, 80)] ??
                "The build is green again, and the release goes out this afternoon.", ["like", "heart"], i % 3 == 0))]));
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
    }
}
