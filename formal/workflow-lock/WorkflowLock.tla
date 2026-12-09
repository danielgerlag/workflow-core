---------------------------- MODULE WorkflowLock ----------------------------
(***************************************************************************)
(* Workflow execution across hosts: WorkflowConsumer.ProcessItem (lines    *)
(* 40-138), SeedSubscription's locked section (EventConsumer 147-183) and  *)
(* the distributed lock provider, for ONE workflow instance.               *)
(*                                                                         *)
(* A "writer" is any code path that does lock -> GetWorkflowInstance ->    *)
(* mutate -> PersistWorkflow -> ReleaseLock: WorkflowConsumer, Seed-       *)
(* Subscription, WorkflowController.Suspend/Resume/Terminate.              *)
(*                                                                         *)
(* LockCanExpire models a lease lapsing while its holder is still inside   *)
(* the critical section (GC pause, partition, or a failed renewal:         *)
(* AzureLockManager.RenewLock only logs errors; RedisLockProvider never    *)
(* checks IRedLock.IsAcquired after acquisition). With FALSE the lock is   *)
(* SingleNodeLockProvider semantics. PersistWorkflow has no version check  *)
(* in any provider (no concurrency token), so it is modelled as a blind    *)
(* overwrite.                                                              *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets

CONSTANTS Writers, LockCanExpire, MaxRuns

VARIABLES owner, ver, pc, copy, runs, lostUpdate

vars == <<owner, ver, pc, copy, runs, lostUpdate>>
FREE == "free"

Init == /\ owner = FREE /\ ver = 0 /\ lostUpdate = FALSE
        /\ pc = [w \in Writers |-> "idle"] /\ copy = [w \in Writers |-> 0]
        /\ runs = [w \in Writers |-> 0]

Acquire(w) == /\ pc[w] = "idle" /\ runs[w] < MaxRuns /\ owner = FREE
              /\ owner' = w /\ pc' = [pc EXCEPT ![w] = "load"]
              /\ runs' = [runs EXCEPT ![w] = @ + 1]
              /\ UNCHANGED <<ver, copy, lostUpdate>>

Load(w) == /\ pc[w] = "load" /\ copy' = [copy EXCEPT ![w] = ver]
           /\ pc' = [pc EXCEPT ![w] = "persist"]
           /\ UNCHANGED <<owner, ver, runs, lostUpdate>>

\* Execute + PersistWorkflow: writes state derived from the loaded copy.
Persist(w) == /\ pc[w] = "persist"
              /\ lostUpdate' = (lostUpdate \/ ver /= copy[w])
              /\ ver' = copy[w] + 1
              /\ pc' = [pc EXCEPT ![w] = "release"]
              /\ UNCHANGED <<owner, copy, runs>>

\* ReleaseLock: providers only release a lock this node still owns.
Release(w) == /\ pc[w] = "release"
              /\ owner' = IF owner = w THEN FREE ELSE owner
              /\ pc' = [pc EXCEPT ![w] = "idle"]
              /\ UNCHANGED <<ver, copy, runs, lostUpdate>>

Expire == /\ LockCanExpire /\ owner /= FREE /\ owner' = FREE
          /\ UNCHANGED <<ver, pc, copy, runs, lostUpdate>>

Done == /\ \A w \in Writers : pc[w] = "idle" /\ runs[w] = MaxRuns
        /\ UNCHANGED vars

Next == \/ \E w \in Writers : Acquire(w) \/ Load(w) \/ Persist(w) \/ Release(w)
        \/ Expire \/ Done

Spec == Init /\ [][Next]_vars
FairSpec == Spec /\ \A w \in Writers : WF_vars(Acquire(w)) /\ WF_vars(Load(w))
                                     /\ WF_vars(Persist(w)) /\ WF_vars(Release(w))

InCS(w) == pc[w] \in {"load", "persist"}
\* No two hosts execute the same instance at once.
MutualExclusion == \A a, b \in Writers : (a /= b) => ~(InCS(a) /\ InCS(b))
\* A persist never overwrites a newer persisted state.
NoLostUpdate == ~lostUpdate
\* Every writer that wants to run eventually finishes all its runs.
AllRunsFinish == <>(\A w \in Writers : runs[w] = MaxRuns /\ pc[w] = "idle")
=============================================================================
