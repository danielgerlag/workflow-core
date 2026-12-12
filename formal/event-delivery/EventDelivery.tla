---------------------------- MODULE EventDelivery ----------------------------
(***************************************************************************)
(* Workflow Core event delivery, modelled from master ef1f296 (v3.23.0).   *)
(*                                                                         *)
(* Actors (one row per C# method; line refs are in formal/README.md):     *)
(*  - Publish        WorkflowController.PublishEvent  (CreateEvent+Queue)   *)
(*  - EC*            EventConsumer.ProcessItem / SeedSubscription          *)
(*  - WC*            WorkflowConsumer.ProcessItem / TryProcessSubscription *)
(*  - Poll*          RunnablePoller.PollEvents / PollWorkflows             *)
(*  - GreyExpire*    GreyList TTL (5 min) elapsing                         *)
(*                                                                         *)
(* Each workflow has exactly one WaitFor pointer:                          *)
(*   init -> waiting (subscription persisted) -> published -> done.        *)
(* All events share one EventName/EventKey, so every event matches every   *)
(* subscription whose SubscribeAsOf <= EventTime.                          *)
(*                                                                         *)
(* Abstractions:                                                           *)
(*  - Locks never expire (SingleNodeLockProvider; RedLock/Azure renew).    *)
(*  - Queue is an at-least-once bag of ids; a host never runs the same     *)
(*    id twice concurrently (QueueConsumer._activeTasks).                  *)
(*  - "Retention elapsed" is a nondeterministic choice (time abstracted).  *)
(*  - Sibling reads in SeedSubscription are one atomic snapshot.           *)
(*  - Everything done while holding the workflow lock is one step.         *)
(*  - TryProcessSubscription's 10 x IdleTime retry loop is abstracted as:  *)
(*    while the event lock is held by someone else it may give up.         *)
(*  - Persistence calls never throw (exception paths not modelled).        *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets, TLC

CONSTANTS Hosts, Wfs, NE, SubAsOfNow, AllowGiveUp, AllowCrash, MaxQ

Evts == 1..NE
NONE == 0
FREE == "free"

VARIABLES clock, evPub, evTime, evProc, sub, wf, got, delivered, completions,
          lkE, lkW, qE, qW, greyE, greyW, ec, wc, orderBad, claimed, expired

vars == <<clock, evPub, evTime, evProc, sub, wf, got, delivered, completions,
          lkE, lkW, qE, qW, greyE, greyW, ec, wc, orderBad, claimed, expired>>

ECIdle == [pc |-> "idle", rem |-> {}, toQ |-> {}, ok |-> TRUE, cur |-> "none"]
WCIdle == [pc |-> "idle", rem |-> {}, all |-> {}]

Init ==
  /\ clock = 0
  /\ evPub = [e \in Evts |-> FALSE]
  /\ evTime = [e \in Evts |-> 0]
  /\ evProc = [e \in Evts |-> FALSE]
  /\ sub = [w \in Wfs |-> [live |-> FALSE, asOf |-> 0, made |-> FALSE]]
  /\ wf = [w \in Wfs |-> [ptr |-> "init", st |-> "runnable", nxt |-> TRUE]]
  /\ got = [w \in Wfs |-> NONE]
  /\ delivered = [w \in Wfs |-> 0]
  /\ completions = [w \in Wfs |-> 0]
  /\ lkE = [e \in Evts |-> FREE]
  /\ lkW = [w \in Wfs |-> FREE]
  /\ qE = [e \in Evts |-> 0]
  /\ qW = [w \in Wfs |-> 1]          \* StartWorkflow queues the new instance
  /\ greyE = [h \in Hosts |-> {}]
  /\ greyW = [h \in Hosts |-> {}]
  /\ ec = [h \in Hosts |-> [e \in Evts |-> ECIdle]]
  /\ wc = [h \in Hosts |-> [w \in Wfs |-> WCIdle]]
  /\ orderBad = FALSE
  /\ claimed = [e \in Evts |-> FALSE]   \* ghost: delivered to some pointer
  /\ expired = [e \in Evts |-> FALSE]   \* ghost: dropped by retention expiry

Matches(e, w) == evPub[e] /\ sub[w].made /\ evTime[e] >= sub[w].asOf

AddQ(q, S) == [x \in DOMAIN q |-> IF x \in S THEN q[x] + 1 ELSE q[x]]

(* WorkflowController.PublishEvent: CreateEvent then QueueWork(Event).    *)
Publish(e) ==
  /\ ~evPub[e]
  /\ \A x \in 1..(e-1) : evPub[x]
  /\ clock' = clock + 1
  /\ evTime' = [evTime EXCEPT ![e] = clock + 1]
  /\ evPub' = [evPub EXCEPT ![e] = TRUE]
  /\ qE' = [qE EXCEPT ![e] = @ + 1]
  /\ UNCHANGED <<evProc, sub, wf, got, delivered, completions, lkE, lkW, qW,
                 greyE, greyW, ec, wc, orderBad>>
  /\ UNCHANGED <<claimed, expired>>

(* QueueConsumer.Execute dequeues; EventConsumer.ProcessItem line 36.     *)
ECDequeue(h, e) ==
  /\ qE[e] > 0 /\ ec[h][e].pc = "idle"
  /\ qE' = [qE EXCEPT ![e] = @ - 1]
  /\ IF lkE[e] = FREE
       THEN /\ lkE' = [lkE EXCEPT ![e] = h]
            /\ ec' = [ec EXCEPT ![h][e].pc = "read"]
       ELSE UNCHANGED <<lkE, ec>>        \* "Event locked": item dropped
  /\ UNCHANGED <<clock, evPub, evTime, evProc, sub, wf, got, delivered,
                 completions, lkW, qW, greyE, greyW, wc, orderBad>>
  /\ UNCHANGED <<claimed, expired>>

(* EventConsumer lines 45-87: GetEvent, IsProcessed, GetSubscriptions.     *)
ECRead(h, e) ==
  /\ ec[h][e].pc = "read"
  /\ LET live == {w \in Wfs : sub[w].live /\ sub[w].asOf <= evTime[e]} IN
     IF evProc[e] THEN
        /\ greyE' = [greyE EXCEPT ![h] = @ \cup {e}]
        /\ lkE' = [lkE EXCEPT ![e] = FREE]
        /\ ec' = [ec EXCEPT ![h][e] = ECIdle]
        /\ UNCHANGED <<evProc, expired>>
     ELSE IF live = {} THEN
        \/ /\ evProc' = [evProc EXCEPT ![e] = TRUE]   \* retention elapsed (line 79-83)
           /\ expired' = [expired EXCEPT ![e] = TRUE]
           /\ lkE' = [lkE EXCEPT ![e] = FREE]
           /\ ec' = [ec EXCEPT ![h][e] = ECIdle]
           /\ UNCHANGED greyE
        \/ /\ greyE' = [greyE EXCEPT ![h] = @ \cup {e}] \* within retention (line 85)
           /\ lkE' = [lkE EXCEPT ![e] = FREE]
           /\ ec' = [ec EXCEPT ![h][e] = ECIdle]
           /\ UNCHANGED <<evProc, expired>>
     ELSE
        /\ ec' = [ec EXCEPT ![h][e] = [pc |-> "sibs", rem |-> live, toQ |-> {},
                                       ok |-> TRUE, cur |-> "none"]]
        /\ UNCHANGED <<evProc, greyE, lkE, expired>>
  /\ UNCHANGED <<clock, evPub, evTime, sub, wf, got, delivered, completions,
                 lkW, qE, qW, greyW, wc, orderBad>>
  /\ UNCHANGED claimed

(* SeedSubscription lines 124-151: sibling ordering guard + workflow lock. *)
ECSibs(h, e) ==
  /\ ec[h][e].pc = "sibs"
  /\ \E w \in ec[h][e].rem :
       LET sibs    == {x \in Evts : x /= e /\ evPub[x] /\ evTime[x] >= sub[w].asOf}
           earlier == {x \in sibs : ~evProc[x] /\ evTime[x] < evTime[e]}
           first   == CHOOSE x \in earlier : \A y \in earlier : evTime[x] <= evTime[y]
       IN IF earlier /= {} THEN
             /\ qE' = [qE EXCEPT ![first] = @ + 1]
             /\ ec' = [ec EXCEPT ![h][e].ok = FALSE, ![h][e].pc = "finish"]
             /\ UNCHANGED lkW
          ELSE IF lkW[w] = FREE THEN
             /\ lkW' = [lkW EXCEPT ![w] = h]
             /\ ec' = [ec EXCEPT ![h][e].toQ = @ \cup {x \in sibs : ~evProc[x]},
                                 ![h][e].cur = w, ![h][e].pc = "deliver"]
             /\ UNCHANGED qE
          ELSE
             /\ ec' = [ec EXCEPT ![h][e].toQ = @ \cup {x \in sibs : ~evProc[x]},
                                 ![h][e].ok = FALSE, ![h][e].pc = "finish"]
             /\ UNCHANGED <<qE, lkW>>
  /\ UNCHANGED <<clock, evPub, evTime, evProc, sub, wf, got, delivered,
                 completions, lkE, qW, greyE, greyW, wc, orderBad>>
  /\ UNCHANGED <<claimed, expired>>

