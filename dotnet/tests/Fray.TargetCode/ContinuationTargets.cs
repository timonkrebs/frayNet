using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code that continues tasks with more than the default options.</summary>
public static class ContinuationTargets
{
    private const TaskContinuationOptions None = TaskContinuationOptions.None;
    private const TaskContinuationOptions Synchronously = TaskContinuationOptions.ExecuteSynchronously;

    private static readonly CancellationToken Canceled = new(canceled: true);

    // -----------------------------------------------------------------
    // All overloads
    // -----------------------------------------------------------------

    /// <summary>What the continuations below run.</summary>
    private sealed class Code
    {
        private readonly Task _antecedent;
        private int _runs;

        public Code(Task antecedent) => _antecedent = antecedent;

        public void Run(Task task)
        {
            Expect(task == _antecedent && task.IsCompleted, "It continues something else.");
            Expect(TaskScheduler.Current == TaskScheduler.Default, "It runs on another scheduler.");
            Interlocked.Increment(ref _runs);
        }

        public void RunWith(Task task, object? state)
        {
            Expect(state is "state", "It is called with something else.");
            Run(task);
        }

        public int One(Task task)
        {
            Run(task);
            return 1;
        }

        public int OneFor(Task task, object? state)
        {
            RunWith(task, state);
            return 1;
        }

        public void ExpectAllToRun(Action complete, Task[] tasks, Task[] tasksWithState)
        {
            var all = tasks.Concat(tasksWithState).ToArray();
            Expect(!all.Any(task => task.IsCompleted) && _runs == 0, "It did not wait for the antecedent.");
            complete();
            Expect(Task.WaitAll(all, 60_000), "It did not end.");
            Expect(_runs == all.Length, $"{_runs} instead of {all.Length} have run.");
            Expect(all.OfType<Task<int>>().All(task => task.Result == 1), "Another result.");
            Expect(all.All(task => task.CreationOptions == TaskCreationOptions.None), "Other options.");
            Expect(tasks.All(task => task.AsyncState == null), "There is a state.");
            Expect(tasksWithState.All(task => task.AsyncState is "state"), "There is no state.");
        }
    }

    public static void EveryWayToContinueATask()
    {
        using var source = new CancellationTokenSource();
        var token = source.Token;
        var scheduler = TaskScheduler.Default;
        var completion = new TaskCompletionSource();
        var task = completion.Task;
        var code = new Code(task);
        code.ExpectAllToRun(completion.SetResult, new[]
        {
            task.ContinueWith(code.Run), task.ContinueWith(code.Run, token), task.ContinueWith(code.Run, scheduler),
            task.ContinueWith(code.Run, None), task.ContinueWith(code.Run, token, None, scheduler),
            task.ContinueWith(code.One), task.ContinueWith(code.One, token), task.ContinueWith(code.One, scheduler),
            task.ContinueWith(code.One, None), task.ContinueWith(code.One, token, None, scheduler),
        }, new[]
        {
            task.ContinueWith(code.RunWith, "state"), task.ContinueWith(code.RunWith, "state", token),
            task.ContinueWith(code.RunWith, "state", scheduler), task.ContinueWith(code.RunWith, "state", None),
            task.ContinueWith(code.RunWith, "state", token, None, scheduler),
            task.ContinueWith(code.OneFor, "state"), task.ContinueWith(code.OneFor, "state", token),
            task.ContinueWith(code.OneFor, "state", scheduler), task.ContinueWith(code.OneFor, "state", None),
            task.ContinueWith(code.OneFor, "state", token, None, scheduler),
        });
    }

    public static void EveryWayToContinueATaskWithAResult()
    {
        using var source = new CancellationTokenSource();
        var token = source.Token;
        var scheduler = TaskScheduler.Default;
        var completion = new TaskCompletionSource<string>();
        var task = completion.Task;
        var code = new Code(task);
        code.ExpectAllToRun(() => completion.SetResult(""), new[]
        {
            task.ContinueWith(code.Run), task.ContinueWith(code.Run, token), task.ContinueWith(code.Run, scheduler),
            task.ContinueWith(code.Run, None), task.ContinueWith(code.Run, token, None, scheduler),
            task.ContinueWith(code.One), task.ContinueWith(code.One, token), task.ContinueWith(code.One, scheduler),
            task.ContinueWith(code.One, None), task.ContinueWith(code.One, token, None, scheduler),
        }, new[]
        {
            task.ContinueWith(code.RunWith, "state"), task.ContinueWith(code.RunWith, "state", token),
            task.ContinueWith(code.RunWith, "state", scheduler), task.ContinueWith(code.RunWith, "state", None),
            task.ContinueWith(code.RunWith, "state", token, None, scheduler),
            task.ContinueWith(code.OneFor, "state"), task.ContinueWith(code.OneFor, "state", token),
            task.ContinueWith(code.OneFor, "state", scheduler), task.ContinueWith(code.OneFor, "state", None),
            task.ContinueWith(code.OneFor, "state", token, None, scheduler),
        });
    }

