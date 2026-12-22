using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code that uses every overload of <c>Task.Run</c> and depends on how the tasks end.</summary>
public static class TaskRunTargets
{
    private static readonly Action Fail = () => throw new FormatException("boom");
    private static readonly Action Cancel = () => throw new OperationCanceledException();
    private static readonly Func<Task> CancelLate = async () =>
    {
        await Task.Yield();
        throw new OperationCanceledException();
    };

    private static async Task<int> AddAsync(int a, int b)
    {
        await Task.Yield();
        return a + b;
    }

    public static void AsyncDelegatesRunToTheirEnd()
    {
        var done = false;
        Task.Run(async () =>
        {
            await Task.Delay(1);
            done = true;
        }).Wait();
        Expect(done, "Did not wait for the asynchronous part.");

        Expect(Task.Run(async () => await AddAsync(1, 2) + await AddAsync(3, 4)).Result == 10, "Wrong sum.");
        Expect(Task.Run(() => AddAsync(20, 22)).Result == 42, "Wrong result of an async method.");
        Expect(Task.Run(() => Task.Run(() => Task.FromResult(42))).Result == 42, "Wrong result of a nested task.");
    }

    public static void AsyncLostUpdate()
    {
        var counter = 0;
        async Task IncrementAsync()
        {
            var tmp = counter;
            await Task.Yield();
            counter = tmp + 1;
        }

        var t1 = Task.Run(IncrementAsync);
        var t2 = Task.Run(async () => await IncrementAsync());
        Task.WaitAll(t1, t2);
        Expect(counter == 2, $"Lost update: counter is {counter}.");
    }

    public static void AsyncLockedUpdate()
    {
        var gate = new object();
        var counter = 0;
        async Task<int> IncrementAsync()
        {
            await Task.Yield();
            lock (gate)
            {
                var tmp = counter;
                counter = tmp + 1;
            }
            return counter;
        }

        var t1 = Task.Run(IncrementAsync);
        var t2 = Task.Run(async () => await IncrementAsync());
        Expect(t1.Result > 0 && t2.Result > 0, "Did not see the own update.");
        Expect(counter == 2, $"Lost update: counter is {counter}.");
    }

    /// <summary>Whether an exception is a failure or a cancellation depends on the kind of delegate.</summary>
    public static void EndsLikeItsDelegate()
    {
        ExpectFailure(Task.Run(Fail));
        ExpectFailure(Task.Run(() => int.Parse("boom")), "The input string 'boom' was not in a correct format.");
        ExpectFailure(Task.Run((Func<Task>)(() => throw new FormatException("boom"))));
        ExpectFailure(Task.Run((Func<Task<int>>)(() => throw new FormatException("boom"))));
        ExpectFailure(Task.Run(async () =>
        {
            await Task.Yield();
            Fail();
        }));

        var task = Task.Run(Cancel);
        Expect(Throws<AggregateException>(() => task.Wait()).InnerException is OperationCanceledException &&
            task.IsFaulted, "An action cannot cancel its task without a token.");
        ExpectCancellation(Task.Run((Func<Task>)(() => throw new OperationCanceledException())));
        ExpectCancellation(Task.Run((Func<Task<int>>)(() => throw new OperationCanceledException())));
        ExpectCancellation(Task.Run(CancelLate));
        ExpectCancellation(Task.Run(() => (Task)null!));
        ExpectCancellation(Task.Run(() => (Task<int>)null!));

        var failures = Task.Run(() => Task.WhenAll(Task.Run(Fail), Task.Run(Fail)));
        Expect(Throws<AggregateException>(() => failures.Wait()).InnerExceptions.Count == 2, "Lost an exception.");
    }

    public static void CanBeCanceledWithAToken()
    {
        using var source = new CancellationTokenSource();
        var token = source.Token;
        Expect(Task.Run(() => 1, token).Result == 1, "Wrong result.");
        Expect(Task.Run(() => AddAsync(1, 2), token).Result == 3, "Wrong result of an async method.");
        Task.Run(async () => await Task.Yield(), token).Wait();
        ExpectCancellation(Task.Run(() =>
        {
            source.Cancel();
            token.ThrowIfCancellationRequested();
        }, token));

        var ran = false;
        ExpectCancellation(Task.Run(() => { ran = true; }, token));
        ExpectCancellation(Task.Run(() => ran = true, token));
        ExpectCancellation(Task.Run(async () =>
        {
            ran = true;
            await Task.Yield();
        }, token));
        ExpectCancellation(Task.Run(() =>
        {
            ran = true;
            return AddAsync(1, 2);
        }, token));
        Expect(!ran, "A task has run although it was canceled before.");
    }

    public static void EitherRunsOrIsCanceled()
    {
        var (ran, canceled) = CancelAfterTheStart();
        Expect(ran != canceled, $"ran: {ran}, canceled: {canceled}");
    }

    public static void AssumesThatACanceledTaskHasRun() =>
        Expect(CancelAfterTheStart().Ran, "It has not run.");

    public static void AssumesThatACanceledTaskHasNotRun() =>
        Expect(!CancelAfterTheStart().Ran, "It has run.");

