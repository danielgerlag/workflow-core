export const title = "IndexConsumer second passes for one workflow (QueueConsumer)";
export const state = (v: any) => {
  const worker =
    v.ex === "none" ? "Idle" :
    v.ex === "start" || v.ex === "proc" ? "Indexing" :
    v.ex === "check" ? "Checking for another pass" : "Finishing";
  const index = v.dirty ? "Index out of date" : "Index up to date";
  const pending = v.sp ? "Second pass recorded" : "No second pass recorded";
  return { Worker: worker, "Search index": index, "Pending pass": pending };
};
const labels: Record<string, string> = {
  Enqueue: "the workflow changes and an index request is queued",
  DDequeue: "the dispatcher takes the request",
  DHas: "the dispatcher sees the item busy and records a second pass",
  DNew: "the dispatcher starts indexing",
  XFetch: "indexing reads the workflow",
  XEnd: "indexing finishes",
  XCheck: "the worker checks for a recorded second pass",
  XFin1: "the worker clears recorded passes",
  XFin2: "the worker marks the item idle",
  Done: "nothing left to do",
};
export const step = (a: string) => labels[a] ?? a;