    // -----------------------------------------------------------------
    // Whether and where they run
    // -----------------------------------------------------------------

    /// <summary>Handles only one of the outcomes, like most code that uses these options.</summary>
    public static void RunsOnlyForSomeOutcomes()
    {
        ExpectToRunFor(Task.Run(() => { }), "succeeded", "not faulted", "not canceled");
        ExpectToRunFor(Task.Run(() => { }, Canceled), "canceled", "not succeeded", "not faulted");
        ExpectToRunFor(Task.Run((Action)(() => throw new FormatException())),
            "faulted", "not succeeded", "not canceled");
    }

    private static void ExpectToRunFor(Task task, params string[] expected)
    {
        var continuations = new Dictionary<string, Task>
        {
            ["succeeded"] = task.ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnRanToCompletion),
            ["faulted"] = task.ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnFaulted),
            ["canceled"] = task.ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnCanceled),
            ["not succeeded"] = task.ContinueWith(_ => { }, TaskContinuationOptions.NotOnRanToCompletion),
            ["not faulted"] = task.ContinueWith(_ => { }, TaskContinuationOptions.NotOnFaulted),
            ["not canceled"] = task.ContinueWith(_ => { }, TaskContinuationOptions.NotOnCanceled),
        };
        foreach (var (name, continuation) in continuations)
        {
            if (expected.Contains(name))
            {
                continuation.Wait();
            }
            else
            {
                Expect(Throws<AggregateException>(continuation.Wait).InnerException is TaskCanceledException e &&
                    e.CancellationToken == default, $"It ran, although the task {name}.");
                Expect(continuation.IsCanceled, "Not canceled.");
            }
        }
    }

    public static void ACancellationReplacesTheContinuation()
    {
        using var source = new CancellationTokenSource();
        var completion = new TaskCompletionSource();
        void Never(Task _) => Expect(false, "It has run.");

        // Not waiting for anything.
        Expect(completion.Task.ContinueWith(Never, Canceled).IsCanceled, "Not canceled.");
        var scheduler = TaskScheduler.Default;
        var eager = completion.Task.ContinueWith(Never, source.Token);
        var lazy = completion.Task.ContinueWith(Never, source.Token, TaskContinuationOptions.LazyCancellation,
            scheduler);
        source.Cancel();
        Expect(Throws<AggregateException>(eager.Wait).InnerException is TaskCanceledException e &&
            e.CancellationToken == source.Token, "Not canceled by the token.");
        Expect(!lazy.IsCompleted, "It did not wait for the antecedent.");
        completion.SetResult();
        Throws<AggregateException>(lazy.Wait);
        Expect(lazy.IsCanceled, "Not canceled.");
    }

    public static void AContinuationRunsWhereItIsToldTo()
    {
        var completion = new TaskCompletionSource();
        var here = Environment.CurrentManagedThreadId;
        var threads = new int[3];
        var synchronous = completion.Task.ContinueWith(_ => threads[0] = Environment.CurrentManagedThreadId,
            Synchronously);
        var other = completion.Task.ContinueWith(_ => threads[1] = Environment.CurrentManagedThreadId);
        completion.SetResult();
        Expect(synchronous.IsCompleted && threads[0] == here, "SetResult did not run it.");
        completion.Task.ContinueWith(_ => threads[2] = Environment.CurrentManagedThreadId, Synchronously);
        Expect(threads[2] == here, "ContinueWith did not run it.");
        other.Wait();
        Expect(threads[1] != here, "SetResult ran it.");

        // This is up to the one that creates the task.
        completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        synchronous = completion.Task.ContinueWith(_ => threads[0] = Environment.CurrentManagedThreadId,
            Synchronously);
        completion.SetResult();
        synchronous.Wait();
        Expect(threads[0] != here, "SetResult ran it.");
    }

    /// <summary>A thread that waits for a task goes on before the continuations of the task have ended.</summary>
    public static void AWaitingThreadDoesNotWaitForContinuations()
    {
        using var goOn = new ManualResetEventSlim();
        var completion = new TaskCompletionSource();
        var continuation = completion.Task.ContinueWith(_ => goOn.Wait(), Synchronously);
        var waiting = new Thread(() =>
        {
            completion.Task.Wait();
            goOn.Set();
        });
        waiting.Start();
        completion.SetResult();
        continuation.Wait();
        waiting.Join();
    }

    public static void AParentWaitsForAContinuation()
    {
        var ended = false;
        var child = new TaskCompletionSource();
        var parent = Task.Factory.StartNew(() =>
        {
            child.Task.ContinueWith(_ => ended = true, TaskContinuationOptions.AttachedToParent);
        });
        Expect(!parent.Wait(10), "It did not wait.");
        child.SetResult();
        parent.Wait();
        Expect(ended, "It did not wait.");
    }

    public static void ContinueWithRejectsWhatDotNetRejects()
    {
        var task = Task.CompletedTask;
        Action<Task>? action = null;
        Func<Task, int>? function = null;
        Throws<ArgumentNullException>(() => task.ContinueWith(action!, Canceled));
        Throws<ArgumentNullException>(() => task.ContinueWith(function!, None));
        Throws<ArgumentNullException>(() => task.ContinueWith((Action<Task, object?>)null!, "state"));
        Throws<ArgumentNullException>(() => task.ContinueWith(_ => { }, (TaskScheduler)null!));
        Throws<ArgumentOutOfRangeException>(() => task.ContinueWith(_ => { },
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.OnlyOnCanceled |
            TaskContinuationOptions.NotOnFaulted));
        Throws<ArgumentNullException>(() => ((Task<Task>)null!).Unwrap());
        Throws<ArgumentNullException>(() => ((Task<Task<int>>)null!).Unwrap());
    }

    // -----------------------------------------------------------------
    // Unwrap
    // -----------------------------------------------------------------

    public static void UnwrapEndsLikeTheInnerTask()
    {
        async Task<int> Inner(Action code)
        {
            await Task.Yield();
            code();
            return 1;
        }

        Expect(Task.Run(() => { }).ContinueWith(_ => Inner(() => { })).Unwrap().Result == 1, "Another result.");
        Task first = Task.Run(() => { }).ContinueWith(_ => (Task)Inner(() => { })).Unwrap();
        first.Wait();
        Expect(Throws<AggregateException>(Task.Run(() => { })
            .ContinueWith(_ => Inner(() => throw new FormatException())).Unwrap().Wait)
            .InnerException is FormatException, "The exception is lost.");
        Expect(Throws<AggregateException>(Task.Run(() => { })
            .ContinueWith(_ => Inner(() => Canceled.ThrowIfCancellationRequested())).Unwrap().Wait)
            .InnerException is TaskCanceledException, "Not canceled.");
        Expect(Throws<AggregateException>(Task.Run(() => { })
            .ContinueWith(Task (_) => throw new FormatException()).Unwrap().Wait)
            .InnerException is FormatException, "The exception is lost.");
        Expect(Throws<AggregateException>(Task.Run(() => { }).ContinueWith(_ => (Task)null!).Unwrap().Wait)
            .InnerException is TaskCanceledException, "Not canceled.");

        var inner = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var outer = new TaskCompletionSource<Task<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var both = outer.Task.Unwrap();
        outer.SetResult(inner.Task);
        Expect(!both.Wait(10), "It did not wait for the inner task.");
        inner.SetResult(1);
        Expect(both.Result == 1, "Another result.");
        var completed = Task.FromResult(1);
        Expect(Task.FromResult(completed).Unwrap() == completed, "It is another task.");
    }

    // -----------------------------------------------------------------
    // Typical code
    // -----------------------------------------------------------------

    /// <summary>Each link of the chain runs after the one before.</summary>
    public static void AChainKeepsItsOrder()
    {
        var text = "";
        var task = Task.Factory.StartNew(() => { text += "a"; })
            .ContinueWith(_ => { text += "b"; }, Synchronously)
            .ContinueWith(_ => { text += "c"; }, default, TaskContinuationOptions.LongRunning, TaskScheduler.Default)
            .ContinueWith((_, state) => { text += state; }, "d")
            .ContinueWith(_ => text);
        Expect(task.Result == "abcd", $"{task.Result} instead of abcd.");
    }

    /// <summary>A bug: the continuations count at the same time.</summary>
    public static void TwoContinuationsCount()
    {
        var count = 0;
        var task = Task.Run(() => { });
        Task.WaitAll(task.ContinueWith(_ => { count++; }, None),
            task.ContinueWith((_, _) => { count++; }, null, CancellationToken.None, None, TaskScheduler.Default));
        Expect(count == 2, $"Lost update: {count} instead of 2.");
    }

    /// <summary>A bug: if the task has completed already, its continuation runs on the thread that adds it.</summary>
    public static void AssumesThatItRunsElsewhere()
    {
        var here = Environment.CurrentManagedThreadId;
        var isElsewhere = false;
        var task = Task.Run(() => { });
        task.ContinueWith(_ => isElsewhere = Environment.CurrentManagedThreadId != here, Synchronously).Wait();
        Expect(isElsewhere, "It ran here.");
    }

    /// <summary>A bug: a lock is held while the continuation runs, which needs another one.</summary>
    public static void CompletesATaskWithinALock()
    {
        var first = new object();
        var second = new object();
        var completion = new TaskCompletionSource();
        completion.Task.ContinueWith(_ =>
        {
            lock (second)
            {
            }
        }, Synchronously);
        var other = new Thread(() =>
        {
            lock (second)
            {
                lock (first)
                {
                }
            }
        });
        other.Start();
        lock (first)
        {
            completion.SetResult();
        }
        other.Join();
    }
}
