# Known issues

Findings from the reviews of the 2.4.0 and 3.0.0 work that are **not fixed**, so nobody has to
rediscover them. Fixed items are in the commit history; this list is only what remains. "Reproduced" means a test or
probe showed it; otherwise it was established by independent source reviews.

## Shutdown

* **Quarantine is a deliberate leak.** If disposal cannot show within 5 seconds that the kernel has finished every
  request of a ring (a request that never ends, a lost completion, or an IO loop that does not stop), the listener,
  its ring, mappings, provided buffers and the connections' pinned memory are kept for the rest of the process
  rather than released while the kernel might still write into them. If the IO loop itself is stuck, received data that was
  waiting for an application stays in memory and counted in the process-wide receive limit. The leak is bounded per affected ring but
  accumulates if it keeps happening. A listening socket that came from `CreateBoundListenSocket` stays open with it. It is logged as an error and counted (`IoUringQuarantine`). Not observed outside
  tests that force it.
* **Deferred recv EOF is not observable while the input pipe is paused (parity, not a regression).** A peer FIN that
  arrives behind unread, backpressured data is delivered after that data. While the application is not reading,
  neither `ConnectionClosed` nor the end of input is signalled; stock `SocketTransport` behaves the same (its receive
  loop awaits the paused flush before it can read the FIN).

## Multi-ring (`ThreadCount > 1`)

* **Multi-ring `SO_REUSEPORT` admits same-user processes.** With the default per-ring `SO_REUSEPORT` sockets
  (`EnableReusePort=true`), Linux lets any socket of a process with the same effective user ID join the group at any
  time, not only at startup (see `socket(7)`): such a process then receives a share of the new connections (for
  example the plaintext HTTP requests). nginx's `reuseport` and other `SO_REUSEPORT` servers have the same property.
  The exclusive bind that checks an explicit port first only turns an instance that is already running into
  Kestrel's "address already in use" error; it cannot keep a later joiner out. Where untrusted code runs as the
  service's user, use one ring, or `EnableReusePort=false` (next item). Ephemeral ports (0) are not checked.
* **`EnableReusePort=false` absorbs connection bursts slowly.** The rings then share one exclusively bound socket.
  Accept requests wait on it exclusively and the kernel gives each new connection to the first one queued; a
  multishot accept stays first and took every connection (256 of 256 over two rings, measured), so each ring uses
  one single-shot accept, which requeues behind its siblings. The rings then hand connections to each other until they are spread
  evenly, with either kind of socket. A single-shot accept takes
  one connection per pass of the ring's loop, where a multishot accept empties the listen queue at once. With 4,000
  clients connecting at once on two rings (this VM, 20-90 s plaintext runs, default backlog 512), 6 of 8
  shared-socket runs had requests waiting over 2 s (wrk timeouts, 2 to 1,148 per
  run; maximum latency 0.6-2.0 s) and the listen queue overflowed (up to 5,654 drops per run, resent SYNs); 5
  `SO_REUSEPORT` runs had no errors, no overflows and a 0.22-0.31 s maximum. A backlog of 4,096 removed the
  overflows but not the timeouts (1,247 in one of two runs). Throughput was the same.
* **`EnableRegisteredFiles` covers 16,384 connections per ring.** Connections beyond that use their descriptors. A table larger
  than `RLIMIT_NOFILE` cannot be registered; the ring then runs without registered files, silently.

## Kernels

* **Multishot accept loses connections before Linux 6.15.** If the completion queue is full when a connection is waiting already,
  the kernel accepts the connection but reports `ECANCELED` instead of its descriptor: the client waits for ever and the descriptor
  leaks. Reproduced with a C program without .NET on 6.1, 6.6, 6.12, 6.13 and 6.14.0. The fix ("io_uring/net: fix accept multishot
  handling") is in 6.15 and in later releases of 6.6, 6.12 and 6.14, which cannot be told apart reliably, so the transport uses
  single-shot accepts, which are not affected, on everything before 6.15. In the churn benchmark the two are equally fast.

## Receive path

* **Data received for a paused connection is queued, within limits.** Completions that are already on their way when a connection's
  input pauses have to be kept: about half a megabyte per connection, on top of the megabyte in its pipe. A connection is aborted if
  it would exceed `max(8 MiB, CQ entries x receive buffer size)`, or if all of them together would exceed a quarter of the memory
  available to the process. SocketTransport has no such limit because it reads only when there is room.
* **Kernels older than 6.0** use single-shot receive by design (5.10-5.19), and kernels older than 5.10 or rings that
  do not implement the transport's opcodes (checked with `IORING_REGISTER_PROBE`) use SocketTransport. CI runs the
  whole suite on the single-shot path (`TEST_IOURING_SINGLESHOT=1`), on a current kernel. The suite also passed in virtual machines
  with Linux 5.10, 5.15, 6.1, 6.6, 6.12 and 6.14, before the release and by hand. The version floor is a heuristic (it exists because the non-blocking eventfd `READ` used for wake-ups does
  not wait correctly on 5.6-5.7); the probe is the real check.
* **Retry passes run after each completion pass** (NEW-10b): receive, cancel and send retries wait for the current
  pass, which handles at most one completion queue's worth of completions before the loop submits and retries.
* **Pipe memory is kept for reuse.** Connection pipes use recycled pinned 4 KiB blocks, one pool per ring. In
  a Kestrel host that is Kestrel's pool, which releases idle blocks over time; without one (a factory created
  directly) the transport's own pool keeps its peak for the listener's lifetime. A quarantined listener keeps its pool.

