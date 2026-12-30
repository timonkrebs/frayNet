using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Threads that do not give up their processor while they wait.</summary>
public static class SpinWaitTargets
{
    public static void CountsItsSpins()
    {
        var spinner = new SpinWait();
        for (var i = 0; i < 30; i++)
        {
            Expect(spinner.Count == i, "The count is wrong.");
            // Without a second processor, it always yields.
            Expect(spinner.NextSpinWillYield == (i >= 10 || Environment.ProcessorCount == 1), "It yields at another time.");
            if (i % 2 == 0)
            {
                spinner.SpinOnce();
            }
            else
            {
                spinner.SpinOnce(sleep1Threshold: -1);
            }
        }
        spinner.Reset();
        Expect(spinner.Count == 0, "It was not reset.");
    }

    public static void RejectsWrongArguments()
    {
        Expect(Throws<ArgumentOutOfRangeException>(() => new SpinWait().SpinOnce(-2)).ParamName == "sleep1Threshold", "SpinOnce");
        foreach (var timeout in new Action[]
                 {
                     () => SpinWait.SpinUntil(() => true, -2), () => SpinWait.SpinUntil(() => true, TimeSpan.FromMilliseconds(-2)),
                     () => SpinWait.SpinUntil(() => true, TimeSpan.MaxValue),
                 })
        {
            Throws<ArgumentOutOfRangeException>(timeout);
        }
        foreach (var condition in new Action[]
                 {
                     () => SpinWait.SpinUntil(null!), () => SpinWait.SpinUntil(null!, 1),
                     () => SpinWait.SpinUntil(null!, TimeSpan.Zero),
                 })
        {
            Throws<ArgumentNullException>(condition);
        }
        Throws<InvalidTimeZoneException>(() => SpinWait.SpinUntil(() => throw new InvalidTimeZoneException()));
        Thread.SpinWait(-5); // Does nothing.
    }

    public static void SaysWhetherTheConditionIsTrue()
    {
        var calls = 0;
        SpinWait.SpinUntil(() => ++calls == 30);
        Expect(calls == 30, "It has asked too often.");
        Expect(SpinWait.SpinUntil(() => true, 0) && SpinWait.SpinUntil(() => true, TimeSpan.FromSeconds(1)), "It was true.");
        Expect(!SpinWait.SpinUntil(() => false, 0) && !SpinWait.SpinUntil(() => false, 20) &&
            !SpinWait.SpinUntil(() => false, TimeSpan.FromMilliseconds(20)), "It was false.");
    }

    // -----------------------------------------------------------------
    // Waiting for another thread
    // -----------------------------------------------------------------

    public static void SpinsOnce() => WhileAnotherThreadWorks(isDone =>
    {
        var spinner = new SpinWait();
        while (!isDone())
        {
            spinner.SpinOnce();
        }
    });

    public static void SpinsWithoutASleep() => WhileAnotherThreadWorks(isDone =>
    {
        var spinner = new SpinWait();
        while (!isDone())
        {
            spinner.SpinOnce(sleep1Threshold: -1);
        }
    });

    public static void SpinsUntil() => WhileAnotherThreadWorks(SpinWait.SpinUntil);

    public static void SpinsWithATimeout() =>
        WhileAnotherThreadWorks(isDone => Expect(SpinWait.SpinUntil(isDone, 10_000), "Gave up."));

    public static void SpinsForSomeIterations() => WhileAnotherThreadWorks(isDone =>
    {
        while (!isDone())
        {
            Thread.SpinWait(10);
        }
    });

    /// <summary>It does a lot in every round, but nothing that helps the other thread.</summary>
    public static void WorksInTheMeantime() => WorksInTheMeantime(50);

    public static void WorksALotInTheMeantime() => WorksInTheMeantime(150);

    private static void WorksInTheMeantime(int steps) => WhileAnotherThreadWorks(isDone =>
    {
        var number = 0;
        while (!isDone())
        {
            for (var i = 0; i < steps; i++)
            {
                Interlocked.Increment(ref number);
            }
            Thread.Yield();
        }
    });

    /// <summary>A bug: whoever waits in a loop gets to look again while the other one still works.</summary>
    public static void ReactsInTheMeantime()
    {
        var isDone = false;
        var hasReacted = false;
        var number = 0;
        void Work()
        {
            for (var i = 0; i < 50; i++)
            {
                Interlocked.Increment(ref number);
            }
        }

        var other = Task.Run(() =>
        {
            Work();
            Volatile.Write(ref isDone, true);
            Work();
            Expect(!Volatile.Read(ref hasReacted), "It has reacted.");
        });
        SpinWait.SpinUntil(() => Volatile.Read(ref isDone));
        Volatile.Write(ref hasReacted, true);
        other.Wait();
    }

