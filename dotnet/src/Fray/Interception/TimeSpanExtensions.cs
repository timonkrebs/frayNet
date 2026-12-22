namespace Fray.Interception;

internal static class TimeSpanExtensions
{
    /// <summary>A timeout in milliseconds. Like .NET, rejects those that do not fit into the number.</summary>
    public static int ToMilliseconds(this TimeSpan timeout)
    {
        var milliseconds = (long)timeout.TotalMilliseconds;
        ArgumentOutOfRangeException.ThrowIfLessThan(milliseconds, Timeout.Infinite, nameof(timeout));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(milliseconds, int.MaxValue, nameof(timeout));
        return (int)milliseconds;
    }
}
