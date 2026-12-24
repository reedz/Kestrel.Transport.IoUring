# Connection lifecycle

The contract between a connection, its listener and the application. The reference is Kestrel's `SocketConnection`
(dotnet/aspnetcore `release/11.0`): where this document does not say otherwise, behaviour an application or a peer can
observe is the same.

## Threads

* **Owner**: the IO loop thread of the connection's ring. All transport state is owner-only unless stated.
* **App**: any other thread, and the owner itself when `UnsafeInlineScheduling` runs application code inline.

## Ownership

| Resource | Owner | Released |
|---|---|---|
| Input writer | transport | completed once, by the owner, when receiving ends |
| Input reader | app | completed by the app, or by `DisposeAsync` on its caller |
| Output writer | app | completed by the app, or by `DisposeAsync` on its caller |
| Output reader | transport | completed once, by the send loop when it ends |
| Pending input flush | transport | its result is consumed once, on the owner, before the input writer is completed; `CancelPendingFlush` makes it settle. Not awaited once the loop has stopped |
| Receive copies queued behind a paused flush | transport | moved into the pipe, or dropped when receiving ends other than by EOF |
| Send pins, gather block | kernel while a send is in flight | after that send's final completion |
| Provided receive buffer | kernel, then transport | recycled once per completion that carries one |
| Socket descriptor | transport | closed by the owner at finalization, after every request on it has completed |
| Socket given to the app (`IConnectionSocketFeature`) | transport; a cached close-on-exec duplicate, created on first use under the lock that retires the descriptor | disposed at finalization, off the owner. Later the feature returns that disposed socket, as with sockets, or throws `ObjectDisposedException` if it was never used |
| Pipe pool | listener | after every connection is finalized; never in quarantine. As with sockets, an application that outlives its listener may get `ObjectDisposedException` for new memory; returning blocks always works |

**O1.** The transport never completes, advances or reads an app-side end. Completing one from another thread returns
blocks the application is still using to the pool, which gives them to another connection.

**O2.** `DisposeAsync` completes the *original* app-side ends itself, on its caller, whether or not the connection is
already finalized and even if middleware replaced `Transport`.

## Receiving

Receiving ends once, when the input writer is completed. Until that moment a recorded shutdown supersedes every other
cause: the writer is completed with *shutdown reason, else the cause below*. After it nothing changes.

| Cause | Input completes with | Queued data |
|---|---|---|
| Peer FIN | no error | delivered first |
| Peer reset (`ECONNRESET`, `EPIPE`) | `ConnectionResetException` | dropped |
| Other receive error, missing or invalid buffer | `SocketException`, or the internal error | dropped |
| The app completed the input reader (seen when a flush reports it) | no error | dropped |
| The connection was shut down (below) | the shutdown reason | dropped |

* A FIN behind a paused flush is deferred, not an end: it is not visible while the application is not reading, as with
  sockets. A shutdown or error arriving before it is published wins. Every other cause cancels the pending flush.
* A completion with result 0 is a FIN only if no shutdown is recorded: our own `shutdown` produces the same result.
* `ENOBUFS`, `EINTR`, `EAGAIN` and an expected cancellation re-arm the receive; they end nothing.
* Shutdown ends receiving **directly**. It does not wait for a completion: a connection waiting for a retry has no request in
  flight and none would come. Completions that arrive later only return their buffer.
* A receive is armed only if receiving has not ended, none is in flight, no cancel of one is outstanding, and no flush or
  deferred FIN is pending.
* Completing the input with an error makes the next read throw even if bytes are still buffered (`Pipe` behaviour, same as
  sockets). An application that completes its output therefore cannot count on reading the rest of its input.
* Ending receiving does **not** end sending.
* When receiving has ended, cancelling the public `ConnectionClosed` token is started once, on the ThreadPool, never on the
  owner (**C1**). A callback may block; the ring does not notice.
* An exception thrown by an application callback that a pipe runs inline is logged and never interrupts cleanup.

## Sending

One send loop per connection reads the output pipe and has at most one send in flight. It ends when

