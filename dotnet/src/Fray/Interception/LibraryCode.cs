using System.Collections;
using System.Runtime.CompilerServices;

namespace Fray.Interception;

/// <summary>
/// Calls code that may belong to a library. Since .NET 10, the JIT can put such code into the method that calls it, even if
/// it contains a lock. The library would be missing in the stack trace then, where <see cref="CallbackHooks"/> looks for it.
/// If the thread had to wait in there without Fray, it may no longer be its turn afterwards.
/// </summary>
internal static class LibraryCode
{
    // The rewriter makes sure that nothing is missing in the code of the test itself.
    private const MethodImplOptions StaysVisible = MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining;

    [MethodImpl(StaysVisible)]
    public static void Call(Action code)
    {
        try
        {
            code();
        }
        finally
        {
            FrayRuntime.OnReturn();
        }
    }

    [MethodImpl(StaysVisible)]
    public static void Call<T>(Action<T> code, T argument)
    {
        try
        {
            code(argument);
        }
        finally
        {
            FrayRuntime.OnReturn();
        }
    }

    [MethodImpl(StaysVisible)]
    public static void Call<T1, T2>(Action<T1, T2> code, T1 argument1, T2 argument2)
    {
        try
        {
            code(argument1, argument2);
        }
        finally
        {
            FrayRuntime.OnReturn();
        }
    }

    [MethodImpl(StaysVisible)]
    public static void Call<T1, T2, T3>(Action<T1, T2, T3> code, T1 argument1, T2 argument2, T3 argument3)
    {
        try
        {
            code(argument1, argument2, argument3);
        }
        finally
        {
            FrayRuntime.OnReturn();
        }
    }

    [MethodImpl(StaysVisible)]
    public static TResult Call<TResult>(Func<TResult> code)
    {
        try
        {
            return code();
        }
        finally
        {
            FrayRuntime.OnReturn();
        }
    }

    [MethodImpl(StaysVisible)]
    public static TResult Call<T, TResult>(Func<T, TResult> code, T argument)
    {
        try
        {
            return code(argument);
        }
        finally
        {
            FrayRuntime.OnReturn();
        }
    }

    [MethodImpl(StaysVisible)]
    public static TResult Call<T1, T2, TResult>(Func<T1, T2, TResult> code, T1 argument1, T2 argument2)
#if NET9_0_OR_GREATER
        where T2 : allows ref struct
#endif
    {
        try
        {
            return code(argument1, argument2);
        }
        finally
        {
            FrayRuntime.OnReturn();
        }
    }

    [MethodImpl(StaysVisible)]
    public static TResult Call<T1, T2, T3, TResult>(Func<T1, T2, T3, TResult> code, T1 argument1, T2 argument2, T3 argument3)
#if NET9_0_OR_GREATER
        where T3 : allows ref struct
#endif
    {
        try
        {
            return code(argument1, argument2, argument3);
        }
        finally
        {
            FrayRuntime.OnReturn();
        }
    }

    [MethodImpl(StaysVisible)]
    public static TResult Call<T1, T2, T3, T4, TResult>(Func<T1, T2, T3, T4, TResult> code, T1 argument1, T2 argument2,
        T3 argument3, T4 argument4)
    {
        try
        {
            return code(argument1, argument2, argument3, argument4);
        }
        finally
        {
            FrayRuntime.OnReturn();
        }
    }

    [MethodImpl(StaysVisible)]
    public static bool MoveNext(IEnumerator enumerator)
    {
        try
        {
            return enumerator.MoveNext();
        }
        finally
        {
            FrayRuntime.OnReturn();
        }
    }

    [MethodImpl(StaysVisible)]
    public static void Dispose(IDisposable disposable)
    {
        try
        {
            disposable.Dispose();
        }
        finally
        {
            FrayRuntime.OnReturn();
        }
    }

    [MethodImpl(StaysVisible)]
    public static ValueTask DisposeAsync(IAsyncDisposable disposable)
    {
        try
        {
            return disposable.DisposeAsync();
        }
        finally
        {
            FrayRuntime.OnReturn();
        }
    }
}
