using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ConcurrentCollections;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Trace;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace WorkflowCore.Services.BackgroundTasks
{
    internal abstract class QueueConsumer : IBackgroundTask
    {
        protected abstract QueueType Queue { get; }
        protected virtual int MaxConcurrentItems => Math.Max(Environment.ProcessorCount, 2);
        protected virtual bool EnableSecondPasses => false;

        protected readonly IQueueProvider QueueProvider;
        protected readonly ILogger Logger;
        protected readonly WorkflowOptions Options;
        protected Task DispatchTask;        
        private CancellationTokenSource _cancellationTokenSource;
        private Dictionary<string, EventWaitHandle> _activeTasks;
        private List<Task> _runningTasks;
        private readonly object _runningTasksLock = new object();
        private ConcurrentHashSet<string> _secondPasses;

        protected QueueConsumer(IQueueProvider queueProvider, ILoggerFactory loggerFactory, WorkflowOptions options)
        {
            QueueProvider = queueProvider;
            Options = options;
            Logger = loggerFactory.CreateLogger(GetType());

            _activeTasks = new Dictionary<string, EventWaitHandle>();
            _runningTasks = new List<Task>();
            _secondPasses = new ConcurrentHashSet<string>();
        }

        protected abstract Task ProcessItem(string itemId, CancellationToken cancellationToken);

        public virtual void Start()
        {
            if (DispatchTask != null)
            {
                throw new InvalidOperationException();
            }

            _cancellationTokenSource = new CancellationTokenSource();

            DispatchTask = Task.Factory.StartNew(Execute, TaskCreationOptions.LongRunning);
        }

        public virtual void Stop()
        {
            _cancellationTokenSource.Cancel();
            if (DispatchTask != null)
            {
                if (!DispatchTask.Wait(TimeSpan.FromSeconds(30)))
                {
                    Logger.LogWarning("Dispatch task did not complete within 30 seconds during shutdown");
                }
                DispatchTask = null;
            }
        }

        private async Task Execute()
        {
            var cancelToken = _cancellationTokenSource.Token;            

            while (!cancelToken.IsCancellationRequested)
            {
                Activity activity = default;
                try
                {
                    var activeCount = 0;
                    lock (_activeTasks)
                    {
                        activeCount = _activeTasks.Count;
                    }
                    if (activeCount >= MaxConcurrentItems)
                    {
                        await Task.Delay(Options.IdleTime);
                        continue;
                    }

                    activity = WorkflowActivity.StartConsume(Queue);
                    var item = await QueueProvider.DequeueWork(Queue, cancelToken);

                    if (item == null)
                    {
                        activity?.Dispose();
                        activity = null;
                        if (!QueueProvider.IsDequeueBlocking)
                            await Task.Delay(Options.IdleTime, cancelToken);
                        continue;
                    }

                    activity?.EnrichWithDequeuedItem(item);

                    var hasTask = false;
                    lock (_activeTasks)
                    {
                        // Record the second pass in the same critical section that ExecuteItem
                        // uses to decide whether to finish, so the request cannot fall between
                        // its last _secondPasses check and its _activeTasks.Remove.
                        hasTask = _activeTasks.ContainsKey(item);
                        if (hasTask)
                            _secondPasses.Add(item);
                    }
                    if (hasTask)
                    {
                        if (!EnableSecondPasses)
                            await QueueProvider.QueueWork(item, Queue);
                        activity?.Dispose();
                        activity = null;
                        continue;
                    }

                    lock (_activeTasks)
                    {
                        _secondPasses.TryRemove(item);
                    }

                    var waitHandle = new ManualResetEvent(false);
                    lock (_activeTasks)
                    {
                        _activeTasks.Add(item, waitHandle);
                    }
                    var task = ExecuteItem(item, waitHandle, activity);
                    lock (_runningTasksLock)
                    {
                        _runningTasks.RemoveAll(t => t.IsCompleted);
                        _runningTasks.Add(task);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, ex.Message);
                    activity?.AddException(ex);
                }
                finally
                {
                    activity?.Dispose();
                }
            }

            List<EventWaitHandle> toComplete;
            lock (_activeTasks)
            {
                toComplete = _activeTasks.Values.ToList();
            }

            foreach (var handle in toComplete)
                handle.WaitOne();

            // Also await all running tasks to ensure proper async completion
            Task[] tasksToAwait;
            lock (_runningTasksLock)
            {
                tasksToAwait = _runningTasks.ToArray();
            }

            if (tasksToAwait.Length > 0)
            {
                try
                {
                    await Task.WhenAll(tasksToAwait);
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(ex, "One or more queued tasks failed");
                }
            }
        }

        private async Task ExecuteItem(string itemId, EventWaitHandle waitHandle, Activity activity)
        {
            var released = false;
            try
            {
                while (true)
                {
                    await ProcessItem(itemId, _cancellationTokenSource.Token);
                    if (!EnableSecondPasses)
                        break;
                    lock (_activeTasks)
                    {
                        if (!_secondPasses.TryRemove(itemId))
                        {
                            _activeTasks.Remove(itemId);
                            released = true;
                            break;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                Logger.LogInformation($"Operation cancelled while processing {itemId}");
            }
            catch (Exception ex)
            {
                Logger.LogError(default(EventId), ex, $"Error executing item {itemId} - {ex.Message}");
                activity?.AddException(ex);
            }
            finally
            {
                waitHandle.Set();
                // When the loop already left _activeTasks under the lock, a new task may own this id
                // and have a second pass recorded, so only clean up here on the other paths.
                if (!released)
                {
                    lock (_activeTasks)
                    {
                        _secondPasses.TryRemove(itemId);
                        _activeTasks.Remove(itemId);
                    }
                }
            }
        }
    }
}
