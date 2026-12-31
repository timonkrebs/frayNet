using System.Collections.Concurrent;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>
/// Somebody does something again and again after some time, next to threads that do not stop working. In reality,
/// they all run at the same time, so that this is hardly ever late.
/// </summary>
public static class PunctualityTargets
{
    /// <summary>So often it could happen until the end.</summary>
    private const int Times = 20;

    // -----------------------------------------------------------------
    // How it gets to know that it is time. All of these return how often this has worked.
    // -----------------------------------------------------------------

    public static int WaitsWithATimeout(TimeSpan duration) => Count(duration, Freely, OnAThread(TryWait));

    public static int Sleeps(TimeSpan duration) => Count(duration, Freely, OnAThread((period, isOver) =>
    {
        Thread.Sleep(period);
        return !isOver.WaitOne(0);
    }));

    public static int AwaitsADelay(TimeSpan duration) => Count(duration, Freely, async (act, period, isOver) =>
    {
        while (!isOver.WaitOne(0))
        {
            await Task.Delay(period);
            act();
        }
    });

    public static int AwaitsAPeriodicTimer(TimeSpan duration) => Count(duration, UsingALock(), async (act, period, isOver) =>
    {
        using var timer = new PeriodicTimer(period);
        while (await timer.WaitForNextTickAsync() && !isOver.WaitOne(0))
        {
            act();
        }
    });

    public static int IsCalledByATimer(TimeSpan duration) => Count(duration, UsingALock(), async (act, period, isOver) =>
    {
        await using var timer = new Timer(_ => act(), null, period, period);
        await Task.Run(isOver.WaitOne);
    }, steps: 250);

    public static int IsWokenByATimer(TimeSpan duration)
    {
        var signal = new AutoResetEvent(false);
        return Count(duration, UsingALock(), WithATimer(() => signal.Set(), OnAThread((_, isOver) =>
        {
            signal.WaitOne();
            return !isOver.WaitOne(0);
        })));
    }

    /// <summary>The timer needs the same lock as the thread that it wakes.</summary>
    public static int IsPulsedByATimer(TimeSpan duration)
    {
        var ticks = new Queue<int>();
        return Count(duration, Freely, WithATimer(() =>
        {
            lock (ticks)
            {
                ticks.Enqueue(1);
                Monitor.Pulse(ticks);
            }
        }, OnAThread((_, isOver) =>
        {
            lock (ticks)
            {
                while (ticks.Count == 0)
                {
                    Monitor.Wait(ticks);
                }
                ticks.Dequeue();
            }
            return !isOver.WaitOne(0);
        })));
    }

    /// <summary>The code goes on wherever the timer has completed what it waits for.</summary>
    public static int AwaitsASignalOfATimer(TimeSpan duration)
    {
        var signal = new SemaphoreSlim(0);
        return Count(duration, UsingALock(), WithATimer(() => signal.Release(), async (act, _, isOver) =>
        {
            while (!isOver.WaitOne(0))
            {
                await signal.WaitAsync();
                act();
            }
        }));
    }

    /// <summary>It even needs the lock to find out that it is time.</summary>
    public static int WaitsForAPulse(TimeSpan duration)
    {
        var gate = new object();
        return Count(duration, act =>
        {
            lock (gate)
            {
                act();
            }
        }, OnAThread((period, isOver) =>
        {
            lock (gate)
            {
                if (isOver.WaitOne(0))
                {
                    return false;
                }
                Monitor.Wait(gate, period);
                return true;
            }
        }, steps: 140), stop: () =>
        {
            lock (gate)
            {
                Monitor.PulseAll(gate);
            }
        });
    }

    /// <summary>Only another thread can answer, and the others keep it busy.</summary>
    public static int AsksAnotherThread(TimeSpan duration) => AsksAnotherThread(duration, steps: 0);

    /// <summary>The one who answers may do this for it.</summary>
    public static int DoesMuchWithTheAnswer(TimeSpan duration) => AsksAnotherThread(duration, steps: 140);