(* SeedSubscription lines 155-182, under the workflow lock.                *)
ECDeliver(h, e) ==
  /\ ec[h][e].pc = "deliver"
  /\ LET w == ec[h][e].cur
         hit == wf[w].ptr = "waiting"     \* !EventPublished && EndTime == null
         rem2 == ec[h][e].rem \ {w}
     IN /\ wf' = [wf EXCEPT ![w].ptr = IF hit THEN "published" ELSE @, ![w].nxt = TRUE]
        /\ got' = IF hit THEN [got EXCEPT ![w] = e] ELSE got
        /\ delivered' = IF hit THEN [delivered EXCEPT ![w] = @ + 1] ELSE delivered
        /\ orderBad' = (orderBad \/ (hit /\ \E x \in Evts :
                           evPub[x] /\ evTime[x] < evTime[e] /\ evTime[x] >= sub[w].asOf
                           /\ ~claimed[x] /\ ~expired[x]))
        /\ claimed' = IF hit THEN [claimed EXCEPT ![e] = TRUE] ELSE claimed
        /\ sub' = [sub EXCEPT ![w].live = FALSE]           \* TerminateSubscription
        /\ lkW' = [lkW EXCEPT ![w] = FREE]
        /\ qW' = [qW EXCEPT ![w] = @ + 1]
        /\ ec' = [ec EXCEPT ![h][e].rem = rem2, ![h][e].cur = "none",
                            ![h][e].pc = IF rem2 = {} THEN "finish" ELSE "sibs"]
  /\ UNCHANGED <<clock, evPub, evTime, evProc, completions, lkE, qE, greyE, greyW, wc>>
  /\ UNCHANGED expired

