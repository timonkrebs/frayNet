using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Fray.Interception;

namespace Fray.Core;

/// <summary>
/// Notices what a test does beyond Fray's control: which of the APIs it uses that
/// Fray does not support, and whether it runs code on threads Fray does not
/// know, usually because an assembly was not rewritten. Whatever starts code
/// elsewhere (threads, tasks, timers, the thread pool) passes the execution
/// context on, and with it a value that was set for the test body. Only code that
/// suppresses this, such as <see cref="Thread.UnsafeStart()"/>, goes unnoticed.
///
/// Libraries, such as .NET itself, use other threads as well, for example to read a file.
/// This does not matter as long as they do not call code of the test there. If that
/// code was rewritten, it asks for its thread. Otherwise nobody can tell the difference.
/// </summary>
internal sealed class UncontrolledCode
{
    private static readonly AsyncLocal<UncontrolledCode?> Watcher = new(OnChanged);

    /// <summary>Whether an assembly was forgotten, for all that have been checked so far.</summary>
    private static readonly ConditionalWeakTable<Assembly, object> KnownAssemblies = new();

    private readonly bool _allowThreads;

    /// <summary>Those that ran anything with the context of the test, with a description.</summary>
    private readonly ConcurrentDictionary<Thread, string> _threads = new();

    /// <summary>Those of them that ran rewritten code.</summary>
    private readonly ConcurrentDictionary<Thread, string> _threadsWithRewrittenCode = new();

    private readonly ConcurrentDictionary<string, bool> _apis = new();
    private volatile NotSupportedException? _rejection;
    private volatile bool _hasForeignCancellation;
    private volatile bool _hasForeignInterrupt;

    /// <param name="allowThreads">Whether it does not matter what other threads do.</param>
    public UncontrolledCode(bool allowThreads) => _allowThreads = allowThreads;

    /// <summary>The one that watches the calling thread, if any.</summary>
    public static UncontrolledCode? Current => Watcher.Value;

    /// <summary>Whether code of the test ran on threads that Fray does not control, as far as one can tell.</summary>
    public bool HasThreads => !Threads.IsEmpty;

    private ConcurrentDictionary<Thread, string> Threads =>
        !_threads.IsEmpty && FindForgotten(AppDomain.CurrentDomain.GetAssemblies()).Count > 0
            ? _threads
            : _threadsWithRewrittenCode;

    /// <summary>Watches the calling thread and everything that it starts from now on.</summary>
    public void Watch() => Watcher.Value = this;

    /// <summary>Called on every thread that Fray controls, before it runs code of the test.</summary>
    public static void ExcludeCurrentThread() => Watcher.Value?._threads.TryRemove(Thread.CurrentThread, out _);

    /// <summary>Rewritten code has asked for its thread, and Fray does not control it.</summary>
    public static void OnRewrittenCode()
    {
        if (Watcher.Value is { _allowThreads: false } watcher)
        {
            AddCurrentThread(watcher._threadsWithRewrittenCode);
        }
    }

    /// <summary>The test is about to use an API that Fray does not support.</summary>
    public static void OnUse(string api) => Watcher.Value?._apis.TryAdd(api, true);

    /// <summary>
    /// Another thread has canceled a token that the test waits for. The threads under Fray's control do
    /// not notice that, because it happens at some moment that nobody could repeat.
    /// </summary>
    public void OnForeignCancellation() => _hasForeignCancellation = true;

    /// <summary>The same for <see cref="Thread.Interrupt"/> if Fray does not control the call.</summary>
    public void OnForeignInterrupt() => _hasForeignInterrupt = true;

    /// <summary>
    /// Returns the exception to throw if the test asks for something that Fray cannot do. In
    /// case somebody swallows it, as .NET does in a <see cref="System.Timers.Timer"/>, it is
    /// noted down for the report.
    /// </summary>
    public static NotSupportedException Reject(string message)
    {
        var rejection = new NotSupportedException(message);
        if (Watcher.Value is { } watcher)
        {
            watcher._rejection ??= rejection;
        }
        return rejection;
    }

    /// <summary>Whether the test has failed only because it asks for something that Fray cannot do.</summary>
    public bool IsRejection(Exception failure) => _rejection != null && failure.GetBaseException() == _rejection;

    /// <summary>
    /// Whether the type belongs to a library, as far as the test cares. An assembly that was built from
    /// source, but not rewritten, is most likely a part of what is to be tested.
    /// </summary>
    public static bool IsLibrary(Type type) =>
        Watcher.Value is { _allowThreads: true } || FindForgotten(type.Assembly).Count == 0;