    private static int AsksAnotherThread(TimeSpan duration, int steps)
    {
        using var server = new BusyServer();
        return Count(duration, Freely, async (act, period, isOver) =>
        {
            while (!isOver.WaitOne(0))
            {
                await Task.Delay(period);
                await server.Ask();
                act();
            }
        }, steps, work: () => server.Ask().Wait());
    }

    /// <summary>It lets a new thread ask every time.</summary>
    public static int LetsAThreadAskAnotherOne(TimeSpan duration)
    {
        using var server = new BusyServer();
        return Count(duration, act => Task.Run(() =>
        {
            server.Ask().Wait();
            act();
        }).Wait(), OnAThread(TryWait), steps: 140, work: () => server.Ask().Wait());
    }

    /// <summary>The same, but it does not even block while it waits for the answer.</summary>
    public static int AsksAnotherThreadInALoop(TimeSpan duration)
    {
        int question = 0, answer = 0;
        return Count(duration, Freely, OnAThread((period, isOver) =>
        {
            Thread.Sleep(period);
            var next = Volatile.Read(ref question) + 1;
            Volatile.Write(ref question, next);
            SpinWait.SpinUntil(() => Volatile.Read(ref answer) == next);
            return !isOver.WaitOne(0);
        }), work: () => Volatile.Write(ref answer, Volatile.Read(ref question)));
    }

    /// <summary>The one who answers looks for questions all the time. It also does what comes after the answer.</summary>
    public static int AsksAThreadThatNeverWaits(TimeSpan duration)
    {
        var questions = new ConcurrentQueue<TaskCompletionSource>();
        return Count(duration, Freely, async (act, period, isOver) =>
        {
            while (!isOver.WaitOne(0))
            {
                await Task.Delay(period);
                var question = new TaskCompletionSource();
                questions.Enqueue(question);
                await question.Task;
                act();
            }
        }, steps: 140, work: () =>
        {
            if (questions.TryDequeue(out var question))
            {
                question.SetResult();
            }
        });
    }

    /// <summary>A timer tells it to ask.</summary>
    public static int AsksAnotherThreadAfterASignalOfATimer(TimeSpan duration)
    {
        var signal = new SemaphoreSlim(0);
        var questions = new ConcurrentQueue<TaskCompletionSource>();
        return Count(duration, Freely, WithATimer(() => signal.Release(), async (act, _, isOver) =>
        {
            while (!isOver.WaitOne(0))
            {
                await signal.WaitAsync();
                var question = new TaskCompletionSource();
                questions.Enqueue(question);
                await question.Task;
                act();
            }
        }), steps: 140, work: () =>
        {
            if (questions.TryDequeue(out var question))
            {
                question.SetResult();
            }
        });
    }

    /// <summary>It would not wait for the answer forever, and already has done something else before.</summary>
    public static int AsksWithATimeout(TimeSpan duration)
    {
        var questions = new ConcurrentQueue<ManualResetEventSlim>();
        return Count(duration, act =>
        {
            var question = new ManualResetEventSlim();
            questions.Enqueue(question);
            Expect(question.Wait(duration), "Nobody has answered.");
            act();
        }, OnAThread(TryWait, steps: 140), work: () =>
        {
            if (questions.TryDequeue(out var question))
            {
                question.Set();
            }
        });
    }

    /// <summary>
    /// The other one has nothing else to do. But it needs an answer and a lock as well, and then it takes many steps.
    /// </summary>
    public static int AsksAnotherThreadForMuch(TimeSpan duration)
    {
        int step = 0, total = 0;
        var exclusively = UsingALock();
        void Work() => exclusively(() => Interlocked.Increment(ref total));
        using var second = new Server(() => { });
        using var first = new Server(() =>
        {
            second.Ask();
            Work();
            MakeSteps(ref step, 140);
        });
        return Count(duration, act =>
        {
            first.Ask();
            act();
        }, OnAThread(TryWait), work: Work);
    }

    /// <summary>It lets a new thread do it every time.</summary>
    public static int StartsAnotherThread(TimeSpan duration)
    {
        var step = 0;
        return Count(duration, act =>
        {
            var thread = new Thread(() =>
            {
                MakeSteps(ref step, 140);
                act();
            });
            thread.Start();
            thread.Join();
        }, OnAThread(TryWait), work: () => Interlocked.Increment(ref step));
    }

