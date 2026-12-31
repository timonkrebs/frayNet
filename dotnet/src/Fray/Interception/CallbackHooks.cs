using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Fray.Interception;

/// <summary>
/// Surrounds methods of rewritten assemblies that .NET calls to compare, hash or
/// print objects. It may hold a lock Fray does not know meanwhile: that of a
/// <c>ConcurrentDictionary</c> or of the console, for example. If Fray switched
/// threads in there, any other thread that needs the lock would block for real. That
/// takes time to notice, and would happen in many tests for no reason. So a thread is
/// then only interrupted if it has to wait itself.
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
                if (MayHoldLock(type))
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

    /// <summary>
    /// Whether anybody but the rewritten assemblies has called the current code of the test, whatever that is, and may hold
    /// a lock. Whoever has called the test itself does not count.
    /// </summary>
    internal static bool IsCalledByLibrary() => FindLibrary(new StackTrace(fNeedFileInfo: false).GetFrames()) >= 0;

    /// <summary>
    /// The same for the current code of another stack trace. Returns the innermost method that is not part of the rewritten
    /// assemblies and may hold a lock, or -1.
    /// </summary>
    internal static int FindLibrary(StackFrame[] frames)
    {
        var library = -1;
        Type? called = null; // The code of the test that the next frame has called.
        for (var i = 0; i < frames.Length; i++)
        {
            if (frames[i].GetMethod()?.DeclaringType is not { } type)
            {
                continue;
            }
            if (type.Assembly == typeof(CallbackHooks).Assembly)
            {
                if (type == typeof(FrayTestRunner) || type.DeclaringType == typeof(FrayTestRunner))
                {
                    return -1;
                }
                called = null;
            }
            else if (!IsRewritten(type.Assembly))
            {
                if (library < 0 && (MayHoldLock(type) || (called != null && IsLibraryMissing(type, called))))
                {
                    library = i;
                }
                called = null;
            }
            else if (library >= 0)
            {
                return library;
            }
            else
            {
                called = type;
            }
        }
        return library;
    }

    /// <summary>
    /// Whether .NET has called a library and not the test itself, although the stack trace does not show that (see
    /// <see cref="LibraryCode"/>). There, nobody gets to the test without Fray, except for async methods that go on.
    /// </summary>
    private static bool IsLibraryMissing(Type caller, Type called) =>
        caller.Namespace is "System.Threading" or "System.Threading.Tasks" &&
        !typeof(IAsyncStateMachine).IsAssignableFrom(called);

    /// <summary>Whether the type, which was not rewritten, may hold a lock while it calls code of the test.</summary>
    private static bool MayHoldLock(Type type) =>
        !Framework.Contains(type.Assembly) || !LockFreeNamespaces.Contains(type.Namespace ?? "");

    internal static bool IsRewritten(Assembly assembly) => (bool)RewrittenAssemblies.GetValue(assembly,
        static a => a.IsDefined(typeof(FrayRewrittenAttribute), inherit: false));
}
