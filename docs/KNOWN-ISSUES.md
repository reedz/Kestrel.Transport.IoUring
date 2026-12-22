# Known issues

Findings from the reviews of the 2.4.0 and 3.0.0 work that are **not fixed**, so nobody has to
rediscover them. Fixed items are in the commit history; this list is only what remains. "Reproduced" means a test or
probe showed it; otherwise it was established by independent source reviews.

## Shutdown

* **Quarantine is a deliberate leak.** If disposal cannot show within 5 seconds that the kernel has finished every
  request of a ring (a request that never ends, a lost completion, or an IO loop that does not stop), the listener,
  its ring, mappings, provided buffers and the connections' pinned memory are kept for the rest of the process
  rather than released while the kernel might still write into them. Received data that was waiting for an application stays counted
  in the process-wide receive limit, because it stays in memory. The leak is bounded per affected ring but
  accumulates if it keeps happening; it is logged as an error and counted (`IoUringQuarantine`). Not observed outside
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
  one single-shot accept, which requeues behind its siblings (117-139 of 256 per ring on an idle machine;
  `SO_REUSEPORT` hashing: 112-144). Unlike a hash, the spread follows scheduling: a ring whose thread runs less
  re-arms less often (121 of 128 went to one ring once on the loaded test machine). And a single-shot accept takes
  one connection per pass of the ring's loop, where a multishot accept empties the listen queue at once. With 4,000
  clients connecting at once on two rings (this VM, 20-90 s plaintext runs, default backlog 512), 6 of 8
  shared-socket runs had requests waiting over 2 s (wrk timeouts, 2 to 1,148 per
  run; maximum latency 0.6-2.0 s) and the listen queue overflowed (up to 5,654 drops per run, resent SYNs); 5
  `SO_REUSEPORT` runs had no errors, no overflows and a 0.22-0.31 s maximum. A backlog of 4,096 removed the
  overflows but not the timeouts (1,247 in one of two runs). Throughput was the same. Handing accepted connections
  from the ring that accepts them to its siblings would remove the limit; it is not implemented.
* **Per-ring tables hold the whole limit.** Connection admission is shared, so each ring's slot table (about 20 bytes
  per slot) and, with `EnableRegisteredFiles`, its fixed-file table are sized for the full `MaxConnections`. A
  fixed-file table larger than `RLIMIT_NOFILE` cannot be registered and the ring silently runs without registered
  files.

## Receive path

* **Data received for a paused connection is queued, within limits.** Completions that are already on their way when a connection's
  input pauses have to be kept: at most `max(8 MiB, CQ entries x receive buffer size)` per connection, and between 16 and 256 MiB
  for the whole process, depending on its memory. A connection that would exceed either is aborted. SocketTransport has no such
  limit because it reads only when there is room.
* **Kernels older than 6.0** use single-shot receive by design (5.10-5.19), and kernels older than 5.10 or rings that
  do not implement the transport's opcodes (checked with `IORING_REGISTER_PROBE`) use SocketTransport. CI runs the
  whole suite on the single-shot path (`TEST_IOURING_SINGLESHOT=1`) but on a current kernel; no 5.x kernel has been
  tested. The version floor is a heuristic (it exists because the non-blocking eventfd `READ` used for wake-ups does
  not wait correctly on 5.6-5.7); the probe is the real check.
* **Retry passes run after each completion pass** (NEW-10b): receive, cancel and send retries wait for the current
  pass, which handles at most one completion queue's worth of completions before the loop submits and retries.
* **Pipe memory is kept for reuse.** Connection pipes use recycled pinned 4 KiB blocks, one pool per ring. In
  a Kestrel host that is Kestrel's pool, which releases idle blocks over time; without one (a factory created
  directly) the transport's own pool keeps its peak for the listener's lifetime. A quarantined listener keeps its pool.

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
  shuts down or closes the socket it was lent; the multi-ring listener stops it after every ring has unbound, and on
  disposal) is covered by `MultiRingPortSharingTests` only.

## Benchmarking

* All measurements were taken on a 2 vCPU shared VM with high run-to-run variance; see `BENCHMARKS.md` for what was
  and was not concluded. Multi-ring scaling, TLS and HTTP/2 were not measured.
* **4,000 connections on one ring, on the 2 vCPU VM:** about 1 run in 10 of 30 s had requests waiting over 2 s. The cause was never
  found. On a machine where server and load generator have their own cores it did not happen: 64 runs of the current code and 32 of
  the one the problem was seen with had no error, and no request took longer than 0.21 s.
