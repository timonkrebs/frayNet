#if NET9_0_OR_GREATER
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code that handles tasks one after the other, as they complete.</summary>
public static class WhenEachTargets
{
    private static async Task<List<T>> ToList<T>(IAsyncEnumerable<T> source)
    {
        var items = new List<T>();
        await foreach (var item in source)
        {
            items.Add(item);
        }
        return items;
    }

    public static void EveryWayToEnumerateTasks()
    {
        foreach (var way in new Func<Task<int>[], IAsyncEnumerable<Task>>[]
        {
            tasks => Task.WhenEach((Task)tasks[0], tasks[1], tasks[2]),
            tasks => Task.WhenEach((Task[])tasks),
            tasks => Task.WhenEach((ReadOnlySpan<Task>)tasks),
            tasks => Task.WhenEach(tasks.Select(task => (Task)task)),
            tasks => Task.WhenEach(tasks[0], tasks[1], tasks[2]),
            tasks => Task.WhenEach(tasks),
            tasks => Task.WhenEach((ReadOnlySpan<Task<int>>)tasks),
            tasks => Task.WhenEach(tasks.Select(task => task)),
            tasks => Task.WhenEach(new List<Task<int>>(tasks)),
        })
        {
            var tasks = new[] { Task.Run(() => 1), Task.FromResult(2), Task.Run(async () =>
            {
                await Task.Yield();
                return 3;
            }) };
            var order = ToList(way(tasks)).Result;
            Expect(order.All(task => task.IsCompletedSuccessfully), "One of them has not completed.");
            Expect(order.Count == 3 && order.ToHashSet().SetEquals(tasks), "They should all be there.");
        }
    }

    public static void TheyComeInTheOrderOfTheirEnd()
    {
        var sources = Enumerable.Range(0, 4).Select(_ => new TaskCompletionSource<int>()).ToArray();
        var tasks = sources.Select(source => source.Task).ToArray();
        sources[2].SetException(new FormatException());
        sources[1].SetCanceled();
        // One of them is there twice.
        var order = ToList(Task.WhenEach(tasks[0], tasks[1], tasks[2], tasks[3], tasks[0]));
        Expect(!order.IsCompleted, "It should wait.");
        sources[3].SetResult(3);
        sources[0].SetResult(0);
        Expect(order.Result.SequenceEqual(new[] { tasks[1], tasks[2], tasks[3], tasks[0], tasks[0] }), "Wrong order.");
    }

    public static void EveryTaskIsThereOnlyOnce()
    {
        var waiting = new TaskCompletionSource();
        var tasks = Task.WhenEach(Task.CompletedTask, waiting.Task, Task.CompletedTask);
        var first = tasks.GetAsyncEnumerator();
        Expect(first.MoveNextAsync().Result && first.Current.IsCompleted, "There should be one.");
        Expect(ToList(tasks).Result.Count == 0, "The second one gets nothing.");
        Expect(first.MoveNextAsync().Result, "There should be another one.");
        var last = first.MoveNextAsync();
        Expect(!last.IsCompleted, "The last one has not completed yet.");
        Throws<NotSupportedException>(() => first.DisposeAsync());
        waiting.SetResult();
        Expect(last.AsTask().Result && first.Current == waiting.Task, "It should be the last one.");
        Expect(!first.MoveNextAsync().Result && !first.MoveNextAsync().Result, "There are only three.");
        Expect(first.Current == null, "Nothing is left of the last one.");
        first.DisposeAsync().GetAwaiter().GetResult();

        var stopped = Task.WhenEach(Task.CompletedTask, Task.CompletedTask).GetAsyncEnumerator();
        Expect(stopped.MoveNextAsync().Result && stopped.Current.IsCompleted, "There should be a first one.");
        stopped.DisposeAsync().GetAwaiter().GetResult();
        Expect(stopped.Current == null && !stopped.MoveNextAsync().Result, "It has stopped.");

        var others = Task.WhenEach(Task.CompletedTask);
        var closed = others.GetAsyncEnumerator();
        closed.DisposeAsync().GetAwaiter().GetResult();
        Expect(!closed.MoveNextAsync().Result, "It is closed.");
        Expect(ToList(others).Result.Count == 1, "It has not taken the task.");
        Expect(ToList(Task.WhenEach()).Result.Count == 0, "There is nothing.");
        Expect(ToList(Task.WhenEach(new List<Task<int>>())).Result.Count == 0, "There is nothing with a result.");
    }

    public static void RejectsWhatDotNetRejects()
    {
        var pending = new TaskCompletionSource<int>().Task;
        Throws<ArgumentNullException>(() => Task.WhenEach((Task[])null!));
        Throws<ArgumentNullException>(() => Task.WhenEach((IEnumerable<Task<int>>)null!));
        foreach (var way in new Action[]
        {
            () => Task.WhenEach(pending, null!), () => Task.WhenEach(new List<Task> { null!, pending }),
            () => Task.WhenEach((Task)pending, null!), () => Task.WhenEach(new List<Task<int>> { null! }),
        })
        {
            Expect(Throws<ArgumentException>(way).ParamName == "tasks", "The message is wrong.");
        }
    }