    private static (bool Ran, bool Canceled) CancelAfterTheStart()
    {
        using var source = new CancellationTokenSource();
        var ran = false;
        var task = Task.Run(() => { ran = true; }, source.Token);
        Thread.Yield();
        source.Cancel();
        try
        {
            task.Wait();
        }
        catch (AggregateException e) when (e.InnerException is TaskCanceledException)
        {
        }
        return (ran, task.IsCanceled);
    }

    public static void RejectsMissingDelegates()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        foreach (var token in new[] { CancellationToken.None, source.Token })
        {
            Expect(Throws<ArgumentNullException>(() => Task.Run((Action)null!, token)).ParamName == "action",
                "Wrong parameter.");
            Expect(Throws<ArgumentNullException>(() => Task.Run((Func<int>)null!, token)).ParamName == "function",
                "Wrong parameter.");
            Expect(Throws<ArgumentNullException>(() => Task.Run((Func<Task>)null!, token)).ParamName == "function",
                "Wrong parameter.");
            Expect(Throws<ArgumentNullException>(() => Task.Run((Func<Task<int>>)null!, token)).ParamName ==
                "function", "Wrong parameter.");
        }
    }

    public static void TasksKnowTheirContext()
    {
        var local = new AsyncLocal<int> { Value = 7 };
        var plain = Task.Run(() => (Task.CurrentId, TaskScheduler.Current, local.Value));
        Expect(plain.Result == (plain.Id, TaskScheduler.Default, 7), $"The task sees {plain.Result}.");
        var continuation = plain.ContinueWith(_ => (Task.CurrentId, TaskScheduler.Current, local.Value));
        Expect(continuation.Result == (continuation.Id, TaskScheduler.Default, 7),
            $"The continuation sees {continuation.Result}.");
        var asynchronous = Task.Run(async () =>
        {
            await Task.Yield();
            return (TaskScheduler.Current, local.Value);
        });
        Expect(asynchronous.Result == (TaskScheduler.Default, 7), $"The async task sees {asynchronous.Result}.");
    }

    public static void WaitingForSeveralTasksKeepsTheirExceptions()
    {
        var all = Task.WhenAll(Task.Run(Fail), Task.Run(CancelLate), Task.Run(() => { }), Task.Run(Fail));
        var exceptions = Throws<AggregateException>(() => all.Wait()).InnerExceptions;
        Expect(all.IsFaulted && exceptions is [FormatException, FormatException], "WhenAll lost an exception.");
        ExpectCancellation(Task.WhenAll(Task.Run(() => { }), Task.Run(CancelLate)));
        Expect(Task.WhenAll().IsCompletedSuccessfully, "There was nothing to wait for.");

        exceptions = Throws<AggregateException>(
            () => Task.WaitAll(Task.Run(Fail), Task.Run(CancelLate), Task.Run(() => { }))).InnerExceptions;
        Expect(exceptions is [FormatException, TaskCanceledException], "WaitAll lost an exception.");
    }

    public static void WhenAllCollectsExceptionsAsTheyOccur()
    {
        static async Task FailAfterAsync(Task start, string message)
        {
            await start;
            throw new FormatException(message);
        }

        var start3 = new TaskCompletionSource();
        var start4 = new TaskCompletionSource();
        var third = FailAfterAsync(start3.Task, "3");
        var fourth = Task.Run(() => FailAfterAsync(start4.Task, "4"));
        // Those that have failed before the call come first, in the order of the arguments.
        var all = Task.WhenAll(fourth, FailAfterAsync(Task.CompletedTask, "1"), third,
            Task.FromException(new FormatException("2")));
        start3.SetResult();
        Throws<FormatException>(() => third.GetAwaiter().GetResult());
        start4.SetResult();
        var exceptions = Throws<AggregateException>(() => all.Wait()).InnerExceptions;
        Expect(string.Concat(exceptions.Select(e => e.Message)) == "1234",
            $"The order is {string.Join(", ", exceptions.Select(e => e.Message))}.");
    }

    public static void ContinuationsRunWhateverHappened()
    {
        Expect(Task.Run(Fail).ContinueWith(t => t.Exception!.InnerException is FormatException).Result,
            "The continuation does not see the failure.");
        Expect(Task.Run(CancelLate).ContinueWith(t => t.IsCanceled).Result,
            "The continuation does not see the cancellation.");
        ExpectFailure(Task.Run(() => 1).ContinueWith(_ => Fail()));
        Expect(Throws<ArgumentNullException>(() => Task.CompletedTask.ContinueWith((Action<Task>)null!)).ParamName ==
            "continuationAction", "Wrong parameter.");
    }

    private static void ExpectFailure(Task task, string message = "boom")
    {
        var exceptions = Throws<AggregateException>(() => task.Wait()).InnerExceptions;
        Expect(task.IsFaulted && exceptions is [FormatException e] && e.Message == message,
            $"Unexpected outcome: {task.Status}, {string.Join(", ", exceptions)}");
    }

    private static void ExpectCancellation(Task task)
    {
        var exceptions = Throws<AggregateException>(() => task.Wait()).InnerExceptions;
        Expect(task.IsCanceled && exceptions is [TaskCanceledException],
            $"Unexpected outcome: {task.Status}, {string.Join(", ", exceptions)}");
    }
}
