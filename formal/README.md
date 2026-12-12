# Formal models of Workflow Core (TLA+)

These are [TLA+](https://lamport.azurewebsites.net/tla/tla.html) models of three concurrency-sensitive parts of the engine. They are checked with the [TLC](https://github.com/tlaplus/tlaplus) model checker, which explores every interleaving of the modelled steps and reports a shortest trace for any property that fails.

The models were written against `master` at `ef1f296` (v3.23.0), and the line references below are for that revision. Since then [#1472](https://github.com/danielgerlag/workflow-core/pull/1472) and [#1473](https://github.com/danielgerlag/workflow-core/pull/1473) have merged, and the `master-*` and `index-master*` configs describe the code after those fixes (see "Known issues" below). They are models of the code, not the code itself: TLC proves nothing about the C# until a model and its code are kept in step by hand.

| Model | Directory | What it answers |
|---|---|---|
| Event delivery | [`event-delivery/`](event-delivery) | Does every event reach every workflow waiting for it, exactly once, and in order? |
| QueueConsumer second passes | [`second-pass/`](second-pass) | Can `QueueConsumer` lose an item that was queued while the same item was running? |
| Workflow lock | [`workflow-lock/`](workflow-lock) | Does lock, load, persist, unlock keep two hosts from running one workflow at once? |

## Event delivery

`event-delivery/EventDelivery.tla`

**Models:**

- `WorkflowController.PublishEvent`.
- `EventConsumer.ProcessItem` and `SeedSubscription`:
  - the event lock and the `IsProcessed` check;
  - `GetSubscriptions` and the `UnmatchedEventRetention` branch added in #1463;
  - the sibling ordering guard, the workflow lock, the pointer update, `TerminateSubscription` and `MarkEventProcessed`;
  - the greylist.
- `WorkflowConsumer.ProcessItem` and `TryProcessSubscription`:
  - persist the workflow and its subscription, release the lock, then `GetEvents`;
  - the per-event lock with 10 retries, `MarkEventUnprocessed`, and re-queueing.
- `RunnablePoller.PollEvents` and `PollWorkflows`, with a per-host greylist whose TTL expiry is a nondeterministic step.
- An at-least-once queue.

Each workflow has one `WaitFor` pointer (`init → waiting → published → done`), and all events share one name and key.

| Code | Where |
|---|---|
| Publish and queue the event | `WorkflowController.cs` 122-124 |
| Event consumer: lock, `IsProcessed`, subscriptions, retention | `EventConsumer.cs` 36-118 |
| `SeedSubscription` (sibling guard, workflow lock, terminate) | `EventConsumer.cs` 124-183 |
| Workflow consumer, persist, release lock | `WorkflowConsumer.cs` 49-113 |
| `TryProcessSubscription` (`GetEvents`, event lock retries, re-open) | `WorkflowConsumer.cs` 170-208 |

**Properties:**

- `NoDoubleDelivery`: a pointer receives event data at most once.
- `CompletesOnce`, `CompleteOnlyWhenDone`: a pointer, and so its workflow, completes at most once and only when done.
- `DeliveredMatches`: a delivered event matches the subscription's `SubscribeAsOf`.
- `MutualExclusion`: one actor at a time in a workflow's locked section.
- `InOrder`: a pointer is never handed an event while an earlier matching event exists that nobody has claimed and whose retention hasn't expired (the #1463 contract, `EventConsumer.cs` 75-78).
- `NoStrandedWaiter`: when nothing is queued or running, every workflow is complete or waits on a live subscription that has no matching event.
- `EventuallyDelivered` (temporal, with fairness): a waiting subscription with a matching event eventually completes.

**Abstractions:**

- Locks never expire (`SingleNodeLockProvider`). Lease expiry is the lock model's job.
- The queue is a bag of ids. One host never runs an id twice at once (`QueueConsumer._activeTasks`), but two hosts can.
- Time is abstract: "retention elapsed" and "greylist TTL elapsed" are nondeterministic choices.
- The reads in `SeedSubscription` are one atomic snapshot, and everything done under the workflow lock is one step.
- `TryProcessSubscription`'s 1 + 10 attempts with `IdleTime` delays are modelled as "while someone else holds the event lock, it may give up".
- Persistence calls don't throw, except in the `AllowCrash` config, which abandons `TryProcessSubscription` after the subscription was saved.
- Subscriptions use `SubscribeAsOf = DateTime.MinValue`, the default for `WaitFor` without `effectiveDate`.

The model is checked with 1 host, 2 workflows, 2 events and queue bound `MaxQ = 2`, using symmetry over workflows. The runs are exhaustive within those bounds: about 32 million distinct states for the largest. Two-host runs did not finish (state explosion) and aren't included. The races found need only one host, because an event consumer task and a workflow consumer task on the same host contend for the same locks.

## QueueConsumer second passes

`second-pass/SecondPass.tla`

**Models:** the dispatcher in `QueueConsumer.Execute` (`QueueConsumer.cs` 69-144) and `ExecuteItem` (175-204) for one item id, including the `_secondPasses.TryRemove` that #1444 added in `finally`. `SecondPasses = TRUE` is `IndexConsumer` (`EnableSecondPasses = true`, a busy item records a second pass and nothing is re-queued). `SecondPasses = FALSE` is `WorkflowConsumer` and `EventConsumer`, which re-queue instead. `Fixed = TRUE` models the fix merged in #1473 (record the second pass inside the same `lock (_activeTasks)` as the busy check, and decide "no pending pass, remove from `_activeTasks`" in one lock section). It is what `master` does now.

**Properties:**

- `NoLostPass`: when idle, no index request is newer than the last time `ProcessItem` read the workflow.
- `NoStaleSecondPass`: the goal of #1444. No `_secondPasses` entry survives when idle.
- `EventuallyIndexed` (temporal, weak fairness): a queued index request is eventually served.

**Abstractions:** `ConcurrentHashSet` operations and each `lock (_activeTasks)` section are atomic. `ProcessItem` is opaque (start, then end), and a ghost variable `dirty` records "a request arrived after the last read".

## Workflow lock

`workflow-lock/WorkflowLock.tla`

**Models:** any path that does lock, `GetWorkflowInstance`, mutate, `PersistWorkflow`, release: `WorkflowConsumer.ProcessItem` (`WorkflowConsumer.cs` 40-138), `SeedSubscription`'s locked section (`EventConsumer.cs` 147-183), and `WorkflowController` Suspend/Resume/Terminate. Two hosts, two runs each. `LockCanExpire = TRUE` lets a lease lapse while its holder is still working (a GC pause, a partition, or a failed renewal; `AzureLockManager.RenewLock` only logs a failed renewal and `RedisLockProvider` never re-checks `IRedLock.IsAcquired`). `PersistWorkflow` is modelled as a blind overwrite, because none of the persistence providers under `src/providers` checks a version or concurrency token.

**Properties:**

- `MutualExclusion`: at most one host inside the critical section.
- `NoLostUpdate`: a persist never overwrites a newer persisted state.
- `AllRunsFinish` (temporal, weak fairness).

## Configs

Config names start with `master-` or end in `-master` when the model describes what `master` does today. Configs named `before-1472-*` and `before-1473-*` describe the code before those fixes merged; they are kept so the bugs can be reproduced, and CI does not run them. For `second-pass/` the middle of the name says which consumer is modelled (`index` or `requeue`).

| Config | Result | Notes |
|---|---|---|
| `workflow-lock/single-node.cfg` | holds | Lock never expires. |
| `workflow-lock/lease-expiry.cfg` | **violates** `MutualExclusion` and `NoLostUpdate` | Lease loss. |
| `second-pass/requeue-master.cfg`, `requeue-master-live.cfg` | holds | `WorkflowConsumer` and `EventConsumer`. |
| `second-pass/index-master.cfg` | holds | `IndexConsumer` after #1473 (`Fixed = TRUE`). |
| `second-pass/index-master-live.cfg` | holds | Same, `EventuallyIndexed`. |
| `second-pass/before-1473-index.cfg` | **violates** `NoLostPass` and `NoStaleSecondPass` | `IndexConsumer` before #1473. Not run in CI. |
| `second-pass/before-1473-index-live.cfg` | **violates** `EventuallyIndexed` | Same bug, as a liveness property. Not run in CI. |
| `second-pass/before-1473-index-chart.cfg` | **violates** | Smaller bound (`MaxEnq = 2`) used to draw the chart. Not run in CI. |
| `event-delivery/master-safety.cfg` | holds | `NoDoubleDelivery`, `CompletesOnce`, `DeliveredMatches`, `MutualExclusion`, `CompleteOnlyWhenDone`, `InOrder`. After #1472 (`AllowGiveUp = FALSE`). |
| `event-delivery/master-nogiveup-safety.cfg` | holds | The same properties plus `NoStrandedWaiter`, after #1472. |
| `event-delivery/master-nogiveup-live.cfg` | holds | After #1472, 2 workflows and 1 event, all invariants plus `EventuallyDelivered`. |
| `event-delivery/master-stranded-crash.cfg` | **violates** `NoStrandedWaiter` | 10-step trace. The past-event check fails or the host dies after the subscription is saved; #1472 does not fix this. |
| `event-delivery/before-1472-stranded-giveup.cfg` | **violates** `NoStrandedWaiter` | 19-step trace, before #1472 (`AllowGiveUp = TRUE`). Not run in CI. |
| `event-delivery/before-1472-giveup-live.cfg` | **violates** `NoStrandedWaiter` | The same path with one workflow and one event (14 steps), before #1472. Not run in CI. |

`checks.txt` is the source of truth for what CI runs and what each config is expected to do.

## Known issues found by the models

Bugs 1 to 3 were each reproduced with a failing test against the real code. Bug 4 was not.

1. **A waiter is stranded when `TryProcessSubscription` gives up on a busy event lock. Fixed by [#1472](https://github.com/danielgerlag/workflow-core/pull/1472).** A workflow that starts waiting while another consumer still holds the lock on the same event (for example, delivering it to another waiting workflow) tried the event lock about 11 times over roughly a second, logged `Failed to lock` and moved on. The consumer then marked the event processed, so the queued copy was dropped and the workflow waited forever for an event that matched. #1472 keeps retrying the event lock instead. The pre-fix behavior is kept in `before-1472-stranded-giveup.cfg` and `before-1472-giveup-live.cfg`.
2. **A waiter is stranded when the past-event check fails or the host dies after the subscription is saved. Still open.** Matching a new subscription against already-published events is a single best-effort step after the persist. If it throws or the process dies, nothing retries it. Config: `master-stranded-crash.cfg`, which still violates after #1472 because it needs a durable check (a design decision). *Design discussion: TODO.*
3. **`QueueConsumer` loses a second pass queued while the item is finishing. Fixed by [#1473](https://github.com/danielgerlag/workflow-core/pull/1473).** With `EnableSecondPasses = true` (`IndexConsumer`), the dispatcher's "item is busy" check and its `_secondPasses.Add` weren't atomic with the worker's last "no second pass" check and `_activeTasks` removal. The request could be dropped, so the search index stayed stale, or a stale `_secondPasses` entry was left behind. The pre-fix behavior is kept in `before-1473-index.cfg` and `before-1473-index-live.cfg`.
4. **Lease expiry lets two hosts run one workflow, and the later persist overwrites the earlier. Still open.** Config: `lease-expiry.cfg`. This one is plausible but unconfirmed against real code (the in-memory lock can't expire, so there is no repro). Closing it needs a fencing token or an optimistic version check on `PersistWorkflow`, which changes the persistence contract. *Investigation: TODO.*

## How CI uses the models

`.github/workflows/formal.yml` runs `formal/run-checks.sh`, which reads `checks.txt` and runs TLC on each config.

- **`fast` suite** (a few seconds, no state-space explosion): `second-pass` and `workflow-lock`. Runs on pull requests and pushes that touch `src/WorkflowCore/**`, `formal/**` or the workflow file.
- **`slow` suite**: `event-delivery`. Runs nightly and on demand (`workflow_dispatch`, which also runs the fast suite). Each config is its own parallel job. The two safety configs (25 to 32 million distinct states each) took 7 to 8 minutes locally with 4 workers, so expect 10 to 15 minutes on a hosted runner. The other two take under a minute.

A config that is expected to hold fails the job if TLC reports any error. A config that reproduces a known violation is checked the other way round: the job fails unless TLC reports exactly the listed properties as violated. This keeps the known issue visible in CI and fails the job if an edit to a model quietly stops reproducing it, which an excluded config couldn't catch. The check is on the model and doesn't depend on the C# code.

Bugs 1 and 3 were fixed by #1472 and #1473, so the configs that model `master` now use the fixed behavior and expect a pass. The configs that model the code before those fixes are kept as `before-1472-*` and `before-1473-*` and are not run in CI. Bugs 2 and 4 are still open and are still checked as expected violations (`master-stranded-crash.cfg`, `lease-expiry.cfg`). When one of them is fixed, switch its config to the fixed model, change its line in `checks.txt` to `pass`, and update this README.

CI pins `tla2tools.jar` to a release and verifies its SHA-256 before running it. The job has `contents: read` permissions and uses no secrets.

## Running TLC locally

You need Java 11 or later. This is the same pinned release that CI uses:

```sh
V=1.7.4
SHA=936a262061c914694dfd669a543be24573c45d5aa0ff20a8b96b23d01e050e88
mkdir -p formal/.tools
curl -fsSL -o formal/.tools/tla2tools.jar \
  https://github.com/tlaplus/tlaplus/releases/download/v$V/tla2tools.jar
echo "$SHA  formal/.tools/tla2tools.jar" | sha256sum --check --strict -   # macOS: shasum -a 256 -c

export TLA2TOOLS=$PWD/formal/.tools/tla2tools.jar
formal/run-checks.sh fast               # seconds
formal/run-checks.sh slow               # the configs run one after another, about 20 minutes in total
formal/run-checks.sh slow master-safety # only configs whose name contains the filter

# optional: WORKERS (default auto) and HEAP (default 6g)
```

To run one config by hand, for example to see a counterexample trace:

```sh
cd formal/second-pass
java -cp $TLA2TOOLS tlc2.TLC -workers auto -continue -config before-1473-index.cfg SecondPass.tla
```

TLC writes `states/` next to the spec; those are ignored by `formal/.gitignore`.

The `view.ts` files and the `charts/` directories come from drawing the shortest bug paths with a statechart tool (`event-delivery/charts/stranded-giveup.md` is the `NoStrandedWaiter` trace, `second-pass/charts/before-1473-index.md` is the full second-pass chart from before #1473). They are documentation only and nothing in CI uses them.

## Out of scope

- **Not modelled.** Activities (`ActivityResult` events and the token APIs), multiple or parallel pointers, `Foreach`/`Parallel`/`If` containers, compensation, retries and `ErrorBehavior`, cancellation conditions, `StepExecutor` middleware, and Failed/Compensated/Sleeping pointer states. The pointer lifecycle is `init → waiting → published → done`.
- **Scheduled commands and time.** `SupportsScheduledCommands`, `PollCommands`, `FutureQueue` timing and future-dated events. Retention and greylist TTLs are nondeterministic rather than real clock values.
- **Provider-specific behavior.** Queue semantics of RabbitMQ, SQS and Azure (redelivery, visibility timeouts) beyond an at-least-once bag, persistence exceptions other than the one crash point, and index providers.
- **Larger bounds.** Event delivery with 2 hosts, and more than 2 workflows or events.
- **The C# code itself.** TLC checks the model. Each model needs a manual update when the code it covers changes, which is why the fast suite runs when `src/WorkflowCore/**` changes: a reviewer is prompted to ask whether the model still matches.
