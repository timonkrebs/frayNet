namespace Fray.Interception;

/// <summary>
/// Called from rewritten code whenever a method has returned a task that may belong to code which
/// was not rewritten. Fray has to know such a task from the start, even if nobody waits for it yet
/// (see <see cref="ForeignTasks"/>).
/// </summary>
public static class TaskHooks
{
    // They return what the test gets. Usually, that is the same task. But if a value task is not
    // backed by one, nobody but Fray may use it.

    public static TTask? OnTask<TTask>(TTask? task) where TTask : Task =>
        task != null && FrayRuntime.ControlledContext() is { } runContext && !ControlledTask.IsTracked(task)
            ? runContext.ForeignTasks.OnReturn(task)
            : task;

    public static ValueTask OnValueTask(ValueTask valueTask) =>
        FrayRuntime.ControlledContext() is { } runContext
            ? ControlledValueTask.OnReturn(runContext.ForeignTasks, valueTask)
            : valueTask;

    public static ValueTask<TResult> OnValueTaskWithResult<TResult>(ValueTask<TResult> valueTask) =>
        FrayRuntime.ControlledContext() is { } runContext
            ? ControlledValueTask.OnReturn(runContext.ForeignTasks, valueTask)
            : valueTask;
}