(* EventConsumer lines 95-118.                                              *)
ECFinish(h, e) ==
  /\ ec[h][e].pc = "finish"
  /\ IF ec[h][e].ok
       THEN /\ evProc' = [evProc EXCEPT ![e] = TRUE] /\ UNCHANGED greyE
       ELSE /\ greyE' = [greyE EXCEPT ![h] = @ \ {e}] /\ UNCHANGED evProc
  /\ qE' = AddQ(qE, ec[h][e].toQ)
  /\ lkE' = [lkE EXCEPT ![e] = FREE]
  /\ ec' = [ec EXCEPT ![h][e] = ECIdle]
  /\ UNCHANGED <<clock, evPub, evTime, sub, wf, got, delivered, completions,
                 lkW, qW, greyW, wc, orderBad>>
  /\ UNCHANGED <<claimed, expired>>

(* WorkflowConsumer.ProcessItem lines 40-53.                               *)
WCDequeue(h, w) ==
  /\ qW[w] > 0 /\ wc[h][w].pc = "idle"
  /\ qW' = [qW EXCEPT ![w] = @ - 1]
  /\ IF lkW[w] = FREE
       THEN /\ lkW' = [lkW EXCEPT ![w] = h]
            /\ wc' = [wc EXCEPT ![h][w].pc = "exec"]
       ELSE UNCHANGED <<lkW, wc>>        \* "Workflow locked": item dropped
  /\ UNCHANGED <<clock, evPub, evTime, evProc, sub, wf, got, delivered,
                 completions, lkE, qE, greyE, greyW, ec, orderBad>>
  /\ UNCHANGED <<claimed, expired>>

