---- MODULE ConnectionLifecycle ----
EXTENDS Naturals, Sequences, FiniteSets

\* Scope / traceability: one connection from accept to finalization, as specified
\* by docs/LIFECYCLE.md. The operators below have the names of the methods they
\* stand for and are evaluated in one step, because all of them run on the ring's
\* thread:
\*   - src/Kestrel.Transport.IoUring/Transport/IoUringConnection.cs
\*     (RecordShutdown, ApplyShutdown, CanArmReceive, OnReceived, WriteAndFlush,
\*      ResumeReceiveAfterFlush, OnReceiveEof, EndReceive, CompleteInput,
\*      RunSendLoopAsync, CompleteSend, ResumeSendRetry, Abort, DisposeAsync)
\*   - src/Kestrel.Transport.IoUring/Transport/IoUringConnectionListener.cs
\*     (ApplyShutdown, OnReceiveEnded, CancelReceive, ArmReceive, HandleRecv,
\*      HandleRecvWithoutData, DrainShutdownRequests, DrainRecvResubmitQueue,
\*      TryFinalize)
\*   - src/Kestrel.Transport.IoUring/Transport/ListenerRecvRetryState.cs
\*     (ProcessRecvRetry and ProcessRecvCancelRetry, which have guards of their
\*      own rather than CanArmReceive: see ArmsOnlyWhenAllowed)
\*
\* Rules checked (names as in docs/LIFECYCLE.md):
\*   O1  the transport never completes the application's output writer, so a block
\*       the application holds is never returned to the pool. A pipe returns all
\*       its blocks once both of its ends are completed. TransportCompletesWriter
\*       is the old behaviour: the writer was completed as soon as the connection
\*       started to close, for example because the client half-closed.
\*   W1  the memory of a send in flight is not released, whatever the wire action.
\*   F1  a connection is finalized only when nothing is outstanding, so every
\*       completion finds it.
\*   S1  no send is staged once the shutdown is applied.
\*   Receiving ends once; a shutdown recorded before that wins; an EOF is only
\*       reported after the data received before it; ending receiving does not end
\*       sending; a receive is armed only if CanArmReceive.
\*   Every connection that was shut down, or disposed by the application, is
\*       eventually finalized. EndReceiveOnlyOnCompletion is the mutation in which
\*       a shutdown waits for a completion to end receiving: a connection waiting
\*       for a receive retry has none coming. CancelAfterShutdown = FALSE is the
\*       code before commit 1d171b4, which relied on the wire action alone to end
\*       the receive: one that was prepared before the wire action and submitted
\*       after it can stay armed.
\*
\* Abstractions:
\*   1. The request flags (recv, cancel, send) are the owner's: set when a request
\*      is staged, cleared when its final completion is handled. The kernel holds a
\*      request while its flag is set and its final completion is not in the CQ. For
\*      a receive, preparing it (staged) and submitting it are two steps. A cancel
\*      is behind it in the submission queue. A send needs no such distinction:
\*      after the wire action it fails at once.
\*   2. "The submission queue is full" is a choice at each submission. Only the
\*      first attempt can fail: a retry is a step that succeeds or is not taken.
\*   3. Received data is a count. Whether the application keeps up (the flush
\*      completes at once) or not (the pipe pauses) is a choice at each write.
\*   4. The wire action (FIN or RST) is one fact, `applied`: it completes the
\*      receive and the send the kernel holds at that moment. A receive submitted
\*      later completes too, unless it is multishot and finds data: it may then wait
\*      for a wake-up that is over (stuck) until it is cancelled or the peer ends the
\*      connection. A graceful end depends on that "finds data": the send loop's own
\*      end does not cancel the receive (EndSendLoop), the completion with the data
\*      does (OnReceiveEnded). Which of FIN and RST is sent follows from the recorded
\*      reason. Abort(null), which sends FIN but may drop output, is not
\*      distinguished from Abort(reason).
\*   5. A send that is partly accepted by the peer is short at most once per block.
\*   6. The kernel's cancel can miss a receive that is about to complete anyway or
\*      goes on receiving (ENOENT, EALREADY), but not one that is stuck.
\*   7. ConnectionClosed, the socket feature, the slot's reuse and the receive
\*      budget are not modelled here (Listener.tla has slots and generations).