    public static void EnumeratingCanBeCanceled()
    {
        foreach (var isLate in new[] { false, true })
        {
            var never = new TaskCompletionSource().Task;
            using var source = new CancellationTokenSource();
            var tasks = Task.WhenEach(Task.CompletedTask, never);
            async Task<int> Count()
            {
                var count = 0;
                await foreach (var _ in tasks.WithCancellation(source.Token).ConfigureAwait(false))
                {
                    count++;
                }
                return count;
            }
            if (!isLate)
            {
                source.Cancel();
            }
            var all = Count();
            if (isLate)
            {
                Expect(!all.IsCompleted, "It should wait.");
                source.Cancel();
            }
            var error = isLate
                ? Throws<TaskCanceledException>(() => all.GetAwaiter().GetResult())
                : Throws<OperationCanceledException>(() => all.GetAwaiter().GetResult());
            Expect(error.CancellationToken == source.Token, "The token is wrong.");
            Expect(ToList(tasks).Result.Count == 0, "Nobody can start anew.");
        }

        var canceled = Task.WhenEach(Task.CompletedTask).GetAsyncEnumerator(new CancellationToken(true));
        Throws<OperationCanceledException>(() => canceled.MoveNextAsync().GetAwaiter().GetResult());
        Expect(!canceled.MoveNextAsync().Result, "It has ended with the exception.");
    }

    private static async Task LoopForever(Action<Exception> onError)
    {
        try
        {
            while (true)
            {
                await foreach (var _ in Task.WhenEach(Task.CompletedTask, Task.CompletedTask))
                {
                }
            }
        }
        catch (NotSupportedException e)
        {
            onError(e);
        }
    }

    /// <summary>The test ends while a loop in the background goes on and on.</summary>
    public static void LoopsInTheBackground(Action<Exception> onError)
    {
        async void Loop()
        {
            await Task.Yield();
            await LoopForever(onError);
        }
        Loop();
        Thread.Yield();
    }

    public static void LoopsItself(Action<Exception> onError) => LoopForever(onError).Wait();

#if NET10_0_OR_GREATER
    public static void OthersCanEnumerateThem()
    {
        Task<int> After(int value) => Task.Run(async () =>
        {
            await Task.Yield();
            return value;
        });
        var sum = Task.WhenEach(After(1), After(2), After(3)).Select(async (Task<int> task, CancellationToken _) => await task)
            .SumAsync();
        Expect(sum.AsTask().Result == 6, "The sum is wrong.");
        Expect(Task.WhenEach(After(4), After(5)).ToBlockingEnumerable().Sum(task => task.Result) == 9, "Wrong items.");
    }
#endif

    // -----------------------------------------------------------------
    // Bugs
    // -----------------------------------------------------------------

    /// <summary>A bug: they come in the order of their end.</summary>
    public static void AssumesTheOrderOfTheArguments()
    {
        var tasks = new[] { Task.Run(() => 1), Task.Run(() => 2) };
        var order = ToList(Task.WhenEach(tasks)).Result;
        Expect(order[0] == tasks[0], "The second one was faster.");
    }

    /// <summary>A bug: once a task has completed, others go on before .NET notes down the order.</summary>
    public static void AssumesThatTheCauseComesFirst()
    {
        var cause = new TaskCompletionSource();
        async Task Follow() => await cause.Task;
        var effect = Follow();
        var order = ToList(Task.WhenEach(cause.Task, effect));
        cause.SetResult();
        Expect(order.Result[0] == cause.Task, "The effect came first.");
    }

    /// <summary>A bug: .NET looks at one task after the other, and both can complete in the meantime.</summary>
    public static void AssumesThatNoTaskIsLate()
    {
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();
        var (firstTask, secondTask) = (first.Task, second.Task);
        var isWaiting = false;
        var completing = Task.Run(() =>
        {
            while (!Volatile.Read(ref isWaiting))
            {
                Thread.Yield();
            }
            second.SetResult();
            first.SetResult();
        });
        Volatile.Write(ref isWaiting, true);
        var order = ToList(Task.WhenEach(firstTask, secondTask)).Result;
        completing.Wait();
        Expect(order[0] == secondTask, "It has looked too late.");
    }

    /// <summary>A bug: two threads use the same enumerable, but only one of them gets the tasks.</summary>
    public static void EnumeratesTwice()
    {
        var tasks = Task.WhenEach(Task.Run(() => 1), Task.Run(() => 2));
        var other = Task.Run(() => ToList(tasks));
        var count = ToList(tasks).Result.Count;
        Expect(count == 2 && other.Result.Count == 0, $"The other one was faster: {count}.");
    }

    /// <summary>A deadlock: one of the tasks never completes.</summary>
    public static void WaitsForATaskThatNeverCompletes()
    {
        var never = new TaskCompletionSource();
        ToList(Task.WhenEach(Task.Run(() => { }), never.Task)).Wait();
    }
}
#endif
