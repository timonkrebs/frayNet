using System.Collections.Concurrent;
using System.Diagnostics;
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

    /// <summary>Lock-free code hardly ever gets any further than the first rounds.</summary>
    public static void OnlyLongWaitsTakeTime()
    {
        var watch = Stopwatch.StartNew();
        foreach (var threshold in new[] { -1, 0, 15, 20, 30 })
        {
            var spinner = new SpinWait();
            void Spin(int rounds)
            {
                for (var i = 0; i < rounds; i++)
                {
                    spinner.SpinOnce(threshold);
                }
            }

            var roundsBefore = threshold == -1 ? 20 : Math.Max(threshold, 10);
            Spin(roundsBefore);
            Expect(watch.ElapsedMilliseconds == 0, $"It has taken {watch.Elapsed} with {threshold}.");
            Spin(5);
            Expect(watch.ElapsedMilliseconds == 5, $"It has only taken {watch.Elapsed} with {threshold}.");
            watch.Restart();
        }
        for (var i = 0; i < 30; i++)
        {
            Thread.SpinWait(100);
        }
        Expect(watch.ElapsedMilliseconds == 0, $"Empty loops have taken {watch.Elapsed}.");

        var asked = 0;
        Expect(SpinWait.SpinUntil(() => ++asked > 20, 1_000) && watch.ElapsedMilliseconds == 0, $"It has taken {watch.Elapsed}.");
        // Whoever waits for a minute does so in vain, so that it does not have to ask 60,000 times.
        asked = 0;
        Expect(!SpinWait.SpinUntil(() => ++asked < 0, 60_000) && asked is > 1_000 and < 3_000, $"It has asked {asked} times.");
    }

    /// <summary>It has given up as soon as the time has come, even if it could find out something else now.</summary>
    public static void GivesUpBeforeItAsksAgain()
    {
        var watch = Stopwatch.StartNew();
        Expect(!SpinWait.SpinUntil(() => watch.ElapsedMilliseconds >= 1_000, 1_000), "It has asked again.");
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

    public static void AsksWithoutWaiting() => WhileAnotherThreadWorks(isDone =>
    {
        while (!SpinWait.SpinUntil(isDone, 0))
        {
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

    /// <summary>All of them only wait, so each of them has to look just once per millisecond.</summary>
    public static void ManyWaitTogether()
    {
        void Wait() => Expect(!SpinWait.SpinUntil(() => false, 200), "It was false.");
        Run(Wait, Wait, Wait, Wait, Wait);
    }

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
    // Giving up
    // -----------------------------------------------------------------

    /// <summary>An interrupt only ends it when .NET sleeps. In the first rounds, and in some of those after that, it does not.</summary>
    public static void InterruptsEndIt()
    {
        Expect(IsInterrupted(() => SpinWait.SpinUntil(() => false)), "It goes on.");
        Expect(IsInterrupted(() => SpinWait.SpinUntil(() => false, 10_000)), "It goes on until the timeout has elapsed.");
        Expect(!IsInterrupted(() => SpinWait.SpinUntil(() => true)), "It did not have to wait.");
        Expect(!IsInterrupted(() => SpinWait.SpinUntil(() => false, 0)), "It did not want to wait.");
        if (Environment.ProcessorCount == 1)
        {
            // .NET sleeps earlier there.
            return;
        }
        foreach (var (roundsBefore, rounds, sleepThreshold, isInterrupted) in new[]
                 {
                     (0, 18, 20, false), (0, 19, 20, true), (19, 1, 20, false), (20, 1, 20, true),
                     (0, 18, -1, false), (0, 19, -1, true), (19, 9, -1, false), (19, 10, -1, true),
                     (0, 10, 0, false), (0, 11, 0, true), (0, 10, 5, false), (0, 11, 5, true),
                     (0, 15, 15, false), (0, 16, 15, true),
                 })
        {
            var spinner = new SpinWait();
            void Spin(int times)
            {
                for (var i = 0; i < times; i++)
                {
                    spinner.SpinOnce(sleepThreshold);
                }
            }

            Spin(roundsBefore);
            Expect(IsInterrupted(() => Spin(rounds)) == isInterrupted,
                $"{rounds} rounds after {roundsBefore} with a threshold of {sleepThreshold}: wrong.");
        }
    }

    private static bool IsInterrupted(Action wait)
    {
        Thread.CurrentThread.Interrupt();
        try
        {
            wait();
        }
        catch (ThreadInterruptedException)
        {
            return true;
        }
        // It ends the next one instead.
        Throws<ThreadInterruptedException>(() => Thread.Sleep(0));
        return false;
    }

    public static void AnotherThreadInterruptsIt()
    {
        var waiting = new Thread(() => Throws<ThreadInterruptedException>(() => SpinWait.SpinUntil(() => false)));
        waiting.Start();
        waiting.Interrupt();
        waiting.Join();
    }

    private sealed class SlowKey
    {
        public override int GetHashCode() => 1;

        public override bool Equals(object? obj)
        {
            Expect(!SpinWait.SpinUntil(() => false, 20), "It was false.");
            return ReferenceEquals(this, obj);
        }
    }

    /// <summary>The dictionary holds a lock in the meantime, so no other thread can go on. The time passes nevertheless.</summary>
    public static void GivesUpUnderALockOfNet()
    {
        var numbers = new ConcurrentDictionary<SlowKey, int>();
        Expect(numbers.TryAdd(new SlowKey(), 1) && numbers.TryAdd(new SlowKey(), 2), "They are the same.");
    }

    /// <summary>Nobody gives way to the thread that works. It takes about 2,000 steps.</summary>
    public static void WaitForAFieldDuringALotOfWork()
    {
        var done = 0;
        var isDone = false;
        var waiters = Enumerable.Range(0, 3).Select(_ => new Thread(() =>
        {
            while (!Volatile.Read(ref isDone))
            {
            }
            Expect(done == 2_000, "They go on too early.");
        })).ToList();
        waiters.ForEach(thread => thread.Start());
        for (var i = 0; i < 2_000; i++)
        {
            Interlocked.Increment(ref done);
        }
        Volatile.Write(ref isDone, true);
        waiters.ForEach(thread => thread.Join());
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

    /// <summary>
    /// Whoever does not get the second one gives up the first one as well. If both did that at the same time again and again,
    /// this would never end.
    /// </summary>
    public static void GetsTwoLocksInAnyOrder()
    {
        static void Work(object first, object second)
        {
            for (var isDone = false; !isDone;)
            {
                if (!Monitor.TryEnter(first))
                {
                    continue;
                }
                if (Monitor.TryEnter(second))
                {
                    isDone = true;
                    Monitor.Exit(second);
                }
                Monitor.Exit(first);
            }
        }

        object one = new(), other = new();
        Run(() => Work(one, other), () => Work(other, one));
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