CONSTANTS
    Multishot,          \* multishot receive with provided buffers, or single-shot
    RecvChunks,         \* how much the peer may send
    SendBlocks,         \* how many blocks the application may write
    MaxBehind,          \* data queued behind a paused flush before the connection is aborted
    TransportCompletesWriter,
    EndReceiveOnlyOnCompletion,
    CancelAfterShutdown

ASSUME
    /\ Multishot \in BOOLEAN
    /\ RecvChunks \in Nat
    /\ SendBlocks \in Nat
    /\ MaxBehind \in Nat \ {0}
    /\ TransportCompletesWriter \in BOOLEAN
    /\ EndReceiveOnlyOnCompletion \in BOOLEAN
    /\ CancelAfterShutdown \in BOOLEAN

Reasons == {"graceful", "sendError", "abort"}
Causes == {"eof", "reset", "readerDone"}

VARIABLES
    c,      \* the connection
    cq,     \* its completions, in order
    peer,   \* "open", "closed" (sent FIN) or "reset"
    unread, \* data the peer may still send
    unwritten \* blocks the application may still write

Vars == << c, cq, peer, unread, unwritten >>

Init ==
    /\ \E armed \in BOOLEAN :
        c = [ \* shutdown
              recorded |-> "none",     \* the first reason; any thread
              requested |-> FALSE,     \* waits in _shutdownRequestQueue
              applied |-> FALSE,       \* ShutdownApplied
              \* requests not completed yet
              recv |-> armed,          \* HasRecvInFlight
              staged |-> armed,        \* that receive is prepared but not submitted
              late |-> FALSE,          \* it was submitted after the wire action
              stuck |-> FALSE,         \* the kernel does not look at the socket again
              cancel |-> FALSE,        \* RecvCancelPending
              send |-> FALSE,          \* HasSendInFlight
              \* retries of requests that found the submission queue full
              recvRetry |-> ~armed,
              cancelRetry |-> FALSE,
              \* receiving
              paused |-> FALSE,        \* RecvRearmPending
              flush |-> "none",        \* the paused flush: "waiting", then "resumed" or "readerDone"
              behind |-> 0,            \* _pendingRecvData
              eofPending |-> FALSE,    \* ReceiveEofPending
              stopping |-> FALSE,      \* _receiveStopping
              error |-> "none",        \* _receiveError
              ended |-> FALSE,         \* ReceiveEnded
              input |-> "open",        \* what the input writer was completed with
              \* sending
              loop |-> "reading",      \* then "sqWait", "sending", "done" (SendLoopCompleted)
              readCancelled |-> FALSE, \* CancelPendingRead
              queued |-> 0,            \* blocks in the output pipe
              shortSent |-> FALSE,     \* part of the first block is sent
              writerDone |-> FALSE,    \* the output pipe's two ends
              readerDone |-> FALSE,
              \* application
              holds |-> FALSE,         \* it is writing to a block of the output pipe
              inputDone |-> FALSE,     \* it completed the input reader
              disposed |-> FALSE,
              finalized |-> FALSE,
              \* observations
              heldBlockReturned |-> FALSE,
              dropped |-> FALSE,       \* received data that was never delivered
              armedWrongly |-> FALSE,
              sentAfterShutdown |-> FALSE ]
    /\ cq = << >>
    /\ peer = "open"
    /\ unread = RecvChunks
    /\ unwritten = SendBlocks

\* --- kernel view -----------------------------------------------------------

Cqe(op, res, more) == [op |-> op, res |-> res, more |-> more]
Completed(op) == \E i \in 1..Len(cq) : cq[i].op = op /\ ~cq[i].more
\* A staged receive also holds back a cancel behind it.
KernelHolds(op) ==
    /\ op \in {"recv", "cancel"} => ~c.staged
    /\ CASE op = "recv" -> c.recv [] op = "send" -> c.send [] op = "cancel" -> c.cancel
    /\ ~Completed(op)

\* --- output pipe -----------------------------------------------------------

