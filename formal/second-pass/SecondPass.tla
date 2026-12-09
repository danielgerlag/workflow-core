----------------------------- MODULE SecondPass -----------------------------
(***************************************************************************)
(* QueueConsumer second-pass logic (src/WorkflowCore/Services/              *)
(* BackgroundTasks/QueueConsumer.cs, master ef1f296) for ONE item id.       *)
(*                                                                         *)
(* The dispatcher (Execute, lines 69-144) is one thread. ExecuteItem       *)
(* (lines 175-204) runs as a separate task. IndexConsumer sets             *)
(* EnableSecondPasses = true; WorkflowConsumer/EventConsumer keep false    *)
(* and re-queue instead.                                                   *)
(*                                                                         *)
(* Ghost "dirty": an index request was queued after the last time          *)
(* ProcessItem started reading the workflow, so the index may be stale.    *)
(*                                                                         *)
(* Abstractions: ConcurrentHashSet ops and _activeTasks lock sections are  *)
(* atomic; ProcessItem is opaque (start = fetch, then end).                *)
(***************************************************************************)
EXTENDS Naturals

CONSTANTS SecondPasses, MaxEnq, Fixed  \* Fixed: model of the proposed fix (see README)

VARIABLES q, active, sp, dp, ex, dirty, enq

vars == <<q, active, sp, dp, ex, dirty, enq>>

Init == /\ q = 0 /\ active = FALSE /\ sp = FALSE
        /\ dp = "deq"      \* dispatcher pc: deq | has | new
        /\ ex = "none"     \* ExecuteItem pc: none | start | proc | check | fin1 | fin2
        /\ dirty = FALSE /\ enq = 0

\* Workflow state changed; WorkflowConsumer queues an Index item (line 79).
Enqueue == /\ enq < MaxEnq /\ q' = q + 1 /\ enq' = enq + 1 /\ dirty' = TRUE
           /\ UNCHANGED <<active, sp, dp, ex>>

\* Lines 90-107: DequeueWork, then read hasTask under lock.
DDequeue == /\ dp = "deq" /\ q > 0
            /\ IF Fixed /\ active
                 THEN \* fix: hasTask check and _secondPasses.Add in one lock section
                      /\ sp' = TRUE /\ dp' = "deq"
                      /\ q' = IF SecondPasses THEN q - 1 ELSE q
                 ELSE /\ q' = q - 1 /\ UNCHANGED sp
                      /\ dp' = IF active THEN "has" ELSE "new"
            /\ UNCHANGED <<active, ex, dirty, enq>>

\* Lines 108-116: item already active -> remember a second pass.
DHas == /\ dp = "has" /\ sp' = TRUE
        /\ q' = IF SecondPasses THEN q ELSE q + 1
        /\ dp' = "deq"
        /\ UNCHANGED <<active, ex, dirty, enq>>

\* Lines 118-125: TryRemove, add to _activeTasks, start ExecuteItem.
DNew == /\ dp = "new" /\ ex = "none"
        /\ sp' = FALSE /\ active' = TRUE /\ ex' = "start" /\ dp' = "deq"
        /\ UNCHANGED <<q, dirty, enq>>

\* ProcessItem fetches the workflow (IndexConsumer.FetchWorkflow).
XFetch == /\ ex = "start" /\ ex' = "proc" /\ dirty' = FALSE
          /\ UNCHANGED <<q, active, sp, dp, enq>>
XEnd   == /\ ex = "proc" /\ ex' = "check" /\ UNCHANGED <<q, active, sp, dp, dirty, enq>>

\* Lines 180-184: while (EnableSecondPasses && _secondPasses.Contains(itemId)).
XCheck == /\ ex = "check"
          /\ IF SecondPasses /\ sp
               THEN sp' = FALSE /\ ex' = "start" /\ UNCHANGED active
               ELSE IF Fixed
                 THEN \* fix: no pending pass -> leave _activeTasks in the same lock section
                      ex' = "none" /\ sp' = FALSE /\ active' = FALSE
                 ELSE ex' = "fin1" /\ UNCHANGED <<sp, active>>
          /\ UNCHANGED <<q, dp, dirty, enq>>

\* Lines 197-198: waitHandle.Set(); _secondPasses.TryRemove(itemId)   (#1444)
XFin1 == /\ ex = "fin1" /\ sp' = FALSE /\ ex' = "fin2"
         /\ UNCHANGED <<q, active, dp, dirty, enq>>
\* Lines 199-202: _activeTasks.Remove(itemId)
XFin2 == /\ ex = "fin2" /\ active' = FALSE /\ ex' = "none"
         /\ UNCHANGED <<q, sp, dp, dirty, enq>>

Quiescent == q = 0 /\ dp = "deq" /\ ex = "none" /\ ~active
Done == Quiescent /\ enq = MaxEnq /\ UNCHANGED vars

Next == Enqueue \/ DDequeue \/ DHas \/ DNew \/ XFetch \/ XEnd \/ XCheck \/ XFin1 \/ XFin2 \/ Done

Spec == Init /\ [][Next]_vars
FairSpec == Spec /\ WF_vars(DDequeue) /\ WF_vars(DHas) /\ WF_vars(DNew)
            /\ WF_vars(XFetch) /\ WF_vars(XEnd) /\ WF_vars(XCheck) /\ WF_vars(XFin1) /\ WF_vars(XFin2)

\* Every index request is eventually served by a ProcessItem that reads the
\* workflow after the request was queued.
NoLostPass == Quiescent => ~dirty
\* #1444's goal: no stale _secondPasses entry survives when nothing is running.
NoStaleSecondPass == Quiescent => ~sp
\* Liveness form of NoLostPass.
EventuallyIndexed == dirty ~> ~dirty
=============================================================================
