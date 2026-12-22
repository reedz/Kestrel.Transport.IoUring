---- MODULE SchedulerWake ----
EXTENDS Naturals, FiniteSets

\* Scope / traceability: why the pipe scheduler clears its wake signal with a full
\* fence.
\*   - src/Kestrel.Transport.IoUring/Transport/IoUringPipeScheduler.cs
\*     (Schedule, DrainWorkItems, HasWork)
\*   - src/Kestrel.Transport.IoUring/Transport/IoUringConnectionListener.cs
\*     (RunIoLoop: drain, check HasWork, wait in the kernel; the eventfd wakes it)
\*
\* A producer enqueues, then exchanges _signalPending with 1 and writes the
\* eventfd only if it was 0. The ring's thread clears the signal, drains, and
\* parks if nothing is left. If the clear can become visible after the drain has
\* read the queue (FullFence = FALSE, a release store), a producer in between
\* still sees 1, skips its wake, and the item waits in a parked loop.
\*
\* Abstractions: the delayed store is one buffered write that becomes visible at
\* any later moment, at the latest with the thread's next interlocked operation
\* (what x86 does).
\* Every other access is sequentially consistent (the producers' exchange is a
\* full fence; Listener.tla assumes the same of every access). The eventfd is a
\* flag. Each producer schedules one item.

CONSTANTS
    Producers,
    FullFence

ASSUME FullFence \in BOOLEAN

VARIABLES
    items,     \* enqueued and not executed
    signal,    \* _signalPending
    clearing,  \* the loop's store of 0 is not visible yet
    eventfd,   \* a wake was written and not read
    loop,      \* "clear", "drain", "parked"
    producer   \* "enqueue", "exchange", "wake", "done"

Vars == << items, signal, clearing, eventfd, loop, producer >>

Init ==
    /\ items = {}
    /\ signal = 0
    /\ clearing = FALSE
    /\ eventfd = FALSE
    /\ loop = "clear"
    /\ producer = [p \in Producers |-> "enqueue"]

Enqueue(p) ==
    /\ producer[p] = "enqueue"
    /\ items' = items \cup {p}
    /\ producer' = [producer EXCEPT ![p] = "exchange"]
    /\ UNCHANGED << signal, clearing, eventfd, loop >>

ExchangeSignal(p) ==
    /\ producer[p] = "exchange"
    /\ signal' = 1
    /\ producer' = [producer EXCEPT ![p] = IF signal = 0 THEN "wake" ELSE "done"]
    /\ UNCHANGED << items, clearing, eventfd, loop >>

WriteEventFd(p) ==
    /\ producer[p] = "wake"
    /\ eventfd' = TRUE
    /\ producer' = [producer EXCEPT ![p] = "done"]
    /\ UNCHANGED << items, signal, clearing, loop >>

ClearSignal ==
    /\ loop = "clear"
    /\ loop' = "drain"
    /\ IF FullFence
           THEN signal' = 0 /\ UNCHANGED clearing
           ELSE clearing' = TRUE /\ UNCHANGED signal
    /\ UNCHANGED << items, eventfd, producer >>

StoreBecomesVisible ==
    /\ clearing
    /\ signal' = 0
    /\ clearing' = FALSE
    /\ UNCHANGED << items, eventfd, loop, producer >>

\* Taking an item is an interlocked operation, which makes the store visible too.
RunItem ==
    /\ loop = "drain"
    /\ \E p \in items : items' = items \ {p}
    /\ signal' = IF clearing THEN 0 ELSE signal
    /\ clearing' = FALSE
    /\ UNCHANGED << eventfd, loop, producer >>

\* The drain and HasWork found nothing.
Park ==
    /\ loop = "drain"
    /\ items = {}
    /\ loop' = "parked"
    /\ UNCHANGED << items, signal, clearing, eventfd, producer >>

Unpark ==
    /\ loop = "parked"
    /\ eventfd
    /\ eventfd' = FALSE
    /\ loop' = "clear"
    /\ UNCHANGED << items, signal, clearing, producer >>

Next ==
    \/ \E p \in Producers : Enqueue(p) \/ ExchangeSignal(p) \/ WriteEventFd(p)
    \/ ClearSignal
    \/ StoreBecomesVisible
    \/ RunItem
    \/ Park
    \/ Unpark

Spec == Init /\ [][Next]_Vars

TypeOK ==
    /\ items \subseteq Producers
    /\ signal \in {0, 1}
    /\ clearing \in BOOLEAN
    /\ eventfd \in BOOLEAN
    /\ loop \in {"clear", "drain", "parked"}
    /\ producer \in [Producers -> {"enqueue", "exchange", "wake", "done"}]

\* An item in front of a parked loop has a wake that is written or on its way.
NoItemWithoutWake ==
    (loop = "parked" /\ items # {}) =>
        eventfd \/ \E p \in Producers : producer[p] \in {"exchange", "wake"}

====
