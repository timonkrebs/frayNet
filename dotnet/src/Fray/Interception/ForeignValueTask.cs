using System.Threading.Tasks.Sources;
using Fray.Core;
using Fray.Core.Contexts;

namespace Fray.Interception;

/// <summary>
/// Stands for a value task of code that was not rewritten if there is no task behind that one either. Fray
/// only wants to know when it completes. The result is up to its source, and only once the test
/// asks for it, as in .NET: a <c>PipeReader</c> returns everything that has been written by then, and
/// an async iterator refuses if it has been used for something else in the meantime.
/// </summary>
internal abstract class ForeignValueTask : IPendingValueTask
{
    private readonly ForeignTasks.ForeignTask _completion;
    private bool _isAwaited;

    private ForeignValueTask(ForeignTasks.ForeignTask completion) => _completion = completion;

    public static ValueTask StandInFor(ValueTask original, ForeignTasks foreignTasks) =>
        new(new WithoutResult(original, foreignTasks.Add(ValueTaskSources.CompletionOf(original),
            ControlledAsync.GetValueTaskBacking(original), () => original.IsCompleted)), 0);

    public static ValueTask<TResult> StandInFor<TResult>(ValueTask<TResult> original, ForeignTasks foreignTasks) =>
        new(new WithResult<TResult>(original, foreignTasks.Add(ValueTaskSources.CompletionOf(original),
            ControlledAsync.GetValueTaskBacking(original), () => original.IsCompleted)), 0);

    public ResourceType Type => ResourceType.Task;

    /// <summary>Libraries usually have a ManualResetValueTaskSourceCore in their sources, too.</summary>
    public Completer Completer => Completer.Source;

    /// <summary>Has to be called before the test looks at the value task or awaits it.</summary>
    public void OnUse() => ControlledTask.Controlled(_completion.Original);

    public Task StartAwaiting()
    {
        OnUse();
        if (_isAwaited)
        {
            throw new InvalidOperationException("Another continuation was already registered.");
        }
        _isAwaited = true;
        return _completion.StandIn;
    }

    public void OnCompleted(Action<object?> continuation, object? state, short token,
        ValueTaskSourceOnCompletedFlags flags) =>
        Resumption.Register(this, StartAwaiting(), continuation, state, flags);

    /// <summary>The test must not notice too early that the original has completed.</summary>
    private bool IsPending
    {
        get
        {
            using var call = RunContext.BeginCall();
            return !_completion.StandIn.IsCompleted;
        }
    }

    private void ThrowIfPending()
    {
        using var call = RunContext.BeginCall();
        if (!_completion.StandIn.IsCompleted && FrayRuntime.ControlledContext() is { } runContext)
        {
            // Maybe it is just about to complete.
            runContext.BeforeObjectOperation(this, MemoryOpType.MemoryRead);
        }
        if (!_completion.StandIn.IsCompleted)
        {
            throw new InvalidOperationException("The asynchronous operation has not completed.");
        }
    }

    private sealed class WithoutResult : ForeignValueTask, IValueTaskSource
    {
        private readonly ValueTask _original;

        public WithoutResult(ValueTask original, ForeignTasks.ForeignTask completion) : base(completion) =>
            _original = original;

        public ValueTaskSourceStatus GetStatus(short token)
        {
            var isPending = IsPending;
            // The source also has to be asked if the answer does not matter: it may have been used for something else.
            return _original switch
            {
                { IsCompleted: false } => ValueTaskSourceStatus.Pending,
                _ when isPending => ValueTaskSourceStatus.Pending,
                { IsFaulted: true } => ValueTaskSourceStatus.Faulted,
                { IsCanceled: true } => ValueTaskSourceStatus.Canceled,
                _ => ValueTaskSourceStatus.Succeeded,
            };
        }

        public void GetResult(short token)
        {
            ThrowIfPending();
            _original.GetAwaiter().GetResult();
        }
    }

    private sealed class WithResult<TResult> : ForeignValueTask, IValueTaskSource<TResult>
    {
        private readonly ValueTask<TResult> _original;

        public WithResult(ValueTask<TResult> original, ForeignTasks.ForeignTask completion) : base(completion) =>
            _original = original;

        public ValueTaskSourceStatus GetStatus(short token)
        {
            var isPending = IsPending;
            return _original switch
            {
                { IsCompleted: false } => ValueTaskSourceStatus.Pending,
                _ when isPending => ValueTaskSourceStatus.Pending,
                { IsFaulted: true } => ValueTaskSourceStatus.Faulted,
                { IsCanceled: true } => ValueTaskSourceStatus.Canceled,
                _ => ValueTaskSourceStatus.Succeeded,
            };
        }

        public TResult GetResult(short token)
        {
            ThrowIfPending();
            return _original.Result;
        }
    }
}
