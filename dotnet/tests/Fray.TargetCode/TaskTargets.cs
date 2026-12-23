namespace Fray.TargetCode;

/// <summary>
/// Plain task-parallel code (no Fray reference): <see cref="Task.Run(Action)"/>,
/// <c>Wait</c>/<c>Result</c>/<c>WaitAll</c>, spinning on <c>IsCompleted</c>.
/// </summary>
public static class TaskTargets
{
    private sealed class Counter
    {
        private int _value;

        public int Value => _value;

        public void Increment()
        {
            var tmp = _value;
            _value = tmp + 1;
        }
    }

    public static void TaskLostUpdate()
    {
        var counter = new Counter();
        var t1 = Task.Run(counter.Increment);
        var t2 = Task.Run(counter.Increment);
        Task.WaitAll(t1, t2);
        if (counter.Value != 2)
        {
            throw new InvalidOperationException($"Lost update: counter is {counter.Value}, expected 2.");
        }
    }

#if NET9_0_OR_GREATER
    public static void WaitsForAList()
    {
        var results = new int[3];
        var tasks = Enumerable.Range(0, 3).Select(i => Task.Run(() => { results[i] = 1; })).ToList();
        Task.WaitAll(tasks);
        if (results.Sum() != 3)
        {
            throw new InvalidOperationException("A task is not done.");
        }
    }

    public static void WaitsForAListWithAToken()
    {
        using var source = new CancellationTokenSource();
        var isDone = false;
        Task.WaitAll(new List<Task> { Task.Run(() => { isDone = true; }) }, source.Token);
        if (!isDone)
        {
            throw new InvalidOperationException("The task is not done.");
        }
    }
#endif

    public static void TaskLockedUpdate()
    {
        var counter = new Counter();
        var gate = new object();
        var t1 = Task.Run(() =>
        {
            lock (gate)
            {
                counter.Increment();
            }
        });
        var t2 = Task.Run(() =>
        {
            lock (gate)
            {
                counter.Increment();
            }
        });
        t1.Wait();
        t2.Wait();
        if (counter.Value != 2)
        {
            throw new InvalidOperationException($"Locked task update went wrong: counter is {counter.Value}.");
        }
    }

    public static void TaskResults()
    {
        var t1 = Task.Run(() => 20);
        var t2 = Task.Run(() => 22);
        var sum = t1.Result + t2.Result;
        if (sum != 42)
        {
            throw new InvalidOperationException($"Task results went wrong: {sum}.");
        }
    }

    public static void TaskFaultObservation()
    {
        // Explicitly an Action: a throw-only lambda would bind to the
        // overload for async delegates.
        Action body = () => throw new InvalidOperationException("boom");
        var t = Task.Run(body);
        try
        {
            t.Wait();
        }
        catch (AggregateException e) when (e.InnerException?.Message == "boom")
        {
            return;
        }
        throw new InvalidOperationException("Expected the task fault to surface from Wait.");
    }

    public static void TaskSpinOnIsCompleted()
    {
        var done = false;
        var t = Task.Run(() => { done = true; });
        while (!t.IsCompleted)
        {
        }
        if (!done)
        {
            throw new InvalidOperationException("IsCompleted was true before the task body ran.");
        }
    }

    public static void TaskDelayCompletes()
    {
        var t = Task.Delay(60_000);
        t.Wait();
    }

    public static void ContinuationChain()
    {
        var t = Task.Run(() => 21);
        var doubled = t.ContinueWith(antecedent => antecedent.Result * 2);
        if (doubled.Result != 42)
        {
            throw new InvalidOperationException($"Continuation chain got {doubled.Result}, expected 42.");
        }
    }

    public static void ContinuationLostUpdate()
    {
        var counter = new Counter();
        var start = Task.Run(() => { });
        var c1 = start.ContinueWith(_ => counter.Increment());
        var c2 = start.ContinueWith(_ => counter.Increment());
        Task.WaitAll(c1, c2);
        if (counter.Value != 2)
        {
            throw new InvalidOperationException($"Lost update: counter is {counter.Value}, expected 2.");
        }
    }
}
