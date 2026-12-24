---- MODULE AcceptDelivery ----
EXTENDS Naturals, Sequences, FiniteSets

\* Scope / traceability: what happens to a connection between the kernel's accept
\* and the application, when the listener of one ring is unbound and disposed at
\* the same time ("Connections the application never received" in
\* docs/LIFECYCLE.md).
\*   - src/Kestrel.Transport.IoUring/Transport/IoUringConnectionListener.cs
\*     (HandleAccept, DeliverAccepted, FlushPendingAccepts, DiscardParkedAccepts,
\*      ProcessLifecycleCommands, TrySubmitAcceptCancel, TryCompleteAcceptStop,
\*      ResumeAcceptIfIdle, FailRing, AcceptAsync, UnbindAsync, DisposeCoreAsync)
\*   - src/Kestrel.Transport.IoUring/Transport/IoUringConnection.cs (Discard)
\*
\* The steps of the ring's thread, of the unbinding and of the disposing thread
\* interleave at every shared variable: DeliverAccepted and UnbindAsync race on
\* _stopping and on the completion of the accept channel.
\*
\* Rules checked:
\*   - A connection has exactly one holder, and the application receives it at most
\*     once.
\*   - When unbind has completed, a connection the application did not receive is
\*     either in the accept channel, where it can still be accepted, or discarded.
\*     With DiscardParked = FALSE (the old behaviour) connections parked because
\*     the channel was full stayed connected until disposal, although nobody could
\*     accept them any more.
\*   - After disposal no connection stays open.
\*
\* Abstractions: Discard and the ring's thread closing the connection are two
\* steps; how a connection ends is ConnectionLifecycle.tla. Entries that are still
\* in the channel after unbind stay open for as long as the listener is not
\* disposed: that is the contract, not an omission. Admission, slots and the
\* timeouts of disposal are not modelled; several rings are MultiListener.tla.

CONSTANTS
    Connections,
    ChannelCapacity,
    DiscardParked

ASSUME
    /\ ChannelCapacity \in Nat \ {0}
    /\ DiscardParked \in BOOLEAN

None == "none"

VARIABLES
    conn,          \* "new", "open", "discarded" (abort recorded, app-side ends completed), "closed"
    accepting,     \* the multishot accept is armed
    cancelling,    \* a cancel of it is outstanding
    cq,            \* accepted connections, or None for the accept's final completion
    handing,       \* the connection DeliverAccepted is working on
    parked,        \* _pendingAccepts
    paused,        \* _acceptPaused
    channel,
    channelClosed,
    delivered,     \* received by the application
    stopping,      \* _stopping
    stopRequested, \* _acceptStopRequested
    stopBegun,     \* _acceptStopBegun
    stopped,       \* _acceptStopped: UnbindAsync returns
    unbind,        \* the unbinding thread: "idle", "stopping", "closed", "requested"
    dispose,       \* the disposing thread: "idle", "drain", "forceClose"
    loop           \* "running" or "failed"

Vars == << conn, accepting, cancelling, cq, handing, parked, paused, channel, channelClosed,
           delivered, stopping, stopRequested, stopBegun, stopped, unbind, dispose, loop >>

Range(s) == { s[i] : i \in 1..Len(s) }

Init ==
    /\ conn = [x \in Connections |-> "new"]
    /\ accepting = TRUE
    /\ cancelling = FALSE
    /\ cq = << >>
    /\ handing = None
    /\ parked = << >>
    /\ paused = FALSE
    /\ channel = << >>
    /\ channelClosed = FALSE
    /\ delivered = {}
    /\ stopping = FALSE
    /\ stopRequested = FALSE
    /\ stopBegun = FALSE
    /\ stopped = FALSE
    /\ unbind = "idle"
    /\ dispose = "idle"
    /\ loop = "running"

\* --- the ring's thread -----------------------------------------------------

Idle == loop = "running" /\ handing = None

Discarded(set) == [x \in Connections |-> IF x \in set /\ conn[x] = "open" THEN "discarded" ELSE conn[x]]