    // -----------------------------------------------------------------
    // What it shares with the others
    // -----------------------------------------------------------------

    public static int NeedsALock(TimeSpan duration) => Count(duration, UsingALock(), OnAThread(TryWait, steps: 140));

    public static int NeedsALockForLong(TimeSpan duration) => Count(duration, UsingALock(), OnAThread(TryWait), steps: 140);

    /// <summary>The one that has the lock takes its time, and those that do not need it do not stop working.</summary>
    public static int NeedsALockOfASlowThread(TimeSpan duration)
    {
        var exclusively = UsingALock();
        var step = 0;
        return CountNextTo(isOver => Task.Run(() =>
        {
            while (!isOver())
            {
                exclusively(() => MakeSteps(ref step, 140));
            }
        }), duration, exclusively);
    }

    public static int NeedsAWriterLock(TimeSpan duration) =>
        Count(duration, UsingAWriterLock(), OnAThread(TryWait, steps: 140));

    /// <summary>Another reader has already left it, and sleeps.</summary>
    public static int NeedsTheLockOfASlowReader(TimeSpan duration)
    {
        var gate = new ReaderWriterLockSlim();
        var step = 0;

        void Read(int steps, Action wait)
        {
            gate.EnterReadLock();
            MakeSteps(ref step, steps);
            gate.ExitReadLock();
            wait();
        }

        return CountNextTo(isOver => Task.WhenAll(new[]
        {
            () => Read(steps: 140, () => { }),
            () => Read(steps: 0, () => Thread.Sleep(duration / Times)),
        }.Select(read => Task.Run(() =>
        {
            while (!isOver())
            {
                read();
            }
        }))), duration, act =>
        {
            gate.EnterWriteLock();
            act();
            gate.ExitWriteLock();
        });
    }

    public static int NeedsASemaphore(TimeSpan duration) =>
        Count(duration, UsingASemaphore(), OnAThread(TryWait, steps: 140));

    /// <summary>Whoever has the semaphore goes on on another thread, and so does whoever waits for it.</summary>
    public static int NeedsAnAsynchronousLock(TimeSpan duration)
    {
        var gate = new SemaphoreSlim(1);
        var isOver = false;
        int times = 0, total = 0;

        async Task Exclusively(Action act)
        {
            await gate.WaitAsync();
            act();
            await Task.Yield();
            gate.Release();
        }

        async Task Act()
        {
            while (!Volatile.Read(ref isOver))
            {
                await Task.Delay(duration / Times);
                await Exclusively(() => times++);
            }
        }

        async Task Work()
        {
            while (!Volatile.Read(ref isOver))
            {
                await Exclusively(() => total++);
            }
        }

        var all = new[] { Task.Run(Act), Task.Run(Work), Task.Run(Work) };
        Thread.Sleep(duration);
        var result = Volatile.Read(ref times);
        Volatile.Write(ref isOver, true);
        Task.WaitAll(all);
        return result;
    }

    // -----------------------------------------------------------------
    // What else happens in the meantime
    // -----------------------------------------------------------------

    /// <summary>There, the code goes on on a new thread all the time.</summary>
    public static int NextToCodeThatYields(TimeSpan duration) => CountNextTo(async isOver =>
    {
        while (!isOver())
        {
            await Task.Yield();
        }
    }, duration);

    /// <summary>Another thread needs the lock, but nobody can do anything about that.</summary>
    public static int NextToASleeperWithALock(TimeSpan duration) => NextToASleeper(duration, UsingALock());

    public static int NextToASleeperWithAWriterLock(TimeSpan duration) => NextToASleeper(duration, UsingAWriterLock());

    public static int NextToASleeperWithAMutex(TimeSpan duration) => NextToASleeper(duration, UsingAMutex());

    private static int NextToASleeper(TimeSpan duration, Action<Action> exclusively) =>
        CountNextTo(isOver => Task.WhenAll(new Action[] { () => Thread.Sleep(duration / Times), () => { } }
            .Select(act => Task.Run(() =>
            {
                while (!isOver())
                {
                    exclusively(act);
                }
            }))), duration);