\* Completing the second end of a pipe returns all of its blocks.
ReturnBlocks(x) ==
    IF x.writerDone /\ x.readerDone
        THEN [x EXCEPT !.queued = 0, !.heldBlockReturned = @ \/ x.holds]
        ELSE x

\* --- receiving -------------------------------------------------------------

CompleteInput(x, cause) ==
    IF x.ended
        THEN x
        ELSE LET reason == IF x.recorded # "none" THEN x.recorded ELSE cause IN
             [x EXCEPT !.ended = TRUE,
                       !.input = reason,
                       !.behind = 0,
                       !.dropped = @ \/ x.behind > 0]

\* CancelPendingFlush settles a paused flush without the application.
EndReceive(x, cause) ==
    IF x.ended
        THEN x
        ELSE IF ~x.paused
            THEN CompleteInput(x, cause)
            ELSE [x EXCEPT !.behind = 0,
                           !.dropped = @ \/ x.behind > 0,
                           !.error = IF @ = "none" THEN cause ELSE @,
                           !.stopping = TRUE,
                           !.flush = IF @ = "waiting" THEN "resumed" ELSE @]

CanArmReceive(x) ==
    ~x.ended /\ ~x.applied /\ ~x.recv /\ ~x.cancel /\ ~x.paused /\ ~x.eofPending

SubmitRecv(x) ==
    [x EXCEPT !.recv = TRUE, !.staged = TRUE, !.late = FALSE, !.stuck = FALSE,
              !.armedWrongly = @ \/ ~CanArmReceive(x)]

ArmReceive(x, room) ==
    IF ~CanArmReceive(x) THEN x
    ELSE IF room THEN SubmitRecv(x) ELSE [x EXCEPT !.recvRetry = TRUE]

CancelReceive(x, room) ==
    IF x.cancel THEN x
    ELSE IF room THEN [x EXCEPT !.cancel = TRUE] ELSE [x EXCEPT !.cancelRetry = TRUE]

TryFinalize(x) ==
    IF x.ended /\ x.loop = "done" /\ ~x.recv /\ ~x.send /\ ~x.cancel
        THEN [x EXCEPT !.finalized = TRUE, !.recvRetry = FALSE, !.cancelRetry = FALSE]
        ELSE x

\* TransportCompletesWriter: BeginCloseConnection used to complete the
\* application's writer here, whatever had ended receiving.
OnReceiveEnded(x, room) ==
    LET forgotten == [x EXCEPT !.recvRetry = FALSE, !.writerDone = @ \/ TransportCompletesWriter]
        stopped == IF forgotten.recv /\ (CancelAfterShutdown \/ ~forgotten.applied)
                       THEN CancelReceive(forgotten, room)
                       ELSE forgotten
    IN TryFinalize(ReturnBlocks(stopped))

\* --- shutdown and the end of the send loop ---------------------------------

RecordShutdown(x, reason) ==
    IF x.recorded = "none" THEN [x EXCEPT !.recorded = reason] ELSE x

\* EndReceive as part of a shutdown.
EndReceiveDirectly(x) ==
    IF EndReceiveOnlyOnCompletion THEN x ELSE EndReceive(x, "none")

\* The finally block of RunSendLoopAsync.
EndSendLoop(x, reason) ==
    LET shutDown == [RecordShutdown(x, reason) EXCEPT !.loop = "done", !.applied = TRUE]
    IN TryFinalize(EndReceiveDirectly(ReturnBlocks([shutDown EXCEPT !.readerDone = TRUE])))

\* IoUringConnection.ApplyShutdown: a loop waiting for submission queue space ends
\* inline, one waiting for data when its cancelled read is delivered, one waiting
\* for a send when the wire action completes that send.
WakeSendLoop(x) ==
    CASE x.loop = "reading" -> [x EXCEPT !.readCancelled = TRUE]
      [] x.loop = "sqWait" -> EndSendLoop(x, "graceful")
      [] OTHER -> x

\* The listener's ApplyShutdown.
ApplyShutdown(x, room) ==
    LET applied == IF x.applied THEN x ELSE WakeSendLoop([x EXCEPT !.applied = TRUE])
    IN OnReceiveEnded(EndReceiveDirectly(applied), room)

\* --- completions -----------------------------------------------------------