(* WorkflowConsumer lines 61-107: load, execute, PersistWorkflow(wf,subs), *)
(* greylist remove, release lock. WaitFor.Run / ExecutionResultProcessor.  *)
WCExec(h, w) ==
  /\ wc[h][w].pc = "exec"
  /\ greyW' = [greyW EXCEPT ![h] = @ \ {w}]
  /\ lkW' = [lkW EXCEPT ![w] = FREE]
  /\ IF wf[w].st = "runnable" /\ wf[w].ptr = "init" THEN
        /\ wf' = [wf EXCEPT ![w].ptr = "waiting", ![w].nxt = FALSE]
        /\ sub' = [sub EXCEPT ![w] = [live |-> TRUE, made |-> TRUE,
                                      asOf |-> IF SubAsOfNow THEN clock + 1 ELSE 0]]
        /\ clock' = IF SubAsOfNow THEN clock + 1 ELSE clock
        /\ wc' = [wc EXCEPT ![h][w].pc = "tpget"]
        /\ UNCHANGED completions
     ELSE IF wf[w].st = "runnable" /\ wf[w].ptr = "published" THEN
        /\ wf' = [wf EXCEPT ![w].ptr = "done", ![w].st = "complete", ![w].nxt = FALSE]
        /\ completions' = [completions EXCEPT ![w] = @ + 1]
        /\ wc' = [wc EXCEPT ![h][w] = WCIdle]
        /\ UNCHANGED <<sub, clock>>
     ELSE
        /\ wf' = IF wf[w].st = "runnable" THEN [wf EXCEPT ![w].nxt = FALSE] ELSE wf
        /\ wc' = [wc EXCEPT ![h][w] = WCIdle]
        /\ UNCHANGED <<sub, clock, completions>>
  /\ UNCHANGED <<evPub, evTime, evProc, got, delivered, lkE, qE, qW, greyE, ec, orderBad>>
  /\ UNCHANGED <<claimed, expired>>

(* TryProcessSubscription line 170: GetEvents(name, key, SubscribeAsOf).   *)
WCTpGet(h, w) ==
  /\ wc[h][w].pc = "tpget"
  /\ LET evs == {e \in Evts : Matches(e, w)} IN
       wc' = [wc EXCEPT ![h][w] = [pc |-> "tp", rem |-> evs, all |-> evs]]
  /\ UNCHANGED <<clock, evPub, evTime, evProc, sub, wf, got, delivered,
                 completions, lkE, lkW, qE, qW, greyE, greyW, ec, orderBad>>
  /\ UNCHANGED <<claimed, expired>>

(* TryProcessSubscription lines 175-203, one event at a time.              *)
WCTpLock(h, w) ==
  /\ wc[h][w].pc = "tp"
  /\ \E e \in wc[h][w].rem :
       \/ /\ lkE[e] = FREE                      \* acquire, unprocess, release
          /\ evProc' = [evProc EXCEPT ![e] = FALSE]
          /\ greyE' = [greyE EXCEPT ![h] = @ \ {e}]
          /\ wc' = [wc EXCEPT ![h][w].rem = @ \ {e}]
       \/ /\ AllowGiveUp /\ lkE[e] /= FREE      \* 10 failed attempts: "Failed to lock"
          /\ wc' = [wc EXCEPT ![h][w].rem = @ \ {e}]
          /\ UNCHANGED <<evProc, greyE>>
  /\ UNCHANGED <<clock, evPub, evTime, sub, wf, got, delivered, completions,
                 lkE, lkW, qE, qW, greyW, ec, orderBad>>
  /\ UNCHANGED <<claimed, expired>>

