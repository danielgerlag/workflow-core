using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using WorkflowCore.Services.BackgroundTasks;
using Xunit;
using Xunit.Abstractions;

namespace WorkflowCore.UnitTests.Services.BackgroundTasks
{
    // Stress test for the race between the dispatcher recording a second pass for an item that is
    // already being processed and ExecuteItem finishing that item. The race window is a handful of
    // instructions with no seam to pause in, so each trial lines the two threads up with a Barrier
    // and the test counts how often the second request is dropped.
    public class QueueConsumerSecondPassRaceTests
    {
        private readonly ITestOutputHelper _out;
        public QueueConsumerSecondPassRaceTests(ITestOutputHelper output) => _out = output;

        private class GatedQueue : IQueueProvider
        {
            private readonly BlockingCollection<(string Id, Barrier Gate)> _items = new BlockingCollection<(string, Barrier)>();
            private int _dequeueCalls;
            private int _gatedCall;
            public bool IsDequeueBlocking => true;

            // The dispatcher is single threaded. The DequeueWork call after the one that returned the
            // gated (second) request only starts once that request has been fully handled: recorded
            // as a second pass, or started as a new task.
            public bool GatedRequestHandled
            {
                get
                {
                    var gated = Volatile.Read(ref _gatedCall);
                    return gated != 0 && Volatile.Read(ref _dequeueCalls) > gated;
                }
            }

            public void ResetGated() => Volatile.Write(ref _gatedCall, 0);

            public void Add(string id, Barrier gate = null) => _items.Add((id, gate));

            public Task QueueWork(string id, QueueType queue)
            {
                _items.Add((id, null));
                return Task.CompletedTask;
            }

            public Task<string> DequeueWork(QueueType queue, CancellationToken ct)
            {
                try
                {
                    var call = Interlocked.Increment(ref _dequeueCalls);
                    var (id, gate) = _items.Take(ct);
                    if (gate != null)
                    {
                        gate.SignalAndWait();               // released together with ProcessItem
                        Volatile.Write(ref _gatedCall, call);
                    }
                    return Task.FromResult(id);
                }
                catch (OperationCanceledException)
                {
                    return Task.FromResult<string>(null);
                }
            }

            public Task Start() => Task.CompletedTask;
            public Task Stop() => Task.CompletedTask;
            public void Dispose() { }
        }

        private class IndexLikeConsumer : QueueConsumer
        {
            public IndexLikeConsumer(IQueueProvider q, WorkflowOptions o) : base(q, new LoggerFactory(), o) { }
            protected override QueueType Queue => QueueType.Index;
            protected override bool EnableSecondPasses => true;     // same as IndexConsumer
            protected override int MaxConcurrentItems => 4;
            public Func<string, Task> OnProcess;
            protected override Task ProcessItem(string itemId, CancellationToken ct) => OnProcess(itemId);

            private object Field(string name) =>
                typeof(QueueConsumer).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(this);

            public bool HasActiveTask(string itemId)
            {
                var dict = (IDictionary)Field("_activeTasks");
                lock (dict) { return dict.Contains(itemId); }
            }
        }

        [Fact(DisplayName = "An index request queued while the same item is finishing must not be lost")]
        public void SecondPassIsNotLost()
        {
            const int trials = 400;
            var options = new WorkflowOptions(A.Fake<IServiceCollection>());
            var queue = new GatedQueue();
            var consumer = new IndexLikeConsumer(queue, options);
            var starts = new ConcurrentDictionary<string, int>();
            var firstFetched = new ConcurrentDictionary<string, ManualResetEventSlim>();
            var gates = new ConcurrentDictionary<string, Barrier>();

            consumer.OnProcess = async id =>
            {
                await Task.Yield();                                     // leave the dispatcher thread
                var n = starts.AddOrUpdate(id, 1, (_, c) => c + 1);    // "fetch" happens here
                if (n == 1)
                {
                    firstFetched[id].Set();
                    gates[id].SignalAndWait();                          // finish together with dispatcher
                }
            };

            consumer.Start();
            var lost = 0;
            var sw = Stopwatch.StartNew();
            try
            {
                for (var i = 0; i < trials; i++)
                {
                    var id = $"wf-{i}";
                    firstFetched[id] = new ManualResetEventSlim(false);
                    gates[id] = new Barrier(2);
                    queue.Add(id);                                      // first index request
                    firstFetched[id].Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the first pass should start");
                    queue.ResetGated();
                    queue.Add(id, gates[id]);                           // workflow changed again: second request

                    // The trial is settled once the dispatcher has fully handled the second request
                    // and the item is no longer active.
                    var deadline = Stopwatch.StartNew();
                    while (starts[id] < 2 &&
                           (consumer.HasActiveTask(id) || !queue.GatedRequestHandled))
                    {
                        if (deadline.Elapsed > TimeSpan.FromSeconds(10))
                            throw new TimeoutException($"trial {i} did not settle");
                        Thread.SpinWait(50);
                    }
                    if (starts[id] < 2)
                    {
                        // The second pass may be running but not yet have reached its fetch.
                        var grace = Stopwatch.StartNew();
                        while (starts[id] < 2 && grace.Elapsed < TimeSpan.FromMilliseconds(100))
                            Thread.Sleep(1);
                        if (starts[id] < 2) lost++;
                    }
                }
            }
            finally
            {
                consumer.Stop();
            }

            _out.WriteLine($"lost second passes: {lost}/{trials} in {sw.Elapsed.TotalSeconds:F1}s");
            lost.Should().Be(0, $"{lost} of {trials} index requests queued after the first pass read the workflow were never processed");
        }
    }
}
