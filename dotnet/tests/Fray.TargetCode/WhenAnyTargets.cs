using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code that waits for the first of several tasks, or for all of their results.</summary>
public static class WhenAnyTargets
{
    private static readonly Func<int> Fail = () => throw new FormatException("boom");

    private static Task<int> Never() => new TaskCompletionSource<int>().Task;

    private static Task<int> Canceled() => Task.FromCanceled<int>(new CancellationToken(true));

    // -----------------------------------------------------------------
    // The first one
    // -----------------------------------------------------------------

    public static void EveryWayToFindTheFirst()
    {
        var never = Never();
        foreach (var way in new Func<Task<int>, Task<Task>>[]
        {
            task => Task.WhenAny((Task)never, task),
            task => Task.WhenAny((Task)task, never),
            task => Task.WhenAny((Task)never, never, task),
            task => Task.WhenAny(new Task[] { never, task }),
            task => Task.WhenAny(new Task[] { task }),
            task => Task.WhenAny(new List<Task> { never, task, never }),
            task => Task.WhenAny(new[] { never, task }.Select(t => (Task)t)),
        })
        {
            var expected = Task.Run(() => 42);
            var first = way(expected);
            Expect(first.Result == expected && first.IsCompletedSuccessfully, "Another task was first.");
            Expect(way(expected).Result == expected, "It has already completed.");
        }
        foreach (var way in new Func<Task<int>, Task<Task<int>>>[]
        {
            task => Task.WhenAny(never, task),
            task => Task.WhenAny(task, never),
            task => Task.WhenAny(never, never, task),
            task => Task.WhenAny(new[] { never, task }),
            task => Task.WhenAny(new[] { task }),
            task => Task.WhenAny(new List<Task<int>> { never, task, never }),
            task => Task.WhenAny(new[] { never, task }.Select(t => t)),
        })
        {
            var expected = Task.Run(() => 42);
            Expect(way(expected).Result == expected, "Another task with a result was first.");
            Expect(way(Task.Run(() => 7)).Result.Result == 7, "Wrong result.");
        }
        foreach (var way in new Func<Task[], int>[]
        {
            Task.WaitAny,
            tasks => Task.WaitAny(tasks, CancellationToken.None),
            tasks => Task.WaitAny(tasks, Timeout.Infinite),
            tasks => Task.WaitAny(tasks, 60_000),
            tasks => Task.WaitAny(tasks, TimeSpan.FromMinutes(1)),
            tasks => Task.WaitAny(tasks, 60_000, new CancellationTokenSource().Token),
        })
        {
            var task = Task.Run(() => 42);
            Expect(way(new Task[] { never, task, never }) == 1, "Wrong index.");
            // Only now: if it completes while .NET looks through the list, it may be the second one.
            Expect(way(new Task[] { never, never, task, task }) == 2, "Wrong index of a completed one.");
        }
    }

    public static void TheFirstInTheListHasPriority()
    {
        var never = Never();
        var done = new Task[] { Task.FromResult(1), Task.FromException(new FormatException()), Canceled() };
        foreach (var expected in done)
        {
            var tasks = done.Prepend(expected).Prepend(never).ToArray();
            Expect(Task.WhenAny(tasks).Result == expected, "WhenAny returns another one.");
            Expect(Task.WhenAny(expected, done[0]).Result == expected, "WhenAny of two returns another one.");
            Expect(Task.WaitAny(tasks) == 1 && Task.WaitAny(tasks, 0) == 1, "WaitAny returns another one.");
        }
    }

    public static void TheFirstCanFail()
    {
        foreach (var end in new Func<Task<int>>[]
        {
            () => Task.Run(Fail), Canceled,
            async () =>
            {
                await Task.Yield();
                throw new OperationCanceledException();
            },
        })
        {
            var task = end();
            var first = Task.WhenAny(Never(), task);
            first.Wait();
            Expect(first.IsCompletedSuccessfully && first.Result == task, $"It is {first.Status}.");
            Expect(Task.WaitAny(Never(), end()) == 1, "WaitAny returns another one.");
        }

        async Task<int> AwaitTheFirst() => await await Task.WhenAny(Never(), Task.Run(Fail));
        Throws<FormatException>(() => AwaitTheFirst().GetAwaiter().GetResult());
    }

    /// <summary>The usual way to handle results as soon as they are available.</summary>
    public static void HandlesOneAfterTheOther()
    {
        async Task<int> SumAsync()
        {
            var tasks = Enumerable.Range(1, 3).Select(i => Task.Run(() => i)).ToList();
            var sum = 0;
            while (tasks.Count > 0)
            {
                var first = await Task.WhenAny(tasks);
                Expect(first.IsCompleted && tasks.Remove(first), "This is none of them.");
                sum += await first;
            }
            return sum;
        }

        Expect(SumAsync().Result == 6, "A result is missing.");
    }