(* TryProcessSubscription lines 205-208: queue every fetched event.        *)
WCTpQueue(h, w) ==
  /\ wc[h][w].pc = "tp" /\ wc[h][w].rem = {}
  /\ qE' = AddQ(qE, wc[h][w].all)
  /\ wc' = [wc EXCEPT ![h][w] = WCIdle]
  /\ UNCHANGED <<clock, evPub, evTime, evProc, sub, wf, got, delivered,
                 completions, lkE, lkW, qW, greyE, greyW, ec, orderBad>>
  /\ UNCHANGED <<claimed, expired>>

(* Host dies after PersistWorkflow but before TryProcessSubscription ends. *)
WCCrash(h, w) ==
  /\ AllowCrash /\ wc[h][w].pc \in {"tpget", "tp"}
  /\ wc' = [wc EXCEPT ![h][w] = WCIdle]
  /\ UNCHANGED <<clock, evPub, evTime, evProc, sub, wf, got, delivered,
                 completions, lkE, lkW, qE, qW, greyE, greyW, ec, orderBad>>
  /\ UNCHANGED <<claimed, expired>>

(* RunnablePoller.PollEvents lines 124-160 (under "unprocessed events").   *)
PollEvents(h) ==
  /\ LET c == {e \in Evts : evPub[e] /\ ~evProc[e] /\ e \notin greyE[h]} IN
       /\ c /= {}
       /\ greyE' = [greyE EXCEPT ![h] = @ \cup c]
       /\ qE' = AddQ(qE, c)
  /\ UNCHANGED <<clock, evPub, evTime, evProc, sub, wf, got, delivered,
                 completions, lkE, lkW, qW, greyW, ec, wc, orderBad>>
  /\ UNCHANGED <<claimed, expired>>

(* RunnablePoller.PollWorkflows lines 65-100 (EF filter: Status=Runnable). *)
PollWorkflows(h) ==
  /\ LET c == {w \in Wfs : wf[w].nxt /\ wf[w].st = "runnable" /\ w \notin greyW[h]} IN
       /\ c /= {}
       /\ greyW' = [greyW EXCEPT ![h] = @ \cup c]
       /\ qW' = AddQ(qW, c)
  /\ UNCHANGED <<clock, evPub, evTime, evProc, sub, wf, got, delivered,
                 completions, lkE, lkW, qE, greyE, ec, wc, orderBad>>
  /\ UNCHANGED <<claimed, expired>>

GreyExpireE(h) ==
  /\ \E e \in greyE[h] : greyE' = [greyE EXCEPT ![h] = @ \ {e}]
  /\ UNCHANGED <<clock, evPub, evTime, evProc, sub, wf, got, delivered,
                 completions, lkE, lkW, qE, qW, greyW, ec, wc, orderBad>>
  /\ UNCHANGED <<claimed, expired>>

GreyExpireW(h) ==
  /\ \E w \in greyW[h] : greyW' = [greyW EXCEPT ![h] = @ \ {w}]
  /\ UNCHANGED <<clock, evPub, evTime, evProc, sub, wf, got, delivered,
                 completions, lkE, lkW, qE, qW, greyE, ec, wc, orderBad>>
  /\ UNCHANGED <<claimed, expired>>

Quiescent ==
  /\ \A e \in Evts : qE[e] = 0 /\ (evPub[e] => evProc[e])
  /\ \A w \in Wfs : qW[w] = 0 /\ ~(wf[w].nxt /\ wf[w].st = "runnable")
  /\ \A h \in Hosts : (\A e \in Evts : ec[h][e].pc = "idle") /\ (\A w \in Wfs : wc[h][w].pc = "idle")

