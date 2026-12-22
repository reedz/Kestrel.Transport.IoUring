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
| Pending input flush | transport | settles before the input writer is completed; `CancelPendingFlush` forces it |
| Receive copies queued behind a paused flush | transport | delivered, or dropped when receiving ends other than by EOF |
| Send pins, gather block | kernel while a send is in flight | after that send's final completion |
| Provided receive buffer | kernel, then transport | recycled once per completion that carries one |
| Socket descriptor | transport | closed by the owner at finalization, after every request on it has completed |
| Socket given to the app (`IConnectionSocketFeature`) | app, over its own `dup` of the descriptor | disposed at finalization |
| Pipe pool | listener | after every connection is finalized; never in quarantine |

**O1.** The transport never completes, advances or reads an app-side end. Completing one from another thread returns
blocks the application is still using to the pool, which gives them to another connection.

**O2.** `DisposeAsync` completes the *original* app-side ends itself, on its caller, whether or not the connection is
already finalized and even if middleware replaced `Transport`.

## Receiving

Receiving ends once. The first cause wins and decides how the input writer is completed.

| Cause | Input completes with | Queued data |
|---|---|---|
| Peer FIN | no error | delivered first |
| Peer reset (`ECONNRESET`, `EPIPE`) | `ConnectionResetException` | dropped |
| Other receive error, missing or invalid buffer | `SocketException`, or the internal error | dropped |
| The app completed the input reader | no error | dropped |
| The connection was shut down (below) | the shutdown reason | dropped |

* Ending with a flush pending cancels the flush, except for a FIN, which waits: a FIN is not visible while the
  application is not reading, as with sockets.
* Ending receiving does **not** end sending.
* When receiving has ended the public `ConnectionClosed` token is cancelled, once, on the ThreadPool, never on the owner
  (**C1**). A callback may block; the ring does not notice.

## Sending

One send loop per connection reads the output pipe and has at most one send in flight. It ends when

1. the app completed the output and everything was sent: shutdown *graceful*;
2. a send failed: shutdown with that error (`ConnectionResetException` for `ECONNRESET`/`EPIPE`);
3. the connection was shut down by something else.

**S1.** After shutdown no send is submitted: checked before the first submission, before the rest of a short send and
after an SQ-full wait.

**S2.** Every step of the loop runs on the owner, including after an SQ-full wait.

**S3.** When the loop ends it completes the output reader (without error for resets and aborts, so later writes by the app
are no-ops), then lets receiving end.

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
  the receive and send in flight. If it fails: linger 0, then `shutdown(SHUT_RDWR)`; the peer may then see FIN, but nothing hangs.
* Either way the kernel still completes every request with a completion. **A wire action is never permission to release
  memory** (**W1**).
* Shutdown also cancels the send loop's pending read and a pending input flush, so both sides end.

`Abort(null)` drops output the kernel has not accepted yet, like sockets. HTTP/1 uses it when the client half-closes.

## Finalization

The owner finalizes a connection when receiving has ended, the send loop has ended, and no receive, send or cancel request is
outstanding. It then closes the descriptor, releases the slot, admission and fixed-file entry, and completes the
finalization task. Until then the connection stays in its slot, so completions always find it (**F1**).

`DisposeAsync`: complete both app-side ends, then await finalization and the end of the `ConnectionClosed` callbacks. It never
aborts; a peer that does not read keeps it waiting, as with sockets, until something aborts the connection. The owner never
waits for it (**F2**).

## Connections the application never received

An accepted connection has exactly one holder: the ring's parked queue, the ring's accept channel, the forwarder, the merged
channel, or the application. Taking it out of a queue transfers it.

* Unbind (owner): connections in the parked queue are aborted and disposed. A connection accepted concurrently, which finds
  the channel completed, is treated the same way. Entries already in the channel can still be accepted, then `AcceptAsync`
  returns null.
* Dispose: entries left in the channel are aborted and disposed.
* "Disposed" means the app-side ends are completed by the holder, since nobody else will, and nothing waits on the owner.
* A failure at any step of accepting releases what was acquired so far. Once the connection is in its slot, failure is an
  abort. Logging never comes before the release.

`AcceptAsync` cancelled by its caller throws `OperationCanceledException`; null means the listener stopped. A loop that ends for any
reason completes the accept channel.

## Receive budget

Data queued behind paused flushes is charged to the connection (existing limit) and to one budget per **listener**, shared
by its rings: a quarter of the memory available to the process, at least 64 MiB. A charge is made before copying and returned when the data is delivered or
dropped. Exceeding either limit aborts the connection.

## Listener disposal and quarantine

1. Stop accepting; reclaim undelivered connections; abort what the application has not disposed.
2. The owner cancels and drains until no request is outstanding, then closes the remaining sockets.
3. Idle ring: release ring, buffers, pool. Connections that never finalized get their *transport* ends completed.
4. Not idle in time (**quarantine**): nothing the kernel may use is released. Applications are still unblocked:

| Situation | Allowed |
|---|---|
| Loop ended, requests outstanding | complete the input writer with the reason; `CancelPendingFlush` on the output; cancel `ConnectionClosed`; complete the finalization task. The output reader and send pins stay |
| Loop still running (wedged) | only thread-safe signals: `CancelPendingRead`, `CancelPendingFlush`, `ConnectionClosed`, the finalization task |

Materializing deferred completions enters the ring, so with `SINGLE_ISSUER` only the owner may do it, before its loop exits.

Concurrent `DisposeAsync` calls on a listener share one task.

## Invariants checked by tests

| Id | Check |
|---|---|
| O1, O2 | A pool that poisons returned blocks and reports writes after return; rented equals returned after dispose |
| Receiving table | Each cause, against SocketTransport, in both scheduling modes and both receive modes |
| C1 | A blocking `ConnectionClosed` callback does not delay another connection |
| S1, S2 | Abort between a short send and its remainder; SQ-full wait under a foreign synchronization context |
| Shutdown table | FIN or RST as seen by the peer, for each trigger |
| W1, F1 | No outstanding request at release; slot, admission, descriptor and pool counts return to their start |
| Undelivered | Capacity 1, several clients, no accepts, then unbind and dispose |
| Quarantine | A backpressured flush and a pending read return while the blocks stay unreleased |
