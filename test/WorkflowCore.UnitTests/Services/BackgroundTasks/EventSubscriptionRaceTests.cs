using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using WorkflowCore.Services;
using WorkflowCore.Services.BackgroundTasks;
using Xunit;

namespace WorkflowCore.UnitTests.Services.BackgroundTasks
{
    // Regression tests for a workflow that starts waiting for an event while the same event is
    // still being delivered to another workflow (the event lock is busy). They use the real
    // EventConsumer / WorkflowConsumer / WorkflowExecutor with the in-memory persistence, lock
    // and greylist, and each step is driven by hand.
    public class EventSubscriptionRaceTests
    {
        public class Data { }

        public class WaitWorkflow : IWorkflow<Data>
        {
            public string Id => "subscription-race-wait";
            public int Version => 1;
            public void Build(IWorkflowBuilder<Data> builder) =>
                builder
                    .StartWith(ctx => ExecutionResult.Next())
                    .WaitFor("approve", data => "k1")
                    .Then(ctx => ExecutionResult.Next());
        }

        private class ManualQueue : IQueueProvider
        {
            public readonly ConcurrentQueue<(string Id, QueueType Q)> Items = new ConcurrentQueue<(string, QueueType)>();
            public bool IsDequeueBlocking => false;
            public Task QueueWork(string id, QueueType queue) { Items.Enqueue((id, queue)); return Task.CompletedTask; }
            public Task<string> DequeueWork(QueueType queue, CancellationToken cancellationToken) => Task.FromResult<string>(null);
            public Task Start() => Task.CompletedTask;
            public Task Stop() => Task.CompletedTask;
            public void Dispose() { }
        }

        private class TestWorkflowConsumer : WorkflowConsumer
        {
            public TestWorkflowConsumer(IServiceProvider sp, IPersistenceProvider p, IQueueProvider q, WorkflowOptions o)
                : base(p, q, sp.GetRequiredService<ILoggerFactory>(), sp, sp.GetRequiredService<IWorkflowRegistry>(),
                       sp.GetRequiredService<IDistributedLockProvider>(), sp.GetRequiredService<IWorkflowExecutor>(),
                       sp.GetRequiredService<IDateTimeProvider>(), sp.GetRequiredService<IGreyList>(), o) { }
            public Task Process(string id) => ProcessItem(id, CancellationToken.None);
        }

        private class TestEventConsumer : EventConsumer
        {
            public TestEventConsumer(IServiceProvider sp, IPersistenceProvider p, IQueueProvider q, WorkflowOptions o)
                : base(p, p, p, q, sp.GetRequiredService<ILoggerFactory>(), sp, sp.GetRequiredService<IWorkflowRegistry>(),
                       sp.GetRequiredService<IDistributedLockProvider>(), o, sp.GetRequiredService<IDateTimeProvider>(),
                       sp.GetRequiredService<IGreyList>()) { }
            public Task Process(string id) => ProcessItem(id, CancellationToken.None);
        }

