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
    public void WaitsForWhatHappensElsewhere(string method) => BehavesLikeInDotNet(Target(method), iterations: 50);

    /// <summary>What a library waits for does not need any real time if only the test can do it.</summary>
    [Theory]
    [InlineData("AnAnswerTakesTenSeconds")]
    [InlineData("ALibraryGoesOnInTheTest")]
    [InlineData("ItemsTakeTenSeconds")]
    [InlineData("ALibraryEnumeratesTheTest")]
    [InlineData("ALibraryReadsAChannel")]
    [InlineData("ALibraryAwaitsASource")]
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

    /// <summary>Even if the library is done before the test can look, this is just luck.</summary>
    [Fact]
    public void LibrariesAreNotAlwaysFast()
    {
        static async Task WaitForAMoment() => await Task.Delay(1);
        static Task Start()
        {
            var end = WaitForAMoment();
            SpinWait.SpinUntil(() => end.IsCompleted);
            return end;
        }
        var assumes = Target<Action<Func<Task>>>("AssumesThatItIsFast");
        Assert.Equal("It has taken longer.", Explore(() => assumes(Start)).BugFound?.Message);
        Assert.Null(Explore(() => assumes(() => Task.CompletedTask)).BugFound);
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
    [Fact]
    public void LibrariesCanGiveUp()
    {
        static async Task<bool> WaitFor(Task task) => await Task.WhenAny(task, Task.Delay(50)) == task;
        var waits = Target<Action<Func<Task, Task<bool>>>>("ALibraryGivesUp");
        BehavesLikeInDotNet(() => waits(WaitFor), iterations: 5);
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
        var counts = Target<Action<Func<Awaitable>>>("CountsAfterAwaiting");
        void GoOnElsewhere() => counts(() => new Awaitable(continuation => ThreadPool.QueueUserWorkItem(_ => continuation())));
        BehavesLikeInDotNet(() => counts(() => new Awaitable()));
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

    /// <summary>The scheduler decides which result the test gets, no matter how fast the library is.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void AReplayFindsTheSameResultOfALibrary(int letters)
    {
        var delays = new[] { 0, 10 };
        var assumes = Target<Action<Mailbox, int, Action>>("AssumesHowManyLettersAreThere");
        void Run() => assumes(new Mailbox { DelayMs = delays[0] }, letters, () => Thread.Sleep(5));
        var reports = Directory.CreateTempSubdirectory("fray-");
        try
        {
            for (var seed = 0; seed < 10; seed++)
            {
                var exploration = FrayTestRunner.Run(Run, new FrayConfiguration
                {
                    Seed = seed,
                    ReportDirectory = reports.FullName,
                    AllowUncontrolledThreads = true,
                });
                Assert.Equal($"There are {3 - letters} letters.", exploration.BugFound?.Message);
                Array.Reverse(delays);
                var configuration = FrayConfiguration.Replay(exploration.ReportPath!);
                configuration.AllowUncontrolledThreads = true;
                var replay = FrayTestRunner.Run(Run, configuration);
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
    public void FindsDeadlocks(string method)
    {
        var result = Explore(Target(method), iterations: 1);
        Assert.IsType<DeadlockException>(result.BugFound);
        var name = method switch
        {
            "NobodyConnects" => Environment.Version.Major >= 11 ? "a Task<TcpClient>" : "TcpListener.AcceptTcpClientAsync",
            "NobodyWrites" => "a value task of Mailbox",
            // Only the threads of the test can do it.
            _ => null,
        };
        Assert.Equal(name == null
            ? null
            : $"Fray does not control {name}, but the test waits for it. If this only takes longer than 5 seconds, it is a false alarm.",
            result.ErrorReport!.Split('\n').FirstOrDefault(line => line.StartsWith("Fray does not control")));
    }
}