    private static int CountNextTo(Func<Func<bool>, Task> act, TimeSpan duration, Action<Action>? exclusively = null)
    {
        var isOver = false;
        var total = 0;
        var other = Task.Run(() => act(() => Volatile.Read(ref isOver)));
        var times = Count(duration, exclusively ?? Freely, OnAThread(TryWait, steps: 140),
            work: () => Interlocked.Increment(ref total));
        Volatile.Write(ref isOver, true);
        other.Wait();
        return times;
    }

    // -----------------------------------------------------------------
    // The others
    // -----------------------------------------------------------------

    /// <summary>During a pause, everybody does something.</summary>
    public static void EverybodyWorks(TimeSpan duration) => EverybodyWorks(duration, _ => Freely, steps: 150);

    public static void EverybodyGetsTheLock(TimeSpan duration) => EverybodyWorks(duration, UsingALock(), steps: 150);

    public static void EverybodyGetsTheWriterLock(TimeSpan duration) =>
        EverybodyWorks(duration, UsingAWriterLock(), steps: 150);

    /// <summary>Fray cannot know that nobody else can release it, so nobody keeps it for that long.</summary>
    public static void EverybodyGetsTheSemaphore(TimeSpan duration) =>
        EverybodyWorks(duration, UsingASemaphore(), steps: 10);

    /// <summary>Some need both of them, and the others only the second one.</summary>
    public static void EverybodyGetsTheirLocks(TimeSpan duration)
    {
        Action<Action> first = UsingALock(), second = UsingALock();
        EverybodyWorks(duration, i => i < 3 ? act => first(() => second(act)) : second, steps: 150);
    }

    private static void EverybodyWorks(TimeSpan duration, Action<Action> exclusively, int steps) =>
        EverybodyWorks(duration, _ => exclusively, steps);

    /// <param name="exclusivelyFor">What each of them needs for whatever it does.</param>
    /// <param name="steps">How much some of them do there.</param>
    private static void EverybodyWorks(TimeSpan duration, Func<int, Action<Action>> exclusivelyFor, int steps)
    {
        var counts = new int[6];
        var step = 0;
        WhileThreadsWork(counts.Length, i => exclusivelyFor(i)(() =>
        {
            MakeSteps(ref step, i % 2 * steps);
            Interlocked.Increment(ref counts[i]);
            // The others may need more time.
        }), () => ExpectProgress(counts, duration, each: 2));
    }

    /// <summary>Between two pauses, this thread does so much that the others already had many turns when the next one begins.</summary>
    public static void EverybodyWorksDuringADelay(TimeSpan duration)
    {
        var counts = new int[6];
        var step = 0;
        WhileThreadsWork(counts.Length, i =>
        {
            MakeSteps(ref step, 25);
            Interlocked.Increment(ref counts[i]);
        }, () => ExpectProgress(counts, duration, wait: time => Task.Delay(time).Wait(), act: () => MakeSteps(ref step, 300)));
    }

    /// <summary>In five rounds, everybody does something.</summary>
    /// <param name="counts">How much they have done.</param>
    /// <param name="duration">How long that takes.</param>
    /// <param name="each">If this is 2, only every other thread has to do something.</param>
    /// <param name="wait">How this thread waits. By default, it sleeps.</param>
    /// <param name="act">What it does before that.</param>
    private static void ExpectProgress(int[] counts, TimeSpan duration, int each = 1, Action<TimeSpan>? wait = null,
        Action? act = null)
    {
        wait ??= Thread.Sleep;
        for (var round = 0; round < 5; round++)
        {
            act?.Invoke();
            var before = counts.Select((_, i) => Volatile.Read(ref counts[i])).ToArray();
            wait(duration / 5);
            for (var i = 0; i < counts.Length; i += each)
            {
                Expect(Volatile.Read(ref counts[i]) > before[i], $"In round {round}, thread {i} has done nothing.");
            }
        }
    }

