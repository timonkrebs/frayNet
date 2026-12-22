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
