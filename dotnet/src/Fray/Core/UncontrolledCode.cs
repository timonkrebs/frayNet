using System.Collections.Concurrent;
using Fray.Interception;

namespace Fray.Core;

/// <summary>
/// Notices what a test does beyond Fray's control: which of the APIs it uses that
/// Fray does not support, and whether it runs code on threads Fray does not
/// know, usually because an assembly was not rewritten. Whatever starts code
/// elsewhere (threads, tasks, timers, the thread pool) passes the execution
/// context on, and with it a value that was set for the test body. Only code that
/// suppresses this, such as <see cref="Thread.UnsafeStart()"/>, goes unnoticed.
/// </summary>
internal sealed class UncontrolledCode
{
    private static readonly AsyncLocal<UncontrolledCode?> Watcher = new(OnChanged);

    private readonly bool _allowThreads;
    private readonly ConcurrentDictionary<Thread, string> _threads = new();
    private readonly ConcurrentDictionary<string, bool> _apis = new();
    private volatile string? _rejection;

    /// <param name="allowThreads">Whether it does not matter what other threads do.</param>
    public UncontrolledCode(bool allowThreads) => _allowThreads = allowThreads;

    /// <summary>The one that watches the calling thread, if any.</summary>
    public static UncontrolledCode? Current => Watcher.Value;

    public bool HasThreads => !_threads.IsEmpty;

    /// <summary>Watches the calling thread and everything that it starts from now on.</summary>
    public void Watch() => Watcher.Value = this;

    /// <summary>Called on every thread that Fray controls, before it runs code of the test.</summary>
    public static void ExcludeCurrentThread() => Watcher.Value?._threads.TryRemove(Thread.CurrentThread, out _);

    /// <summary>The test is about to use an API that Fray does not support.</summary>
    public static void OnUse(string api) => Watcher.Value?._apis.TryAdd(api, true);

    /// <summary>
    /// Returns the exception to throw if the test asks for something that Fray cannot do. In
    /// case somebody swallows it, as .NET does in a <see cref="System.Timers.Timer"/>, it is
    /// noted down for the report.
    /// </summary>
    public static NotSupportedException Reject(string message)
    {
        if (Watcher.Value is { } watcher)
        {
            watcher._rejection ??= message;
        }
        return new NotSupportedException(message);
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
            var thread = Thread.CurrentThread;
            watcher._threads.TryAdd(thread,
                thread.IsThreadPoolThread ? "thread pool" : thread.Name == null ? "unnamed" : $"'{thread.Name}'");
        }
    }

    /// <summary>What may have led to the problem in the report. Empty if there was nothing.</summary>
    public string Explain(string? report) =>
        (_rejection is { } rejection && report?.Contains(rejection) != true
            ? $"This exception was thrown, but somebody has caught it: {rejection}\n"
            : "") + this;

    /// <summary>Empty if there was nothing.</summary>
    public override string ToString()
    {
        var description = "";
        if (!_apis.IsEmpty)
        {
            description += $"The test has used {string.Join(", ", _apis.Keys.Order())}, which Fray does not control.\n";
        }
        if (HasThreads)
        {
            description += $"Code of this test ran on {_threads.Count} thread(s) that Fray does not control " +
                $"({string.Join(", ", _threads.Values.Distinct().Order())}).\n" + RewritingHint();
        }
        return description;
    }

    /// <summary>Why Fray may not control something, with the assemblies that were probably forgotten.</summary>
    public static string RewritingHint()
    {
        var forgotten = AppDomain.CurrentDomain.GetAssemblies()
            .Where(assembly => !assembly.IsDynamic && assembly.Location.Length > 0)
            .GroupBy(assembly => Path.GetDirectoryName(assembly.Location)!)
            .SelectMany(directory =>
            {
                try
                {
                    var own = OwnAssemblies.In(directory.Key);
                    return directory.Where(assembly => own.Contains(assembly.Location));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Such as a temporary directory that has been deleted since.
                    return Enumerable.Empty<System.Reflection.Assembly>();
                }
            })
            .Where(assembly => !assembly.IsDefined(typeof(FrayRewrittenAttribute), inherit: false))
            .Select(assembly => Path.GetFileName(assembly.Location)).Distinct().Order().ToList();
        return "Fray controls plain threads, tasks and locks only in assemblies that were rewritten with " +
               "fray-rewrite, which also warns about calls that it cannot control.\n" +
               (forgotten.Count == 0 ? "" : $"Not rewritten: {string.Join(", ", forgotten)}\n");
    }
}