    /// <summary>The usual way to give up on something.</summary>
    public static void GivesUpInTime()
    {
        static async Task<bool> EndsIn(Task task, int timeout)
        {
            using var source = new CancellationTokenSource();
            var delay = Task.Delay(timeout, source.Token);
            var isInTime = await Task.WhenAny(task, delay) == task;
            source.Cancel();
            return isInTime;
        }

        Expect(EndsIn(Task.Run(() => { }), 60_000).Result, "The task has timed out.");
        Expect(EndsIn(Task.Delay(1), 60_000).Result, "The short delay has timed out.");
        Expect(!EndsIn(Task.Delay(60_000), 1).Result && !EndsIn(Never(), 1).Result, "The end came too early.");
        Expect(Task.WaitAny(new Task[] { Never(), Never() }, 1) == -1 &&
            Task.WaitAny(new Task[] { Never() }, TimeSpan.FromMilliseconds(1)) == -1 &&
            Task.WaitAny(new Task[] { Never() }, 0) == -1 && Task.WaitAny() == -1, "One of them has completed.");
    }

    public static void EnumeratesTheTasksOnce()
    {
        var started = 0;
        IEnumerable<Task<int>> Start()
        {
            for (var i = 0; i < 3; i++)
            {
                started++;
                yield return Task.Run(() => 7);
            }
        }

        Expect(Task.WhenAny((IEnumerable<Task>)Start()).Result is Task<int> { Result: 7 } && started == 3,
            $"WhenAny has started {started} tasks.");
        Expect(Task.WhenAny(Start()).Result.Result == 7 && started == 6, $"WhenAny<T> has started {started - 3} tasks.");
        Expect(Task.WhenAll(Start()).Result.Length == 3 && started == 9, $"WhenAll<T> has started {started - 6} tasks.");
        Task.WhenAll((IEnumerable<Task>)Start()).Wait();
        Expect(started == 12, $"WhenAll has started {started - 9} tasks.");
    }

    public static void TheArrayCanChange()
    {
        var source = new TaskCompletionSource<int>();
        var tasks = new[] { Never(), source.Task };
        var any = Task.WhenAny(tasks);
        var all = Task.WhenAll(tasks[1], tasks[1]);
        tasks[1] = Never();
        source.SetResult(1);
        Expect(any.Result == source.Task && all.Result.Length == 2, "The tasks were replaced.");
    }

    public static void TheArrayCanChangeMeanwhile()
    {
        var source = new TaskCompletionSource<int>();
        var tasks = new Task[] { Never(), Never(), source.Task };
        var thread = new Thread(() => tasks[2] = null!);
        thread.Start();
        try
        {
            var first = Task.WhenAny(tasks);
            source.SetResult(1);
            Expect(first.Result == source.Task, "Another task was first.");
        }
        catch (ArgumentException e)
        {
            Expect(e.ParamName == "tasks", "The task was not yet missing at the start.");
        }
        thread.Join();
    }

    /// <summary>On which thread the code runs that depends on the first task.</summary>
    public static void TheEndOfATaskIsNoticedAtOnce()
    {
        foreach (var options in new[] { TaskCreationOptions.None, TaskCreationOptions.RunContinuationsAsynchronously })
        {
            foreach (var combine in new Func<Task<int>, Task>[]
            {
                task => Task.WhenAny(Never(), task), task => Task.WhenAny((Task)task, Never(), Never()),
                task => Task.WhenAll(Task.FromResult(1), task),
            })
            {
                var source = new TaskCompletionSource<int>(options);
                var thread = combine(source.Task).ContinueWith(_ => Environment.CurrentManagedThreadId,
                    TaskContinuationOptions.ExecuteSynchronously);
                source.SetResult(1);
                var isHere = thread.Result == Environment.CurrentManagedThreadId;
                Expect(isHere == (options == TaskCreationOptions.None), $"With {options}, isHere is {isHere}.");
            }
        }
    }

    // -----------------------------------------------------------------
    // All results
    // -----------------------------------------------------------------

    public static void ResultsKeepTheirOrder()
    {
        static Task<int>[] Start() => new[] { 1, 2, 3 }.Select(i => Task.Run(() => i)).ToArray();

        var tasks = Start();
        foreach (var all in new[]
        {
            Task.WhenAll(tasks[0], tasks[1], tasks[2]), Task.WhenAll(tasks), Task.WhenAll(Start()),
            Task.WhenAll(Start().AsEnumerable()), Task.WhenAll(Start().ToList()), Task.WhenAll(tasks),
        })
        {
            Expect(all.Result is [1, 2, 3], $"The results are {string.Join(", ", all.Result)}.");
        }
        Expect(Task.WhenAll(Array.Empty<Task<int>>()).Result.Length == 0, "There are no results.");

        async Task<int> SumAsync() => (await Task.WhenAll(Start())).Sum();
        Expect(SumAsync().Result == 6, "Wrong sum.");
    }

