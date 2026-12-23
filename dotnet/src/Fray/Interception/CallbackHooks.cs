using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Fray.Interception;

/// <summary>
/// Surrounds methods of rewritten assemblies that .NET calls to compare, hash or
/// print objects. It may hold a lock Fray does not know meanwhile: that of a
/// <c>ConcurrentDictionary</c> or of the console, for example. If Fray switched
/// threads in there, any other thread that needs the lock would block for real and
/// hang the test. A thread is then only interrupted if it has to wait itself.
/// </summary>
public static class CallbackHooks
{
    /// <summary>What contains the namespaces below. Libraries can use the same ones.</summary>
    private static readonly HashSet<Assembly> Framework = new()
    {
        typeof(object).Assembly, typeof(SortedSet<>).Assembly, typeof(Enumerable).Assembly, typeof(ImmutableArray).Assembly,
    };

    /// <summary>
    /// The types in there call such methods, or code that does, but never while they
    /// hold a lock. That is not known of any others.
    /// </summary>
    private static readonly HashSet<string> LockFreeNamespaces = new()
    {
        "System", "System.Collections.Generic", "System.Collections.Immutable", "System.Collections.ObjectModel",
        "System.Linq", "System.Reflection", "System.Runtime.CompilerServices", "System.Text", "System.Threading",
        "System.Threading.Tasks",
    };

    private static readonly ConditionalWeakTable<Assembly, object> RewrittenAssemblies = new();

    /// <summary>Which methods the rewriter surrounds.</summary>
    public static bool IsCallback(string method, bool isVirtual) =>
        isVirtual &&
        // Without the name of the interface in an explicit implementation.
        method[(method.LastIndexOf('.') + 1)..] is nameof(Equals) or nameof(GetHashCode) or
            nameof(IComparable.CompareTo) or nameof(IComparer<int>.Compare) or nameof(ToString) or
            nameof(ISpanFormattable.TryFormat);

    public static void Enter() => Count(1);

    public static void Leave() => Count(-1);

    private static void Count(int change)
    {
        if (FrayRuntime.CurrentThreadContext is { } thread)
        {
            thread.CallbackDepth += change;
        }
    }

    /// <summary>
    /// Whether anybody but the rewritten assemblies has called one of the
    /// <paramref name="depth"/> callbacks that the current thread is in, and may hold a lock.
    /// </summary>
    internal static bool AreUnderLock(int depth)
    {
        foreach (var frame in new StackTrace(fNeedFileInfo: false).GetFrames())
        {
            if (frame.GetMethod() is not { DeclaringType: { } type } method || type.Assembly == typeof(CallbackHooks).Assembly)
            {
                continue;
            }
            if (!IsRewritten(type.Assembly))
            {
                if (!Framework.Contains(type.Assembly) || !LockFreeNamespaces.Contains(type.Namespace ?? ""))
                {
                    return true;
                }
            }
            else if (IsCallback(method.Name, method.IsVirtual))
            {
                depth--;
            }
            else if (depth <= 0)
            {
                return false;
            }
        }
        return false;
    }

    internal static bool IsRewritten(Assembly assembly) => (bool)RewrittenAssemblies.GetValue(assembly,
        static a => a.IsDefined(typeof(FrayRewrittenAttribute), inherit: false));
}
