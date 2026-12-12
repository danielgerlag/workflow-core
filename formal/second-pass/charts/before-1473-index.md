# SecondPass

TLC reached 55 states and 80 steps. The chart draws 8 states and 10 arrows.
The chart does not draw 27 steps that stay in one chart state.
The step the worker checks for a recorded second pass changes Worker and Pending pass at the same time.

## NoStaleSecondPass breaks
The shortest path has 11 steps:
0. Worker Idle, Search index Index up to date, Pending pass No second pass recorded
1. the workflow changes and an index request is queued: Worker Idle, Search index Index out of date, Pending pass No second pass recorded
2. the dispatcher takes the request: Worker Idle, Search index Index out of date, Pending pass No second pass recorded
3. the dispatcher starts indexing: Worker Indexing, Search index Index out of date, Pending pass No second pass recorded
4. the workflow changes and an index request is queued: Worker Indexing, Search index Index out of date, Pending pass No second pass recorded
5. the dispatcher takes the request: Worker Indexing, Search index Index out of date, Pending pass No second pass recorded
6. indexing reads the workflow: Worker Indexing, Search index Index up to date, Pending pass No second pass recorded
7. indexing finishes: Worker Checking for another pass, Search index Index up to date, Pending pass No second pass recorded
8. the worker checks for a recorded second pass: Worker Finishing, Search index Index up to date, Pending pass No second pass recorded
9. the worker clears recorded passes: Worker Finishing, Search index Index up to date, Pending pass No second pass recorded
10. the dispatcher sees the item busy and records a second pass: Worker Finishing, Search index Index up to date, Pending pass Second pass recorded
11. the worker marks the item idle: Worker Idle, Search index Index up to date, Pending pass Second pass recorded

## NoLostPass breaks
The shortest path has 11 steps:
0. Worker Idle, Search index Index up to date, Pending pass No second pass recorded
1. the workflow changes and an index request is queued: Worker Idle, Search index Index out of date, Pending pass No second pass recorded
2. the dispatcher takes the request: Worker Idle, Search index Index out of date, Pending pass No second pass recorded
3. the dispatcher starts indexing: Worker Indexing, Search index Index out of date, Pending pass No second pass recorded
4. indexing reads the workflow: Worker Indexing, Search index Index up to date, Pending pass No second pass recorded
5. the workflow changes and an index request is queued: Worker Indexing, Search index Index out of date, Pending pass No second pass recorded
6. the dispatcher takes the request: Worker Indexing, Search index Index out of date, Pending pass No second pass recorded
7. indexing finishes: Worker Checking for another pass, Search index Index out of date, Pending pass No second pass recorded
8. the worker checks for a recorded second pass: Worker Finishing, Search index Index out of date, Pending pass No second pass recorded
9. the dispatcher sees the item busy and records a second pass: Worker Finishing, Search index Index out of date, Pending pass Second pass recorded
10. the worker clears recorded passes: Worker Finishing, Search index Index out of date, Pending pass No second pass recorded
11. the worker marks the item idle: Worker Idle, Search index Index out of date, Pending pass No second pass recorded

## Rules that hold
NoDeadlock