    public static void OneWithoutAResultIsEnough()
    {
        var all = Task.WhenAll(Task.Run(Fail), Task.Run(() => 1), Canceled(), Task.Run(Fail));
        var exceptions = Throws<AggregateException>(() => _ = all.Result).InnerExceptions;
        Expect(all.IsFaulted && exceptions is [FormatException, FormatException], "An exception is missing.");

        all = Task.WhenAll(Task.Run(() => 1), Canceled());
        exceptions = Throws<AggregateException>(() => _ = all.Result).InnerExceptions;
        Expect(all.IsCanceled && exceptions is [TaskCanceledException], $"It is {all.Status}.");
    }

    public static void RejectsWhatDotNetRejects()
    {
        var task = Never();
        foreach (var (call, parameter) in new (Action, string)[]
        {
            (() => _ = Task.WhenAny((Task[])null!), "tasks"),
            (() => _ = Task.WhenAny((IEnumerable<Task>)null!), "tasks"),
            (() => _ = Task.WhenAny((Task<int>[])null!), "tasks"),
            (() => _ = Task.WhenAny((IEnumerable<Task<int>>)null!), "tasks"),
            (() => _ = Task.WhenAll((Task<int>[])null!), "tasks"),
            (() => _ = Task.WhenAll((IEnumerable<Task<int>>)null!), "tasks"),
            (() => Task.WaitAny((Task[])null!), "tasks"),
            (() => _ = Task.WhenAny(null!, task), "task1"),
            (() => _ = Task.WhenAny(task, (Task)null!), "task2"),
            (() => _ = Task.WhenAny(new Task[] { task, null! }), "task2"),
            (() => _ = Task.WhenAny(new List<Task<int>> { null!, task }), "task1"),
        })
        {
            Expect(Throws<ArgumentNullException>(call).ParamName == parameter, $"Not because of {parameter}.");
        }
        foreach (var call in new Action[]
        {
            () => _ = Task.WhenAny(), () => _ = Task.WhenAny(new List<Task<int>>()),
            () => _ = Task.WhenAny(task, null!, task), () => _ = Task.WhenAny(new Task[] { null! }),
            () => _ = Task.WhenAny(new Task[] { task, null! }.Select(t => t)),
            () => _ = Task.WhenAll(task, null!), () => _ = Task.WhenAll(new[] { null!, task }.Select(t => t)),
            () => Task.WaitAny(task, null!), () => Task.WaitAny(new Task[] { Task.CompletedTask, null! }, 0),
        })
        {
            Expect(Throws<ArgumentException>(call).ParamName == "tasks", "Another argument.");
        }
        Throws<ArgumentOutOfRangeException>(() => Task.WaitAny(new Task[] { task }, -2));
        Throws<ArgumentOutOfRangeException>(() => Task.WaitAny(new Task[] { null! }, TimeSpan.FromDays(50)));
    }

    // -----------------------------------------------------------------
    // Bugs
    // -----------------------------------------------------------------

    public static void AssumesThatAllHaveCompleted()
    {
        var a = Task.Run(() => { });
        var b = Task.Run(() => { });
        Task.WhenAny(a, b).Wait();
        Expect(a.IsCompleted && b.IsCompleted, "One of them is still running.");
    }

    public static void TheOthersKeepRunning()
    {
        var counter = 0;
        async Task IncrementAsync()
        {
            await Task.Yield();
            var tmp = counter;
            counter = tmp + 1;
        }

        async Task RunAsync()
        {
            var tasks = new[] { IncrementAsync(), IncrementAsync() };
            await Task.WhenAny(tasks);
            await IncrementAsync();
            await Task.WhenAll(tasks);
        }

        RunAsync().Wait();
        Expect(counter == 3, $"Lost update: counter is {counter}.");
    }

    public static void AssumesThatTheFirstOneIsFaster() =>
        Expect(Task.WaitAny(Task.Run(() => { }), Task.Run(() => { })) == 0, "The second one was faster.");

    /// <summary>If the first one has completed after WhenAny has looked at it, the second one can win.</summary>
    public static void AssumesThatTheOrderDecides()
    {
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();
        new Thread(() =>
        {
            first.SetResult();
            second.SetResult();
        }).Start();
        Expect(Task.WhenAny(first.Task, second.Task).Result == first.Task, "The second one has won.");
    }

    public static void TheTimeoutIsTooShort()
    {
        var work = Task.Delay(100);
        Expect(Task.WhenAny(work, Task.Delay(110)).Result == work, "The work has timed out.");
    }

    public static void NoneOfThemEverCompletes() => Task.WhenAny(Never(), Never()).Wait();

    public static void WaitsForNoneOfThem() => Task.WaitAny(Never(), Never());

    public static void OneResultIsMissing() => Task.WhenAll(Task.Run(() => 1), Never()).Wait();

    public static void FindsTheFirstOf(Task task) => Task.WhenAny(task, Task.Run(() => { })).Wait();

    public static void WaitsForAnyOf(Task task) => Task.WaitAny(task, Task.Run(() => { }));

    public static void GetsAllResultsOf(Task<int> task) => Task.WhenAll(task, Task.Run(() => 1)).Wait();
}