        [Fact(DisplayName = "A waiter whose subscription is created while the event is being delivered to another waiter must still get the event")]
        public async Task SecondWaiterGetsEventWhenEventLockIsBusy()
        {
            var memory = new MemoryPersistenceProvider();
            var persistence = A.Fake<IPersistenceProvider>(o => o.Wrapping(memory));
            var queue = new ManualQueue();

            // Gate: pause the EventConsumer right before MarkEventProcessed, i.e. after it has
            // delivered the event to w1 and while it still holds the "evt:<id>" lock
            // (EventConsumer.cs line 97; the lock is released at line 118).
            var paused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gateArmed = 1;
            A.CallTo(() => persistence.MarkEventProcessed(A<string>._, A<CancellationToken>._))
                .ReturnsLazily(async (string id, CancellationToken ct) =>
                {
                    if (Interlocked.Exchange(ref gateArmed, 0) == 1)
                    {
                        paused.SetResult(true);
                        await resume.Task;
                    }
                    await memory.MarkEventProcessed(id, ct);
                });

            // Count failed AcquireLock("evt:...") calls so we can release the EventConsumer only
            // after TryProcessSubscription has exhausted its 1 + 10 attempts (no timing guesswork).
            var realLocks = new SingleNodeLockProvider();
            var locks = A.Fake<IDistributedLockProvider>(o => o.Wrapping(realLocks));
            var evtLockFailures = 0;
            var exhausted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            A.CallTo(() => locks.AcquireLock(A<string>.That.StartsWith("evt:"), A<CancellationToken>._))
                .ReturnsLazily(async (string id, CancellationToken ct) =>
                {
                    var ok = await realLocks.AcquireLock(id, ct);
                    if (!ok && Interlocked.Increment(ref evtLockFailures) >= 11)
                        exhausted.TrySetResult(true);
                    return ok;
                });

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddWorkflow(o =>
            {
                o.UsePersistence(_ => persistence);
                o.UseQueueProvider(_ => queue);
                o.UseDistributedLockManager(_ => locks);
            });
            var sp = services.BuildServiceProvider();
            var options = sp.GetRequiredService<WorkflowOptions>();
            sp.GetRequiredService<IWorkflowRegistry>().RegisterWorkflow(new WaitWorkflow());
            var controller = sp.GetRequiredService<IWorkflowController>();
            var wc = new TestWorkflowConsumer(sp, persistence, queue, options);
            var ec = new TestEventConsumer(sp, persistence, queue, options);

            var w1 = await controller.StartWorkflow("subscription-race-wait", new Data());
            var w2 = await controller.StartWorkflow("subscription-race-wait", new Data());
            while (queue.Items.TryDequeue(out _)) { }

            // w1 runs until it waits; its subscription is persisted.
            await RunUntilWaiting(wc, memory, w1);

            // The event is published.
            await controller.PublishEvent("approve", "k1", "payload");
            var evtId = (await memory.GetRunnableEvents(DateTime.UtcNow.AddMinutes(1))).Single();
            while (queue.Items.TryDequeue(out _)) { }

            // An EventConsumer delivers the event to w1 and is paused before
            // MarkEventProcessed, still holding evt:<id>.
            var ecTask = Task.Run(() => ec.Process(evtId));
            await paused.Task;
            (await memory.GetWorkflowInstance(w1)).ExecutionPointers.Single(p => p.EventName == "approve").EventPublished.Should().BeTrue();

            // w2 runs and starts waiting. TryProcessSubscription finds the event,
            // fails to take evt:<id> 11 times (IdleTime 100 ms each) and gives up
            // (WorkflowConsumer.cs lines 181-191), then queues the event (line 207).
            var w2Task = RunUntilWaiting(wc, memory, w2);
            await Task.WhenAny(exhausted.Task, Task.Delay(TimeSpan.FromSeconds(30)));
            exhausted.Task.IsCompleted.Should().BeTrue("TryProcessSubscription should have hit the busy event lock 11 times");

            // The EventConsumer finishes and marks the event processed.
            resume.SetResult(true);
            await ecTask;
            await w2Task;

            // Drain every queue and poll until idle.
            var poller = new RunnablePoller(persistence, queue, sp.GetRequiredService<ILoggerFactory>(), sp,
                sp.GetRequiredService<IWorkflowRegistry>(), sp.GetRequiredService<IDistributedLockProvider>(),
                sp.GetRequiredService<IGreyList>(), sp.GetRequiredService<IDateTimeProvider>(), options);
            for (var round = 0; round < 5; round++)
            {
                await poller.PollEvents();
                while (queue.Items.TryDequeue(out var item))
                {
                    if (item.Q == QueueType.Event) await ec.Process(item.Id);
                    if (item.Q == QueueType.Workflow) await wc.Process(item.Id);
                }
                foreach (var id in await memory.GetRunnableInstances(DateTime.Now))
                    await wc.Process(id);
            }

            (await memory.GetWorkflowInstance(w1)).Status.Should().Be(WorkflowStatus.Complete);

            var evt = await memory.GetEvent(evtId);
            var sub2 = (await memory.GetSubscriptions("approve", "k1", evt.EventTime)).SingleOrDefault(s => s.WorkflowId == w2);
            var wf2 = await memory.GetWorkflowInstance(w2);
            var ptr2 = wf2.ExecutionPointers.Single(p => p.EventName == "approve");

            // Expected: w2 receives the event exactly as it would have if its subscription had
            // been created a moment earlier or later. On master it is stranded: the event is
            // processed, nothing is runnable, and w2's live subscription never fires.
            ptr2.EventPublished.Should().BeTrue(
                $"w2 is waiting (status {ptr2.Status}), its subscription {(sub2 == null ? "is gone" : "is still live")}, " +
                $"event IsProcessed={evt.IsProcessed}, runnable events={(await memory.GetRunnableEvents(DateTime.UtcNow.AddMinutes(1))).Count()}");
            wf2.Status.Should().Be(WorkflowStatus.Complete);
        }

        [Fact(DisplayName = "Control: two waiters on the same event both receive it when there is no overlap")]
        public async Task ControlWithoutOverlap()
        {
            var memory = new MemoryPersistenceProvider();
            var queue = new ManualQueue();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddWorkflow(o =>
            {
                o.UsePersistence(_ => memory);
                o.UseQueueProvider(_ => queue);
            });
            var sp = services.BuildServiceProvider();
            var options = sp.GetRequiredService<WorkflowOptions>();
            sp.GetRequiredService<IWorkflowRegistry>().RegisterWorkflow(new WaitWorkflow());
            var controller = sp.GetRequiredService<IWorkflowController>();
            var wc = new TestWorkflowConsumer(sp, memory, queue, options);
            var ec = new TestEventConsumer(sp, memory, queue, options);

            var w1 = await controller.StartWorkflow("subscription-race-wait", new Data());
            var w2 = await controller.StartWorkflow("subscription-race-wait", new Data());
            while (queue.Items.TryDequeue(out _)) { }
            await RunUntilWaiting(wc, memory, w1);
            await controller.PublishEvent("approve", "k1", "payload");
            var evtId = (await memory.GetRunnableEvents(DateTime.UtcNow.AddMinutes(1))).Single();
            while (queue.Items.TryDequeue(out _)) { }
            await ec.Process(evtId);                 // delivered to w1, marked processed
            await RunUntilWaiting(wc, memory, w2);   // w2 subscribes afterwards; TryProcessSubscription re-opens the event

            for (var round = 0; round < 5; round++)
            {
                while (queue.Items.TryDequeue(out var item))
                {
                    if (item.Q == QueueType.Event) await ec.Process(item.Id);
                    if (item.Q == QueueType.Workflow) await wc.Process(item.Id);
                }
                foreach (var id in await memory.GetRunnableInstances(DateTime.Now))
                    await wc.Process(id);
            }

            (await memory.GetWorkflowInstance(w1)).Status.Should().Be(WorkflowStatus.Complete);
            (await memory.GetWorkflowInstance(w2)).Status.Should().Be(WorkflowStatus.Complete);
        }
        private static async Task RunUntilWaiting(TestWorkflowConsumer wc, MemoryPersistenceProvider memory, string id)
        {
            for (var i = 0; i < 5; i++)
            {
                await wc.Process(id);
                var wf = await memory.GetWorkflowInstance(id);
                if (wf.ExecutionPointers.Any(p => p.Status == PointerStatus.WaitingForEvent))
                    return;
            }
            throw new Exception("workflow never reached WaitFor");
        }
    }
}