    /// <summary>They have to do a lot before they begin.</summary>
    public static void EverybodyIsReady(TimeSpan duration)
    {
        var areReady = new bool[4];
        var step = 0;
        WhileThreadsWork(areReady.Length, i =>
        {
            if (!Volatile.Read(ref areReady[i]))
            {
                MakeSteps(ref step, 140);
                Volatile.Write(ref areReady[i], true);
            }
        }, () =>
        {
            Thread.Sleep(duration);
            for (var i = 0; i < areReady.Length; i++)
            {
                Expect(Volatile.Read(ref areReady[i]), $"Thread {i} is not ready.");
            }
        });
    }

    /// <summary>There is always a new thread that has hardly done anything yet.</summary>
    public static void EverybodyStartsTheNextTask(TimeSpan duration)
    {
        var isOver = false;
        var count = 0;
        using var ends = new CountdownEvent(6);

        void Act()
        {
            Interlocked.Increment(ref count);
            if (Volatile.Read(ref isOver))
            {
                ends.Signal();
            }
            else
            {
                Task.Run(Act);
            }
        }

        for (var i = 0; i < ends.InitialCount; i++)
        {
            Task.Run(Act);
        }
        Thread.Sleep(duration);
        Volatile.Write(ref isOver, true);
        ends.Wait();
    }

    /// <summary>They tell what time it is, so the clock does not wait for them.</summary>
    public static void EverybodyIsAlive(TimeSpan duration)
    {
        var latest = Enumerable.Repeat(Environment.TickCount64, 3).ToArray();
        WhileThreadsWork(latest.Length, i => Volatile.Write(ref latest[i], Environment.TickCount64), () =>
        {
            for (var round = 0; round < 10; round++)
            {
                Thread.Sleep(duration / 10);
                for (var i = 0; i < latest.Length; i++)
                {
                    var time = Environment.TickCount64 - Volatile.Read(ref latest[i]);
                    Expect(time < 4 * duration.TotalMilliseconds / 10, $"In round {round}, thread {i} was silent for {time} ms.");
                }
            }
        });
    }

    /// <summary>They have waited until they begin to work, but then they do not stop.</summary>
    public static void EverybodyGetsTheLockAfterASleep(TimeSpan duration)
    {
        var exclusively = UsingALock();
        var counts = new int[10];
        WhileThreadsWork(counts.Length, i =>
        {
            if (Volatile.Read(ref counts[i]) == 0)
            {
                Thread.Sleep(duration / 100 * i);
            }
            exclusively(() => Interlocked.Increment(ref counts[i]));
        }, () =>
        {
            Thread.Sleep(duration / 5);
            ExpectProgress(counts, duration);
        });
    }

    /// <summary>Once they have been woken, they do not stop working, either. The next ones wake up nevertheless.</summary>
    public static void EverybodyWakesUp(TimeSpan duration)
    {
        var counts = new int[12];
        WhileThreadsWork(counts.Length, i =>
        {
            if (Interlocked.Increment(ref counts[i]) == 1)
            {
                Thread.Sleep(duration / counts.Length * i);
            }
        }, () =>
        {
            Thread.Sleep(duration * 1.5);
            for (var i = 0; i < counts.Length; i++)
            {
                Expect(Volatile.Read(ref counts[i]) > 1, $"Thread {i} has not woken up.");
            }
        });
    }

    /// <summary>One of them only waits once. When the time has come, another one has the lock that it needs to go on.</summary>
    public static void SomebodyWakesUpWithALock(TimeSpan duration)
    {
        var gate = new object();
        using var isReady = new ManualResetEvent(false);
        var isDone = false;
        int count = 0, step = 0;
        WhileThreadsWork(3, _ =>
        {
            lock (gate)
            {
                count++;
            }
        }, () =>
        {
            var sleeper = Task.Run(() =>
            {
                MakeSteps(ref step, 300);
                lock (gate)
                {
                    isReady.Set();
                    while (Monitor.Wait(gate, duration / 5))
                    {
                        // Nobody has called it. This can happen nevertheless.
                    }
                }
                MakeSteps(ref step, 140);
                Volatile.Write(ref isDone, true);
            });
            isReady.WaitOne();
            Thread.Sleep(duration);
            Expect(Volatile.Read(ref isDone), "It is late.");
            sleeper.Wait();
        });
    }

