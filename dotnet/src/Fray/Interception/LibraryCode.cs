using System.Collections;
using System.Runtime.CompilerServices;

namespace Fray.Interception;

/// <summary>
/// Calls code that may belong to a library. Since .NET 10, the JIT can put such code into the method that calls it, even if
/// it contains a lock. The library would be missing in the stack trace then, where <see cref="CallbackHooks"/> looks for it.
/// If the thread has to wait in there without Fray, others go on, and it may no longer be its turn afterwards.
/// </summary>
internal static class LibraryCode
{
    // The rewriter makes sure that nothing is missing in the code of the test itself.
    private const MethodImplOptions StaysVisible = MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining;

    [MethodImpl(StaysVisible)]
    public static void Call(Action code)
    {
        var depth = FrayRuntime.OnLeave();
        try
        {
            code();
        }
        finally
        {
            FrayRuntime.OnReturn(depth);
        }
    }

    [MethodImpl(StaysVisible)]
    public static void Call<T>(Action<T> code, T argument)
    {
        var depth = FrayRuntime.OnLeave();
        try
        {
            code(argument);
        }
        finally
        {
            FrayRuntime.OnReturn(depth);
        }
    }

    [MethodImpl(StaysVisible)]
    public static void Call<T1, T2>(Action<T1, T2> code, T1 argument1, T2 argument2)
    {
        var depth = FrayRuntime.OnLeave();
        try
        {
            code(argument1, argument2);
        }
        finally
        {
            FrayRuntime.OnReturn(depth);
        }
    }

    [MethodImpl(StaysVisible)]
    public static void Call<T1, T2, T3>(Action<T1, T2, T3> code, T1 argument1, T2 argument2, T3 argument3)
    {
        var depth = FrayRuntime.OnLeave();
        try
        {
            code(argument1, argument2, argument3);
        }
        finally
        {
            FrayRuntime.OnReturn(depth);
        }
    }

    [MethodImpl(StaysVisible)]
    public static TResult Call<TResult>(Func<TResult> code)
    {
        var depth = FrayRuntime.OnLeave();
        try
        {
            return code();
        }
        finally
        {
            FrayRuntime.OnReturn(depth);
        }
    }

    [MethodImpl(StaysVisible)]
    public static TResult Call<T, TResult>(Func<T, TResult> code, T argument)
    {
        var depth = FrayRuntime.OnLeave();
        try
        {
            return code(argument);
        }
        finally
        {
            FrayRuntime.OnReturn(depth);
        }
    }

    [MethodImpl(StaysVisible)]
    public static TResult Call<T1, T2, TResult>(Func<T1, T2, TResult> code, T1 argument1, T2 argument2)
#if NET9_0_OR_GREATER
        where T2 : allows ref struct
#endif
    {
        var depth = FrayRuntime.OnLeave();
        try
        {
            return code(argument1, argument2);
        }
        finally
        {
            FrayRuntime.OnReturn(depth);
        }
    }

    [MethodImpl(StaysVisible)]
    public static TResult Call<T1, T2, T3, TResult>(Func<T1, T2, T3, TResult> code, T1 argument1, T2 argument2, T3 argument3)
#if NET9_0_OR_GREATER
        where T3 : allows ref struct
#endif
    {
        var depth = FrayRuntime.OnLeave();
        try
        {
            return code(argument1, argument2, argument3);
        }
        finally
        {
            FrayRuntime.OnReturn(depth);
        }
    }

    [MethodImpl(StaysVisible)]
    public static TResult Call<T1, T2, T3, T4, TResult>(Func<T1, T2, T3, T4, TResult> code, T1 argument1, T2 argument2,
        T3 argument3, T4 argument4)
    {
        var depth = FrayRuntime.OnLeave();
        try
        {
            return code(argument1, argument2, argument3, argument4);
        }
        finally
        {
            FrayRuntime.OnReturn(depth);
        }
    }

    [MethodImpl(StaysVisible)]
    public static bool MoveNext(IEnumerator enumerator)
    {
        var depth = FrayRuntime.OnLeave();
        try
        {
            return enumerator.MoveNext();
        }
        finally
        {
            FrayRuntime.OnReturn(depth);
        }
    }

    [MethodImpl(StaysVisible)]
    public static void Dispose(IDisposable disposable)
    {
        var depth = FrayRuntime.OnLeave();
        try
        {
            disposable.Dispose();
        }
        finally
        {
            FrayRuntime.OnReturn(depth);
        }
    }

    [MethodImpl(StaysVisible)]
    public static ValueTask DisposeAsync(IAsyncDisposable disposable)
    {
        var depth = FrayRuntime.OnLeave();
        try
        {
            return disposable.DisposeAsync();
        }
        finally
        {
            FrayRuntime.OnReturn(depth);
        }
    }
}