## Kestrel

* **HTTP/2 responses that never finish** (seen with .NET 11.0.1 and a preview of 11.0.2): `Response.Body.WriteAsync` sometimes never
  returns, and Kestrel logs "application never completed" for the connection. In every case that was recorded, the client gave up on the
  response while its first write was waiting. With clients that do this all the time it took 90,000 to 1 million exchanges. It happens with
  SocketTransport as well, so it is not specific to this transport; the cause is not known. It resembles dotnet/aspnetcore#53736, but the fix
  for that, which 11.0.2 has, does not prevent it. With a window larger than the response in the client it did not happen in 1.8 million
  exchanges, so the soak test does that (`--h2-window 65535` is the usual one).

## Formal models

* `docs/LIFECYCLE.md` is modelled in `specs/tla` by `ConnectionLifecycle.tla` (one connection) and `AcceptDelivery.tla`
  (undelivered connections of one ring). `Listener.tla` (several slots, a bounded submission queue, a parking loop) and
  `MultiListener.tla` (several rings) use the same rules, but that the models agree is an assumption, not a checked
  refinement. `ConnectionClosed`, the socket feature and the size of the receive budget are covered by tests only.
* `MultiListener.tla` takes for granted that the ring of a discarded connection finalizes it (header item 9).
* The receive-retry arm budget and FIFO order are tested (`ListenerRecvRetryBudgetTests`) but only abstracted in the
  models.
* `Teardown.tla` models the drain with one request per kind and a bounded completion queue; `Listener.tla` models
  the bounded snapshot drain that now runs only for a quarantined ring.
* Listening sockets are outside the models (`MultiListener.tla` header item 2). The shared-socket rule (a ring never
  shuts down or closes the socket it was lent; the multi-ring listener stops it, if it created it, after every ring has unbound, and on
  disposal) is covered by `MultiRingPortSharingTests` only.

## Performance

* **Few connections on several processors:** with 16 connections that send small requests as fast as they can, on 4 processors,
  SocketTransport answers 15-26% more of them, and 3-8% more with TLS, which is within the noise. Every request passes from the ring's thread to the application's
  and back, and with so few there is little to handle in batches. On one processor, and with 32 connections or more, io_uring is ahead in
  nearly every workload. (Large responses with TLS on 4 processors: SocketTransport answers 4-11% more, perhaps more than
  that, because the load generator was near its limit with it.)
* **The same over a network, and with HTTP/2:** 64 connections with TLS and JSON of 1.5 KB reached 0.84x of SocketTransport's requests per second,
  HTTP/2 with 64 connections and 10 streams each 0.94x, with the same CPU time per request; with 500 HTTP/2 connections io_uring was ahead (1.06x).
  The processors are not busy all the time there (3.3 and 3.7 of 4 cores, 3.8 and 4.0 with SocketTransport), while the rings' threads wait to run.
  Giving them the normal scheduling policy made it worse (three times as many context switches), and more or fewer rings did not help. Letting
  workers yield to the rings gained 25-28% with 64 HTTP/1.1 connections over TLS, nothing with HTTP/2, and at the expense of others ([BENCHMARKS.md](../BENCHMARKS.md), "Tried and not adopted"). At 64% of
  the maximum rate the 99th percentile with HTTP/2 was still 30% higher (3.0 instead of 2.3 ms).
* **The same with .NET 10 at high load:** at 70% of that rate, the 99th percentile of the latency was 16-27 ms without TLS and 53-131 ms
  with it, 3-5 ms with SocketTransport. With .NET 11 it was the same as or better than with SocketTransport. Threads of .NET 10's ThreadPool
  spin for a while when they run out of work, and the rings' threads have to wait for a processor. With the environment variable
  `DOTNET_ThreadPool_UnfairSemaphoreSpinLimit=0` for the application it was 5 ms without TLS (two runs); with TLS that was not measured.
  Spreading the connections over another ring made it worse, and another scheduling policy for the rings' threads changed nothing.
* **Large responses at high load:** a ring sends on one thread, and that is work for a whole processor at about 20 Gbit/s. What exceeds
  512 KB per pass is therefore offered to ThreadPool threads, which send all responses with SocketTransport, unless there is only one
  processor. A ring that has nothing else to do takes back what no thread has begun, but stops as soon as that is 512 KB or more. Without either of the two,
  a ring that fell behind needed up to half a second to catch up.
* **4,000 connections on one ring, on the 2 vCPU VM:** about 1 run in 10 of 30 s had requests waiting over 2 s. The cause was never
  found. On a machine where server and load generator have their own cores it did not happen: 64 runs of the code of that time and 32 of
  the one the problem was seen with had no error, and no request took longer than 0.21 s.
