using System.Text;
using Fray.Core.Operations;

namespace Fray.Interception;

/// <summary>
/// Scheduling-point hooks inserted by the IL rewriter before calls that use a
/// <see cref="StringBuilder"/>, a <see cref="Random"/>, a stream, or a reader or writer. Fray
/// executes such a call in one step. In reality, others can get in its way, which
/// <see cref="Core.RunContext"/> finds out about here.
/// </summary>
public static class UnsafeObjectHooks
{
    /// <param name="obj">Also a part of a <see cref="StringBuilder"/>, such as an interpolated string for it.</param>
    /// <param name="method">The method that is called on it.</param>
    /// <param name="isVirtual">
    /// Whether a class of the test may have replaced the method, or one that does the work
    /// for it. Then, the hooks in there find out what it really does.
    /// </param>
    public static void OnCall(object? obj, string method, bool isVirtual)
    {
        if (obj is ValueType part)
        {
            (obj, method) = UnsafeObjectType.OwnerOf(part, method);
        }
        Announce(obj, method, null, isVirtual);
    }

    /// <param name="obj">What a method gets as an argument.</param>
    /// <param name="method">The method of <paramref name="obj"/> that has the same effect on it.</param>
    /// <param name="caller">For reports: what gets the argument.</param>
    public static void OnArgument(object? obj, string method, string caller) =>
        Announce(obj, method, caller, isVirtual: true);

    /// <summary>Before a method of <see cref="Console"/> that uses <see cref="Console.Out"/> or <see cref="Console.In"/>.</summary>
    public static void OnConsoleCall(string method)
    {
        if (!FrayRuntime.IsControlled)
        {
            return;
        }
        object Current() => method.StartsWith("Read", StringComparison.Ordinal) ? Console.In : Console.Out;
        object announced;
        do
        {
            announced = Current();
            Announce(announced, method, $"Console.{method}", isVirtual: true);
        }
        while (Current() != announced); // Others may have redirected the console before it was the turn of the thread.
    }

    private static void Announce(object? obj, string method, string? caller, bool isVirtual)
    {
        if (obj == null || FrayRuntime.ControlledContext() is not { } runContext)
        {
            return;
        }
        var (locks, uses) = UnsafeObjectType.FindUses(obj, method, isVirtual);
        runContext.CallOfNet(locks, uses.Select(use => new UnsafeObjectOperation(use.Object, obj, use.Use,
            caller ?? $"{TypeNames.Of(obj.GetType())}.{method}")));
        if (obj is Random random)
        {
            RandomHooks.OnUse(random);
        }
    }
}