\* A connection accepted while stopping never becomes one: its descriptor is closed.
HandleAccept ==
    /\ Idle
    /\ cq # << >>
    /\ cq' = Tail(cq)
    /\ IF Head(cq) = None
           THEN /\ accepting' = FALSE
                /\ UNCHANGED << conn, handing >>
           ELSE /\ conn' = [conn EXCEPT ![Head(cq)] = IF stopping THEN "closed" ELSE "open"]
                /\ handing' = IF stopping THEN None ELSE Head(cq)
                /\ UNCHANGED accepting
    /\ UNCHANGED << cancelling, parked, paused, channel, channelClosed, delivered, stopping,
                    stopRequested, stopBegun, stopped, unbind, dispose, loop >>

CanWrite == ~channelClosed /\ Len(channel) < ChannelCapacity

\* DeliverAccepted, first check: TryWrite.
DeliverToChannel ==
    /\ handing # None
    /\ parked = << >>
    /\ CanWrite
    /\ channel' = Append(channel, handing)
    /\ handing' = None
    /\ UNCHANGED << conn, accepting, cancelling, cq, parked, paused, channelClosed, delivered,
                    stopping, stopRequested, stopBegun, stopped, unbind, dispose, loop >>

\* DeliverAccepted, TryWrite failed: the channel is full, or closed by an unbind.
DeliverElsewhere ==
    /\ handing # None
    /\ parked # << >> \/ ~CanWrite
    /\ handing' = None
    /\ IF stopping /\ DiscardParked
           THEN /\ conn' = Discarded({handing})
                /\ UNCHANGED << parked, paused, cancelling >>
           ELSE /\ parked' = Append(parked, handing)
                /\ paused' = TRUE
                /\ cancelling' = (cancelling \/ accepting)
                /\ UNCHANGED conn
    /\ UNCHANGED << accepting, cq, channel, channelClosed, delivered, stopping, stopRequested,
                    stopBegun, stopped, unbind, dispose, loop >>

FlushPendingAccepts ==
    /\ Idle
    /\ parked # << >>
    /\ CanWrite
    /\ channel' = Append(channel, Head(parked))
    /\ parked' = Tail(parked)
    /\ paused' = (Tail(parked) # << >>)
    /\ UNCHANGED << conn, accepting, cancelling, cq, handing, channelClosed, delivered, stopping,
                    stopRequested, stopBegun, stopped, unbind, dispose, loop >>

ResumeAccept ==
    /\ Idle
    /\ ~paused /\ ~accepting /\ ~cancelling /\ ~stopping
    /\ accepting' = TRUE
    /\ UNCHANGED << conn, cancelling, cq, handing, parked, paused, channel, channelClosed,
                    delivered, stopping, stopRequested, stopBegun, stopped, unbind, dispose, loop >>

BeginAcceptStop ==
    /\ Idle
    /\ stopRequested
    /\ ~stopBegun
    /\ stopBegun' = TRUE
    /\ IF DiscardParked
           THEN conn' = Discarded(Range(parked)) /\ parked' = << >> /\ paused' = FALSE
           ELSE UNCHANGED << conn, parked, paused >>
    /\ UNCHANGED << accepting, cancelling, cq, handing, channel, channelClosed, delivered,
                    stopping, stopRequested, stopped, unbind, dispose, loop >>

CancelAccept ==
    /\ Idle
    /\ stopRequested \/ paused
    /\ accepting
    /\ ~cancelling
    /\ cancelling' = TRUE
    /\ UNCHANGED << conn, accepting, cq, handing, parked, paused, channel, channelClosed,
                    delivered, stopping, stopRequested, stopBegun, stopped, unbind, dispose, loop >>

CompleteAcceptStop ==
    /\ Idle
    /\ stopping /\ stopBegun /\ ~accepting /\ ~cancelling
    /\ ~stopped
    /\ stopped' = TRUE
    /\ UNCHANGED << conn, accepting, cancelling, cq, handing, parked, paused, channel,
                    channelClosed, delivered, stopping, stopRequested, stopBegun, unbind,
                    dispose, loop >>

\* The abort a Discard requested is applied and the connection finalized.
CloseDiscarded(x) ==
    /\ Idle
    /\ conn[x] = "discarded"
    /\ conn' = [conn EXCEPT ![x] = "closed"]
    /\ UNCHANGED << accepting, cancelling, cq, handing, parked, paused, channel, channelClosed,
                    delivered, stopping, stopRequested, stopBegun, stopped, unbind, dispose, loop >>