1. the app completed the output and everything was sent: shutdown *graceful*;
2. a send failed: shutdown with that error (`ConnectionResetException` for `ECONNRESET`/`EPIPE`);
3. the connection was shut down by something else.

**S1.** Once a shutdown is recorded, no send is staged, even before the owner has applied it. It is checked before the first
submission, before the rest of a short send and after an SQ-full wait. A send already staged stays accounted for until its completion.

**S2.** Every step of the loop runs on the owner, including after an SQ-full wait.

**S3.** When the loop ends it applies the shutdown, completes the output reader (without error for a graceful end, resets and
aborts, so later flushes report `IsCompleted`; with the error for an unexpected failure), then ends receiving.

## Shutdown

Shutdown happens once. The first caller's reason wins and is recorded **before** anything observes it, on the calling
thread; the wire action follows on the owner.

| Trigger | Reason | Wire |
|---|---|---|
| Send loop finished gracefully | `ConnectionAbortedException` ("send loop completed gracefully") | FIN |
| `Abort(null)`: Kestrel's "transport completed" | same | FIN |
| Send error | the error | RST |
| `Abort(reason)` | the reason | RST |
| Listener disposal, for connections the app has not disposed | `ConnectionAbortedException` | RST |
| Internal failure (dispatch error, receive budget exceeded) | `ConnectionAbortedException` with the cause | RST |

With the `Microsoft.AspNetCore.Server.Kestrel.FinOnError` switch every row uses FIN.

* **FIN**: `shutdown(SHUT_RDWR)`.
* **RST**: `connect(AF_UNSPEC)`. `SO_LINGER 0` and `close` send nothing while a request in flight, a registered-file slot or a
  `dup` still references the socket. The disconnect acts on the socket itself, so references do not matter, and it completes
  the receive and send in flight. If it fails (a seccomp profile that denies `connect`): linger 0, then `shutdown(SHUT_RDWR)`. The peer may then see FIN.
* A receive still in flight is cancelled as well. One that was prepared before the wire action and submitted after it can stay
  armed: the wake-up is already over, and with enough data queued a multishot receive does not look again (Linux 7.0).
* Either way the kernel still completes every request with a completion. **A wire action is never permission to release
  memory** (**W1**).
* Applying a shutdown also ends whatever the send loop waits for: its pending read, or an SQ-full wait. A send in the kernel ends
  with the wire action.
* `Abort` returns before the wire action has happened; sockets close before returning. What the owner is sending or delivering at
  that very moment may still go out.

`Abort(null)` is not application disposal: it drops output the kernel has not accepted yet, like sockets. HTTP/1 calls it when
`ConnectionClosed` fires (for example because the client half-closed), or passes a reason if `FinOnError` is set.

## Finalization

The owner finalizes a connection when receiving has ended, the send loop has ended, and no receive, send or cancel request is
outstanding. The completion of a cancel request does not count as the completion of its target. The owner then closes the
descriptor, releases the slot, admission and fixed-file entry (a failed removal keeps its entry reserved and is retried), and
completes the finalization task. This happens once. Until then the connection stays in its slot, so completions always find it (**F1**).

`DisposeAsync`: complete both app-side ends, then await finalization and the end of the `ConnectionClosed` callbacks. All callers
share one task. It never aborts; a peer that does not read keeps it waiting, as with sockets, until something aborts the
connection. The owner never waits for it (**F2**), and a `ConnectionClosed` callback must not either.

## Connections the application never received

An accepted connection has exactly one holder: the ring that accepted it, the queue in which it is handed over to another ring of the
listener, that ring's parked queue, the ring's accept channel, the forwarder, the merged
channel, or the application. Taking it out of a queue transfers it.

* A connection gets its place within `MaxConnections` on the ring that accepts it. The place goes with the descriptor when that is handed
  over, and is given back by whoever closes it.
* A ring takes descriptors over only while it accepts connections itself, and at most 32 may wait for it, so that a ring that is stuck
  does not collect them. It closes what is still queued when it stops accepting or its loop ends, and a ring that handed one over looks
  again afterwards, so none stays behind.