\* Writes `n` chunks. `pausesAt` is the chunk whose flush pauses, 0 for none.
\* Returns the connection and whether everything was written.
Write(x, n, pausesAt) ==
    IF x.inputDone
        THEN [conn |-> CompleteInput(x, "readerDone"), outcome |-> "ended"]
        ELSE IF pausesAt = 0
            THEN [conn |-> [x EXCEPT !.behind = 0], outcome |-> "continue"]
            ELSE [conn |-> [x EXCEPT !.behind = n - pausesAt, !.paused = TRUE, !.flush = "waiting"],
                  outcome |-> "deferred"]

OnReceived(x, pauses) ==
    IF x.ended \/ x.stopping
        THEN [conn |-> x, outcome |-> "ended"]
        ELSE IF x.paused
            THEN IF x.behind = MaxBehind
                     THEN [conn |-> RecordShutdown(x, "abort"), outcome |-> "shutdown"]
                     ELSE [conn |-> [x EXCEPT !.behind = @ + 1], outcome |-> "deferred"]
            ELSE Write(x, 1, IF pauses THEN 1 ELSE 0)

HandleRecv(x, cqe, pauses, room) ==
    LET y == IF cqe.more THEN x ELSE [x EXCEPT !.recv = FALSE, !.late = FALSE, !.stuck = FALSE]
        \* EndReceiveOnlyOnCompletion: the completion is what ends receiving.
        late == IF EndReceiveOnlyOnCompletion /\ y.applied THEN EndReceive(y, "none") ELSE y
        received == OnReceived(late, pauses)
        afterEnd(z) == IF z.ended THEN OnReceiveEnded(z, room) ELSE TryFinalize(z)
    IN CASE cqe.res = "data" ->
              (CASE received.outcome = "continue" -> ArmReceive(received.conn, room)
                 [] received.outcome = "deferred" ->
                        IF cqe.more THEN CancelReceive(received.conn, room) ELSE received.conn
                 [] received.outcome = "ended" -> OnReceiveEnded(received.conn, room)
                 [] received.outcome = "shutdown" -> ApplyShutdown(received.conn, room))
         [] cqe.res = "enobufs" /\ ~late.ended -> [late EXCEPT !.recvRetry = TRUE]
         [] cqe.res \in {"enobufs", "canceled"} -> TryFinalize(ArmReceive(late, room))
         [] cqe.res = "eof" ->
              IF late.paused /\ ~late.stopping /\ late.recorded = "none"
                  THEN TryFinalize([late EXCEPT !.eofPending = TRUE])
                  ELSE afterEnd(EndReceive(late, "eof"))
         [] cqe.res = "reset" -> afterEnd(EndReceive(late, "reset"))

SubmitSend(x, room) ==
    IF room
        THEN [x EXCEPT !.send = TRUE, !.loop = "sending",
                       !.sentAfterShutdown = @ \/ x.applied]
        ELSE [x EXCEPT !.loop = "sqWait"]

\* CompleteSend resumes the send loop inline.
HandleSend(x, cqe, room) ==
    LET y == [x EXCEPT !.send = FALSE]
    IN CASE cqe.res = "error" -> EndSendLoop(y, "sendError")
         [] cqe.res # "error" /\ y.applied -> EndSendLoop(y, "graceful")
         [] cqe.res = "short" /\ ~y.applied -> SubmitSend([y EXCEPT !.shortSent = TRUE], room)
         [] cqe.res = "full" /\ ~y.applied ->
              [y EXCEPT !.queued = @ - 1, !.shortSent = FALSE, !.loop = "reading"]

HandleCancel(x, room) ==
    TryFinalize(ArmReceive([x EXCEPT !.cancel = FALSE], room))

\* --- owner steps -----------------------------------------------------------

HandleCompletion ==
    /\ cq # << >>
    /\ cq' = Tail(cq)
    /\ \E pauses, room \in BOOLEAN :
        c' = CASE Head(cq).op = "recv" -> HandleRecv(c, Head(cq), pauses, room)
               [] Head(cq).op = "send" -> HandleSend(c, Head(cq), room)
               [] Head(cq).op = "cancel" -> HandleCancel(c, room)
    /\ UNCHANGED << peer, unread, unwritten >>

