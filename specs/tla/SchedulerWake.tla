---- MODULE SchedulerWake ----
EXTENDS Naturals, FiniteSets

\* Scope / traceability: why both sides of the pipe scheduler's wake-up protocol
\* need a full fence.
\*   - src/Kestrel.Transport.IoUring/Transport/IoUringPipeScheduler.cs
\*     (Schedule, TryPark, Unpark, DrainWorkItems)
\*   - src/Kestrel.Transport.IoUring/Transport/IoUringConnectionListener.cs
\*     (RunIoLoop, WaitForCompletions; the eventfd wakes the loop)
\*
\* The loop drains, announces that it is about to wait (_parked = 1), looks at the
\* queue once more and waits only if it is empty. A producer enqueues, then looks at
\* the announcement; if it is set, it exchanges it with 0, and whoever took the 1
\* writes the eventfd. Each side writes one variable and then reads the other's. If
\* either write can become visible after the read that follows it (a store buffer,
\* LoopFence or ProducerFence = FALSE), both can miss each other: the loop waits
\* with an item in the queue and nobody wakes it.
\*
\* Abstractions: a delayed store is one buffered write that becomes visible at any
\* later moment, at the latest with the thread's next interlocked operation. Other
\* accesses are sequentially consistent. The eventfd is a flag. The loop may also be
\* woken by a completion at any time, but the liveness property does not count on it.
\* Each producer schedules one item. What the loop's own thread schedules needs no
\* wake-up and is not modelled.

CONSTANTS
    Producers,
    LoopFence,
    ProducerFence

ASSUME
    /\ LoopFence \in BOOLEAN
    /\ ProducerFence \in BOOLEAN

VARIABLES
    items,       \* enqueued, visible to the loop, and not executed
    buffered,    \* enqueued, but the store is not visible yet
    parked,      \* _parked
    announcing,  \* the loop's store of 1 is not visible yet
    eventfd,     \* a wake was written and not read
    loop,        \* "drain", "look", "committed" (saw nothing, not in the kernel yet), "waiting"
    producer     \* "enqueue", "look", "exchange", "wake", "done"

Vars == << items, buffered, parked, announcing, eventfd, loop, producer >>

Init ==
    /\ items = {}
    /\ buffered = {}
    /\ parked = 0
    /\ announcing = FALSE
    /\ eventfd = FALSE
    /\ loop = "drain"
    /\ producer = [p \in Producers |-> "enqueue"]

Enqueue(p) ==
    /\ producer[p] = "enqueue"
    /\ IF ProducerFence
           THEN items' = items \cup {p} /\ UNCHANGED buffered
           ELSE buffered' = buffered \cup {p} /\ UNCHANGED items
    /\ producer' = [producer EXCEPT ![p] = "look"]
    /\ UNCHANGED << parked, announcing, eventfd, loop >>

ItemBecomesVisible(p) ==
    /\ p \in buffered
    /\ buffered' = buffered \ {p}
    /\ items' = items \cup {p}
    /\ UNCHANGED << parked, announcing, eventfd, loop, producer >>

LookAtAnnouncement(p) ==
    /\ producer[p] = "look"
    /\ producer' = [producer EXCEPT ![p] = IF parked = 1 THEN "exchange" ELSE "done"]
    /\ UNCHANGED << items, buffered, parked, announcing, eventfd, loop >>

\* Interlocked, so the item is visible as well.
TakeAnnouncement(p) ==
    /\ producer[p] = "exchange"
    /\ parked' = 0
    /\ items' = IF p \in buffered THEN items \cup {p} ELSE items
    /\ buffered' = buffered \ {p}
    /\ producer' = [producer EXCEPT ![p] = IF parked = 1 THEN "wake" ELSE "done"]
    /\ UNCHANGED << announcing, eventfd, loop >>

WriteEventFd(p) ==
    /\ producer[p] = "wake"
    /\ eventfd' = TRUE
    /\ producer' = [producer EXCEPT ![p] = "done"]
    /\ UNCHANGED << items, buffered, parked, announcing, loop >>