    /// <summary>
    /// Two of them wake up at the same time, and another one sleeps until they are done. Returns which one is faster.
    /// </summary>
    public static int SomebodyIsFaster(TimeSpan duration)
    {
        int first = 0, step = 0;
        WhileThreadsWork(2, _ => Interlocked.Increment(ref step), () =>
        {
            var both = new[] { 1, 2 }.Select(i => Task.Run(() =>
            {
                for (var round = 0; round < 5; round++)
                {
                    Thread.Sleep(duration / 10);
                }
                MakeSteps(ref step, 140);
                Interlocked.CompareExchange(ref first, i, 0);
            })).ToArray();
            Thread.Sleep(duration);
            Expect(Volatile.Read(ref first) != 0, "Nobody has woken up in time.");
            Task.WaitAll(both);
        });
        return first;
    }

    /// <summary>The others do not stop until this thread has got what they need, too. No time passes.</summary>
    public static void OneOfThemGetsTheLock() => OneOfThemGetsIt(UsingALock());

    public static void OneOfThemGetsTheWriterLock() => OneOfThemGetsIt(UsingAWriterLock());

    public static void OneOfThemGetsTheSemaphore() => OneOfThemGetsIt(UsingASemaphore());

    private static void OneOfThemGetsIt(Action<Action> exclusively)
    {
        var count = 0;
        WhileThreadsWork(2, _ => exclusively(() => Interlocked.Increment(ref count)), () => exclusively(() => { }));
    }

    /// <summary>Nobody waits for the time anymore while this thread does what it has slept for.</summary>
    public static void OneOfThemWorksAfterASleep()
    {
        int count = 0, step = 0;
        WhileThreadsWork(2, _ => Interlocked.Increment(ref count), () =>
        {
            Thread.Sleep(10);
            MakeSteps(ref step, 500);
        });
    }

    /// <summary>
    /// Another thread has waited for this one, but not for its turn. Returns whether it is faster as soon as it can go on.
    /// </summary>
    public static bool TheOtherOneIsFaster()
    {
        var isAwake = false;
        var step = 0;
        using var signal = new SemaphoreSlim(0);
        var other = Task.Run(() =>
        {
            signal.Wait();
            Volatile.Write(ref isAwake, true);
        });
        Thread.Sleep(10);
        MakeSteps(ref step, 30_000);
        signal.Release();
        MakeSteps(ref step, 100);
        var result = Volatile.Read(ref isAwake);
        other.Wait();
        return result;
    }

    /// <param name="count">How many threads there are. The pool of .NET would start some of them later.</param>
    /// <param name="work">What they do again and again.</param>
    /// <param name="act">They stop as soon as it comes to its end.</param>
    private static void WhileThreadsWork(int count, Action<int> work, Action act)
    {
        var isOver = false;
        var threads = Enumerable.Range(0, count).Select(i => new Thread(() =>
        {
            while (!Volatile.Read(ref isOver))
            {
                work(i);
            }
        })).ToArray();
        Array.ForEach(threads, thread => thread.Start());
        try
        {
            act();
        }
        finally
        {
            Volatile.Write(ref isOver, true);
        }
        Array.ForEach(threads, thread => thread.Join());
    }

    // -----------------------------------------------------------------

    private static bool TryWait(TimeSpan period, ManualResetEvent isOver) => !isOver.WaitOne(period);

    private static void Freely(Action act) => act();

    private static Action<Action> UsingALock()
    {
        var gate = new object();
        return act =>
        {
            lock (gate)
            {
                act();
            }
        };
    }

    private static Action<Action> UsingAWriterLock()
    {
        var gate = new ReaderWriterLockSlim();
        return act =>
        {
            gate.EnterWriteLock();
            act();
            gate.ExitWriteLock();
        };
    }

    private static Action<Action> UsingAMutex()
    {
        var mutex = new Mutex();
        return act =>
        {
            mutex.WaitOne();
            act();
            mutex.ReleaseMutex();
        };
    }

