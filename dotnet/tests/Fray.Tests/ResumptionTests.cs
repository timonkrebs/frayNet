using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>After an <c>await</c>, rewritten code goes on where it does so in .NET.</summary>
public class ResumptionTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public ResumptionTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) => Target<Action>(method);

    private TDelegate Target<TDelegate>(string method) where TDelegate : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.ResumptionTargets")!.GetMethod(method)!.CreateDelegate<TDelegate>();

    private static FrayResult Explore(Action target, int iterations = 200, bool allowUncontrolledThreads = false) =>
        FrayTestRunner.Run(target, new FrayConfiguration
        {
            Iterations = iterations, Seed = 42, AllowUncontrolledThreads = allowUncontrolledThreads,
        });

    private static void BehavesLikeInDotNet(Action target, int iterations, bool allowUncontrolledThreads = false)
    {
        var result = Explore(target, iterations, allowUncontrolledThreads);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(target);
    }

    // Most of them contain many small programs.
    [Theory]
    [InlineData("WhoeverCompletesATaskRunsTheMethod", 20)]
    [InlineData("SomeTasksDoNotRunTheMethod", 20)]
    [InlineData("SomebodyElseCompletesACombination", 20)]
    [InlineData("OnlyTheFirstMethodRunsThere", 200)]
    [InlineData("TheOrderStaysTheSame", 200)]
    [InlineData("AWaitingThreadDoesNotDependOnTheMethod", 200)]
    [InlineData("ADelayDoesNotInterruptOthers", 50)]
    [InlineData("ACanceledTaskDoesNotRunTheMethod", 50)]
    [InlineData("ItIsTooLateToRunThere", 100)]
    [InlineData("CombinationsAreNeverLate", 500)]
    [InlineData("OneThreadRunsManyMethodsInARow", 3)]
    [InlineData("AContextOnlyRunsItsOwnMethods", 20)]
    [InlineData("ASchedulerOnlyRunsItsOwnMethods", 20)]
    [InlineData("TheMethodDoesNotBelongToItsCaller", 100)]
    [InlineData("ASourceDoesNotLookAtTheCaller", 20)]
    [InlineData("AChannelOnlyRunsTheMethodIfItMay", 20)]
    [InlineData("AReaderDoesNotRunTheWriter", 20)]
    [InlineData("AChannelOnlyLooksForTheContextOfTheMethod", 20)]
    [InlineData("OthersUseAChannelAtItsEnd", 200)]
    [InlineData("AMethodCancelsTheNextOne", 200)]
    [InlineData("AClosedChannelRunsOneMethodAfterTheOther", 20)]
    [InlineData("LeavesItsLockFirst", 200)]
    [InlineData("ReliesOnTheConsumer", 200)]
    public void GoesOnWhereDotNetDoes(string method, int iterations) => BehavesLikeInDotNet(Target(method), iterations);

    // -----------------------------------------------------------------
    // Libraries: the following methods are part of this assembly, which was not rewritten.
    // -----------------------------------------------------------------

    private volatile bool _usesThreadPool;

    private void GoOn() => _usesThreadPool |= Thread.CurrentThread.IsThreadPoolThread;

    private async Task Follow(Task task)
    {
        await task;
        GoOn();
    }

    private async Task Follow(ValueTask<int> task)
    {
        await task;
        GoOn();
    }

    private static Task FollowElsewhere(Task task)
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        task.ContinueWith(_ => source.SetResult(), TaskContinuationOptions.ExecuteSynchronously);
        return source.Task;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<int> FollowWithSource(Task task)
    {
        await task;
        GoOn();
        return 1;
    }

    private async IAsyncEnumerable<int> ItemsAfter(Task task)
    {
        await task;
        GoOn();
        yield return 1;
    }

    private void DoesNotDependOnALibrary(Action target, int iterations)
    {
        var result = Explore(target, iterations, allowUncontrolledThreads: true);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);
        Assert.False(_usesThreadPool, "Fray does not control the library.");

        WithoutFray.Run(target);
        _usesThreadPool = false;
    }

    [Fact]
    public void ALibraryDoesNotChangeThat()
    {
        var isInBetween = Target<Action<Func<Task, Task>>>("ALibraryIsInBetween");
        DoesNotDependOnALibrary(() => isInBetween(Follow), iterations: 100);

        var isMoreCareful = Target<Action<Func<Task, Task>>>("ALibraryIsMoreCareful");
        DoesNotDependOnALibrary(() => isMoreCareful(FollowElsewhere), iterations: 50);

        var awaitsAValueTask = Target<Action<Func<ValueTask<int>, Task>>>("ALibraryAwaitsAValueTask");
        DoesNotDependOnALibrary(() => awaitsAValueTask(Follow), iterations: 50);

        var awaitsTheSameTask = Target<Action<Func<Task, Task>>>("ALibraryAwaitsTheSameTask");
        DoesNotDependOnALibrary(() => awaitsTheSameTask(Follow), iterations: 100);

        var takesTheMethodAlong = Target<Action<Func<Task, Action, Task>>>("ALibraryTakesTheMethodAlong");
        DoesNotDependOnALibrary(() => takesTheMethodAlong((task, then) => Await(task, returns: true, then)), iterations: 20);

        var hasSource = Target<Action<Func<Task, ValueTask<int>>>>("ALibraryHasASource");
        DoesNotDependOnALibrary(() => hasSource(FollowWithSource), iterations: 50);

        var hasItems = Target<Action<Func<Task, IAsyncEnumerable<int>>>>("ALibraryHasItems");
        DoesNotDependOnALibrary(() => hasItems(ItemsAfter), iterations: 50);
    }

    /// <summary>Calls the action once it is flushed.</summary>
    private sealed class FlushedStream : MemoryStream
    {
        private readonly Task _flush;
        private readonly Action _closed;

        public FlushedStream(Task flush, Action closed) => (_flush, _closed) = (flush, closed);

        public override Task FlushAsync(CancellationToken cancellationToken) => _flush;

        protected override void Dispose(bool disposing)
        {
            _closed();
            base.Dispose(disposing);
        }
    }

    /// <param name="returns">Whether to go on in the current context.</param>
    private static async Task Await(Task task, bool returns, Action then)
    {
        await task.ConfigureAwait(returns);
        then();
    }

    private static Task Register(Task task, bool returns, bool flowsLocals, Action then)
    {
        var end = new TaskCompletionSource();
        void GoOn()
        {
            then();
            end.SetResult();
        }
        var awaiter = task.ConfigureAwait(returns).GetAwaiter();
        if (flowsLocals)
        {
            awaiter.OnCompleted(GoOn);
        }
        else
        {
            awaiter.UnsafeOnCompleted(GoOn);
        }
        return end.Task;
    }

    [Theory]
    [InlineData("await")]
    [InlineData("WhenAny")]
    [InlineData("OnCompleted")]
    [InlineData("UnsafeOnCompleted")]
    [InlineData("DisposeAsync")]
    public void ALibraryGoesOnWhereDotNetDoes(string method)
    {
        Task Wait(Task task, bool returns, Action then) => method switch
        {
            "await" => Await(task, returns, then),
            "WhenAny" => Await(Task.WhenAny(task, Task.Delay(Timeout.Infinite)), returns, then),
            "OnCompleted" => Register(task, returns, flowsLocals: true, then),
            "UnsafeOnCompleted" => Register(task, returns, flowsLocals: false, then),
            _ => new StreamWriter(new FlushedStream(task, then)).DisposeAsync().AsTask(),
        };
        Func<Task, Action, Task> WaitAndGoOn(bool returns) => (task, then) => Wait(task, returns, () =>
        {
            GoOn();
            then();
        });
        void Run(string name, bool returns)
        {
            var target = Target<Action<Func<Task, Action, Task>>>(name);
            DoesNotDependOnALibrary(() => target(WaitAndGoOn(returns)), iterations: 10);
        }

        Run("ALibraryWaitsForTheTest", returns: false);
        if (method != "WhenAny")
        {
            // Every WhenAny returns a task of its own.
            Run("ALibraryIsNotTheOnlyOne", returns: false);
        }
        if (method != "DisposeAsync")
        {
            Run("ALibraryReturnsToTheTest", returns: true);
            Run("ALibraryKeepsItsTurn", returns: true);

            var runsALibrary = Target<Action<Func<Task, Action, Task>, bool>>("SomebodyElseRunsALibrary");
            DoesNotDependOnALibrary(() => runsALibrary(WaitAndGoOn(returns: true), method == "WhenAny"), iterations: 10);
        }
        if (method != "UnsafeOnCompleted")
        {
            Run("ALibraryHasValuesOfItsOwn", returns: false);
            Run("ALibraryHasValuesOfItsOwn", returns: true);
        }
    }

    /// <summary>The limit is lower than that of .NET, so that a replay does not depend on the size of the stack.</summary>
    [Fact]
    public void OnlySomeMethodsRunWithinEachOther()
    {
        var target = Target<Func<int, int, int>>("ManyMethodsRunWithinEachOther");
        void ExpectCount(int bytes, int stackSize, int min, int max)
        {
            var counts = new List<int>();
            BehavesLikeInDotNet(() => counts.Add(target(bytes, stackSize)), iterations: 3);
            Assert.All(counts.Take(3), count => Assert.InRange(count, min, max));
        }

        ExpectCount(bytes: 16, stackSize: 0, min: 100, max: 100);
        ExpectCount(bytes: 64 * 1024, stackSize: 1536 * 1024, min: 1, max: 99);
    }

    [Fact]
    public void ALibraryMayBeginToWaitWhenTheTestIsOver()
    {
        var isLate = Target<Action<Func<ValueTask<int>, Task>>>("ALibraryIsLate");
        BehavesLikeInDotNet(() => isLate(Follow), iterations: 200, allowUncontrolledThreads: true);
    }

    /// <summary>Runs its tasks when somebody wants it to.</summary>
    private sealed class LateScheduler : TaskScheduler
    {
        private readonly ConcurrentQueue<Task> _tasks = new();

        protected override void QueueTask(Task task) => _tasks.Enqueue(task);

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        protected override IEnumerable<Task> GetScheduledTasks() => _tasks;

        public void Run()
        {
            while (_tasks.TryDequeue(out var task))
            {
                TryExecuteTask(task);
            }
        }
    }

    /// <summary>A library with a scheduler of its own does not have to be in step with the test.</summary>
    [Fact]
    public void ALibraryMayGoOnWhenTheTestIsOver()
    {
        var isNotImportant = Target<Action<Action<Task>>>("ALibraryIsNotImportant");
        var scheduler = new LateScheduler();
        var ends = 0;
        var result = Explore(() => isNotImportant(task =>
        {
            Task.Factory.StartNew(() => Await(task, returns: true, () => ends++), CancellationToken.None,
                TaskCreationOptions.None, scheduler);
            // In the second execution, the first one goes on.
            scheduler.Run();
        }), iterations: 2, allowUncontrolledThreads: true);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(1, ends);

        scheduler.Run();
        Assert.Equal(2, ends);
    }

    private sealed class LateContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<Action> _posted = new();

        public override void Post(SendOrPostCallback d, object? state) => _posted.Enqueue(() => d(state));

        public void Run()
        {
            while (_posted.TryDequeue(out var action))
            {
                action();
            }
        }
    }

    /// <summary>A static field can keep a method alive that has not come to its end.</summary>
    [Theory]
    [InlineData("a thread")]
    [InlineData("a thread that Fray does not control")]
    [InlineData("a context")]
    public void NothingGoesOnInTheNextExecution(string by)
    {
        var isLate = Target<Func<SynchronizationContext?, Action, Action>>("AMethodIsLate");
        var context = by == "a context" ? new LateContext() : null;
        Action? complete = null;
        var goesOn = false;
        var result = FrayTestRunner.Run(() =>
        {
            if (context != null)
            {
                context.Run();
            }
            else if (by == "a thread")
            {
                complete?.Invoke();
            }
            else if (complete != null)
            {
                var thread = new Thread(() => complete());
                thread.Start();
                thread.Join();
                SpinWait.SpinUntil(() => goesOn, 50);
            }
            complete = isLate(context, () => goesOn = true);
            if (context != null)
            {
                complete();
            }
        }, new FrayConfiguration
        {
            Iterations = 3, AbortThreadsAfterMainExit = context == null, AllowUncontrolledThreads = true,
        });
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(3, result.Iterations);
        Assert.False(goesOn, "The method goes on, although its execution has ended.");
    }

    /// <summary>One that Fray does not know. In a deadlock, nobody waits for it forever.</summary>
    private sealed class ForeignLock
    {
        private readonly object _gate = new();

        public void Run(Action action)
        {
            Assert.True(Monitor.TryEnter(_gate, 5000), "Somebody still holds the lock.");
            try
            {
                action();
            }
            finally
            {
                Monitor.Exit(_gate);
            }
        }

        public void Use() => Run(() => { });
    }

    /// <summary>In .NET, this would be a deadlock.</summary>
    /// <param name="isMethod">Whether the library holds the lock at the end of an async method.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NothingRunsUnderALockOfALibrary(bool isMethod)
    {
        var holds = Target<Action<Task, Action, Action>>("ALibraryHoldsALock");
        var result = Explore(() =>
        {
            var gate = new ForeignLock();
            var start = new TaskCompletionSource<int>();
            var source = new TaskCompletionSource();
            void CompleteUnderLock() => gate.Run(source.SetResult);
            async Task CompleteLater()
            {
                await start.Task;
                CompleteUnderLock();
            }

            _ = isMethod ? CompleteLater() : null;
            holds(source.Task, isMethod ? () => start.SetResult(1) : CompleteUnderLock, gate.Use);
        }, iterations: 20, allowUncontrolledThreads: true);
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void NothingRunsUnderALockWhileALibraryGoesOnElsewhere()
    {
        var holds = Target<Action<Func<Task, Action, Task>, Action, Action>>("ALibraryHoldsALockMeanwhile");
        var result = Explore(() =>
        {
            var gate = new ForeignLock();
            var source = new TaskCompletionSource();
            holds((task, then) => Task.WhenAny(Await(task, returns: false, then), source.Task),
                () => gate.Run(source.SetResult), gate.Use);
        }, iterations: 20, allowUncontrolledThreads: true);
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void ALibraryMayBeginToWaitUnderItsLock()
    {
        var calls = Target<Action<Func<ValueTask<int>, Task>>>("TwoThreadsCallALibrary");
        BehavesLikeInDotNet(() =>
        {
            var gate = new ForeignLock();
            calls(task =>
            {
                Task? end = null;
                gate.Run(() => end = Follow(task));
                return end!;
            });
        }, iterations: 200, allowUncontrolledThreads: true);
    }

    /// <summary>There is no use in waiting for the library in the meantime.</summary>
    [Fact]
    public void ALibraryThatNeedsTheTestDoesNotTakeRealTime()
    {
        var needs = Target<Action<Func<Task, Action, Task>>>("ALibraryNeedsTheTestForTenSeconds");
        var result = Explore(() => needs((task, then) => Await(task, returns: false, then)), iterations: 10,
            allowUncontrolledThreads: true);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.InRange(result.ElapsedMilliseconds, 0, 10_000);
    }

    private static void Finds(Func<string> target, params string[] expected)
    {
        var found = new HashSet<string>();
        var result = Explore(() => found.Add(target()), iterations: 500);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(expected, found.Order());
    }

    [Theory]
    [InlineData("a task")]
    [InlineData("a source")]
    [InlineData("a channel")]
    public void FindsEveryoneWhoCanRunAMethod(string awaited)
    {
        var who = Target<Func<string, string>>("WhoRunsTheMethod");
        Finds(() => who(awaited), "another thread", "the caller", "whoever completes the task");
    }

    [Theory]
    [InlineData("the end")]
    [InlineData("an item")]
    [InlineData("whether there is an item")]
    public void FindsWhatHappensBetweenTwoMethods(string first)
    {
        var cancels = Target<Func<string, bool, string>>("SomebodyCancelsTheSecondMethod");
        Finds(() => cancels(first, true), "canceled", "closed");
    }

    [Fact]
    public void FindsWhatHappensBetweenTwoWaitingReaders()
    {
        var looks = Target<Func<string>>("TheFirstMethodLooksAtTheSecond");
        Finds(looks, "can read", "is still waiting");
    }

    /// <summary>Since .NET 10, whoever writes decides about all at once.</summary>
    [Fact]
    public void FindsWhatHappensBetweenTwoMethodsOnlyInOldVersions()
    {
        var cancels = Target<Func<string, bool, string>>("SomebodyCancelsTheSecondMethod");
        Finds(() => cancels("whether there is an item", false),
            Environment.Version.Major >= 10 ? new[] { "can read" } : new[] { "can read", "canceled" });
    }

    [Theory]
    [InlineData("CompletesATaskUnderItsLock")]
    [InlineData("WritesUnderItsLock")]
    public void FindsDeadlocks(string method)
    {
        var result = Explore(Target(method));
        Assert.IsType<DeadlockException>(result.BugFound);
        Assert.Equal(1, result.Iterations);
    }

    [Theory]
    [InlineData("EnumeratesThoseThatWait", "Collection was modified; enumeration operation may not execute.")]
    [InlineData("CompletesATaskTooEarly", "There is no answer yet.")]
    public void FindsBugsThatAlwaysHappen(string method, string message)
    {
        Assert.Equal(message, Explore(Target(method), iterations: 1).BugFound?.Message);

        Assert.Equal(message, Assert.Throws<InvalidOperationException>(() => WithoutFray.Run(Target(method))).Message);
    }

    [Theory]
    [InlineData("FailsWithinTheCompletion")]
    [InlineData("FailsWhereItsSchedulerWantsIt")]
    public void FindsFailuresThatNobodyCatches(string method)
    {
        var result = Explore(Target(method));
        Assert.Equal("Nobody can catch this.", Assert.IsType<FormatException>(result.BugFound).Message);
    }

    // -----------------------------------------------------------------
    // Reports
    // -----------------------------------------------------------------

    private static string[] SuspendedMethods(FrayResult result) =>
        result.ErrorReport!.Split('\n').Where(line => line.Contains("suspended", StringComparison.OrdinalIgnoreCase)).ToArray();

    [Fact]
    public void ReportsWhatTheMethodsWaitFor()
    {
        var waits = Target<Action<int>>("WaitsForEachOther");
        var result = Explore(() => waits(0));
        Assert.IsType<DeadlockException>(result.BugFound);
        Assert.Collection(SuspendedMethods(result),
            first => Assert.StartsWith("Suspended method: ResumptionTargets.WaitsForEachOther", first),
            second => Assert.StartsWith("Suspended method: ResumptionTargets.WaitsForEachOther", second));
        Assert.DoesNotContain("false alarm", result.ErrorReport);

        result = Explore(Target("WaitsForASource"));
        Assert.StartsWith("Suspended method: ResumptionTargets.WaitsForASource", Assert.Single(SuspendedMethods(result)));

        result = Explore(() => waits(20));
        Assert.Equal("2 more methods are suspended.", SuspendedMethods(result)[^1]);
        Assert.Equal(21, SuspendedMethods(result).Length);
    }

    [Fact]
    public void ReportsThatSomebodyElseMayHelp()
    {
        var result = Explore(Target("WaitsForAChannel"));
        Assert.IsType<DeadlockException>(result.BugFound);
        Assert.Contains("this is a false alarm.", result.ErrorReport);
    }

    // -----------------------------------------------------------------
    // The end of an execution
    // -----------------------------------------------------------------

    /// <summary>In the end, only the main thread can still do anything.</summary>
    [Theory]
    [InlineData("GetsStuckWithinTheCompletion", "consumer", "producer")]
    [InlineData("GetsStuckOnAnotherThread")]
    [InlineData("GetsStuckInItsContext")]
    [InlineData("CompletesEverythingInTheEnd", "end")]
    public void NothingGoesOnAfterADeadlock(string method, params string[] expected)
    {
        var target = Target<Action<Action<string>>>(method);
        var log = new List<string>();
        var result = Explore(() => target(log.Add), allowUncontrolledThreads: true);
        Assert.IsType<DeadlockException>(result.BugFound);
        Assert.Equal(1, result.Iterations);
        Assert.Equal(expected, log);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WaitsForMethodsLikeForThreads(bool abortThreads)
    {
        var leavesBehind = Target<Action<int, Action>>("LeavesAMethodBehind");
        var ends = 0;
        FrayResult Run(int delay) => FrayTestRunner.Run(() => leavesBehind(delay, () => ends++),
            new FrayConfiguration { Iterations = 20, Seed = 42, AbortThreadsAfterMainExit = abortThreads });

        var result = Run(delay: 10_000);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(abortThreads ? 0 : 20, ends);

        result = Run(delay: 0);
        if (abortThreads)
        {
            Assert.True(result.BugFound == null, result.ErrorReport);
        }
        else
        {
            Assert.IsType<DeadlockException>(result.BugFound);
            Assert.StartsWith("Suspended method: ResumptionTargets.LeavesAMethodBehind", Assert.Single(SuspendedMethods(result)));
        }
    }

    /// <summary>What the method has been waiting for has happened.</summary>
    [Theory]
    [InlineData("AContextForgetsAMethod")]
    [InlineData("ASourceRunsAMethod")]
    public void OnlyWaitsForMethodsThatWaitThemselves(string method)
    {
        var result = FrayTestRunner.Run(Target(method),
            new FrayConfiguration { Iterations = 50, Seed = 42, AbortThreadsAfterMainExit = false });
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    /// <summary>The library waits for the test, not the other way around.</summary>
    [Theory]
    [InlineData("a channel")]
    [InlineData("a source")]
    public void DoesNotBlameALibrary(string awaited)
    {
        var forgets = Target<Action<string, Func<ValueTask<int>, Task>>>("AContextForgetsALibrary");
        var result = Explore(() => forgets(awaited, Follow), allowUncontrolledThreads: true);
        Assert.IsType<DeadlockException>(result.BugFound);
        Assert.DoesNotContain("Fray does not control", result.ErrorReport);
    }

    /// <summary>What an execution has left behind does not go on in a later one, or after all of them.</summary>
    [Fact]
    public void MethodsDoNotOutliveTheirExecution()
    {
        var leavesBehind = Target<Func<Action, Action>>("LeavesTwoMethodsBehind");
        var ends = 0;
        void Count() => Interlocked.Increment(ref ends);
        var goOn = new List<Action>();
        var result = Explore(() =>
        {
            goOn.Add(leavesBehind(Count));
            if (goOn.Count == 2)
            {
                goOn[0]();
            }
        }, iterations: 2);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, ends);

        goOn[1]();
        // Whatever the thread pool had got before has come to an end then.
        using var isOver = new CountdownEvent(100);
        for (var i = 0; i < isOver.InitialCount; i++)
        {
            ThreadPool.QueueUserWorkItem(_ => isOver.Signal());
        }
        isOver.Wait();
        Assert.Equal(0, ends);
    }

    /// <summary>Fray controls neither the thread nor what goes on because of it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SomebodyElseCanLetMethodsGoOn(bool allowUncontrolledThreads)
    {
        var target = Target<Action<Action<Action>, Action>>("SomebodyElseCompletesWhatItAwaits");
        using var ends = new CountdownEvent(2);
        void RunElsewhere(Action action)
        {
            ends.Reset();
            var thread = new Thread(() => action());
            thread.Start();
            Assert.True(ends.Wait(10_000), "Something does not go on.");
            thread.Join();
        }

        var result = Explore(() => target(RunElsewhere, () => ends.Signal()), iterations: 5, allowUncontrolledThreads);
        if (allowUncontrolledThreads)
        {
            Assert.True(result.BugFound == null, result.ErrorReport);
        }
        else
        {
            Assert.IsType<UncontrolledThreadException>(result.BugFound);
        }
    }

    /// <summary>They still go on where they want to.</summary>
    [Fact]
    public void SomebodyElseCanLetMethodsReturn()
    {
        var target = Target<Action<Action<Action>, Action<string>>>("SomebodyElseLetsMethodsReturn");
        BehavesLikeInDotNet(() =>
        {
            var places = new ConcurrentQueue<string>();
            target(action =>
            {
                new Thread(() => action()).Start();
                SpinWait.SpinUntil(() => places.Count == 2, 10_000);
            }, places.Enqueue);
            Assert.Equal(new[] { "where its context wants it", "where its scheduler wants it" }, places.Order());
        }, iterations: 5, allowUncontrolledThreads: true);
    }

    /// <summary>.NET still knows everything that has ever waited for the task.</summary>
    [Fact]
    public void ForgetsEarlierExecutions()
    {
        var awaits = Target<Action<TaskCompletionSource, bool>>("AwaitsASharedTask");
        var source = new TaskCompletionSource();
        var executions = 0;
        var result = Explore(() => awaits(source, ++executions == 3), iterations: 3);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.True(source.Task.IsCompleted);
    }

    // -----------------------------------------------------------------
    // Replays
    // -----------------------------------------------------------------

    [Theory]
    [InlineData(SchedulerKind.Random)]
    [InlineData(SchedulerKind.Pct)]
    [InlineData(SchedulerKind.Pos)]
    [InlineData(SchedulerKind.Surw)]
    public void RepeatsWhoHasRunTheMethod(SchedulerKind scheduler)
    {
        var who = Target<Func<string, string>>("WhoRunsTheMethod");
        foreach (var expected in new[] { "another thread", "the caller", "whoever completes the task" })
        {
            var reports = Directory.CreateTempSubdirectory("fray-resumption-");
            try
            {
                void Fail()
                {
                    var runs = who("a task");
                    if (runs == expected)
                    {
                        throw new InvalidOperationException(runs);
                    }
                }
                var exploration = FrayTestRunner.Run(Fail, new FrayConfiguration
                {
                    Iterations = 1000, Seed = 42, Scheduler = scheduler, ReportDirectory = reports.FullName,
                });
                Assert.Equal(expected, exploration.BugFound?.Message);

                var replay = FrayTestRunner.Run(Fail, FrayConfiguration.Replay(exploration.ReportPath!));
                Assert.Equal(expected, replay.BugFound?.Message);
                Assert.True(replay.ReplayDivergence == null, replay.ReplayDivergence);
            }
            finally
            {
                reports.Delete(recursive: true);
            }
        }
    }
}