RunItem ==
    /\ loop = "drain"
    /\ \E p \in items : items' = items \ {p}
    /\ UNCHANGED << buffered, parked, announcing, eventfd, loop, producer >>

Announce ==
    /\ loop = "drain"
    /\ items = {}
    /\ loop' = "look"
    /\ IF LoopFence
           THEN parked' = 1 /\ UNCHANGED announcing
           ELSE announcing' = TRUE /\ UNCHANGED parked
    /\ UNCHANGED << items, buffered, eventfd, producer >>

AnnouncementBecomesVisible ==
    /\ announcing
    /\ parked' = 1
    /\ announcing' = FALSE
    /\ UNCHANGED << items, buffered, eventfd, loop, producer >>

FindWork ==
    /\ loop = "look"
    /\ items # {}
    /\ parked' = 0
    /\ announcing' = FALSE
    /\ loop' = "drain"
    /\ UNCHANGED << items, buffered, eventfd, producer >>

SeeNothing ==
    /\ loop = "look"
    /\ items = {}
    /\ loop' = "committed"
    /\ UNCHANGED << items, buffered, parked, announcing, eventfd, producer >>

\* Whatever was scheduled since the look.
Wait ==
    /\ loop = "committed"
    /\ loop' = "waiting"
    /\ UNCHANGED << items, buffered, parked, announcing, eventfd, producer >>

ReturnByEventFd ==
    /\ loop = "waiting"
    /\ eventfd
    /\ eventfd' = FALSE
    /\ parked' = 0
    /\ announcing' = FALSE
    /\ loop' = "drain"
    /\ UNCHANGED << items, buffered, producer >>

ReturnByOtherCompletion ==
    /\ loop = "waiting"
    /\ UNCHANGED eventfd
    /\ parked' = 0
    /\ announcing' = FALSE
    /\ loop' = "drain"
    /\ UNCHANGED << items, buffered, producer >>

Next ==
    \/ \E p \in Producers :
        Enqueue(p) \/ ItemBecomesVisible(p) \/ LookAtAnnouncement(p) \/ TakeAnnouncement(p) \/ WriteEventFd(p)
    \/ RunItem
    \/ Announce
    \/ AnnouncementBecomesVisible
    \/ FindWork
    \/ SeeNothing
    \/ Wait
    \/ ReturnByEventFd
    \/ ReturnByOtherCompletion

Spec == Init /\ [][Next]_Vars

LiveSpec ==
    /\ Spec
    /\ \A p \in Producers :
        /\ WF_Vars(Enqueue(p))
        /\ WF_Vars(ItemBecomesVisible(p))
        /\ WF_Vars(LookAtAnnouncement(p))
        /\ WF_Vars(TakeAnnouncement(p))
        /\ WF_Vars(WriteEventFd(p))
    /\ WF_Vars(RunItem)
    /\ WF_Vars(Announce)
    /\ WF_Vars(AnnouncementBecomesVisible)
    /\ WF_Vars(FindWork)
    /\ WF_Vars(SeeNothing)
    /\ WF_Vars(Wait)
    /\ WF_Vars(ReturnByEventFd)

TypeOK ==
    /\ items \subseteq Producers
    /\ buffered \subseteq Producers
    /\ parked \in {0, 1}
    /\ announcing \in BOOLEAN
    /\ eventfd \in BOOLEAN
    /\ loop \in {"drain", "look", "committed", "waiting"}
    /\ producer \in [Producers -> {"enqueue", "look", "exchange", "wake", "done"}]

\* An item in front of a waiting loop has a wake that is written or on its way.
NoItemWithoutWake ==
    (loop = "waiting" /\ items # {}) =>
        eventfd \/ \E p \in Producers : producer[p] \in {"look", "exchange", "wake"}

\* Everything scheduled runs, without any other completion.
EveryItemRuns ==
    \A p \in Producers : <>(producer[p] = "done" /\ p \notin items /\ p \notin buffered)

====
