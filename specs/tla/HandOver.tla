---- MODULE HandOver ----
EXTENDS Naturals, FiniteSets

\* Scope / traceability: a ring gives connections it accepted to another ring, which
\* may stop at the same time.
\*   - src/Kestrel.Transport.IoUring/Transport/IoUringConnectionListener.cs
\*     (TryHandOver, TryTakeOver, AcceptHandedOver, StopTakingOver, CloseHandedOver)
\*
\* The giving ring checks that the taking ring is open, enqueues the descriptor and
\* then checks once more. The taking ring serves what is queued; when its loop ends
\* it declares itself closed and closes what is left. Without the second check
\* (Recheck = FALSE) a descriptor enqueued after that last look stays open for ever:
\* the client waits for a server that does not know about it.
\*
\* Abstractions: every access is sequentially consistent (the enqueue and the second
\* check are separated by a full fence, the declaration is interlocked). Taking a
\* descriptor out of the queue is atomic. "served" includes closing it because the
\* taking ring is unbinding. One taking ring; the giving ones are independent.

CONSTANTS
    Connections,
    Recheck

ASSUME Recheck \in BOOLEAN

VARIABLES
    fd,      \* "accepted", "checked", "queued", "kept", "served", "closed"
    giver,   \* its giving ring: "check", "enqueue", "recheck", "close", "done"
    ring,    \* the taking ring: "running", "closing", "ended"
    closed   \* _handOverClosed

Vars == << fd, giver, ring, closed >>

Init ==
    /\ fd = [c \in Connections |-> "accepted"]
    /\ giver = [c \in Connections |-> "check"]
    /\ ring = "running"
    /\ closed = FALSE

Check(c) ==
    /\ giver[c] = "check"
    /\ IF closed
           THEN fd' = [fd EXCEPT ![c] = "kept"] /\ giver' = [giver EXCEPT ![c] = "done"]
           ELSE UNCHANGED fd /\ giver' = [giver EXCEPT ![c] = "enqueue"]
    /\ UNCHANGED << ring, closed >>

Enqueue(c) ==
    /\ giver[c] = "enqueue"
    /\ fd' = [fd EXCEPT ![c] = "queued"]
    /\ giver' = [giver EXCEPT ![c] = IF Recheck THEN "recheck" ELSE "done"]
    /\ UNCHANGED << ring, closed >>

CheckAgain(c) ==
    /\ giver[c] = "recheck"
    /\ giver' = [giver EXCEPT ![c] = IF closed THEN "close" ELSE "done"]
    /\ UNCHANGED << fd, ring, closed >>

\* The giver closes whatever it finds in the queue, not only its own.
GiverCloses(c) ==
    /\ giver[c] = "close"
    /\ IF \E x \in Connections : fd[x] = "queued"
           THEN /\ \E x \in Connections : fd[x] = "queued" /\ fd' = [fd EXCEPT ![x] = "closed"]
                /\ UNCHANGED giver
           ELSE /\ giver' = [giver EXCEPT ![c] = "done"]
                /\ UNCHANGED fd
    /\ UNCHANGED << ring, closed >>

Serve ==
    /\ ring = "running"
    /\ \E c \in Connections : fd[c] = "queued" /\ fd' = [fd EXCEPT ![c] = "served"]
    /\ UNCHANGED << giver, ring, closed >>

StopTakingOver ==
    /\ ring = "running"
    /\ ring' = "closing"
    /\ closed' = TRUE
    /\ UNCHANGED << fd, giver >>

CloseQueued ==
    /\ ring = "closing"
    /\ \E c \in Connections : fd[c] = "queued" /\ fd' = [fd EXCEPT ![c] = "closed"]
    /\ UNCHANGED << giver, ring, closed >>

End ==
    /\ ring = "closing"
    /\ \A c \in Connections : fd[c] # "queued"
    /\ ring' = "ended"
    /\ UNCHANGED << fd, giver, closed >>

Next ==
    \/ \E c \in Connections : Check(c) \/ Enqueue(c) \/ CheckAgain(c) \/ GiverCloses(c)
    \/ Serve
    \/ StopTakingOver
    \/ CloseQueued
    \/ End

Spec == Init /\ [][Next]_Vars

\* The taking ring runs or ends, but does not get stuck; that is what quarantine is for.
LiveSpec ==
    /\ Spec
    /\ \A c \in Connections :
        WF_Vars(Check(c)) /\ WF_Vars(Enqueue(c)) /\ WF_Vars(CheckAgain(c)) /\ WF_Vars(GiverCloses(c))
    /\ WF_Vars(Serve)
    /\ WF_Vars(CloseQueued)
    /\ WF_Vars(End)

TypeOK ==
    /\ fd \in [Connections -> {"accepted", "queued", "kept", "served", "closed"}]
    /\ giver \in [Connections -> {"check", "enqueue", "recheck", "close", "done"}]
    /\ ring \in {"running", "closing", "ended"}
    /\ closed \in BOOLEAN

\* A served, kept or closed descriptor never changes again.
OneOwner ==
    [][\A c \in Connections : fd[c] \in {"kept", "served", "closed"} => fd'[c] = fd[c]]_Vars

\* Once the taking ring has ended, a queued descriptor still has a giver that will close it.
NothingForgotten ==
    ring = "ended" => \A c \in Connections : fd[c] = "queued" =>
        \E x \in Connections : giver[x] \in {"recheck", "close"}

EveryConnectionIsSettled ==
    \A c \in Connections : <>(fd[c] \in {"kept", "served", "closed"})

====