DrainShutdownRequest ==
    /\ c.requested
    /\ \E room \in BOOLEAN :
        c' = LET x == [c EXCEPT !.requested = FALSE]
             IN IF x.finalized THEN x ELSE ApplyShutdown(x, room)
    /\ UNCHANGED << cq, peer, unread, unwritten >>

\* DrainRecvResubmitQueue: the paused flush has settled.
ResumeReceive ==
    /\ c.paused
    /\ c.flush # "waiting"
    /\ \E pausesAt \in 0..c.behind, room \in BOOLEAN :
        LET x == [c EXCEPT !.paused = FALSE, !.flush = "none"]
            stopped == x.stopping \/ c.flush = "readerDone" \/ x.recorded # "none"
            written == Write(x, x.behind, pausesAt)
        IN /\ stopped => pausesAt = 0
           /\ c' = IF stopped
                       THEN OnReceiveEnded(
                                CompleteInput(x, IF c.flush = "readerDone" /\ x.error = "none"
                                                     THEN "readerDone" ELSE x.error), room)
                       ELSE IF x.behind = 0 \/ written.outcome = "continue"
                           THEN IF x.eofPending
                                    THEN OnReceiveEnded(CompleteInput([x EXCEPT !.behind = 0], "eof"), room)
                                    ELSE ArmReceive([x EXCEPT !.behind = 0], room)
                           ELSE IF written.outcome = "ended"
                               THEN OnReceiveEnded(written.conn, room)
                               ELSE written.conn
    /\ UNCHANGED << cq, peer, unread, unwritten >>

\* ReadAsync returned.
RunSendLoop ==
    /\ c.loop = "reading"
    /\ c.readCancelled \/ c.queued > 0 \/ c.writerDone
    /\ \E room \in BOOLEAN :
        c' = IF c.applied \/ c.readCancelled \/ c.queued = 0
                 THEN EndSendLoop(c, "graceful")
                 ELSE SubmitSend(c, room)
    /\ UNCHANGED << cq, peer, unread, unwritten >>

ResumeSendRetry ==
    /\ c.loop = "sqWait"
    /\ c' = SubmitSend(c, TRUE)
    /\ UNCHANGED << cq, peer, unread, unwritten >>

\* ProcessRecvRetry. Its guard leaves out ReceiveEnded and ReceiveEofPending.
RetryReceive ==
    /\ c.recvRetry
    /\ c' = [(IF c.applied \/ c.recv \/ c.cancel \/ c.paused THEN c ELSE SubmitRecv(c))
                 EXCEPT !.recvRetry = FALSE]
    /\ UNCHANGED << cq, peer, unread, unwritten >>

\* ProcessRecvCancelRetry. Also after a shutdown, as long as the receive is armed.
RetryCancel ==
    /\ c.cancelRetry
    /\ ~c.recv \/ ~c.cancel
    /\ c' = [c EXCEPT !.cancelRetry = FALSE, !.cancel = @ \/ c.recv]
    /\ UNCHANGED << cq, peer, unread, unwritten >>

\* The loop submits what was prepared, before it waits for completions.
SubmitStaged ==
    /\ c.staged
    /\ c' = [c EXCEPT !.staged = FALSE, !.late = c.applied]
    /\ UNCHANGED << cq, peer, unread, unwritten >>

\* --- application -----------------------------------------------------------

\* A block that arrives after the transport's end is completed is dropped.
AppGetMemory ==
    /\ unwritten > 0
    /\ ~c.holds
    /\ ~c.disposed
    /\ c' = [c EXCEPT !.holds = TRUE]
    /\ unwritten' = unwritten - 1
    /\ UNCHANGED << cq, peer, unread >>

AppFlush ==
    /\ c.holds
    /\ c' = [c EXCEPT !.holds = FALSE, !.queued = IF c.readerDone THEN @ ELSE @ + 1]
    /\ UNCHANGED << cq, peer, unread, unwritten >>

AppReads ==
    /\ c.flush = "waiting"
    /\ c' = [c EXCEPT !.flush = "resumed"]
    /\ UNCHANGED << cq, peer, unread, unwritten >>

ReaderDone(x) ==
    [x EXCEPT !.inputDone = TRUE, !.flush = IF @ = "waiting" THEN "readerDone" ELSE @]