\* Disposal aborts every connection that is left.
ForceClose ==
    /\ Idle
    /\ dispose = "forceClose"
    /\ \E x \in Connections : conn[x] = "open"
    /\ conn' = [x \in Connections |-> IF conn[x] = "open" THEN "closed" ELSE conn[x]]
    /\ UNCHANGED << accepting, cancelling, cq, handing, parked, paused, channel, channelClosed,
                    delivered, stopping, stopRequested, stopBegun, stopped, unbind, dispose, loop >>

\* FailRing and the end of RunIoLoop: the ring's connections end, the channel is
\* completed, and an unbind that waits is released. Accepted descriptors still in
\* the completion queue are closed by the drain (Teardown.tla).
LoopFails ==
    /\ Idle
    /\ loop' = "failed"
    /\ stopping' = TRUE
    /\ channelClosed' = TRUE
    /\ stopped' = TRUE
    /\ conn' = [x \in Connections |-> IF conn[x] = "new" /\ x \notin Range(cq) THEN "new" ELSE "closed"]
    /\ parked' = << >>
    /\ paused' = FALSE
    /\ accepting' = FALSE
    /\ cancelling' = FALSE
    /\ cq' = << >>
    /\ UNCHANGED << handing, channel, delivered, stopRequested, stopBegun, unbind, dispose >>

\* --- other threads ---------------------------------------------------------

AcceptAsync ==
    /\ channel # << >>
    /\ channel' = Tail(channel)
    /\ delivered' = delivered \cup {Head(channel)}
    /\ UNCHANGED << conn, accepting, cancelling, cq, handing, parked, paused, channelClosed,
                    stopping, stopRequested, stopBegun, stopped, unbind, dispose, loop >>

Unbind ==
    \/ /\ unbind = "idle"
       /\ unbind' = "stopping"
       /\ stopping' = TRUE
       /\ UNCHANGED << channelClosed, stopRequested >>
    \/ /\ unbind = "stopping"
       /\ unbind' = "closed"
       /\ channelClosed' = TRUE
       /\ UNCHANGED << stopping, stopRequested >>
    \/ /\ unbind = "closed"
       /\ unbind' = "requested"
       /\ stopRequested' = TRUE
       /\ UNCHANGED << stopping, channelClosed >>

UnbindAsync ==
    /\ Unbind
    /\ UNCHANGED << conn, accepting, cancelling, cq, handing, parked, paused, channel, delivered,
                    stopBegun, stopped, dispose, loop >>

\* Disposal unbinds first. Taking an entry out of the channel is what makes it the
\* disposing thread's: an AcceptAsync at the same time gets another one or null.
DisposeAsync ==
    \/ /\ dispose = "idle"
       /\ unbind = "requested" /\ stopped
       /\ dispose' = "drain"
       /\ UNCHANGED << conn, channel >>
    \/ /\ dispose = "drain"
       /\ channel # << >>
       /\ channel' = Tail(channel)
       /\ conn' = Discarded({Head(channel)})
       /\ UNCHANGED dispose
    \/ /\ dispose = "drain"
       /\ channel = << >>
       /\ dispose' = "forceClose"
       /\ UNCHANGED << conn, channel >>

Dispose ==
    /\ DisposeAsync
    /\ UNCHANGED << accepting, cancelling, cq, handing, parked, paused, channelClosed, delivered,
                    stopping, stopRequested, stopBegun, stopped, unbind, loop >>

\* --- kernel ----------------------------------------------------------------

KernelAccepts(x) ==
    /\ accepting
    /\ None \notin Range(cq)
    /\ conn[x] = "new"
    /\ x \notin Range(cq)
    /\ cq' = Append(cq, x)
    /\ UNCHANGED << conn, accepting, cancelling, handing, parked, paused, channel, channelClosed,
                    delivered, stopping, stopRequested, stopBegun, stopped, unbind, dispose, loop >>

