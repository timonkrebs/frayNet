#if NET9_0_OR_GREATER
using Fray.Core;
using Fray.Core.Contexts;
using Fray.Core.Operations;

namespace Fray.Interception;

/// <summary>What <c>Task.WhenEach</c> returns: the tasks, one after the other, as they complete.</summary>
internal sealed class TasksInOrder<TTask> : IAsyncEnumerable<TTask> where TTask : Task
{
    private readonly Queue<TTask> _completed = new();
    private int _remaining;
    private bool _isEnumerated;
    private TaskCompletionSource? _next;

    public TasksInOrder(RunContext runContext, IEnumerable<TTask> tasks)
    {
        foreach (var task in tasks)
        {
            if (task == null)
            {
                Task.WhenEach(new Task[] { null! }); // Throws.
                return;
            }
            using var call = RunContext.BeginCall();
            _remaining++;
            var controlled = ControlledTask.Controlled(task);
            if (!controlled.IsCompleted)
            {
                runContext.BeforeObjectOperation(controlled, MemoryOpType.MemoryRead);
            }
            if (controlled.IsCompleted)
            {
                _completed.Enqueue(task);
            }
            else
            {
                ControlledTask.OnCompletion(task, this, () => Add(task));
            }
        }
    }

    private void Add(TTask task)
    {
        _completed.Enqueue(task);
        _next?.TrySetResult();
    }

    /// <summary>Every task is there only once, no matter how many there are who enumerate them.</summary>
    public IAsyncEnumerator<TTask> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
        new Enumerator(this, cancellationToken);

    private sealed class Enumerator : IAsyncEnumerator<TTask>
    {
        private readonly TasksInOrder<TTask> _tasks;
        private readonly CancellationToken _cancellationToken;
        private bool _hasStarted;
        private bool _hasEnded;
        private bool _isMoving;

        public Enumerator(TasksInOrder<TTask> tasks, CancellationToken cancellationToken)
        {
            _tasks = tasks;
            _cancellationToken = cancellationToken;
        }

        public TTask Current { get; private set; } = null!;

        public ValueTask<bool> MoveNextAsync() => PendingValueTask.Of(FindNextAsync(), ResourceType.Task);

        private async ValueTask<bool> FindNextAsync()
        {
            _isMoving = true;
            var hasNext = false;
            try
            {
                while (FindNext(out hasNext) is { } completion)
                {
                    await PendingValueTask.Await(ControlledTask.WaitAsync(completion, _cancellationToken)).ConfigureAwait(false);
                }
                return hasNext;
            }
            finally
            {
                if (!hasNext)
                {
                    End();
                }
                _isMoving = false;
            }
        }

        /// <summary>Returns null, unless another task has to complete first.</summary>
        private Task? FindNext(out bool hasNext)
        {
            using var call = RunContext.BeginCall();
            FrayRuntime.ControlledContext()?.BeforeObjectOperation(_tasks, MemoryOpType.MemoryWrite);
            hasNext = false;
            // Whoever is disposed before the first use leaves the tasks to others.
            if (!_hasStarted && !_hasEnded)
            {
                _hasStarted = true;
                _hasEnded = _tasks._isEnumerated;
                _tasks._isEnumerated = true;
            }
            if (_hasEnded || _tasks._remaining == 0)
            {
                return null;
            }
            if (_tasks._completed.TryDequeue(out var task))
            {
                _cancellationToken.ThrowIfCancellationRequested();
                _tasks._remaining--;
                Current = task;
                hasNext = true;
                return null;
            }
            // As in .NET, whoever completes a task does not run the loop.
            _tasks._next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return ControlledTask.Track(_tasks._next.Task);
        }

        public ValueTask DisposeAsync()
        {
            if (_isMoving)
            {
                throw new NotSupportedException();
            }
            End();
            return default;
        }

        private void End()
        {
            _hasEnded = true;
            Current = null!;
        }
    }
}
#endif
