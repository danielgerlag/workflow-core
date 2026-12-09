const ptr: Record<string, string> = {
  init: "Not started",
  waiting: "Waiting for event",
  published: "Event delivered, not yet run",
  done: "Finished",
};
export const title = "Workflow Core event delivery: two workflows waiting on the same event";
const tpBusy = (v: any, w: string) =>
  Object.keys(v.wc).some((h) => ["tpget", "tp"].includes(v.wc[h][w].pc));
export const state = (v: any) => {
  const r: Record<string, string> = {};
  for (const w of Object.keys(v.wf).sort()) {
    const base = ptr[v.wf[w].ptr];
    r[`Workflow ${w}`] = v.wf[w].ptr === "waiting" && tpBusy(v, w) ? "Waiting, checking past events" : base;
  }
  const e = 1;
  const locked = v.lkE[e] !== "free";
  r["Event"] = !v.evPub[e] ? "Not published" : locked ? "Locked by an event consumer" : v.evProc[e] ? "Marked processed" : "Unprocessed";
  return r;
};
const labels: Record<string, string> = {
  Publish: "an event is published",
  ECDequeue: "an event consumer picks up the event",
  ECRead: "the consumer reads the event and current subscriptions",
  ECSibs: "the consumer locks the waiting workflow",
  ECDeliver: "the consumer hands the event to the waiting step",
  ECFinish: "the consumer marks the event processed",
  WCDequeue: "a workflow consumer picks up the workflow",
  WCExec: "the workflow runs and saves its state",
  WCTpGet: "the workflow looks up past events for its new subscription",
  WCTpQueue: "the workflow queues the past events",
  WCCrash: "the host crashes after saving the subscription",
  PollEvents: "the poller re-queues unprocessed events",
  PollWorkflows: "the poller re-queues runnable workflows",
  GreyExpireE: "a greylist entry expires",
  GreyExpireW: "a greylist entry expires",
  Settled: "nothing left to do",
};
export const step = (action: string, from: any, to: any) => {
  if (action === "WCTpLock") {
    const reopened = Object.keys(to.evProc).some((k) => from.evProc[k] && !to.evProc[k]);
    return reopened ? "the workflow re-opens a past event" : "the workflow gives up: the event is locked";
  }
  if (action === "ECRead" && to.lkE[1] === "free" && from.evProc[1]) return "the consumer sees the event already processed and drops it";
  return labels[action] ?? action;
};