    private static Action<Action> UsingASemaphore()
    {
        var gate = new SemaphoreSlim(1);
        return act =>
        {
            gate.Wait();
            act();
            gate.Release();
        };
    }

    /// <param name="wait">Returns whether to do it once more.</param>
    /// <param name="steps">How many steps it takes before it needs what the others use.</param>
    private static Func<Action, TimeSpan, ManualResetEvent, Task> OnAThread(
        Func<TimeSpan, ManualResetEvent, bool> wait, int steps = 0)
    {
        // Not a variable of the thread itself, because Fray would not care about that.
        var step = 0;
        return (act, period, isOver) => Task.Run(() =>
        {
            while (wait(period, isOver))
            {
                MakeSteps(ref step, steps);
                act();
            }
        });
    }

    /// <summary>Many can ask it at the same time.</summary>
    private sealed class BusyServer : IDisposable
    {
        private readonly Queue<TaskCompletionSource?> _requests = new();
        private readonly Task _task;

        public BusyServer() => _task = Task.Run(() =>
        {
            while (Next() is { } request)
            {
                request.SetResult();
            }
        });

        private TaskCompletionSource? Next()
        {
            lock (_requests)
            {
                while (_requests.Count == 0)
                {
                    Monitor.Wait(_requests);
                }
                return _requests.Dequeue();
            }
        }

        private void Add(TaskCompletionSource? request)
        {
            lock (_requests)
            {
                _requests.Enqueue(request);
                Monitor.Pulse(_requests);
            }
        }

        public Task Ask()
        {
            var request = new TaskCompletionSource();
            Add(request);
            return request.Task;
        }

        public void Dispose()
        {
            Add(null);
            _task.Wait();
        }
    }

    /// <summary>It only does something if somebody asks it to.</summary>
    private sealed class Server : IDisposable
    {
        private readonly SemaphoreSlim _request = new(0), _answer = new(0);
        private readonly Task _task;
        private bool _isOver;

        public Server(Action act) => _task = Task.Run(() =>
        {
            for (_request.Wait(); !Volatile.Read(ref _isOver); _request.Wait())
            {
                act();
                _answer.Release();
            }
        });

        public void Ask()
        {
            _request.Release();
            _answer.Wait();
        }

        public void Dispose()
        {
            Volatile.Write(ref _isOver, true);
            _request.Release();
            _task.Wait();
        }
    }

    private static Func<Action, TimeSpan, ManualResetEvent, Task> WithATimer(Action tick,
        Func<Action, TimeSpan, ManualResetEvent, Task> serve) => async (act, period, isOver) =>
        {
            await using var timer = new Timer(_ => tick(), null, period, period);
            await serve(act, period, isOver);
        };

    private static void MakeSteps(ref int step, int count)
    {
        for (var i = 0; i < count; i++)
        {
            Volatile.Write(ref step, i);
        }
    }

    /// <param name="duration">When everything ends.</param>
    /// <param name="exclusively">What everybody needs for whatever they do.</param>
    /// <param name="serve">Does something again and again after some time.</param>
    /// <param name="steps">How many steps that takes.</param>
    /// <param name="work">What the others do all the time.</param>
    /// <param name="stop">Tells it that everything is over, unless it finds out on its own.</param>
    private static int Count(TimeSpan duration, Action<Action> exclusively,
        Func<Action, TimeSpan, ManualResetEvent, Task> serve, int steps = 0, Action? work = null, Action? stop = null)
    {
        var isOver = false;
        int times = 0, step = 0, total = 0;
        using var end = new ManualResetEvent(false);
        var service = serve(() => exclusively(() =>
        {
            MakeSteps(ref step, steps);
            Interlocked.Increment(ref times);
        }), duration / Times, end);
        work ??= () => exclusively(() => Interlocked.Increment(ref total));
        var workers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            while (!Volatile.Read(ref isOver))
            {
                work();
            }
        })).ToArray();
        Thread.Sleep(duration);
        var result = Volatile.Read(ref times);
        // It may still need an answer.
        end.Set();
        stop?.Invoke();
        service.Wait();
        Volatile.Write(ref isOver, true);
        Task.WaitAll(workers);
        return result;
    }
}