AppCompletesReader ==
    /\ ~c.inputDone
    /\ c' = ReaderDone(c)
    /\ UNCHANGED << cq, peer, unread, unwritten >>

AppAborts ==
    /\ ~c.requested
    /\ c.recorded # "abort"
    /\ c' = [RecordShutdown(c, "abort") EXCEPT !.requested = TRUE]
    /\ UNCHANGED << cq, peer, unread, unwritten >>

\* The application has stopped using its ends before it disposes the connection.
AppDisposes ==
    /\ ~c.disposed
    /\ ~c.holds
    /\ c' = ReturnBlocks([ReaderDone(c) EXCEPT !.disposed = TRUE, !.writerDone = TRUE])
    /\ UNCHANGED << cq, peer, unread, unwritten >>

\* --- kernel and peer -------------------------------------------------------

Post(completions) ==
    /\ cq' = cq \o completions
    /\ UNCHANGED << peer, unwritten >>

KernelReceives ==
    /\ KernelHolds("recv")
    /\ ~c.stuck
    /\ unread > 0
    /\ peer = "open"
    /\ unread' = unread - 1
    /\ \E more \in {FALSE, Multishot} :
        /\ Post(<< Cqe("recv", "data", more) >>)
        /\ c' \in {c, [c EXCEPT !.stuck = more /\ c.late]}

\* The pool of provided buffers is empty.
KernelLacksBuffers ==
    /\ Multishot
    /\ KernelHolds("recv")
    /\ ~c.applied
    /\ Post(<< Cqe("recv", "enobufs", FALSE) >>)
    /\ UNCHANGED << c, unread >>

\* The peer closed or reset, or our own wire action ended the TCP connection.
KernelEndsReceive ==
    /\ KernelHolds("recv")
    /\ \/ peer \in {"closed", "reset"}
       \/ c.applied /\ ~c.stuck
    /\ \E res \in {"eof", "reset"} :
        /\ ~c.applied => res = (IF peer = "closed" THEN "eof" ELSE "reset")
        /\ Post(<< Cqe("recv", res, FALSE) >>)
    /\ UNCHANGED << c, unread >>

KernelCancels ==
    /\ KernelHolds("cancel")
    /\ LET done == Cqe("cancel", "done", FALSE)
           canceled == Cqe("recv", "canceled", FALSE)
       IN \/ ~(KernelHolds("recv") /\ c.stuck) /\ Post(<< done >>)
          \/ KernelHolds("recv") /\ (Post(<< canceled, done >>) \/ Post(<< done, canceled >>))
    /\ UNCHANGED << c, unread >>

\* With fairness this assumes a peer that reads.
KernelSends ==
    /\ KernelHolds("send")
    /\ \E res \in {"full", "short", "error"} :
        /\ res = "short" => ~c.shortSent
        /\ res = "error" => peer = "reset" \/ c.applied
        /\ peer = "reset" => res = "error"
        /\ Post(<< Cqe("send", res, FALSE) >>)
    /\ UNCHANGED << c, unread >>

PeerEnds ==
    /\ peer = "open"
    /\ peer' \in {"closed", "reset"}
    /\ UNCHANGED << c, cq, unread, unwritten >>

Next ==
    \/ HandleCompletion
    \/ DrainShutdownRequest
    \/ ResumeReceive
    \/ RunSendLoop
    \/ ResumeSendRetry
    \/ RetryReceive
    \/ RetryCancel
    \/ SubmitStaged
    \/ AppGetMemory
    \/ AppFlush
    \/ AppReads
    \/ AppCompletesReader
    \/ AppAborts
    \/ AppDisposes
    \/ KernelReceives
    \/ KernelLacksBuffers
    \/ KernelEndsReceive
    \/ KernelCancels
    \/ KernelSends
    \/ PeerEnds

Spec == Init /\ [][Next]_Vars

