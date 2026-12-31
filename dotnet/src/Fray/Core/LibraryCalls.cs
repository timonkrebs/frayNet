using System.Diagnostics;
using Fray.Interception;

namespace Fray.Core;

/// <summary>
/// The calls that a thread was in at some moment, if code that Fray does not know is among them and has called the test.
/// This code may hold a lock, which it does not release before the test returns to it.
/// </summary>
internal sealed class LibraryCalls
{
    /// <summary>In case that the machine has a lot of other things to do.</summary>
    private const int MaxWaitMs = 1000;

    /// <summary>Where each method goes on, from the outermost one to the innermost one of the library.</summary>
    private readonly int[] _places;

    private LibraryCalls(int[] places) => _places = places;

    /// <summary>Null if there is no such code.</summary>
    public static LibraryCalls? OfCurrentThread() => Find(new StackTrace(fNeedFileInfo: false).GetFrames());

    private static LibraryCalls? Find(StackFrame[] frames)
    {
        var library = CallbackHooks.FindLibrary(frames);
        return library < 0 ? null : new LibraryCalls(PlacesIn(frames).Take(frames.Length - library).ToArray());
    }

    /// <summary>
    /// Whether the thread, which is the current one, has returned to a library since it was asked for the last time.
    /// </summary>
    public static bool HaveEnded(ThreadContext thread)
    {
        var former = thread.LibraryCalls;
        if (thread.State == FrayThreadState.Completed)
        {
            thread.LibraryCalls = null;
            return former != null;
        }
        var frames = new StackTrace(fNeedFileInfo: false).GetFrames();
        if (former?.AreIn(frames) == true)
        {
            return false;
        }
        thread.LibraryCalls = Find(frames);
        return former != null;
    }

    private bool AreIn(StackFrame[] frames) =>
        frames.Length >= _places.Length && PlacesIn(frames).Take(_places.Length).SequenceEqual(_places);

    private static IEnumerable<int> PlacesIn(StackFrame[] frames)
    {
        for (var i = frames.Length - 1; i >= 0; i--)
        {
            yield return frames[i].GetNativeOffset();
        }
    }

    /// <summary>
    /// Whether one of the threads is in such a call. All of them have to be parked, except for the current one.
    /// </summary>
    public static bool ExistIn(IReadOnlyCollection<ThreadContext> threads)
    {
        if (!threads.Any(thread => thread.IsCalledByLibrary == true))
        {
            LookAtStacks(threads.Where(thread => thread.IsCalledByLibrary == null).ToList());
        }
        return threads.Any(thread => thread.IsCalledByLibrary == true);
    }

    /// <summary>Only the thread itself can take a look at its stack.</summary>
    private static void LookAtStacks(List<ThreadContext> threads)
    {
        using var engineScope = FrayRuntime.EnterEngine();
        // Not disposed: a thread that has taken too long still uses it.
        var open = new CountdownEvent(threads.Count + 1);
        foreach (var thread in threads)
        {
            void Look()
            {
                try
                {
                    thread.IsCalledByLibrary = CallbackHooks.IsCalledByLibrary();
                }
                finally
                {
                    open.Signal();
                }
            }
            if (thread.Thread == Thread.CurrentThread)
            {
                Look();
            }
            else
            {
                thread.RunWhileParked(Look);
            }
        }
        open.Signal();
        RealWait.Uninterrupted(() => open.Wait(MaxWaitMs));
    }
}