    /// <summary>Throws if somebody waits for something that does not belong to a library.</summary>
    /// <param name="type">An awaiter, an <see cref="System.Threading.Tasks.Sources.IValueTaskSource"/> or an async method.</param>
    public static void RequireLibrary(Type type)
    {
        if (!IsLibrary(type))
        {
            throw Reject($"Fray: cannot wait for {TypeNames.OfMethod(type) ?? $"a {type}"}, because the assembly " +
                $"{type.Assembly.GetName().Name} was not rewritten with fray-rewrite. If it is not part of what you want " +
                "to test, set AllowUncontrolledThreads to true.");
        }
    }

    /// <summary>
    /// Runs <paramref name="signal"/>, which wakes other threads for real. The
    /// test does not wait for threads that Fray does not control, so it may
    /// already have ended and disposed what one of them signals. Nobody needs
    /// the signal then, but the exception would end the whole process.
    /// </summary>
    public static T? Signal<T>(Func<T> signal)
    {
        try
        {
            return signal();
        }
        catch (ObjectDisposedException) when (Watcher.Value != null && FrayRuntime.CurrentThreadContext == null)
        {
            return default;
        }
    }

    private static void OnChanged(AsyncLocalValueChangedArgs<UncontrolledCode?> change)
    {
        // An exception in here would end the process.
        if (change is { ThreadContextChanged: true, CurrentValue: { _allowThreads: false } watcher } &&
            FrayRuntime.CurrentThreadContext == null)
        {
            AddCurrentThread(watcher._threads);
        }
    }

    private static void AddCurrentThread(ConcurrentDictionary<Thread, string> threads)
    {
        var thread = Thread.CurrentThread;
        if (!threads.ContainsKey(thread))
        {
            threads.TryAdd(thread,
                thread.IsThreadPoolThread ? "thread pool" : thread.Name == null ? "unnamed" : $"'{thread.Name}'");
        }
    }

    /// <summary>What may have led to the problem in the report. Empty if there was nothing.</summary>
    public string Explain(string? report) =>
        (_rejection is { } rejection && report?.Contains(rejection.Message) != true
            ? $"This exception was thrown, but somebody has caught it: {rejection.Message}\n"
            : "") + this;

    /// <summary>Empty if there was nothing.</summary>
    public override string ToString()
    {
        var description = "";
        if (!_apis.IsEmpty)
        {
            description += $"The test has used {string.Join(", ", _apis.Keys.Order())}, which Fray does not control.\n";
        }
        if (_hasForeignCancellation)
        {
            description += "A thread that Fray does not control has canceled a CancellationToken. Threads that wait for " +
                "this do not notice it.\n";
        }
        if (_hasForeignInterrupt)
        {
            description += "Code that Fray does not control has called Thread.Interrupt(). The interrupted thread does not " +
                "notice it.\n";
        }
        if (Threads is { IsEmpty: false } threads)
        {
            description += $"Code of this test ran on {threads.Count} thread(s) that Fray does not control " +
                $"({string.Join(", ", threads.Values.Distinct().Order())}).\n" + RewritingHint();
        }
        return description;
    }

    /// <summary>Why Fray may not control something, with the assemblies that were probably forgotten.</summary>
    public static string RewritingHint()
    {
        var forgotten = FindForgotten(AppDomain.CurrentDomain.GetAssemblies())
            .Select(assembly => Path.GetFileName(assembly.Location)).Distinct().Order().ToList();
        return "Fray controls plain threads, tasks and locks only in assemblies that were rewritten with " +
               "fray-rewrite, which also warns about calls that it cannot control.\n" +
               (forgotten.Count == 0 ? "" : $"Not rewritten: {string.Join(", ", forgotten)}\n");
    }

    /// <summary>Those that were built from source, but not rewritten.</summary>
    private static List<Assembly> FindForgotten(params Assembly[] assemblies)
    {
        foreach (var directory in assemblies.Where(assembly => !KnownAssemblies.TryGetValue(assembly, out _))
            .GroupBy(assembly => assembly.IsDynamic ? null : Path.GetDirectoryName(assembly.Location)))
        {
            var own = FindOwn(directory.Key);
            foreach (var assembly in directory)
            {
                KnownAssemblies.AddOrUpdate(assembly, own?.Contains(assembly.Location) == true && !CallbackHooks.IsRewritten(assembly));
            }
        }
        return assemblies.Where(assembly => KnownAssemblies.TryGetValue(assembly, out var isForgotten) && (bool)isForgotten).ToList();
    }

    private static IReadOnlySet<string>? FindOwn(string? directory)
    {
        try
        {
            return string.IsNullOrEmpty(directory) ? null : OwnAssemblies.In(directory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Such as a temporary directory that has been deleted since.
            return null;
        }
    }
}
