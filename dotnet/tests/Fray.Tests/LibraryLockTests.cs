using System.Diagnostics;
using Fray.Core;
using Fray.Core.Randomness;
using Fray.Core.Scheduling;
using Fray.TargetLibrary;
using Xunit;
using ThreadState = System.Threading.ThreadState;

namespace Fray.Tests;

/// <summary>Rewritten code that a library calls while it holds a lock of its own. The library is not rewritten.</summary>
public class LibraryLockTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public LibraryLockTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) => Target<Action>(method);

    private TDelegate Target<TDelegate>(string method) where TDelegate : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.LibraryLockTargets")!.GetMethod(method)!.CreateDelegate<TDelegate>();

    private Action Target(string method, string kind)
    {
        var target = Target<Action<string>>(method);
        return () => target(kind);
    }

    private static FrayResult Explore(Action target, SchedulerKind scheduler = SchedulerKind.Random, int iterations = 200,
        int timeoutMs = 60_000) => FrayTestRunner.Run(target, new FrayConfiguration
        {
            Iterations = iterations,
            Seed = 42,
            Scheduler = scheduler,
            IterationTimeoutMs = timeoutMs,
        });

    public static TheoryData<string> Kinds => new()
    {
        "Monitor", "SemaphoreSlim", "Semaphore", "Mutex", "ReaderWriterLockSlim", "AutoResetEvent", "SpinLock", "Task", "Sleep",
    };

    [Theory]
    [InlineData("TwoThreadsShareASingleton")]
    [InlineData("ObjectsNeedEachOther")]
    [InlineData("AMinuteUnderTheLock")]
    [InlineData("OthersHelpUnderTheLock")]
    [InlineData("ReadersGoOnTogether")]
    [InlineData("AStoreHandsOver")]
    [InlineData("SomebodyStillWaitsAtTheEnd")]
    [InlineData("AnExceptionReleasesTheLock")]
    [InlineData("ManyThreads")]
    [InlineData("AFactoryWaitsForAsyncCode")]
    [InlineData("LoopsAndTasksUseTheLibrary")]
    [InlineData("ACollectionUsesTheLibrary")]
    [InlineData("AContextTakesPartInWaits")]
    public void GoesOnWithoutThreadsThatWait(string method)
    {
        foreach (var scheduler in Enum.GetValues<SchedulerKind>())
        {
            var result = Explore(Target(method), scheduler, iterations: method == "ManyThreads" ? 30 : 100);
            Assert.True(result.BugFound == null, $"{scheduler}: {result.ErrorReport}");
            Assert.Equal(0, result.AbortedIterations);
        }
        if (method != "AMinuteUnderTheLock")
        {
            WithoutFray.Run(Target(method));
        }
    }

    /// <summary>Fray lets others go on as soon as the call has reached the code of the test, and only then.</summary>
    [Theory]
    [InlineData("Await")]
    [InlineData("Barrier")]
    [InlineData("Cancel")]
    [InlineData("Channel")]
    [InlineData("Context")]
    [InlineData("DroppedItem")]
    [InlineData("Library")]
    [InlineData("Scheduler")]
    [InlineData("SchedulerOfThePool")]
    [InlineData("Yield")]
    public void ThreadsCanWaitInTheMiddleOfACall(string how)
    {
        var target = Target("ACallLeadsToTheLibrary", how);
        var result = Explore(target, timeoutMs: 5_000);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);
        WithoutFray.Run(target);
    }

    /// <summary>What Fray does before that is another matter.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HandlersOfTimersCanAlsoWait(bool realClocks)
    {
        var result = FrayTestRunner.Run(Target("ATimerUsesTheLibrary"), new FrayConfiguration
        {
            Iterations = 100,
            Seed = 42,
            RealClocks = realClocks,
            IterationTimeoutMs = 20_000,
        });

        Assert.True(result.BugFound == null, result.ErrorReport);
        WithoutFray.Run(Target("ATimerUsesTheLibrary"));
    }

    /// <summary>Nobody waits for such a thread at the end, and it does not go on with the test later.</summary>
    [Theory]
    [InlineData("Monitor", false)]
    [InlineData("SpinLock", false)]
    [InlineData("Undisturbed", false)]
    [InlineData("Monitor", true)]
    [InlineData("Undisturbed", true)]
    public void ThreadsThatNeverGoOnDoNoHarm(string kind, bool duringACall)
    {
        var target = Target<Action<Exclusive, bool, Action<string>>>("OneThreadNeverGetsTheLock");
        var locks = new List<Exclusive>();
        var threads = new List<Thread>();
        var reports = new List<string>();
        void Report(string message)
        {
            lock (reports)
            {
                reports.Add(message);
                if (message == "begin")
                {
                    threads.Add(Thread.CurrentThread);
                }
            }
        }
        var result = Explore(() =>
        {
            locks.Add(Exclusive.With(kind));
            target(locks[^1], duringACall, Report);
        }, iterations: 5, timeoutMs: 5_000);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);
        Assert.Equal(5, threads.Count);

        // Fray interrupts them at the end. If this does not help, they keep on waiting.
        if (kind == "Undisturbed")
        {
            Assert.All(threads, thread => Assert.True(thread.IsAlive, "It does not wait."));
            locks.ForEach(exclusive => exclusive.Exit());
        }
        Assert.All(threads, thread => Assert.True(thread.Join(10_000), "It is still running."));
        Assert.Equal(kind == "Undisturbed" ? 5 : 0, reports.Count(report => report == "got the lock"));
        Assert.DoesNotContain("went on", reports);

        // Fray no longer controls anything here.
        Target("OnlyOneAtATimeWithoutACallback", "Monitor")();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void ALibraryCanUseAnyLock(string kind)
    {
        foreach (var method in new[] { "OnlyOneAtATime", "OnlyOneAtATimeWithoutACallback" })
        {
            var result = Explore(Target(method, kind));
            Assert.True(result.BugFound == null, $"{method}: {result.ErrorReport}");
            Assert.Equal(0, result.AbortedIterations);
            WithoutFray.Run(Target(method, kind));
        }
    }

    [Theory]
    [InlineData("OnlyATokenEndsTheWait")]
    [InlineData("AJoinGivesUp")]
    public void TimePassesWithoutThreadsThatWait(string method)
    {
        // At first, Fray waits for a while in reality as well, because others may need their time.
        var result = Explore(Target(method), iterations: 100, timeoutMs: 2_000);
        Assert.True(result.BugFound == null, result.ErrorReport);
        WithoutFray.RunWithTimeouts(Target(method));
    }

    [Fact]
    public void ALibraryCanGiveUp()
    {
        foreach (var kind in new[] { "Monitor", "SemaphoreSlim" })
        {
            var result = Explore(Target("AnAttemptIsInTime", kind));
            Assert.True(result.BugFound == null, $"{kind}: {result.ErrorReport}");
            WithoutFray.RunWithTimeouts(Target("AnAttemptIsInTime", kind));
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void AnInterruptReachesALibrary(string kind)
    {
        var target = Target("OnlyAnInterruptEndsTheWait", kind);
        var result = Explore(target);
        Assert.True(result.BugFound == null, result.ErrorReport);
        WithoutFray.Run(target);
    }

    [Fact]
    public void ALibraryCanPutOffAnInterrupt()
    {
        var target = Target<Action<Action>>("ALibraryPutsOffAnInterrupt");
        foreach (var milliseconds in new[] { 0, 20 })
        {
            void Call() => Undisturbed.Wait(() => Thread.Sleep(milliseconds));
            var result = Explore(() => target(Call), iterations: 50, timeoutMs: 5_000);
            Assert.True(result.BugFound == null, result.ErrorReport);
            WithoutFray.Run(() => target(Call));
        }
    }

    /// <summary>In the meantime, others go on without the thread.</summary>
    [Fact]
    public void AnInterruptWaitsUntilTheLibraryDoes()
    {
        var target = Target<Action<Action>>("AnInterruptComesTooEarly");
        // On Windows, Thread.Sleep of .NET 11.0.1 can miss an interrupt.
        using var never = new ManualResetEvent(false);
        void Wait() => never.WaitOne();
        var result = Explore(() => target(() =>
        {
            Work(milliseconds: 700);
            Wait();
        }), SchedulerKind.Fifo, iterations: 1, timeoutMs: 5_000);

        Assert.True(result.BugFound == null, result.ErrorReport);
        WithoutFray.Run(() => target(Wait));
    }

    /// <summary>Does not wait in between.</summary>
    private static void Work(int milliseconds) => WorkUntil(() => false, milliseconds);

    private static void WorkUntil(Func<bool> condition, int timeoutMs)
    {
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < timeoutMs && !condition())
        {
            Thread.SpinWait(100);
        }
    }

    /// <summary>If a call takes long, the library most likely waits, but it may also have a lot to do.</summary>
    [Fact]
    public void AThreadHasTheStateOfItsLibrary()
    {
        var stateDuringACall = Target<Func<Action, Action, ThreadState>>("StateDuringACall");
        // The call is not over before somebody has looked.
        IEnumerable<ThreadState> StatesDuring(Action<SemaphoreSlim> call)
        {
            var states = new List<ThreadState>();
            var result = Explore(() =>
            {
                using var hasLooked = new SemaphoreSlim(0);
                states.Add(stateDuringACall(() => call(hasLooked), () => hasLooked.Release()));
            }, iterations: 10, timeoutMs: 5_000);
            Assert.True(result.BugFound == null, result.ErrorReport);
            return states.Distinct().Order();
        }

        Assert.Equal(new[] { ThreadState.Running },
            StatesDuring(hasLooked => WorkUntil(() => hasLooked.CurrentCount > 0, timeoutMs: 10_000)));
        Assert.Equal(new[] { ThreadState.Running, ThreadState.WaitSleepJoin }, StatesDuring(hasLooked => hasLooked.Wait()));
    }

    /// <summary>Whoever waits without a lock could also just wait for something that takes a moment, such as a file.</summary>
    [Fact]
    public void OnlyTheFirstWaitTakesLong()
    {
        const int Iterations = 400;
        var target = Target<Action<string, Action, Action, Action>>("OneThreadWaitsForAnother");

        var result = Explore(() =>
        {
            using var signal = new AutoResetEvent(false);
            target("LazyValue", () => signal.WaitOne(), () => signal.Set(), () => { });
        }, SchedulerKind.Fifo, Iterations);

        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(Iterations, result.Iterations);
        // If it was never less than the first time, they would take twice as long.
        Assert.InRange(result.ElapsedMilliseconds, 0, 20_000);
    }

    /// <summary>Even if the thread does not do anything yet that others notice.</summary>
    [Theory]
    [InlineData("LazyValue")]
    [InlineData("Timers")]
    public void WhoeverHasWaitedWaitsForItsTurn(string first)
    {
        var target = Target<Action<string, Action, Action, Action>>("OneThreadWaitsForAnother");
        var log = new List<string>();
        void Log(string message)
        {
            lock (log)
            {
                log.Add(message);
            }
        }
        var result = Explore(() =>
        {
            log.Clear();
            using var signal = new ManualResetEventSlim();
            target(first, () =>
            {
                Log("wait");
                signal.Wait();
            }, () =>
            {
                signal.Set();
                Work(milliseconds: 5);
                Log("signal");
            }, () => Log("go on"));
            Assert.Equal("go on", log[^1]);
        }, iterations: 100);
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    /// <summary>It does not matter how long this takes as long as the thread gets to Fray from time to time.</summary>
    [Fact]
    public void NobodyGoesOnWithoutAThreadThatWorks()
    {
        var target = Target<Action<Action>>("SomebodyLooksDuringACall");
        var asksFray = Target<Func<bool>>("AsksFray");
        var longestMs = 0.0;
        void Call()
        {
            longestMs = 0;
            var latest = Stopwatch.GetTimestamp();
            for (var i = 0; i < 60; i++)
            {
                Work(milliseconds: 10);
                asksFray();
                var now = Stopwatch.GetTimestamp();
                longestMs = Math.Max(longestMs, Stopwatch.GetElapsedTime(latest, now).TotalMilliseconds);
                latest = now;
            }
        }
        FrayResult result;
        var attempts = 0;
        do
        {
            // Others would go on after a tenth of the time.
            result = Explore(() => target(Call), SchedulerKind.Fifo, iterations: 1, timeoutMs: 2_000);
            attempts++;
        }
        while (longestMs > 100 && attempts < 5); // The machine is busy with something else.
        Assert.True(result.BugFound == null || longestMs > 100, result.ErrorReport);
    }

    /// <summary>Whoever has waited is awake a moment later. Until then, the others could always be faster.</summary>
    [Theory]
    [InlineData("Exit")]
    [InlineData("Return")]
    [InlineData("Interrupt")]
    public void EverybodyCanBeTheFirstAfterAWait(string how)
    {
        var target = Target<Func<string, int>>("WhoIsFirstAfterAWait");
        var results = new int[3];
        var result = Explore(() => results[target(how)]++);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.True(results[1] >= 10 && results[2] >= 10 && results[1] + results[2] == 200, string.Join(", ", results));
    }

    [Fact]
    public void StopsAtAnyStep()
    {
        for (var maxSteps = 1; maxSteps <= 40; maxSteps++)
        {
            var result = FrayTestRunner.Run(Target("TwoThreadsShareASingleton"), new FrayConfiguration
            {
                Iterations = 5,
                Seed = maxSteps,
                MaxScheduledSteps = maxSteps,
                IterationTimeoutMs = 5_000,
            });
            Assert.True(result.BugFound == null, $"{maxSteps} steps: {result.ErrorReport}");
        }
    }

    /// <summary>There is more than one thing that somebody can really wait for.</summary>
    [Fact]
    public void LibrariesCanAlsoAnswerLater()
    {
        var result = FrayTestRunner.Run(Target("AStoreIsFilledAfterAnAnswer"), new FrayConfiguration
        {
            Iterations = 20,
            Seed = 42,
            IterationTimeoutMs = 5_000,
            AllowUncontrolledThreads = true,
        });
        Assert.True(result.BugFound == null, result.ErrorReport);

        var answer = Target<Action<Action>>("AnAnswerComesAfterACall");
        result = Explore(() => answer(() => Thread.Sleep(50)), iterations: 5);
        Assert.True(result.BugFound == null, result.ErrorReport);
        // Fray does not wait for the answer any longer as soon as somebody can go on.
        Assert.InRange(result.ElapsedMilliseconds, 0, 3_000);
    }

    /// <summary>So Fray does not wait for the task before.</summary>
    [Fact]
    public void WhoeverComesBackCanCompleteATask()
    {
        var target = Target<Action<Func<Task>, Action, Action>>("SomebodyCompletesATaskAfterACall");
        void Test()
        {
            var source = new TaskCompletionSource();
            target(() => source.Task, () => Thread.Sleep(300), source.SetResult);
        }

        var result = Explore(Test, iterations: 10);

        Assert.True(result.BugFound == null, result.ErrorReport);
        // The calls take three seconds. Otherwise, there would be five more in each of the executions.
        Assert.InRange(result.ElapsedMilliseconds, 0, 20_000);
        WithoutFray.Run(Test);
    }

    [Fact]
    public void AStaticConstructorCanKeepOthersOut()
    {
        Action TargetFor(Type type) => _fixture.Assembly.GetType("Fray.TargetCode.LibraryLockTargets")!
            .GetMethod("AStaticConstructorTakesSomeTime")!.MakeGenericMethod(type).CreateDelegate<Action>();
        // Only the first execution with each of the types matters.
        foreach (var type in new[] { typeof(sbyte), typeof(short), typeof(int), typeof(long) })
        {
            var result = Explore(TargetFor(type), iterations: 1);
            Assert.True(result.BugFound == null, result.ErrorReport);
            Assert.InRange(result.ElapsedMilliseconds, 0, 4_000);
        }
        WithoutFray.Run(TargetFor(typeof(string)));
    }

    // -----------------------------------------------------------------
    // Libraries that need some time
    // -----------------------------------------------------------------

    /// <summary>No timeout of the test elapses earlier than in reality, and no loop gives up.</summary>
    [Theory]
    [InlineData("Join")]
    [InlineData("Loop")]
    [InlineData("LoopWithYield")]
    [InlineData("LoopWithSleep")]
    [InlineData("LoopWithTimeout")]
    [InlineData("LoopUntilLater")]
    [InlineData("SpinUntil")]
    [InlineData("Timer")]
    public void SlowCallsAreInTime(string how)
    {
        var target = Target<Action<Action, string>>("SomebodyWaitsForASlowCall");
        foreach (var call in new Action[] { () => Thread.Sleep(300), () => SpinWait.SpinUntil(() => false, 300) })
        {
            // A loop does not have to turn all the time, either.
            var result = FrayTestRunner.Run(() => target(call, how),
                new FrayConfiguration { Iterations = 5, Seed = 42, MaxScheduledSteps = 10_000 });
            Assert.True(result.BugFound == null, result.ErrorReport);
            Assert.Equal(0, result.AbortedIterations);
        }
        WithoutFray.RunWithTimeouts(() => target(() => Thread.Sleep(20), how));
    }

    /// <summary>
    /// If a call comes to its end right after somebody else has done something, this can be the reason for it. Then it would
    /// have been in vain to wait for it. But on a machine that is busy, it often only looks like that.
    /// </summary>
    /// <param name="slowCalls">How often it does not look like that before.</param>
    [Theory]
    [InlineData(0, 3)]
    [InlineData(8, 4)]
    public void SomeCoincidencesDoNotMatter(int slowCalls, int coincidences)
    {
        var target = Target<Action<Action, Action>>("TimePassesDuringACall");
        FrayResult result;
        var attempts = 0;
        do
        {
            var iteration = 0;
            result = Explore(() =>
            {
                using var signal = new SemaphoreSlim(0);
                var isCoincidence = iteration >= slowCalls && iteration < slowCalls + coincidences;
                Action call = isCoincidence ? signal.Wait : () => Thread.Sleep(iteration < slowCalls ? 150 : 500);
                target(call, () => signal.Release());
                iteration++;
            }, iterations: slowCalls + coincidences + 1);
            attempts++;
        }
        while (result.BugFound != null && attempts < 3); // There can be more of them than that.
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    /// <summary>
    /// The scheduler prefers the thread that waits in the library. Others also get their turn while it is away, but that is
    /// not enough.
    /// </summary>
    [Fact]
    public void EverybodyGetsOnNextToALibrary()
    {
        var target = Target<Action<Action, Action>>("WaitsAgainAndAgain");
        using var signal = new SemaphoreSlim(0);
        var waits = 0;
        var result = Explore(() => target(() =>
        {
            waits++;
            signal.Wait();
        }, () => signal.Release()), SchedulerKind.Fifo, iterations: 1);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.InRange(waits, 1, 80);
    }

    /// <summary>The loop only takes more steps than it gets.</summary>
    [Fact]
    public void ALoopThatWaitsForALibraryIsNoLivelock()
    {
        var target = Target<Action<Action, string>>("SomebodyWaitsForASlowCall");
        // This is over as soon as the loop is, no matter how busy the machine is.
        var result = FrayTestRunner.Run(() => target(() => Thread.Sleep(20_000), "Loop"), new FrayConfiguration
        {
            Iterations = 1,
            Seed = 42,
            MaxScheduledSteps = 500,
            ReportLivelocks = true,
        });
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(1, result.AbortedIterations);
    }

    /// <summary>In a replay, the same thread is away at the same time, even if the library is faster or slower now.</summary>
    [Theory]
    [InlineData(150, 0)]
    [InlineData(150, 20)]
    [InlineData(0, 150)]
    public void AReplayDoesNotDependOnTheSpeedOfALibrary(int milliseconds, int millisecondsOfReplay)
    {
        var target = Target<Action<Action>>("SomebodyLooksDuringACall");
        var time = milliseconds;
        FindsAndReplays(() => target(() => Thread.Sleep(time)), "Somebody was busy.", prepare: isReplay =>
            time = isReplay ? millisecondsOfReplay : milliseconds);
    }

    /// <summary>The others have to go on at exactly the same place.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(150)]
    [InlineData(300)]
    public void AReplayAlsoRepeatsWhoHasALock(int millisecondsOfReplay)
    {
        var target = Target<Action<Action>>("SomebodyTriesTheLocksDuringACall");
        var time = 0;
        FindsAndReplays(() => target(() => Thread.Sleep(time)), "Somebody was busy.", prepare: isReplay =>
            time = isReplay ? millisecondsOfReplay : 150);
    }

    /// <summary>The others must not go on earlier, either. It does not matter what the library waits for.</summary>
    [Theory]
    [InlineData("SomebodyLooksSoonAfterACall", "It has just done something.", false)]
    [InlineData("SomebodyLooksSoonAfterACall", "It has just done something.", true)]
    [InlineData("TheBugComesRightAfterACall", "This always happens.", false)]
    [InlineData("TheBugComesRightAfterACall", "This always happens.", true)]
    public void AReplayIsMorePatientWithALibrary(string method, string message, bool isLocked)
    {
        var target = Target<Action<Action>>(method);
        var library = Exclusive.With("Monitor");
        var time = 0;
        FindsAndReplays(() => target(() => library.Run(() => Thread.Sleep(time))), message,
            prepare: isReplay =>
            {
                if (isReplay && isLocked)
                {
                    using var hasLock = new ManualResetEventSlim();
                    new Thread(() => library.Run(() =>
                    {
                        hasLock.Set();
                        Thread.Sleep(600);
                    })).Start();
                    hasLock.Wait();
                }
                else if (isReplay)
                {
                    time = 300;
                }
            });
    }

    /// <summary>What Fray has noted down does not matter anymore if the bug is not there anymore, for example.</summary>
    /// <param name="before">If there are more steps before the bug, the replay does not come to the end of the notes.</param>
    [Theory]
    [InlineData("OneThreadAlone", 0)]
    [InlineData("OneThreadAlone", 50)]
    [InlineData("ManyThreads", 0)]
    [InlineData("ManyThreads", 50)]
    public void AReplayOfSomethingElseGoesOnAsUsual(string method, int before)
    {
        var target = Target<Action<Action>>("SomebodyLooksDuringACall");
        var anySteps = Target("OneThreadAlone");
        void Test()
        {
            for (var i = 0; i < before; i++)
            {
                anySteps();
            }
            target(() => Thread.Sleep(150));
        }
        var reports = Directory.CreateTempSubdirectory("fray-");
        try
        {
            var exploration = Find(Test, "Somebody was busy.", SchedulerKind.Random, reports);
            var replay = FrayTestRunner.Run(Target(method), FrayConfiguration.Replay(exploration.ReportPath!));
            Assert.True(replay.BugFound == null, replay.ErrorReport);
            Assert.NotNull(replay.ReplayDivergence);
            // Otherwise, it would only end at the time limit.
            Assert.InRange(replay.ElapsedMilliseconds, 0, 20_000);
        }
        finally
        {
            reports.Delete(recursive: true);
        }
    }

    /// <summary>For example, because the library has cached something.</summary>
    [Theory]
    [InlineData(SchedulerKind.Random)]
    [InlineData(SchedulerKind.Fifo)]
    public void ALibraryCanDoSomethingElseInAReplay(SchedulerKind scheduler)
    {
        var target = Target<Action<Action>>("SomebodyLooksDuringACall");
        var asksFray = Target<Func<bool>>("AsksFray");
        var isLessWork = false;
        FindsAndReplays(() => target(() =>
        {
            for (var i = 0; i < 5 && !isLessWork; i++)
            {
                asksFray();
            }
            Thread.Sleep(isLessWork ? 0 : 150);
        }), "Somebody was busy.", scheduler, prepare: isReplay => isLessWork = isReplay);
    }

    [Fact]
    public void AReplayAlsoRepeatsTheStateOfAThread()
    {
        var stateDuringACall = Target<Func<Action, Action, ThreadState>>("StateDuringACall");
        Action<int> spend = Thread.Sleep;
        FindsAndReplays(() =>
        {
            if (stateDuringACall(() => spend(150), () => { }) == ThreadState.WaitSleepJoin)
            {
                throw new InvalidOperationException("The library waits.");
            }
        }, "The library waits.", prepare: isReplay => spend = isReplay ? Work : Thread.Sleep);
    }

    [Fact]
    public void AReplayDoesNotDependOnStaticConstructors()
    {
        var target = _fixture.Assembly.GetType("Fray.TargetCode.LibraryLockTargets")!
            .GetMethod("AStaticConstructorComesFirst")!;
        // Only the first execution with each of the types runs the constructor. With this scheduler, it finds the bug.
        foreach (var type in new[] { typeof(sbyte), typeof(short), typeof(int), typeof(long) })
        {
            var targetFor = target.MakeGenericMethod(type).CreateDelegate<Action<Action>>();
            FindsAndReplays(() => targetFor(() => Thread.Sleep(150)), "Somebody was busy.", SchedulerKind.Fifo);
        }
    }

    /// <summary>It can also be that only the replay runs one. Nobody may go on any earlier or later because of that.</summary>
    [Theory]
    [InlineData(SchedulerKind.Random)]
    [InlineData(SchedulerKind.Pct)]
    [InlineData(SchedulerKind.Pos)]
    [InlineData(SchedulerKind.Surw)]
    public void AReplayDoesNotDependOnStaticConstructorsNextToALock(SchedulerKind scheduler)
    {
        var target = _fixture.Assembly.GetType("Fray.TargetCode.LibraryLockTargets")!
            .GetMethod("AStaticConstructorRunsNextToALock")!;
        // The constructor has not run yet for any of them.
        var types = new Queue<Type>(typeof(object).Assembly.GetExportedTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false, IsGenericType: false })
            .Select(type => type.MakeArrayType((int)scheduler + 1)));
        var known = types.Dequeue();
        var log = new List<string>();
        var reports = Directory.CreateTempSubdirectory("fray-");

        FrayResult Run(Type type, bool comesFirst, FrayConfiguration configuration)
        {
            log.Clear();
            var targetFor = target.MakeGenericMethod(type).CreateDelegate<Action<bool, Action<string>>>();
            return FrayTestRunner.Run(() => targetFor(comesFirst, message =>
            {
                lock (log)
                {
                    log.Add(message);
                }
            }), configuration);
        }

        void RunsAndReplays(Type type, Type typeOfReplay, bool comesFirst, int seed)
        {
            var original = Run(type, comesFirst,
                new FrayConfiguration { Iterations = 1, Seed = seed, Scheduler = scheduler, ReportDirectory = reports.FullName });
            Assert.Equal("This always happens.", original.BugFound?.Message);
            var originalLog = log.ToList();

            var replay = Run(typeOfReplay, comesFirst, FrayConfiguration.Replay(original.ReportPath!));

            var which = $"seed {seed}, {type.Name} and {typeOfReplay.Name}, {(comesFirst ? "before" : "between")} the locks";
            Assert.True(replay.ReplayDivergence == null, $"{which}: {replay.ReplayDivergence}");
            Assert.Equal("This always happens.", replay.BugFound?.Message);
            // Fray does not know the log, so the order in there can differ.
            Assert.True(originalLog.Order().SequenceEqual(log.Order()),
                $"{which}: {string.Join("; ", originalLog)} and {string.Join("; ", log)}");
        }

        try
        {
            foreach (var comesFirst in new[] { true, false })
            {
                Run(known, comesFirst, new FrayConfiguration { Iterations = 1, Seed = 1 });
                for (var seed = 0; seed < 20; seed++)
                {
                    RunsAndReplays(known, types.Dequeue(), comesFirst, seed);
                    RunsAndReplays(types.Dequeue(), known, comesFirst, seed);
                    RunsAndReplays(types.Dequeue(), types.Dequeue(), comesFirst, seed);
                }
            }
        }
        finally
        {
            reports.Delete(recursive: true);
        }
    }

    [Fact]
    public void AReplayAlsoRepeatsWhatIsNoStep()
    {
        var target = Target<Action<Action, Action<string>>>("EverybodyLooksAroundTheCall");
        var time = 0;
        var log = new List<string>();
        void Test()
        {
            lock (log)
            {
                log.Clear();
            }
            target(() => Thread.Sleep(time), message =>
            {
                lock (log)
                {
                    log.Add(message);
                }
            });
        }
        foreach (var (milliseconds, millisecondsOfReplay) in new[] { (150, 0), (150, 0), (0, 150), (150, 300) })
        {
            List<string>? original = null;
            FindsAndReplays(Test, "This always happens.", prepare: isReplay =>
            {
                original = log.ToList();
                time = isReplay ? millisecondsOfReplay : milliseconds;
            });
            // Fray does not know the log, so the order in there can differ.
            Assert.Equal(original!.Order(), log.Order());
        }
    }

    // -----------------------------------------------------------------
    // Bugs
    // -----------------------------------------------------------------

    private static FrayResult Find(Action target, string message, SchedulerKind scheduler, DirectoryInfo reports)
    {
        var result = FrayTestRunner.Run(target, new FrayConfiguration
        {
            Iterations = 500,
            Seed = 42,
            Scheduler = scheduler,
            ReportDirectory = reports.FullName,
        });
        Assert.True(result.BugFound?.Message == message, $"{scheduler}: {result.ErrorReport}");
        return result;
    }

    private static void FindsAndReplays(Action target, string message, SchedulerKind scheduler = SchedulerKind.Random,
        Action<bool>? prepare = null)
    {
        var reports = Directory.CreateTempSubdirectory("fray-");
        try
        {
            prepare?.Invoke(false);
            var exploration = Find(target, message, scheduler, reports);
            prepare?.Invoke(true);
            var replay = FrayTestRunner.Run(target, FrayConfiguration.Replay(exploration.ReportPath!));
            Assert.True(replay.ReplayDivergence == null, $"{scheduler}: {replay.ReplayDivergence}");
            Assert.Equal(message, replay.BugFound?.Message);
            // No more steps than that, either.
            Assert.Equal(exploration.FailingSchedule!.Select(step => (step.Scheduled, step.Operation)),
                replay.FailingSchedule!.Select(step => (step.Scheduled, step.Operation)));
        }
        finally
        {
            reports.Delete(recursive: true);
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void FindsWhatHappensAfterALock(string kind)
    {
        foreach (var scheduler in new[] { SchedulerKind.Random, SchedulerKind.Pct, SchedulerKind.Pos, SchedulerKind.Surw })
        {
            FindsAndReplays(Target("TwoLibrariesDoNotKnowEachOther", kind), "An update was lost.", scheduler);
            FindsAndReplays(Target("TheOtherOneIsFaster", kind), "The other one was faster.", scheduler);
            FindsAndReplays(Target("TheFirstOneGoesOn", kind), "The first one was faster.", scheduler);
        }
    }

    [Fact]
    public void FindsDeadlocksWithALibrary()
    {
        FindsDeadlock(Target("DeadlockInALog"), timeoutMs: 2_000);
        var former = LetManyThreadsEnd();
        // .NET notices that somebody waits for a lock. So this does not take until the end of the time limit.
        var result = FindsDeadlock(Target("DeadlockWithALibrary", "Monitor"), timeoutMs: 20_000);
        Assert.InRange(result.ElapsedMilliseconds, 0, 12_000);
        GC.KeepAlive(former);
    }

    /// <summary>The threads could also just wait for a server. So Fray gives them as much time as it can.</summary>
    [Fact]
    public void FindsDeadlocksThatDoNotLookLikeOne()
    {
        var result = FindsDeadlock(Target("DeadlockWithALibrary", "SemaphoreSlim"), timeoutMs: 2_000);
        Assert.Contains("Not rewritten: ", result.ErrorReport);
        FindsDeadlock(Target("DeadlockWithALibrary", "SpinLock"), timeoutMs: 2_000);
        var attempts = 0;
        do
        {
            result = FindsDeadlock(Target("DeadlockOfTwoLibraries"), timeoutMs: 2_000);
            attempts++;
        }
        while (result.ErrorReport!.Contains(TooLate) && attempts < 5); // The machine may be busy.
        // There is enough time left to tell what has happened, and to come to an end.
        Assert.DoesNotContain(TooLate, result.ErrorReport);
    }

    private const string TooLate = "did not finish within";

    /// <summary>
    /// Another one is unwound meanwhile, and releases the lock for which the first one had to wait before. This must not
    /// matter to it anymore.
    /// </summary>
    [Theory]
    [InlineData("Monitor")]
    [InlineData("ReadLock")]
    [InlineData("WriteLock")]
    public void AThreadCanWaitInALibraryAfterADeadlock(string kind)
    {
        var target = Target<Action<Action<int>, Action<int>, Action<int>, Action<int>, Action>>("DeadlockWithACleanUp");
        using var signal = new SemaphoreSlim(0);
        var count = 0;
        Thread? waiting = null;
        var couldBeChosen = false;
        void CleanUp()
        {
            if (Interlocked.Increment(ref count) % 2 == 0)
            {
                signal.Release();
                return;
            }
            Volatile.Write(ref waiting, Thread.CurrentThread);
            signal.Wait();
            Thread.Sleep(3);
            Volatile.Write(ref waiting, null);
        }
        var result = FrayTestRunner.Run(() =>
        {
            var monitors = new[] { new object(), new object() };
            var locks = new[] { new FrayReaderWriterLock(), new FrayReaderWriterLock() };
            if (kind == "Monitor")
            {
                target(i => FrayMonitor.Enter(monitors[i]), i => FrayMonitor.Exit(monitors[i]),
                    i => FrayMonitor.Enter(monitors[i]), i => FrayMonitor.Exit(monitors[i]), CleanUp);
            }
            else if (kind == "WriteLock")
            {
                target(i => locks[i].EnterWriteLock(), i => locks[i].ExitWriteLock(),
                    i => locks[i].EnterWriteLock(), i => locks[i].ExitWriteLock(), CleanUp);
            }
            else
            {
                target(i => locks[i].EnterWriteLock(), i => locks[i].ExitWriteLock(),
                    i => locks[i].EnterReadLock(), i => locks[i].ExitReadLock(), CleanUp);
            }
        }, new FrayConfiguration
        {
            Iterations = 150,
            SchedulerFactory = randomness => new WatchedScheduler(randomness, enabled =>
                couldBeChosen |= enabled.Any(thread => thread.Thread == Volatile.Read(ref waiting))),
            Seed = 17,
            ExploreMode = true,
            IterationTimeoutMs = 10_000,
        });
        Assert.True(result.BugFound is DeadlockException, $"{result.BugFound}");
        Assert.Equal(150, result.Iterations);
        Assert.False(couldBeChosen);
    }

    /// <param name="look">Gets the threads that can go on at every step.</param>
    private sealed class WatchedScheduler(IRandomness randomness, Action<IReadOnlyList<ThreadContext>> look) : IScheduler
    {
        private readonly RandomScheduler _scheduler = new(randomness);

        public ThreadContext ScheduleNextOperation(IReadOnlyList<ThreadContext> threads, IReadOnlyCollection<ThreadContext> allThreads)
        {
            look(threads);
            return _scheduler.ScheduleNextOperation(threads, allThreads);
        }

        public IScheduler NextIteration(IRandomness randomness) => new WatchedScheduler(randomness, look);
    }

    /// <summary>As the first request of all, for example.</summary>
    [Fact]
    public void AVerySlowCallIsNoDeadlock()
    {
        var target = Target<Action<Action, string>>("SomebodyWaitsForASlowCall");
        var result = Explore(() => target(() => Thread.Sleep(7_000), "Callback"), iterations: 1);
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    /// <summary>
    /// Until .NET 10, it takes some time afterwards to find out whether anybody has waited for a lock. So Fray does not ask for
    /// that all the time.
    /// </summary>
    /// <returns>To be kept alive. Otherwise, this is over as soon as .NET has collected them.</returns>
    private static List<Thread> LetManyThreadsEnd() => Enumerable.Range(0, 10_000).Select(_ =>
    {
        var thread = new Thread(() => { }, maxStackSize: 256 * 1024);
        thread.Start();
        thread.Join();
        return thread;
    }).ToList();

    /// <summary>Somebody waits for a lock right before.</summary>
    [Fact]
    public void ASlowCallUnderALockIsNoDeadlock()
    {
        var former = LetManyThreadsEnd();
        var target = Target<Action<Action>>("ASlowCallUnderALock");
        FrayResult result;
        long waits;
        var attempts = 0;
        do
        {
            var before = Monitor.LockContentionCount;
            var hasAnybodyWaited = false;
            result = FrayTestRunner.Run(() => target(() =>
            {
                hasAnybodyWaited = Monitor.LockContentionCount > before;
                Thread.Sleep(3_000);
            }), new FrayConfiguration
            {
                Iterations = 1,
                Scheduler = SchedulerKind.Fifo,
                IterationTimeoutMs = 8_000,
            });
            Assert.True(hasAnybodyWaited);
            waits = Monitor.LockContentionCount - before;
            attempts++;
        }
        while (result.BugFound != null && waits > 1 && attempts < 5); // Somebody else has waited as well, such as another test.
        GC.KeepAlive(former);
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    /// <summary>
    /// .NET counts how often threads wait for locks, but does not tell which ones. Others can do so as well, for example those
    /// of a test that runs at the same time.
    /// </summary>
    [Fact]
    public void SomebodyElseCanWaitForALock()
    {
        var target = Target<Action<Action, string>>("SomebodyWaitsForASlowCall");
        FrayResult result;
        var attempts = 0;
        do
        {
            result = FrayTestRunner.Run(() => target(() =>
            {
                LetSomebodyWaitForALock();
                // Even if the machine is busy, Fray has a look at the thread before it begins to wait.
                Work(milliseconds: 250);
                Thread.Sleep(3_000);
            }, "Callback"), new FrayConfiguration
            {
                Iterations = 1,
                IterationTimeoutMs = 8_000,
                AllowUncontrolledThreads = true,
            });
            attempts++;
        }
        while (result.BugFound != null && attempts < 5); // Another test may do the same at just the wrong moment.
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    private static void LetSomebodyWaitForALock()
    {
        var gate = new object();
        var before = Monitor.LockContentionCount;
        lock (gate)
        {
            new Thread(() =>
            {
                lock (gate)
                {
                }
            }).Start();
            while (Monitor.LockContentionCount == before)
            {
                Thread.SpinWait(100);
            }
        }
    }

    private static FrayResult FindsDeadlock(Action target, int timeoutMs)
    {
        var result = Explore(target, iterations: 500, timeoutMs: timeoutMs);
        Assert.True(result.BugFound is DeadlockException, $"{result.BugFound}");
        Assert.Contains(", in code that Fray does not control", result.ErrorReport);
        Assert.Contains("Libraries can hold locks while they call the test.", result.ErrorReport);
        return result;
    }
}
