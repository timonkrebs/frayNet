using System.Collections.Concurrent;
using Fray.Interception;

namespace Fray.Core;

/// <summary>
/// Notices code of a test that runs on threads Fray does not control, usually
/// because an assembly was not rewritten. Whatever starts code elsewhere
/// (threads, tasks, timers, the thread pool) passes the execution context on, and
/// with it a value that was set for the test body. Only code that suppresses
/// this, such as <see cref="Thread.UnsafeStart()"/>, goes unnoticed.
/// </summary>
internal sealed class UncontrolledThreads
{
    private static readonly AsyncLocal<UncontrolledThreads?> Watcher = new(OnChanged);

    private readonly ConcurrentDictionary<Thread, string> _threads = new();

    public bool Any => !_threads.IsEmpty;

    /// <summary>Watches everything that the calling thread starts from now on.</summary>
    public void Watch() => Watcher.Value = this;

    /// <summary>Called on every thread that Fray controls, before it runs code of the test.</summary>
    public static void ExcludeCurrentThread() => Watcher.Value?._threads.TryRemove(Thread.CurrentThread, out _);

    private static void OnChanged(AsyncLocalValueChangedArgs<UncontrolledThreads?> change)
    {
        // An exception in here would end the process.
        if (change is { ThreadContextChanged: true, CurrentValue: { } watcher } &&
            FrayRuntime.CurrentThreadContext == null)
        {
            var thread = Thread.CurrentThread;
            watcher._threads.TryAdd(thread,
                thread.IsThreadPoolThread ? "thread pool" : thread.Name == null ? "unnamed" : $"'{thread.Name}'");
        }
    }

    public override string ToString() =>
        $"code of this test ran on {_threads.Count} thread(s) that Fray does not control " +
        $"({string.Join(", ", _threads.Values.Distinct().Order())}).\n" + RewritingHint();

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