\* The cancel ends the accept, or misses it (the accept was not cancellable yet).
KernelCancels ==
    /\ cancelling
    /\ cancelling' = FALSE
    /\ cq' = IF accepting /\ None \notin Range(cq) THEN Append(cq, None) ELSE cq
    /\ UNCHANGED << conn, accepting, handing, parked, paused, channel, channelClosed, delivered,
                    stopping, stopRequested, stopBegun, stopped, unbind, dispose, loop >>

KernelMissesCancel ==
    /\ cancelling
    /\ accepting
    /\ cancelling' = FALSE
    /\ UNCHANGED << conn, accepting, cq, handing, parked, paused, channel, channelClosed,
                    delivered, stopping, stopRequested, stopBegun, stopped, unbind, dispose, loop >>

LoopStep ==
    \/ HandleAccept
    \/ DeliverToChannel
    \/ DeliverElsewhere
    \/ FlushPendingAccepts
    \/ ResumeAccept
    \/ BeginAcceptStop
    \/ CancelAccept
    \/ CompleteAcceptStop
    \/ ForceClose
    \/ \E x \in Connections : CloseDiscarded(x)

Next ==
    \/ LoopStep
    \/ LoopFails
    \/ AcceptAsync
    \/ UnbindAsync
    \/ Dispose
    \/ \E x \in Connections : KernelAccepts(x)
    \/ KernelCancels
    \/ KernelMissesCancel

Spec == Init /\ [][Next]_Vars

\* The ring's thread runs, the kernel does not miss every cancel, and what was
\* started (unbind, dispose) continues. The application need not accept.
LiveSpec ==
    /\ Spec
    /\ WF_Vars(HandleAccept)
    /\ WF_Vars(DeliverToChannel)
    /\ WF_Vars(DeliverElsewhere)
    /\ WF_Vars(BeginAcceptStop)
    /\ WF_Vars(CancelAccept)
    /\ WF_Vars(CompleteAcceptStop)
    /\ WF_Vars(ForceClose)
    /\ \A x \in Connections : WF_Vars(CloseDiscarded(x))
    /\ SF_Vars(KernelCancels)
    /\ WF_Vars(unbind # "idle" /\ UnbindAsync)
    /\ WF_Vars(dispose # "idle" /\ Dispose)

\* --- properties ------------------------------------------------------------

TypeOK ==
    /\ conn \in [Connections -> {"new", "open", "discarded", "closed"}]
    /\ {accepting, cancelling, paused, channelClosed, stopping, stopRequested, stopBegun, stopped}
           \subseteq BOOLEAN
    /\ handing \in Connections \cup {None}
    /\ Range(channel) \cup Range(parked) \cup delivered \subseteq Connections
    /\ Len(channel) <= ChannelCapacity
    /\ unbind \in {"idle", "stopping", "closed", "requested"}
    /\ dispose \in {"idle", "drain", "forceClose"}
    /\ loop \in {"running", "failed"}

OneHolder ==
    /\ Cardinality(Range(channel)) = Len(channel)
    /\ Cardinality(Range(parked)) = Len(parked)
    /\ Range(channel) \cap Range(parked) = {}
    /\ delivered \cap (Range(channel) \cup Range(parked)) = {}
    /\ handing \notin Range(channel) \cup Range(parked) \cup delivered
    /\ \A x \in Connections :
           conn[x] = "open" =>
               x = handing \/ x \in Range(channel) \cup Range(parked) \cup delivered

\* Only a connection nobody else can have is discarded.
DeliveredIsNeverDiscarded == \A x \in delivered : conn[x] # "discarded"

ParkedOnlyWhilePaused == parked # << >> => paused

\* Unbind has completed: what is still open is with the application or can be
\* accepted by it.
UnbindLeavesOnlyAcceptableConnections ==
    stopped => \A x \in Connections : conn[x] = "open" => x \in delivered \cup Range(channel)

\* From the start of an unbind, a connection either reaches the application or its
\* channel, or is closed.
UndeliveredEventuallySettles ==
    \A x \in Connections :
        (stopping /\ conn[x] = "open" /\ x \notin delivered \cup Range(channel))
            ~> (conn[x] = "closed" \/ x \in delivered \cup Range(channel))

UnbindEventuallyCompletes == (unbind # "idle") ~> stopped

DisposeEventuallyClosesEverything ==
    (dispose # "idle") ~> (\A x \in Connections : conn[x] \in {"new", "closed"})

====
