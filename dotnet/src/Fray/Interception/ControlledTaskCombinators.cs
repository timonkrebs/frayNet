using System.Diagnostics.CodeAnalysis;
using Fray.Core;
using Fray.Core.Operations;

namespace Fray.Interception;

/// <summary>
/// Replacements for the methods of <see cref="Task"/> that wait for many tasks, used by
/// the IL rewriter.
/// </summary>
[Replaces(typeof(Task))]
public static class ControlledTaskCombinators
{
    // -----------------------------------------------------------------
    // WhenAll
    // -----------------------------------------------------------------

    /// <summary>What <c>WhenAll(a, b)</c> means since .NET 9.</summary>
    public static Task WhenAll(ReadOnlySpan<Task> tasks) => WhenAll(tasks.ToArray());

    public static Task WhenAll(IEnumerable<Task> tasks) => WhenAll(tasks?.ToArray()!);

    public static Task WhenAll(params Task[] tasks)
    {
        using var call = RunContext.BeginCall();
        return FrayRuntime.ControlledContext() == null || !ControlledTask.HasToWait(ControlledTask.ControlledAll(tasks))
            ? Task.WhenAll(tasks)
            : ControlledTask.Track(Task.WhenAll(Array.ConvertAll(tasks, ControlledTask.KeepOffThreadPool)));
    }

    /// <inheritdoc cref="WhenAll(ReadOnlySpan{Task})"/>
    public static Task<TResult[]> WhenAll<TResult>(ReadOnlySpan<Task<TResult>> tasks) => WhenAll(tasks.ToArray());

    public static Task<TResult[]> WhenAll<TResult>(IEnumerable<Task<TResult>> tasks) => WhenAll(tasks?.ToArray()!);

    public static Task<TResult[]> WhenAll<TResult>(params Task<TResult>[] tasks)
    {
        using var call = RunContext.BeginCall();
        return FrayRuntime.ControlledContext() == null || !ControlledTask.HasToWait(ControlledTask.ControlledAll(tasks))
            ? Task.WhenAll(tasks)
            : ControlledTask.Track(Task.WhenAll(Array.ConvertAll(tasks, ControlledTask.KeepOffThreadPool)));
    }

    // -----------------------------------------------------------------
    // WhenAny
    // -----------------------------------------------------------------

    public static Task<Task> WhenAny(Task task1, Task task2) =>
        FirstOf(new[] { task1, task2 }) ?? Task.WhenAny(task1, task2);

    public static Task<Task> WhenAny(params Task[] tasks) => FirstOf(tasks) ?? Task.WhenAny(tasks);

    /// <summary>What <c>WhenAny(a, b, c)</c> means since .NET 9.</summary>
    public static Task<Task> WhenAny(ReadOnlySpan<Task> tasks) => WhenAny(tasks.ToArray());

    public static Task<Task> WhenAny(IEnumerable<Task> tasks)
    {
        EnumerateOnce(ref tasks);
        return FirstOf(tasks?.ToArray()) ?? Task.WhenAny(tasks!);
    }

    public static Task<Task<TResult>> WhenAny<TResult>(Task<TResult> task1, Task<TResult> task2) =>
        FirstOf(new[] { task1, task2 }) ?? Task.WhenAny(task1, task2);

    public static Task<Task<TResult>> WhenAny<TResult>(params Task<TResult>[] tasks) =>
        FirstOf(tasks) ?? Task.WhenAny(tasks);

    /// <inheritdoc cref="WhenAny(ReadOnlySpan{Task})"/>
    public static Task<Task<TResult>> WhenAny<TResult>(ReadOnlySpan<Task<TResult>> tasks) => WhenAny(tasks.ToArray());

    public static Task<Task<TResult>> WhenAny<TResult>(IEnumerable<Task<TResult>> tasks)
    {
        EnumerateOnce(ref tasks);
        return FirstOf(tasks?.ToArray()) ?? Task.WhenAny(tasks!);
    }

    /// <summary>
    /// Enumerating can start the tasks. .NET distinguishes arrays and lists from other
    /// collections when it rejects a null among them.
    /// </summary>
    private static void EnumerateOnce<TTask>([NotNullIfNotNull(nameof(tasks))] ref IEnumerable<TTask>? tasks)
    {
        if (tasks is not (null or TTask[] or List<TTask>))
        {
            tasks = Array.AsReadOnly(tasks.ToArray());
        }
    }

    /// <summary>Null if .NET rejects the tasks.</summary>
    internal static Task<TTask>? FirstOf<TTask>(TTask[]? tasks) where TTask : Task
    {
        if (FrayRuntime.ControlledContext() is not { } runContext || tasks is not { Length: > 0 } || tasks.Contains(null))
        {
            return null;
        }
        using var call = RunContext.BeginCall();
        // The test can change its array in the meantime.
        tasks = tasks.ToArray();
        ControlledTask.OnAnyOf(runContext, tasks);
        var hasToWait = ControlledTask.ControlledAll(tasks)!.All(task => !task.IsCompleted);
        foreach (var task in tasks)
        {
            var controlled = ControlledTask.Controlled(task);
            if (hasToWait)
            {
                // Like .NET, look at one after the other: one that completes late can be
                // found before one that has completed after its turn.
                runContext.BeforeObjectOperation(controlled, MemoryOpType.MemoryRead);
            }
            if (controlled.IsCompleted)
            {
                return Task.FromResult(task);
            }
        }
        var first = new TaskCompletionSource<TTask>();
        foreach (var task in tasks)
        {
            ControlledTask.OnCompletion(task, first.Task,
                () => ControlledTask.Complete(first.Task, () => first.TrySetResult(task)));
        }
        return ControlledTask.Track(first.Task);
    }

#if NET9_0_OR_GREATER
    // -----------------------------------------------------------------
    // WhenEach
    // -----------------------------------------------------------------

    public static IAsyncEnumerable<Task> WhenEach(params Task[] tasks) => InOrder(tasks) ?? Task.WhenEach(tasks);

    public static IAsyncEnumerable<Task> WhenEach(ReadOnlySpan<Task> tasks) => WhenEach(tasks.ToArray());

    public static IAsyncEnumerable<Task> WhenEach(IEnumerable<Task> tasks) => InOrder(tasks) ?? Task.WhenEach(tasks);

    public static IAsyncEnumerable<Task<TResult>> WhenEach<TResult>(params Task<TResult>[] tasks) =>
        InOrder(tasks) ?? Task.WhenEach(tasks);

    public static IAsyncEnumerable<Task<TResult>> WhenEach<TResult>(ReadOnlySpan<Task<TResult>> tasks) =>
        WhenEach(tasks.ToArray());

    public static IAsyncEnumerable<Task<TResult>> WhenEach<TResult>(IEnumerable<Task<TResult>> tasks) =>
        InOrder(tasks) ?? Task.WhenEach(tasks);

    private static TasksInOrder<TTask>? InOrder<TTask>(IEnumerable<TTask> tasks) where TTask : Task =>
        FrayRuntime.ControlledContext() is { } runContext && tasks != null
            ? new TasksInOrder<TTask>(runContext, tasks)
            : null;
#endif
}
