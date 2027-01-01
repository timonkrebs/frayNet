using System.Threading.Channels;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code that blocks on <c>GetAwaiter().GetResult()</c>.</summary>
public static class AwaiterTargets
{
    private static async Task CompleteLater(Action action)
    {
        await Task.Yield();
        action();
    }

    private static async Task<int> ReturnLater(Func<int> function)
    {
        await Task.Yield();
        return function();
    }

    private static async ValueTask CompleteValueLater(Action action)
    {
        await Task.Yield();
        action();
    }

    private static async ValueTask<int> ReturnValueLater(Func<int> function)
    {
        await Task.Yield();
        return function();
    }

    public static void WaitsForEveryKindOfTask()
    {
        var done = 0;
        void Finish() => done++;
        int Get() => ++done;

        CompleteLater(Finish).GetAwaiter().GetResult();
        Expect(done == 1, "Did not wait for a task.");
        CompleteLater(Finish).ConfigureAwait(false).GetAwaiter().GetResult();
        Expect(done == 2, "Did not wait for a configured task.");
        CompleteValueLater(Finish).GetAwaiter().GetResult();
        Expect(done == 3, "Did not wait for a value task.");
        CompleteValueLater(Finish).ConfigureAwait(false).GetAwaiter().GetResult();
        Expect(done == 4, "Did not wait for a configured value task.");

        Expect(ReturnLater(Get).GetAwaiter().GetResult() == 5, "Wrong result of a task.");
        Expect(ReturnLater(Get).ConfigureAwait(false).GetAwaiter().GetResult() == 6,
            "Wrong result of a configured task.");
        Expect(ReturnValueLater(Get).GetAwaiter().GetResult() == 7, "Wrong result of a value task.");
        Expect(ReturnValueLater(Get).ConfigureAwait(false).GetAwaiter().GetResult() == 8,
            "Wrong result of a configured value task.");

        Task.Run(Finish).GetAwaiter().GetResult();
        Task.Delay(1).GetAwaiter().GetResult();
        Task.Run(() => CompleteLater(Finish)).GetAwaiter().GetResult();
        Expect(done == 10, "Did not wait for a task of the pool.");
    }

    /// <summary>Unlike <c>Wait()</c>, which wraps it.</summary>
    public static void ThrowsTheOriginalException()
    {
        Action fail = () => throw new FormatException("boom");
        Func<int> cancel = () => throw new OperationCanceledException("enough");
        Throws<FormatException>(() => Task.Run(fail).GetAwaiter().GetResult());
        Throws<FormatException>(() => CompleteLater(fail).ConfigureAwait(false).GetAwaiter().GetResult());
        Throws<FormatException>(() => CompleteValueLater(fail).GetAwaiter().GetResult());
        Expect(Throws<OperationCanceledException>(() => ReturnLater(cancel).GetAwaiter().GetResult()).Message ==
            "enough", "Wrong exception of a task.");
        Expect(Throws<OperationCanceledException>(() => ReturnValueLater(cancel).ConfigureAwait(false).GetAwaiter()
            .GetResult()).Message == "enough", "Wrong exception of a value task.");
        CompleteLater(fail).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
    }

    /// <summary>These awaiters never claim to be complete, not even after the await.</summary>
    public static void ForcedYield()
    {
        var steps = 0;
        async Task Run()
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            steps++;
            await CompleteLater(() => steps++).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            steps++;
        }