* Unbind (owner): connections in the parked queue are aborted and disposed. A connection accepted concurrently, which finds
  the channel completed, is treated the same way. Entries already in the channel can still be accepted, then `AcceptAsync`
  returns null.
* Dispose: entries left in the channel are aborted and disposed, by whoever takes them out; taking is atomic, so an accept
  racing with it gets a connection or null, never the same one.
* Multi-ring unbind closes delivery to the application first, then completes the merged channel, then waits for the
  forwarders. A forwarder disposes what it can no longer pass on; one drain disposes what is left in the merged channel.
* "Disposed" means the app-side ends are completed by the holder, since nobody else will, and nothing waits on the owner.
* A failure at any step of accepting releases what was acquired so far. Once the connection is in its slot, failure is an
  abort. Logging never comes before the release.

`AcceptAsync` cancelled by its caller throws `OperationCanceledException`; null means the listener stopped. A loop that ends for any
reason completes the accept channel.

## Receive budget

Data queued behind paused flushes is charged to the connection (existing limit) and to one budget for the **process**: a
quarter of the memory available to it, but at least 16 MiB. Beyond half of it, receives that are armed deliver one buffer at a time. A charge is made before copying and returned once, when the
data moves into the pipe or is dropped. In quarantine it is dropped too, unless the loop is stuck: then the loop still owns
it, and it stays in memory and charged. Exceeding either limit aborts the connection.

## Listener disposal and quarantine

1. Stop accepting; reclaim undelivered connections; abort what the application has not disposed. Connections it has disposed may
   finish sending for up to 5 seconds, then they are aborted as well.
2. The owner cancels and drains until no request is outstanding, then closes the remaining sockets.
3. Idle ring: release ring, buffers, pool. Connections that never finalized get their *transport* ends completed.
4. Not idle in time (**quarantine**): nothing the kernel may use is released; with SQPOLL that includes descriptors, because the poll
   thread looks them up only when it takes a request. Waiting applications are woken, once, best effort;
   later IO on such a connection need not finish. Everything that can run application code runs on the ThreadPool, after the
   finalization task is completed, because that code may wait for `DisposeAsync`:

| Situation | Allowed |
|---|---|
| Loop ended, requests outstanding | complete the input writer with the reason; `CancelPendingFlush` on the output pipe; cancel `ConnectionClosed`. The output reader and send pins stay |
| Loop still running (wedged) | `CancelPendingRead` on the input pipe and `CancelPendingFlush` on the output pipe (the one exception to O1: they wake a waiter and touch no memory); cancel `ConnectionClosed`. No transport end is completed |

Materializing deferred completions enters the ring, so with `SINGLE_ISSUER` only the owner may do it, before its loop exits.

Concurrent `DisposeAsync` calls on a listener share one task.

## Invariants checked by tests

| Id | Check |
|---|---|
| O1, O2 | A pool that poisons returned blocks and reports writes after return, with the app holding output memory across every kind of ending; replaced `Transport`; dispose before and after finalization; rented equals returned |
| Receiving table | Each cause, against SocketTransport, in both scheduling and both receive modes; a proven pause; shutdown over a deferred FIN; shutdown while waiting for a receive retry |
| C1 | A blocking `ConnectionClosed` callback, for every trigger, does not delay another connection on the same ring |
| S1, S2 | Abort between a short send and its remainder, and during an SQ-full wait; every step on the owner thread |
| Shutdown table | FIN or RST as seen by the peer, for each trigger, with `FinOnError` on and off, a receive armed, a send stalled, fixed files, the socket feature in use; through real HTTP/1 as well |
| W1, F1 | No outstanding request at release; slot, admission, descriptor, budget and pool counts return to their start |
| Undelivered | Every holder occupied, then unbind and dispose, or dispose directly |
| Quarantine | Both rows, both scheduling modes: a backpressured flush and a pending read return, `DisposeAsync` completes, blocks stay unreleased |
