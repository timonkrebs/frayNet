using System.Diagnostics;
using Fray.Core;
using Fray.Interception;
using Fray.TargetLibrary;
using Mono.Cecil;
using Mono.Cecil.Cil;
using System.Threading.Channels;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code that waits for tasks of .NET, which is not rewritten.</summary>
public class LibraryTaskTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public LibraryTaskTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private Action Target(string method) => Target<Action>(method);

    private TDelegate Target<TDelegate>(string method) where TDelegate : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.LibraryTaskTargets")!.GetMethod(method)!.CreateDelegate<TDelegate>();

    // .NET reads files on other threads. This assembly was not rewritten, so its code could run there as well.
    private static FrayResult Explore(Action target, int iterations = 200) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = iterations, Seed = 42, AllowUncontrolledThreads = true });

    private static void BehavesLikeInDotNet(Action target, int iterations = 200)
    {
        var result = Explore(target, iterations);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(target);
    }

    [Theory]
    [InlineData("EveryWayToWaitForAnAnswer")]
    [InlineData("AnAnswerKeepsItsFailure")]
    [InlineData("AnAnswerCanBeCanceled")]
    [InlineData("AnAnswerTakesTooLong")]
    [InlineData("AReaderWaitsForItsStream")]
    [InlineData("ItemsArriveOneAfterTheOther")]
    [InlineData("LibrariesGoOnElsewhere")]
    [InlineData("LibrariesGoOnAtOnce")]
    [InlineData("ALibraryAndASchedulerWaitForTheTest")]
    public void ControlsLibrariesThatWaitForTheTest(string method)
    {
        // Notices all other threads. If they called the test, it would not be under control.
        var result = FrayTestRunner.Run(Target(method), new FrayConfiguration { Iterations = 200, Seed = 42 });
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(Target(method));
    }

    [Theory]
    [InlineData("ReadsWhatItHasWritten")]
    [InlineData("TalksToItself")]
    [InlineData("AFileIsFasterThanASecond")]
    [InlineData("ASecondIsEnoughForAFile")]
    [InlineData("AsksWhetherAFileIsThere")]
    [InlineData("NoLetterGetsLost")]
    [InlineData("ALetterIsOnlyForOne")]
    [InlineData("SeesAtOnceThatALetterHasArrived")]
    [InlineData("WaitingForALetterHasNoSideEffects")]
    [InlineData("OpensLettersElsewhere")]
    public void WaitsForWhatHappensElsewhere(string method) => BehavesLikeInDotNet(Target(method), iterations: 50);

    /// <summary>What a library waits for does not need any real time if only the test can do it, or nobody.</summary>
    [Theory]
    [InlineData("AnAnswerTakesTenSeconds")]
    [InlineData("ALibraryGoesOnInTheTest")]
    [InlineData("ItemsTakeTenSeconds")]
    [InlineData("ALibraryEnumeratesTheTest")]
    [InlineData("ALibraryReadsAChannel")]
    [InlineData("ALibraryAwaitsASource")]
    [InlineData("SleepsAfterItHasReplacedAMailbox")]
    public void DoesNotWaitForItself(string method)
    {
        var result = Explore(Target(method), iterations: 20);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.InRange(result.ElapsedMilliseconds, 0, 20_000);
    }

    /// <summary>Not every time, or it would take as long as a file may take at most.</summary>
    [Fact]
    public void LosesPatienceWithWhatNeverHappens()
    {
        var sleeps = Target("SleepsWhileAServerWaits");
        var times = new List<double>();
        var result = Explore(() =>
        {
            var start = Stopwatch.GetTimestamp();
            sleeps();
            times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }, iterations: 200);
        Assert.True(result.BugFound == null, result.ErrorReport);
        // With endless patience, each of them would take more than 50 milliseconds. Now, it should be about 5.
        Assert.InRange(times.Order().ElementAt(times.Count / 4), 0, 45);

        WithoutFray.Run(sleeps);
    }

    [Fact]
    public void LibrariesCanWaitForTheTest()
    {
        var waits = Target<Action<Func<Func<Task>, Task<Exception?>>>>("ALibraryWaitsForTheTest");
        Task<Exception?> Catch(Func<Task> code) => Record.ExceptionAsync(code)!;
        BehavesLikeInDotNet(() => waits(Catch));
    }

    /// <summary>
    /// Something can already be over when the library returns. If it had to wait for that, this is just luck. A
    /// replay has the same luck.
    /// </summary>
    [Theory]
    [InlineData(true, "It has taken longer.")]
    [InlineData(false, "It is already over.")]
    public void LibrariesCanBeFastOrSlow(bool assumed, string message)
    {
        static async Task WaitForAMoment() => await Task.Delay(1);
        var isSlow = false;
        Task Start()
        {
            var end = WaitForAMoment();
            _ = isSlow || SpinWait.SpinUntil(() => end.IsCompleted, 5_000);
            return end;
        }
        var assumes = Target<Action<Func<Task>, bool>>("AssumesHowLongItTakes");
        FindsAndReplays(() => assumes(Start, assumed), message, prepare: (_, isReplay) => isSlow = isReplay);
        var assumesForLetters = Target<Action<bool>>("AssumesHowLongALetterTakes");
        FindsAndReplays(() => assumesForLetters(assumed), message);
    }

    [Fact]
    public void LibrariesDoNotAlwaysHaveToWait()
    {
        static async IAsyncEnumerable<int> FailBefore()
        {
            await Task.CompletedTask;
            yield return int.Parse("one");
        }
        static async IAsyncEnumerable<int> FailAfter()
        {
            try
            {
                yield return 1;
            }
            finally
            {
                await Task.CompletedTask;
                _ = int.Parse("one");
            }
        }
        BehavesLikeInDotNet(() => Target<Action<Func<Task>, bool>>("AssumesHowLongItTakes")(() => Task.CompletedTask, true));
        var fails = Target<Action<Func<IAsyncEnumerable<int>>, Func<IAsyncEnumerable<int>>>>("SeesAtOnceThatALibraryFails");
        BehavesLikeInDotNet(() => fails(FailBefore, FailAfter));
    }

    [Fact]
    public void LibrariesCanReturnTheSameTaskAgain()
    {
        static async Task WaitForAMoment() => await Task.Yield();
        var looks = Target<Action<Func<Task>>>("NothingStartsAgain");
        BehavesLikeInDotNet(() =>
        {
            var task = WaitForAMoment();
            looks(() => task);
        });
    }

    /// <summary>The others do not have to wait for that.</summary>
    [Fact]
    public void LibrariesCanEndWhileOthersAreAtWork()
    {
        var works = Target<Action<Func<Task>>>("WorksInTheMeantime");
        Assert.Equal("The other thread is still at work.", Explore(() => works(() => Task.Delay(1))).BugFound?.Message);
    }

    /// <summary>As long as nobody asks for the task, the test does not wait. So it has to do that later.</summary>
    [Fact]
    public void LibrariesGetTheTimeThatHasPassed()
    {
        static Task Start() => Task.Delay(200);
        var waits = Target<Action<Func<Task>>>("WaitsForASecond");
        BehavesLikeInDotNet(() => waits(Start), iterations: 5);
    }

    /// <summary>First, it waits for the test. From then on, Fray has to wait for the library.</summary>
    [Fact]
    public void LibrariesCanTakeSomeTimeAfterwards()
    {
        static async Task GoOn(ValueTask<int> signal)
        {
            await signal;
            await Task.Delay(100);
        }
        var waits = Target<Action<Func<ValueTask<int>, Task>>>("WaitsForASecondAfterTheSignal");
        BehavesLikeInDotNet(() => waits(GoOn), iterations: 5);
    }

    [Fact]
    public void ALibraryDoesNotHideADeadlock()
    {
        var result = Explore(Target("ALibraryCountsTheTicks"));
        Assert.IsType<DeadlockException>(result.BugFound);
    }

    /// <summary>Only the library knows how long it waits for something that the test does not do.</summary>
    [Theory]
    [InlineData(50, 5)]
    [InlineData(1500, 1)]
    public void LibrariesCanGiveUp(int milliseconds, int iterations)
    {
        async Task<bool> WaitFor(Task task) => await Task.WhenAny(task, Task.Delay(milliseconds)) == task;
        var waits = Target<Action<Func<Task, Task<bool>>>>("ALibraryGivesUp");
        BehavesLikeInDotNet(() => waits(WaitFor), iterations);
    }

    /// <summary>Whoever waits right at the beginning has as much time as everybody else.</summary>
    [Fact]
    public void LibrariesCanTakeTheirTimeAtTheBeginning()
    {
        static async Task<bool> WaitFor(Task task) => await Task.WhenAny(task, Task.Delay(1)) == task;
        var waits = Target<Action<Func<Task, Task<bool>>>>("ALibraryGivesUp");
        for (var i = 0; i < 300; i++)
        {
            var result = Explore(() => waits(WaitFor), iterations: 1);
            Assert.True(result.BugFound == null, result.ErrorReport);
        }
    }

    /// <summary>This does not mean that code of the test runs there.</summary>
    [Fact]
    public void OtherThreadsCanCompleteTasks()
    {
        static ValueTask<int> Answer()
        {
            var answer = new TaskCompletionSource<int>();
            new Thread(() => answer.SetResult(1)).UnsafeStart();
            return new ValueTask<int>(answer.Task);
        }
        var adds = Target<Action<Func<ValueTask<int>>>>("AddsUpAnswers");
        var result = FrayTestRunner.Run(() => adds(Answer), new FrayConfiguration { Seed = 42 });
        Assert.Equal("An answer is missing.", result.BugFound?.Message);
        Assert.DoesNotContain("Fray does not control", result.ErrorReport);
    }

    /// <summary>Wherever the library calls the rest of the method, that runs under Fray's control.</summary>
    [Fact]
    public void LibrariesCanHaveAwaiters()
    {
        var counts = Target<Action<Func<Awaitable>, bool>>("CountsAfterAwaiting");
        void GoOnElsewhere() =>
            counts(() => new Awaitable(continuation => ThreadPool.QueueUserWorkItem(_ => continuation())), false);
        BehavesLikeInDotNet(() => counts(() => new Awaitable(), true));
        Assert.Equal("Both have waited.", Explore(GoOnElsewhere).BugFound?.Message);
    }

    /// <summary>Nobody could repeat at which moment that happens.</summary>
    [Fact]
    public void SaysThatItDoesNotNoticeWhenAnotherThreadCancels()
    {
        var waits = Target<Action<CancellationToken, Action>>("WaitsUntilItIsCanceled");
        void Wait()
        {
            using var source = new CancellationTokenSource();
            waits(source.Token, () =>
            {
                var thread = new Thread(source.Cancel);
                thread.Start();
                thread.Join(); // For real.
            });
        }
        var result = Explore(Wait, iterations: 1);
        Assert.IsType<DeadlockException>(result.BugFound);
        Assert.Contains("A thread that Fray does not control has canceled a CancellationToken.", result.ErrorReport);

        WithoutFray.Run(Wait);
    }

    [Fact]
    public void LibrariesCanCancelAfterSomeTime()
    {
        // This code is not rewritten.
        static CancellationToken Start(int milliseconds) => new CancellationTokenSource(milliseconds).Token;
        var sleeps = Target<Action<Func<int, CancellationToken>>>("SleepsUntilTheTimeIsUp");
        BehavesLikeInDotNet(() => sleeps(Start));
        var notices = Target<Action<Func<int, CancellationToken[]>>>("EveryWayToNoticeATimeout");
        BehavesLikeInDotNet(() => notices(milliseconds => new[] { Start(milliseconds) }), iterations: 50);
    }

    [Fact]
    public void LibrariesCanChangeTheirTimeouts()
    {
        var change = Target<Action<CancellationToken, Action<int>>>("TimeoutsCanChange");
        // .NET has different kinds of linked sources for one, two or more tokens.
        foreach (var others in new[] { 0, 1, 2 })
        {
            var result = Explore(() => Change(others));
            Assert.True(result.BugFound == null, result.ErrorReport);
            Assert.Equal(0, result.AbortedIterations);
        }
        WithoutFray.Run(() => Change(0));

        void Change(int others)
        {
            using var source = new CancellationTokenSource();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                Enumerable.Range(0, others).Select(_ => new CancellationTokenSource().Token).Append(source.Token).ToArray());
            // Enough until Fray stops the real timer, even on a busy machine.
            source.CancelAfter(500);
            change(linked.Token, source.CancelAfter);
        }
    }

    [Fact]
    public void TimeoutsDoNotDependOnTheSpeedOfTheMachine()
    {
        var works = Target<Action<CancellationToken, Action>>("WorksHard");
        var result = Explore(() =>
        {
            using var source = new CancellationTokenSource(500);
            works(source.Token, () => Thread.Sleep(1000)); // For real.
        }, iterations: 1);
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void LibrariesKnowWhetherATimeoutHasElapsed()
    {
        var finish = Target<Action<CancellationToken, Func<bool>>>("FinishesInTime");
        var bug = Explore(() =>
        {
            using var source = new CancellationTokenSource(200);
            finish(source.Token, source.TryReset);
        }).BugFound;
        Assert.Equal("It has taken too long.", bug?.Message);
    }

    /// <summary>Otherwise, time could pass for something that Fray does not know about.</summary>
    [Theory]
    [InlineData("New", 1)]
    [InlineData("Known", 0)]
    public void LearnsOfNewTasksAndTokensAtOnce(string kind, int hooks)
    {
        static bool IsHook(Instruction instruction) => instruction.Operand is MethodReference
        {
            DeclaringType.Name: nameof(TaskHooks) or nameof(CancellationTokenHooks),
        };
        using var assembly = AssemblyDefinition.ReadAssembly(_fixture.Assembly.Location);
        var type = assembly.MainModule.GetType("Fray.TargetCode.ReturnedTaskTargets").NestedTypes.Single(t => t.Name == kind);
        Assert.All(type.Methods, method => Assert.True(method.Body.Instructions.Count(IsHook) == hooks, method.Name));
    }

    /// <summary>Even if the disk or the network takes more or less time than before.</summary>
    [Theory]
    [InlineData("AsksTwice")]
    [InlineData("AssumesThatTheAnswerIsThere")]
    [InlineData("AssumesThatAFileIsFaster")]
    [InlineData("AssumesThatFilesKeepTheirOrder")]
    [InlineData("AddsUpTheLengthsOfFiles")]
    public void RepeatsWhatItHasFound(string method)
    {
        var reports = Directory.CreateTempSubdirectory("fray-");
        try
        {
            for (var seed = 0; seed < 10; seed++)
            {
                var exploration = FrayTestRunner.Run(Target(method), new FrayConfiguration
                {
                    Iterations = 1000,
                    Seed = seed,
                    ReportDirectory = reports.FullName,
                    AllowUncontrolledThreads = true,
                });
                var configuration = FrayConfiguration.Replay(exploration.ReportPath!);
                configuration.AllowUncontrolledThreads = true;
                var replay = FrayTestRunner.Run(Target(method), configuration);
                Assert.Equal(exploration.BugFound!.Message, replay.BugFound?.Message);
                Assert.True(replay.ReplayDivergence == null, replay.ReplayDivergence);
            }
        }
        finally
        {
            reports.Delete(recursive: true);
        }
    }

    /// <summary>A replay does the same even if everything is already there this time, or not yet.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RepeatsHowFastALibraryWas(bool isFast)
    {
        static async Task<int> AnswerLater()
        {
            await Task.Delay(1);
            return 1;
        }
        ValueTask<int> AnswerFromChannel()
        {
            var channel = Channel.CreateUnbounded<int>();
            var answer = channel.Reader.ReadAsync();
            _ = Task.Run(() => channel.Writer.TryWrite(1));
            SpinWait.SpinUntil(() => !isFast || answer.IsCompleted);
            return answer;
        }
        // .NET always returns the same task for such a result.
        ValueTask<int> Answer() => new(isFast ? Task.FromResult(1) : AnswerLater());
        var adds = Target<Action<Func<ValueTask<int>>>>("AddsUpAnswers");
        var reports = Directory.CreateTempSubdirectory("fray-");
        try
        {
            foreach (var answer in new[] { Answer, AnswerFromChannel, () => isFast ? new ValueTask<int>(1) : AnswerFromChannel() })
            {
                for (var seed = 0; seed < 10; seed++)
                {
                    var exploration = FrayTestRunner.Run(() => adds(answer), new FrayConfiguration
                    {
                        Seed = seed,
                        ReportDirectory = reports.FullName,
                        AllowUncontrolledThreads = true,
                    });
                    isFast = !isFast;
                    var configuration = FrayConfiguration.Replay(exploration.ReportPath!);
                    configuration.AllowUncontrolledThreads = true;
                    var replay = FrayTestRunner.Run(() => adds(answer), configuration);
                    isFast = !isFast;
                    Assert.Equal(exploration.BugFound!.Message, replay.BugFound?.Message);
                    Assert.True(replay.ReplayDivergence == null, replay.ReplayDivergence);
                }
            }
        }
        finally
        {
            reports.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(1, "There are 2 letters.")]
    [InlineData(2, "There are 1 letters.")]
    public void FindsEveryResultOfALibrary(int assumed, string message)
    {
        var assumes = Target<Action<int>>("AssumesHowManyLettersAreThere");
        FindsAndReplays(() => assumes(assumed), message);
    }

    /// <summary>The scheduler decides what the test sees, no matter how fast the library is.</summary>
    [Theory]
    [InlineData(true, false, "There is no letter.")]
    [InlineData(true, true, "There is no letter.")]
    [InlineData(false, false, "There is a letter.")]
    [InlineData(false, true, "There is a letter.")]
    public void AReplayFindsTheSameResultOfALibrary(bool isThere, bool triesToOpenIt, string message)
    {
        var delayMs = 0;
        var assumes = Target<Action<bool, bool, int, Action>>("AssumesWhetherALetterIsThere");
        FindsAndReplays(() => assumes(isThere, triesToOpenIt, delayMs, () => Thread.Sleep(5)), message,
            prepare: (seed, isReplay) => delayMs = seed % 2 == 0 == isReplay ? 10 : 0);
    }

    /// <param name="prepare">Gets the seed, and whether what follows is a replay.</param>
    private static void FindsAndReplays(Action target, string message, Action<int, bool>? prepare = null)
    {
        var reports = Directory.CreateTempSubdirectory("fray-");
        try
        {
            for (var seed = 0; seed < 5; seed++)
            {
                prepare?.Invoke(seed, false);
                var exploration = FrayTestRunner.Run(target, new FrayConfiguration
                {
                    Seed = seed,
                    ReportDirectory = reports.FullName,
                    AllowUncontrolledThreads = true,
                });
                Assert.Equal(message, exploration.BugFound?.Message);
                prepare?.Invoke(seed, true);
                var configuration = FrayConfiguration.Replay(exploration.ReportPath!);
                configuration.AllowUncontrolledThreads = true;
                var replay = FrayTestRunner.Run(target, configuration);
                Assert.Equal(exploration.BugFound!.Message, replay.BugFound?.Message);
                Assert.True(replay.ReplayDivergence == null, replay.ReplayDivergence);
            }
        }
        finally
        {
            reports.Delete(recursive: true);
        }
    }

    [Fact]
    public void ALibraryDecidesHowLongAResultIsValid()
    {
        static async IAsyncEnumerable<int> CountAfter(Task start)
        {
            await start;
            for (var i = 0; i < 2; i++)
            {
                await Task.Yield();
                yield return i;
            }
        }
        var looks = Target<Action<Func<Task, IAsyncEnumerable<int>>>>("LooksAtAnItemTooLate");
        BehavesLikeInDotNet(() => looks(CountAfter), iterations: 50);
    }

    [Theory]
    [InlineData("AsksTwice", "One answer would have been enough.")]
    [InlineData("AssumesThatTheAnswerIsThere", "The answer has not arrived yet.")]
    [InlineData("AssumesThatAFileIsFaster", "It has taken longer.")]
    [InlineData("AssumesThatFilesKeepTheirOrder", "The second one was faster.")]
    [InlineData("AddsUpTheLengthsOfFiles", "A file is missing.")]
    public void FindsBugs(string method, string message)
    {
        var bug = Explore(Target(method)).BugFound;
        Assert.Contains(message, (bug is AggregateException { InnerException: { } inner } ? inner : bug)?.Message);
    }

    [Theory]
    [InlineData("NobodyAnswers")]
    [InlineData("NobodyConnects")]
    [InlineData("NobodyWrites")]
    [InlineData("NobodyWritesAnyLetters")]
    [InlineData("NobodyWritesToTheOldMailbox")]
    public void FindsDeadlocks(string method)
    {
        var result = Explore(Target(method), iterations: 1);
        Assert.IsType<DeadlockException>(result.BugFound);
        static string DoesNotControl(string name) =>
            $"Fray does not control {name}, but the test waits for it. If this only takes longer than 5 seconds, it is a false alarm.";
        // Since .NET 11, its async methods do not have a state machine.
        var hasNames = Environment.Version.Major < 11;
        var hint = method switch
        {
            "NobodyAnswers" => $"The test and {(hasNames ? "HttpClient.GetStringAsyncCore" : "a Task<string>")} wait for each other. If " +
                               "a library gives up after more than 5 seconds, this is a false alarm.",
            "NobodyConnects" => DoesNotControl(hasNames ? "TcpListener.AcceptTcpClientAsync" : "a Task<TcpClient>"),
            "NobodyWrites" => DoesNotControl("a value task of Mailbox"),
            "NobodyWritesAnyLetters" => DoesNotControl("Inbox.TakeAllAsync"),
            // Only the threads of the test can do it, or nobody.
            _ => null,
        };
        Assert.Equal(hint, result.ErrorReport!.Split('\n').SingleOrDefault(line => line.Contains("5 seconds")));
    }

    /// <summary>Nobody would learn who waits for what if the execution just ran out of time.</summary>
    [Theory]
    [InlineData("NobodyAnswers")]
    [InlineData("NobodyConnects")]
    public void ReportsDeadlocksInTime(string method)
    {
        var result = FrayTestRunner.Run(Target(method), new FrayConfiguration
        {
            Iterations = 1,
            Seed = 42,
            IterationTimeoutMs = 3_000,
            AllowUncontrolledThreads = true,
        });
        Assert.IsType<DeadlockException>(result.BugFound);
    }
}
