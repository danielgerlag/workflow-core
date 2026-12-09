# EventDelivery

TLC reached more states than the chart budget of 500, so the chart draws only the bug paths: 11 states and 10 arrows.
The chart does not draw 9 steps that stay in one chart state.
The step the workflow runs and saves its state changes only one of Workflow w1 and Workflow w2 at a time.
With SYMMETRY, TLC keeps one representative for each group of states that it counts as the same. An arrow can lead to the representative rather than to the state that the step reaches.

## NoStrandedWaiter breaks
The shortest path has 19 steps:
0. Workflow w1 Not started, Workflow w2 Not started, Event Not published
1. a workflow consumer picks up the workflow: Workflow w1 Not started, Workflow w2 Not started, Event Not published
2. the workflow runs and saves its state: Workflow w1 Waiting, checking past events, Workflow w2 Not started, Event Not published
3. the workflow looks up past events for its new subscription: Workflow w1 Waiting, checking past events, Workflow w2 Not started, Event Not published
4. an event is published: Workflow w1 Waiting, checking past events, Workflow w2 Not started, Event Unprocessed
5. an event consumer picks up the event: Workflow w1 Waiting, checking past events, Workflow w2 Not started, Event Locked by an event consumer
6. the consumer reads the event and current subscriptions: Workflow w1 Waiting, checking past events, Workflow w2 Not started, Event Locked by an event consumer
7. the consumer locks the waiting workflow: Workflow w1 Waiting, checking past events, Workflow w2 Not started, Event Locked by an event consumer
8. the consumer hands the event to the waiting step: Workflow w1 Event delivered, not yet run, Workflow w2 Not started, Event Locked by an event consumer
9. the workflow queues the past events: Workflow w1 Event delivered, not yet run, Workflow w2 Not started, Event Locked by an event consumer
10. a workflow consumer picks up the workflow: Workflow w1 Event delivered, not yet run, Workflow w2 Not started, Event Locked by an event consumer
11. the workflow runs and saves its state: Workflow w1 Finished, Workflow w2 Not started, Event Locked by an event consumer
12. a workflow consumer picks up the workflow: Workflow w1 Finished, Workflow w2 Not started, Event Locked by an event consumer
13. the workflow runs and saves its state: Workflow w1 Finished, Workflow w2 Waiting, checking past events, Event Locked by an event consumer
14. the workflow looks up past events for its new subscription: Workflow w1 Finished, Workflow w2 Waiting, checking past events, Event Locked by an event consumer
15. the workflow gives up: the event is locked: Workflow w1 Finished, Workflow w2 Waiting, checking past events, Event Locked by an event consumer
16. the consumer marks the event processed: Workflow w1 Finished, Workflow w2 Waiting, checking past events, Event Marked processed
17. the workflow queues the past events: Workflow w1 Finished, Workflow w2 Waiting for event, Event Marked processed
18. an event consumer picks up the event: Workflow w1 Finished, Workflow w2 Waiting for event, Event Locked by an event consumer
19. the consumer sees the event already processed and drops it: Workflow w1 Finished, Workflow w2 Waiting for event, Event Marked processed

## Rules not checked
NoDeadlock
After the first break, each TLC run stops at 100,000 distinct states. A run reached that bound before it checked this rule in every state.
