namespace Fray.Interception;

/// <summary>
/// Replacement for <see cref="TaskScheduler.Current"/>, used by the IL rewriter. A
/// scheduler that the test implements itself works without any: Fray controls its
/// threads, and .NET does the rest.
/// </summary>
[Replaces(typeof(TaskScheduler))]
public static class ControlledTaskScheduler
{
    public static TaskScheduler GetCurrent() =>
        CarrierScheduler.IsDefault(TaskScheduler.Current) ? TaskScheduler.Default : TaskScheduler.Current;
}
