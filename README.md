# Kestrel.Transport.IoUring

[![NuGet](https://img.shields.io/nuget/v/Kestrel.Transport.IoUring.svg)](https://www.nuget.org/packages/Kestrel.Transport.IoUring)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://github.com/reedz/Kestrel.Transport.IoUring/blob/main/LICENSE)

A Linux `io_uring` transport for ASP.NET Core Kestrel. It is registered as an
`IConnectionListenerFactory` and falls back to Kestrel's `SocketTransport` when
`io_uring`, the endpoint type, or ring setup is unavailable.

## Features

- Multishot accept with automatic single-shot fallback.
- Multishot receive backed by provided buffer rings, including cancellation under pipe backpressure.
- Connection pipes on Kestrel's memory pool, as the socket transport uses; responses are sent straight from its pinned blocks.
- Application work handed to the ThreadPool in batches, one wake-up for many requests.
- The connection behaviour of Kestrel's socket transport: resets, half-closed connections, aborts and backpressure look the same to
  the application ([docs/LIFECYCLE.md](https://github.com/reedz/Kestrel.Transport.IoUring/blob/main/docs/LIFECYCLE.md)), and the same tests run against both.
- Optional registered file descriptors (`EnableRegisteredFiles`).
- Generation-tagged connection slots that reject stale completions.
- One IO thread per ring, and as many rings as the machine calls for (per-ring `SO_REUSEPORT` sockets by default, or one shared,
  exclusively bound socket).
- Socket fallback for unsupported hosts, setup failures, and non-IP endpoints.
- Targets .NET 10 and .NET 11.

## Requirements

- Linux 6.0+ for the default receive path (multishot receive with provided buffer rings).
- Linux 5.10-5.19 works through automatic single-shot receive, which is slower and not covered by CI.
  Older kernels, and environments whose io_uring does not implement the opcodes the transport needs (checked with
  `IORING_REGISTER_PROBE`, for example gVisor's experimental support), use SocketTransport. Developed and
  tested on Linux 6.17 and 7.0; the test suite also passed on 5.10, 5.15, 6.1, 6.6, 6.12 and 6.14 in virtual machines.
- .NET 10 or later.

Containers or hosts that block `io_uring_setup` through seccomp,
`kernel.io_uring_disabled`, or permissions use SocketTransport.

## Installation

```bash
dotnet add package Kestrel.Transport.IoUring
```

## Usage

```csharp
using Kestrel.Transport.IoUring;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.UseIoUring();

var app = builder.Build();
app.MapGet("/", () => "Hello from io_uring!");
app.Run();
```

The defaults suit most applications; `UseIoUring(options => ...)` changes them.
`UseIoUring()` is also available on `IHostBuilder`. For direct DI registration,
use `services.AddIoUringTransport(...)`.

## Important options

| Option | Default | Description |
|---|---:|---|
| `RingSize` | 1024 | SQ/CQ depth; power of two, maximum 32768. |
| `BufferRingSize` | 0 (auto) | Receive buffers per ring; power of two. 0 starts with 64 and adds more whenever all of them are in use, up to 4096 per ring and an eighth of the memory available to the process. |
| `ReceiveBufferSize` | 0 (auto) | Bytes per receive buffer. 0 means 16 KB for the buffers a ring's connections share, and 2 KB on kernels where every connection needs its own. |
| `MaxConnections` | unlimited | Simultaneous connection limit for the listener, shared by all of its rings; excess connections are closed at once. Kestrel's `Limits.MaxConcurrentConnections` is usually the better limit. |
| `AcceptQueueCapacity` | 1024 | Accepted connections of a ring that wait for Kestrel; fewer if there is little memory, because they receive already. When it is full the ring pauses accepting (clients wait in the listen backlog) instead of aborting connections. |
| `ThreadCount` | 0 (auto) | Rings, each with its own IO thread. 0 means three for every four processors, at most 16. Connections are spread evenly over them; a few connections use only a few rings. Every endpoint has its own rings, so an application with many endpoints may want fewer. With more than one, each ring binds its own `SO_REUSEPORT` socket by default (see `EnableReusePort`); an explicit port is first checked with an exclusive bind, so a second instance fails with Kestrel's "address already in use" like a single-ring listener. |
| `EnableReusePort` | `true` | With more than one ring: each ring accepts from its own `SO_REUSEPORT` socket. Any process running as the same user can join an `SO_REUSEPORT` group later and receive connections. `false` makes the rings accept from one exclusively bound socket that nothing else can join, which absorbs bursts of new connections much more slowly (see `docs/KNOWN-ISSUES.md`). |
| `EnableMultishotAccept` | `true` | One accept request for many connections. Only used on Linux 6.15 and later, because older kernels can lose connections (see `docs/KNOWN-ISSUES.md`), and not with several rings and `EnableReusePort=false`. |
| `EnableBufferRing` | `true` | Provided-buffer multishot receive. |
| `EnableRegisteredFiles` | `false` | Fixed-file table; adds synchronous updates on connection churn. |
| `UnsafeInlineScheduling` | `false` | Runs the application on the ring's IO thread instead of the ThreadPool. Saves a thread switch per request, but one request that blocks or computes for long holds up every connection of its ring. |
| `RequireIoUring` | `false` | Throw instead of silently falling back to SocketTransport when io_uring is unavailable or ring setup fails (also `IOURING_REQUIRE=1`). |
| `ListenBacklog` | 512 | `listen(2)` backlog. When not set, `SocketTransportOptions.Backlog` applies. |

`EnableSingleIssuer` and `EnableDeferTaskRun` are on by default: the kernel then finishes requests in batches, which was 2-5% faster in
every measurement. Kernels before 6.0 and 6.1 run without them. `EnableCoopTaskRun` and `EnableSqPoll` (a kernel thread per ring that
polls for work) are off. `Bindings[..].SetupFlags` shows what the kernel accepted.

### SocketTransportOptions

The `SocketTransportOptions` settings that mean the same thing here are honoured: `NoDelay` (default `true`),
`Backlog` (unless `ListenBacklog` is set explicitly), and `MaxReadBufferSize` / `MaxWriteBufferSize` (the input and
output pipe limits; `null` means unlimited). If `MaxWriteBufferSize` has its default of 64 KB, this transport uses 128 KB, which made
large responses up to 40% faster; any other value applies as it is. A custom `CreateBoundListenSocket` is used as well; several rings
then share the socket it returns, and it is closed but never shut down, so whoever else holds it can go on accepting. Configure them with `services.Configure<SocketTransportOptions>(...)`. Socket-specific settings such as `IOQueueCount`,
`WaitForDataBeforeAllocatingBuffer` and `UnsafePreferInlineScheduling` do not apply; see `UnsafeInlineScheduling`.

### Shutdown

`UnbindAsync` only stops accepting. `DisposeAsync` aborts what the application has not closed, then the ring's
owner thread cancels every outstanding request and consumes completions until each request has ended, and only
then is memory released (closing the ring alone does not stop the kernel from using it). If that cannot be shown
within 5 seconds, the listener and its memory are kept for the rest of the process instead (logged as an error)
rather than risk the kernel writing into released memory; its port stops listening either way. Every wait during
disposal is bounded, also with several rings, so a stuck ring cannot hang host shutdown.

### Verifying which transport is active

`IoUringTransportFactory.IsUsingIoUring` only reports whether the host *supports* io_uring. To see what actually
served each listener (for example before trusting a benchmark), resolve the factory and read `Bindings`:

```csharp
using Kestrel.Transport.IoUring.Transport;
using Microsoft.AspNetCore.Connections;

var factory = app.Services.GetServices<IConnectionListenerFactory>()
    .OfType<IoUringTransportFactory>().Single();
foreach (var b in factory.Bindings)
    Console.WriteLine($"{b.EndPoint}: {b.Mode}, rings={b.RingCount}, fallback={b.FallbackReason}");
```

Set `RequireIoUring = true` in benchmarks and tests so a host that blocks io_uring fails loudly. Kestrel gives
endpoints that io_uring never serves, such as Unix domain sockets, to SocketTransport directly; they are not listed.

`IOURING_FORCE_FALLBACK=1` forces SocketTransport for fallback testing. `IOURING_SPIN_COUNT` controls optional completion
polling before the IO thread waits.

### Metrics

The meter `Kestrel.Transport.IoUring` covers all listeners of the process; `dotnet-counters` and OpenTelemetry can read it.
Kestrel's own meter has connections and requests. These are worth an alert:

| Instrument | Meaning |
|---|---|
| `iouring.connections.rejected` | Connections closed because `MaxConnections` was reached. |
| `iouring.accept.pauses` | A ring stopped accepting because Kestrel had not taken the connections it had accepted. |
| `iouring.receive.aborts` | Connections aborted because too much received data was waiting for applications that do not read. |
| `iouring.rings.quarantined` | Rings that did not become idle at shutdown and are kept with their memory. |

`iouring.connections`, `iouring.receive.buffers`, `iouring.receive.buffers.exhausted`, `iouring.receive.waiting` and
`iouring.receive.retries` show how busy the rings are.

## Architecture

```text
Kestrel
  |
  +-- IoUringTransportFactory
        |
        +-- Ring (SQ, CQ, mmap ownership)
        |
        +-- IoUringConnectionListener (accept, completion loop, lifecycle)
              |
              +-- IoUringConnection (pipes, recv/send state)
              +-- ProvidedBufferRing
              +-- IoUringPipeScheduler
```

Each SQE carries a 64-bit routing value:

```text
bits 63..24: connection slot (40 bits)
bits 23..8 : low 16 bits of the slot generation
bits 7..0  : operation type (8 bits)
```

Accept and eventfd operations use reserved sentinel values. The listener's own control queues compare the full
64-bit generation; 16 bits suffice in completions because a slot is reused only after every request of its previous
occupant has completed.

## Performance

Compared with Kestrel's SocketTransport on the same runtime, on a 16-core AMD server with the load generator on cores of its own:

| | Requests per second |
|---|---|
| One processor, small requests | 1.6-1.8x |
| One processor, small requests with TLS | 1.4-1.5x |
| One processor, 64 KB uploads | 2.1-2.5x |
| One processor, responses of 118 KB / 1 MB | 1.2x / 0.96x (.NET 11, within the noise), 1.1x (.NET 10) |
| Four processors, 64 connections, small requests | 1.3x (with TLS 1.1-1.2x) |
| Four processors, 64 KB uploads | 1.9-2.0x |
| Four processors, responses of 118 KB / 1 MB | 1.1x (118 KB with TLS **0.90-0.96x**) |
| Four processors, only 16 connections | **0.79-0.87x** (with TLS **0.93-0.97x**) |

How far io_uring is ahead depends on the machine and on how much the application does. On a virtual machine with one core for server and load generator together,
one processor (hyper-thread) each, it was 1.3x for small JSON with TLS and 1.2x for JSON of 1.5 KB with TLS.

Between two machines, .NET 11, the server with four processors:

| | Requests per second |
|---|---|
| 2,000 connections, small JSON, with and without TLS | 1.1-1.2x |
| 2,000 connections, responses of 10 KB | 1.0x (near the limit of the network) |
| 64 connections, small JSON / JSON of 1.5 KB with TLS | 1.02x / **0.84x** |
| HTTP/2, 500 connections / 64 connections | 1.06x / **0.94x** |

With few connections on several processors SocketTransport is faster without TLS, and with .NET 10 also has much lower latency at high load
([known issues](https://github.com/reedz/Kestrel.Transport.IoUring/blob/main/docs/KNOWN-ISSUES.md#performance)). [BENCHMARKS.md](https://github.com/reedz/Kestrel.Transport.IoUring/blob/main/BENCHMARKS.md) has every workload, the latencies and memory use, and how to run the
comparison on your own hardware, which is worth more than any of this.

## More documentation

- [docs/DOTNET11.md](https://github.com/reedz/Kestrel.Transport.IoUring/blob/main/docs/DOTNET11.md): evidence that stock .NET 11 has no io_uring socket transport.
- [docs/KNOWN-ISSUES.md](https://github.com/reedz/Kestrel.Transport.IoUring/blob/main/docs/KNOWN-ISSUES.md): review findings that are not fixed.

## License

MIT
