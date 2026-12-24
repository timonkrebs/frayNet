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
            }
            _remaining++;
            if (!task!.IsCompleted)
            {
                runContext.BeforeObjectOperation(task, MemoryOpType.MemoryRead);
            }
            if (task.IsCompleted)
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
            var isOver = true;
            try
            {
                BeforeOperation();
                // Whoever is disposed before the first use leaves the tasks to others.
                if (!_hasStarted && !_hasEnded)
                {
                    _hasStarted = true;
                    _hasEnded = _tasks._isEnumerated;
                    _tasks._isEnumerated = true;
                }
                while (!_hasEnded && _tasks._remaining > 0)
                {
                    if (_tasks._completed.TryDequeue(out var task))
                    {
                        _cancellationToken.ThrowIfCancellationRequested();
                        _tasks._remaining--;
                        Current = task;
                        isOver = false;
                        return true;
                    }
                    // As in .NET, whoever completes a task does not run the loop.
                    _tasks._next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var next = ControlledTask.WaitAsync(ControlledTask.Track(_tasks._next.Task), _cancellationToken);
                    await PendingValueTask.Await(next).ConfigureAwait(false);
                    BeforeOperation();
                }
                return false;
            }
            finally
            {
                if (isOver)
                {
                    End();
                }
                _isMoving = false;
            }
        }

        private void BeforeOperation() =>
            FrayRuntime.ControlledContext()?.BeforeObjectOperation(_tasks, MemoryOpType.MemoryWrite);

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
