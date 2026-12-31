using System.Runtime.CompilerServices;

namespace Fray.Interception;

/// <summary>
/// Calls code that may belong to a library. Since .NET 10, the JIT can put such code into the method that calls it, even if
/// it contains a lock. The library would be missing in the stack trace then, where <see cref="CallbackHooks"/> looks for it.
/// </summary>
internal static class LibraryCode
{
    // The rewriter makes sure that nothing is missing in the code of the test itself.
    private const MethodImplOptions StaysVisible = MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining;

    [MethodImpl(StaysVisible)]
    public static void Call(Action code) => code();

    [MethodImpl(StaysVisible)]
    public static void Call<T>(Action<T> code, T argument) => code(argument);

    [MethodImpl(StaysVisible)]
    public static void Call<T1, T2>(Action<T1, T2> code, T1 argument1, T2 argument2) => code(argument1, argument2);

    [MethodImpl(StaysVisible)]
    public static void Call<T1, T2, T3>(Action<T1, T2, T3> code, T1 argument1, T2 argument2, T3 argument3) =>
        code(argument1, argument2, argument3);

    [MethodImpl(StaysVisible)]
    public static TResult Call<TResult>(Func<TResult> code) => code();

    [MethodImpl(StaysVisible)]
    public static TResult Call<T, TResult>(Func<T, TResult> code, T argument) => code(argument);

    [MethodImpl(StaysVisible)]
    public static TResult Call<T1, T2, TResult>(Func<T1, T2, TResult> code, T1 argument1, T2 argument2)
#if NET9_0_OR_GREATER
        where T2 : allows ref struct
#endif
        => code(argument1, argument2);

    [MethodImpl(StaysVisible)]
    public static TResult Call<T1, T2, T3, TResult>(Func<T1, T2, T3, TResult> code, T1 argument1, T2 argument2, T3 argument3)
#if NET9_0_OR_GREATER
        where T3 : allows ref struct
#endif
        => code(argument1, argument2, argument3);

    [MethodImpl(StaysVisible)]
    public static TResult Call<T1, T2, T3, T4, TResult>(Func<T1, T2, T3, T4, TResult> code, T1 argument1, T2 argument2,
        T3 argument3, T4 argument4) =>
        code(argument1, argument2, argument3, argument4);

    [MethodImpl(StaysVisible)]
    public static void Dispose(IDisposable disposable) => disposable.Dispose();

    [MethodImpl(StaysVisible)]
    public static ValueTask DisposeAsync(IAsyncDisposable disposable) => disposable.DisposeAsync();
}