Settled == Quiescent /\ UNCHANGED vars

Next ==
  \/ \E e \in Evts : Publish(e)
  \/ \E h \in Hosts, e \in Evts : ECDequeue(h, e) \/ ECRead(h, e) \/ ECSibs(h, e)
                                  \/ ECDeliver(h, e) \/ ECFinish(h, e)
  \/ \E h \in Hosts, w \in Wfs : WCDequeue(h, w) \/ WCExec(h, w) \/ WCTpGet(h, w)
                                 \/ WCTpLock(h, w) \/ WCTpQueue(h, w) \/ WCCrash(h, w)
  \/ \E h \in Hosts : PollEvents(h) \/ PollWorkflows(h) \/ GreyExpireE(h) \/ GreyExpireW(h)
  \/ Settled

Fairness ==
  /\ \A h \in Hosts, e \in Evts : WF_vars(ECDequeue(h, e)) /\ WF_vars(ECRead(h, e))
        /\ WF_vars(ECSibs(h, e)) /\ WF_vars(ECDeliver(h, e)) /\ WF_vars(ECFinish(h, e))
  /\ \A h \in Hosts, w \in Wfs : WF_vars(WCDequeue(h, w)) /\ WF_vars(WCExec(h, w))
        /\ WF_vars(WCTpGet(h, w)) /\ SF_vars(WCTpLock(h, w)) /\ WF_vars(WCTpQueue(h, w))
  /\ \A h \in Hosts : WF_vars(PollEvents(h)) /\ WF_vars(PollWorkflows(h))
        /\ WF_vars(GreyExpireE(h)) /\ WF_vars(GreyExpireW(h))

Spec == Init /\ [][Next]_vars
FairSpec == Spec /\ Fairness

Sym == Permutations(Hosts) \cup Permutations(Wfs)

StateBound == /\ \A e \in Evts : qE[e] <= MaxQ
              /\ \A w \in Wfs : qW[w] <= MaxQ

-----------------------------------------------------------------------------
(* Properties *)

\* A pointer receives event data at most once.
NoDoubleDelivery == \A w \in Wfs : delivered[w] <= 1
\* A pointer (and so its workflow) completes at most once.
CompletesOnce == \A w \in Wfs : completions[w] <= 1
\* A delivered event matches the subscription's SubscribeAsOf.
DeliveredMatches == \A w \in Wfs : got[w] /= NONE => evTime[got[w]] >= sub[w].asOf
\* Delivery in EventTime order (documented intent of #1463, EventConsumer lines
\* 75-78: "leave the event unprocessed so a later WaitFor can claim it in EventTime
\* order"): a pointer is never handed an event while an earlier matching event
\* exists that nobody has claimed and that retention has not expired.
\* (expired is sticky: an event once dropped by retention is outside the
\* ordering contract even if TryProcessSubscription later re-opens it.)
InOrder == ~orderBad
\* Workflow lock gives mutual exclusion.
MutualExclusion == \A w \in Wfs :
   Cardinality({h \in Hosts : wc[h][w].pc = "exec"}) +
   Cardinality({<<h, e>> \in Hosts \X Evts : ec[h][e].pc = "deliver" /\ ec[h][e].cur = w}) <= 1
\* Completes only after its pointer is done.
CompleteOnlyWhenDone == \A w \in Wfs : wf[w].st = "complete" => wf[w].ptr = "done"
\* Once nothing is queued, running or unprocessed, no waiting subscription is
\* left with a matching event it never received.
NoStrandedWaiter == Quiescent =>
   \A w \in Wfs : \/ wf[w].st = "complete"
                  \/ (wf[w].ptr = "waiting" /\ sub[w].live /\ ~\E e \in Evts : Matches(e, w))

\* Liveness: a waiting subscription with a matching published event completes.
EventuallyDelivered == \A w \in Wfs :
   (wf[w].ptr = "waiting" /\ \E e \in Evts : Matches(e, w)) ~> (wf[w].st = "complete")
=============================================================================