        Run().ConfigureAwait(ConfigureAwaitOptions.ForceYielding).GetAwaiter().GetResult();
        Expect(steps == 3, $"Only took {steps} steps.");
    }

    /// <summary>Nobody else would get anywhere if these loops did not let them.</summary>
    public static void AsksEveryKindOfAwaiter()
    {
        var done = 0;
        void Finish() => done++;
        int Get() => ++done;

        var task = CompleteLater(Finish).GetAwaiter();
        while (!task.IsCompleted)
        {
        }
        var configuredTask = CompleteLater(Finish).ConfigureAwait(false).GetAwaiter();
        while (!configuredTask.IsCompleted)
        {
        }
        var taskWithResult = ReturnLater(Get).GetAwaiter();
        while (!taskWithResult.IsCompleted)
        {
        }
        var configuredTaskWithResult = ReturnLater(Get).ConfigureAwait(false).GetAwaiter();
        while (!configuredTaskWithResult.IsCompleted)
        {
        }
        var valueTask = CompleteValueLater(Finish).GetAwaiter();
        while (!valueTask.IsCompleted)
        {
        }
        var configuredValueTask = CompleteValueLater(Finish).ConfigureAwait(false).GetAwaiter();
        while (!configuredValueTask.IsCompleted)
        {
        }
        var valueTaskWithResult = ReturnValueLater(Get).GetAwaiter();
        while (!valueTaskWithResult.IsCompleted)
        {
        }
        var configuredValueTaskWithResult = ReturnValueLater(Get).ConfigureAwait(false).GetAwaiter();
        while (!configuredValueTaskWithResult.IsCompleted)
        {
        }
        Expect(done == 8, $"Only {done} of them are done.");
    }

    /// <summary>The same for a value task without a task, for two awaiters at once, and for a clock.</summary>
    public static void AsksSeveralAwaiters()
    {
        var channel = Channel.CreateUnbounded<int>();
        var item = channel.Reader.ReadAsync().GetAwaiter();
        var writer = Task.Run(() => channel.Writer.TryWrite(1)).GetAwaiter();
        while (!item.IsCompleted || !writer.IsCompleted)
        {
        }
        Expect(item.GetResult() == 1 && writer.GetResult(), "It is another item.");

        var start = Environment.TickCount64;
        var delay = Task.Delay(50).GetAwaiter();
        while (!delay.IsCompleted)
        {
        }
        Expect(Environment.TickCount64 - start >= 30, "It was too early.");
    }

    private static int _steps;

    /// <summary>The answer is always the same.</summary>
    public static void AsksAnAwaiter(string how)
    {
        var task = new TaskCompletionSource().Task;
        var awaiter = task.GetAwaiter();
        var other = new ValueTask(new TaskCompletionSource().Task).GetAwaiter();
        static async Task Await(Task task) => await task;

        switch (how)
        {
            case "once":
                _ = awaiter.IsCompleted;
                break;
            case "twice":
                _ = awaiter.IsCompleted;
                _ = awaiter.IsCompleted;
                break;
            case "two of them":
                _ = awaiter.IsCompleted;
                _ = other.IsCompleted;
                break;
            case "before and after a step":
                _ = awaiter.IsCompleted;
                Interlocked.Increment(ref _steps);
                _ = awaiter.IsCompleted;
                break;
            case "with await":
                _ = Await(task);
                break;
        }
    }

    public static void AnInterruptEndsTheWait()
    {
        var never = new TaskCompletionSource<int>();
        var interrupts = 0;
        var thread = new Thread(() =>
        {
            try
            {
                never.Task.GetAwaiter().GetResult();
            }
            catch (ThreadInterruptedException)
            {
                interrupts++;
            }

            // Without a need to wait, the interrupt stays pending.
            Thread.CurrentThread.Interrupt();
            Task.CompletedTask.GetAwaiter().GetResult();
            Task.FromResult(1).ConfigureAwait(false).GetAwaiter().GetResult();
            try
            {
                Thread.Sleep(1);
            }
            catch (ThreadInterruptedException)
            {
                interrupts++;
            }
        });
        thread.Start();
        thread.Interrupt();
        thread.Join();
        Expect(interrupts == 2, $"{interrupts} interrupts were noticed.");
    }

    public static void BlocksForever() => new TaskCompletionSource().Task.GetAwaiter().GetResult();

    /// <summary>Blocks the only thread that could complete the task.</summary>
    public static void WaitsForItself()
    {
        var gate = new object();
        async Task UpdateAsync()
        {
            await Task.Yield();
            lock (gate)
            {
            }
        }

        lock (gate)
        {
            UpdateAsync().GetAwaiter().GetResult();
        }
    }
}