    /// <summary>A bug: a loop can see a state that only lasts until the next step of another thread.</summary>
    public static void SeesEveryState()
    {
        int state = 0, seen = 0, rounds = 0;
        var other = Task.Run(() =>
        {
            for (var i = 1; i <= 8; i++)
            {
                Volatile.Write(ref state, i);
            }
        });
        while (!other.IsCompleted)
        {
            seen |= 1 << Volatile.Read(ref state);
            Interlocked.Increment(ref rounds);
            Interlocked.Increment(ref rounds);
        }
        Expect(seen != 0b1_1111_1111, "It has seen all of them.");
    }

    private static void WhileAnotherThreadWorks(Action<Func<bool>> wait)
    {
        var isDone = false;
        var number = 0;
        var other = new Thread(() =>
        {
            for (var i = 0; i < 100; i++)
            {
                Interlocked.Increment(ref number);
            }
            Thread.Sleep(20);
            for (var i = 0; i < 100; i++)
            {
                Interlocked.Increment(ref number);
            }
            Volatile.Write(ref isDone, true);
        });
        other.Start();
        wait(() => Volatile.Read(ref isDone));
        Expect(number == 200, "It was not done.");
        other.Join();
    }

    // -----------------------------------------------------------------
    // Threads that take turns
    // -----------------------------------------------------------------

    public static void TakesTurnsWithEmptyLoops() => TakeTurns(() => { });

    public static void TakesTurnsAndYields() => TakeTurns(() => Thread.Yield());

    public static void TakesTurnsAndSleepsForNoTime() => TakeTurns(() => Thread.Sleep(0));

    public static void TakesTurnsAndSpins() => TakeTurns(() => Thread.SpinWait(1));

    private static void TakeTurns(Action spin)
    {
        var turn = 0;
        var log = new List<int>();
        var threads = Enumerable.Range(0, 3).Select(me => new Thread(() =>
        {
            for (var i = 0; i < 3; i++)
            {
                while (Volatile.Read(ref turn) % 3 != me)
                {
                    spin();
                }
                log.Add(me);
                Interlocked.Increment(ref turn);
            }
        })).ToList();
        threads.ForEach(thread => thread.Start());
        threads.ForEach(thread => thread.Join());
        Expect(log.SequenceEqual(new[] { 0, 1, 2, 0, 1, 2, 0, 1, 2 }), "A thread did not wait for its turn.");
    }

    // -----------------------------------------------------------------
    // Code without locks
    // -----------------------------------------------------------------

    private sealed class SpinningLock
    {
        private int _isLocked;

        public void Enter()
        {
            var spinner = new SpinWait();
            while (Interlocked.CompareExchange(ref _isLocked, 1, 0) != 0)
            {
                spinner.SpinOnce();
            }
        }

        public void Exit() => Volatile.Write(ref _isLocked, 0);
    }

    public static void ALockThatSpinsExcludesOthers()
    {
        var gate = new SpinningLock();
        var number = 0;
        void Increment()
        {
            for (var i = 0; i < 3; i++)
            {
                gate.Enter();
                number++;
                gate.Exit();
            }
        }

        Run(Increment, Increment, Increment);
        Expect(number == 9, "An increment is missing.");
    }

    private sealed record Node(int Value, Node? Next);

    public static void AStackWithoutLocksLosesNothing()
    {
        Node? head = null;
        void Push(int value)
        {
            var spinner = new SpinWait();
            while (true)
            {
                var current = Volatile.Read(ref head);
                if (Interlocked.CompareExchange(ref head, new Node(value, current), current) == current)
                {
                    return;
                }
                spinner.SpinOnce();
            }
        }

        Run(() => Push(1), () => Push(2), () => Push(3));
        var sum = 0;
        for (var node = head; node != null; node = node.Next)
        {
            sum += node.Value;
        }
        Expect(sum == 6, "A value is missing.");
    }

    // -----------------------------------------------------------------
    // Bugs
    // -----------------------------------------------------------------

    /// <summary>Usually, the other one is much faster.</summary>
    public static void GivesUpAfterAFewRounds()
    {
        var isDone = false;
        var other = new Thread(() => Volatile.Write(ref isDone, true));
        other.Start();
        var spinner = new SpinWait();
        for (var i = 0; i < 3 && !Volatile.Read(ref isDone); i++)
        {
            spinner.SpinOnce();
        }
        var gaveUp = !Volatile.Read(ref isDone);
        other.Join();
        Expect(!gaveUp, "It gave up.");
    }

    public static void LeavesTheLockTooEarly()
    {
        var gate = new SpinningLock();
        var number = 0;
        Both(() =>
        {
            gate.Enter();
            var next = number + 1;
            gate.Exit();
            number = next;
        });
        Expect(number == 2, "An increment is missing.");
    }
}