\* The ring's thread keeps running and the kernel completes what it can complete.
\* Nothing is assumed about the application or about when the peer closes.
LiveSpec ==
    /\ Spec
    /\ WF_Vars(HandleCompletion)
    /\ WF_Vars(DrainShutdownRequest)
    /\ WF_Vars(ResumeReceive)
    /\ WF_Vars(RunSendLoop)
    /\ WF_Vars(ResumeSendRetry)
    /\ WF_Vars(RetryReceive)
    /\ WF_Vars(RetryCancel)
    /\ WF_Vars(SubmitStaged)
    /\ WF_Vars(KernelEndsReceive)
    /\ WF_Vars(KernelCancels)
    /\ WF_Vars(KernelSends)

\* --- properties ------------------------------------------------------------

TypeOK ==
    /\ c.recorded \in Reasons \cup {"none"}
    /\ {c.requested, c.applied, c.recv, c.staged, c.late, c.stuck, c.cancel, c.send, c.recvRetry, c.cancelRetry, c.paused,
        c.eofPending, c.stopping, c.ended, c.readCancelled, c.shortSent, c.writerDone, c.readerDone,
        c.holds, c.inputDone, c.disposed, c.finalized} \subseteq BOOLEAN
    /\ c.flush \in {"none", "waiting", "resumed", "readerDone"}
    /\ c.behind \in 0..MaxBehind
    /\ c.error \in Causes \cup {"none"}
    /\ c.input \in Reasons \cup Causes \cup {"open"}
    /\ c.loop \in {"reading", "sqWait", "sending", "done"}
    /\ c.queued \in 0..SendBlocks
    /\ peer \in {"open", "closed", "reset"}
    /\ unread \in 0..RecvChunks
    /\ unwritten \in 0..SendBlocks
    /\ \A i \in 1..Len(cq) : cq[i].op \in {"recv", "send", "cancel"} /\ cq[i].more \in BOOLEAN

\* O1.
HeldBlockNeverReturned == ~c.heldBlockReturned

OnlyApplicationCompletesOutput == c.writerDone => c.disposed

\* W1: the pages of a send stay until its completion.
SendMemoryStaysUntilCompletion == c.send => ~c.readerDone /\ c.queued > 0

\* F1.
FinalizedMeansNothingOutstanding ==
    c.finalized => /\ ~c.recv /\ ~c.staged /\ ~c.send /\ ~c.cancel
                   /\ cq = << >>
                   /\ c.ended /\ c.loop = "done" /\ c.applied

\* S1.
NoSendAfterShutdown == ~c.sentAfterShutdown

ArmsOnlyWhenAllowed == ~c.armedWrongly

\* Why ProcessRecvRetry may leave out ReceiveEnded: after a shutdown it checks that
\* instead, and otherwise OnReceiveEnded has removed the retry. Likewise an EOF is
\* only pending while the flush is.
EndedReceiveIsNotRetried == (c.ended /\ ~c.applied => ~c.recvRetry) /\ (c.eofPending /\ ~c.ended => c.paused)

InputCompletedOnce == c.ended <=> c.input # "open"

EofFollowsItsData == c.input = "eof" => ~c.dropped

\* FIN is sent only after everything the application wrote.
GracefulMeansEverythingSent == c.recorded = "graceful" => c.queued = 0 /\ c.writerDone

ShutdownIsRecordedBeforeItIsApplied == c.applied => c.recorded # "none"

ShutdownReasonWins ==
    [][(~c.ended /\ c'.ended /\ c.recorded # "none") => c'.input = c.recorded]_Vars

FirstReasonWins ==
    [][c.recorded # "none" => c'.recorded = c.recorded]_Vars

\* Receiving can end for a reason that is not a shutdown; sending goes on.
EndOfReceivingDoesNotShutDown ==
    [][(c'.ended /\ c'.input \in Causes /\ ~c.ended) => c'.applied = c.applied]_Vars

ShutdownEventuallyFinalizes ==
    (c.recorded # "none") ~> c.finalized

DisposeEventuallyFinalizes ==
    c.disposed ~> c.finalized

\* Also after receiving has ended: what the application wrote is sent, unless the
\* connection is shut down.
OutputEventuallySent ==
    (c.queued > 0) ~> (c.queued = 0 \/ c.applied)

ReceiveEventuallyArmed ==
    (~c.ended /\ ~c.recv) ~> (c.recv \/ c.ended \/ c.applied \/ c.flush = "waiting")

====
