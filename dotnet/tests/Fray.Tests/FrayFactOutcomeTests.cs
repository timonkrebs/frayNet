using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using Fray.Core;
using Fray.Core.Operations;
using Fray.Interception;
using Fray.Xunit;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Fray.Tests;

/// <summary>
/// What xUnit gets to see from a <c>[FrayFact]</c>: a test that fails, or that
/// could not check anything, must not pass. Runs the methods of
/// <see cref="FrayFactTargets"/> through the real discovery and execution.
/// </summary>
public class FrayFactOutcomeTests
{
    [Theory]
    [InlineData(nameof(FrayFactTargets.AsyncVoid), "async void")]
    [InlineData(nameof(FrayFactTargets.Iterator), "IEnumerable<int>")]
    [InlineData(nameof(FrayFactTargets.AsyncIterator), "IAsyncEnumerable<int>")]
    public async Task BodyThatMayReturnBeforeItIsDoneIsRejected(string target, string reason)
    {
        var failure = await Fails(target);

        Assert.Equal(typeof(NotSupportedException).FullName, failure.ExceptionTypes[0]);
        Assert.Contains(reason, failure.Messages[0]);
    }

    [Fact]
    public async Task FailureNamesTheSeedThatFindsItAgain()
    {
        var failure = await Fails(nameof(FrayFactTargets.LostUpdate));

        Assert.Equal(typeof(FrayBugFoundException).FullName, failure.ExceptionTypes[0]);
        Assert.Contains("Lost update", failure.Messages[0]);
        var headline = Regex.Match(failure.Messages[0], @"after (\d+) iteration\(s\) with Seed = (\d+):");
        Assert.True(headline.Success, failure.Messages[0]);

        var again = FrayTestRunner.Run(new FrayFactTargets().LostUpdate, new FrayConfiguration
        {
            Iterations = 500,
            Seed = int.Parse(headline.Groups[2].Value),
        });
        Assert.NotNull(again.BugFound);
        Assert.Equal(int.Parse(headline.Groups[1].Value), again.Iterations);
    }

    [Theory]
    [InlineData(nameof(FrayFactTargets.EndlessLoop))]
    [InlineData(nameof(FrayFactTargets.EndlessLoopInAThread))]
    [InlineData(nameof(FrayFactTargets.EndlessLoopAfterALostUpdate))]
    public async Task EndlessLoopFailsAndIsLocated(string target)
    {
        var failure = await Fails(target);

        Assert.Equal(typeof(FrayBugFoundException).FullName, failure.ExceptionTypes[0]);
        Assert.Equal(typeof(LivenessException).FullName, failure.ExceptionTypes[1]);
        Assert.Contains($"{FrayFactTargets.StepLimit} scheduling steps", failure.Messages[0]);
        Assert.Contains(target, failure.Messages[0]);
    }

    [Theory]
    [InlineData(nameof(FrayFactTargets.SpinWaitWithoutAnyExploration))]
    [InlineData(nameof(FrayFactTargets.SpinWaitForASleepingThread))]
    public async Task SpinWaitEnds(string target) => await Passes(target);

    [Fact]
    public async Task TestThatNeverGetsToItsEndFails()
    {
        // The program is correct, so no bug may be claimed. But whatever
        // comes after the loop was never executed.
        var failure = await Fails(nameof(FrayFactTargets.SpinWaitForATimeout));

        Assert.Equal(typeof(InvalidOperationException).FullName, failure.ExceptionTypes[0]);
        Assert.Contains("None of the 3 iterations", failure.Messages[0]);
    }

    [Fact]
    public async Task SingleCutOffIterationsAreOnlyMentioned()
    {
        var passed = await Passes(nameof(FrayFactTargets.SpinWaitForATimeoutInSomeIterations));

        Assert.Matches(@"cut off \d+ of 20 iterations", passed.Output);
    }

    [Fact]
    public async Task TimeoutLimitsTheTimeOfAnIteration()
    {
        var failure = await Fails(nameof(FrayFactTargets.WaitsForSomethingReal));
        FrayFactTargets.Something.Set();

        Assert.Contains($"did not finish within {FrayFactTargets.TimeLimit}ms", failure.Messages[0]);
    }

    [Fact]
    public async Task UncontrolledThreadFailsUnlessItIsAllowed()
    {
        var failure = await Fails(nameof(FrayFactTargets.PlainThread));
        Assert.Equal(typeof(UncontrolledThreadException).FullName, Assert.Single(failure.ExceptionTypes));

        await Passes(nameof(FrayFactTargets.AllowedPlainThread));
    }

    /// <summary>It is no bug if somebody forgets to rewrite the code.</summary>
    [Fact]
    public async Task AsyncTestFailsUnlessItIsRewritten()
    {
        var failure = await Fails(nameof(FrayFactTargets.PlainAsyncCode));
        Assert.StartsWith("Fray cannot check this test.", failure.Messages[0]);
        Assert.Contains("the assembly Fray.Tests was not rewritten with fray-rewrite.", failure.Messages[0]);

        await Passes(nameof(FrayFactTargets.AllowedPlainAsyncCode));
    }

    [Fact]
    public async Task CollectionRaceFailsUnlessItIsAllowed()
    {
        var failure = await Fails(nameof(FrayFactTargets.CollectionRace));
        Assert.Contains("Two threads use the same List<int> at the same time", failure.Messages[0]);

        await Passes(nameof(FrayFactTargets.AllowedCollectionRace));
    }

    [Fact]
    public async Task ClocksShowTheTimeOfTheTestUnlessTheyHaveToBeReal()
    {
        var failure = await Fails(nameof(FrayFactTargets.LooksAtTheClock));
        Assert.Contains("An hour has passed.", failure.Messages[0]);

        await Passes(nameof(FrayFactTargets.LooksAtTheRealClock));
    }

    [Fact]
    public async Task SavedFailureCanBeReplayed()
    {
        try
        {
            var failure = await Fails(nameof(FrayFactTargets.SavesItsFailure));
            Assert.Contains(Path.GetFullPath(FrayFactTargets.SavedFailure), failure.Messages[0]);

            var replayed = await Fails(nameof(FrayFactTargets.ReplaysTheFailure));
            Assert.Equal(typeof(FrayBugFoundException).FullName, replayed.ExceptionTypes[0]);
            Assert.Contains("Always fails", replayed.Messages[0]);
            Assert.DoesNotContain("did not follow", replayed.Messages[0]);

            await Passes(nameof(FrayFactTargets.ReplaysFixedCode));

            // Passing would claim that the recorded schedule is fine now.
            foreach (var target in new[] { nameof(FrayFactTargets.ReplaysOtherCode), nameof(FrayFactTargets.ReplaysShorterCode) })
            {
                var diverged = await Fails(target);
                Assert.Contains("did not follow the recorded schedule", diverged.Messages[0]);
            }
        }
        finally
        {
            DeleteReports();
        }
    }

    [Fact]
    public async Task AnyNameWillDoToSaveAFailure()
    {
        const string name = "works for 1/2?";
        var type = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Dynamic"), AssemblyBuilderAccess.Run)
            .DefineDynamicModule("Dynamic").DefineType("Dynamic.Tests", TypeAttributes.Public);
        var method = type.DefineMethod(name, MethodAttributes.Public);
        method.GetILGenerator().ThrowException(typeof(InvalidOperationException));
        var fact = typeof(FrayFactAttribute);
        method.SetCustomAttribute(new CustomAttributeBuilder(fact.GetConstructor(Type.EmptyTypes)!, Array.Empty<object>(),
            new[] { fact.GetProperty(nameof(FrayFactAttribute.ReportDirectory))! }, new object[] { FrayFactTargets.Reports }));
        try
        {
            var failure = Assert.IsAssignableFrom<ITestFailed>(await Run(Discover(type.CreateType(), name)));

            var report = Assert.Single(Directory.GetDirectories(FrayFactTargets.Reports));
            Assert.StartsWith("Dynamic.Tests.works for 1_2", Path.GetFileName(report));
            Assert.Contains(Path.GetFullPath(Path.Combine(report, "recording_0")), failure.Messages[0]);
        }
        finally
        {
            DeleteReports();
        }
    }

    private static void DeleteReports()
    {
        if (Directory.Exists(FrayFactTargets.Reports))
        {
            Directory.Delete(FrayFactTargets.Reports, recursive: true);
        }
    }

    private static async Task<ITestFailed> Fails(string target)
    {
        var result = await Run(target);
        return Assert.IsAssignableFrom<ITestFailed>(result);
    }

    private static async Task<ITestPassed> Passes(string target)
    {
        var result = await Run(target);
        Assert.True(result is ITestPassed, (result as ITestFailed)?.Messages[0]);
        return (ITestPassed)result;
    }

    /// <summary>Some runners hand over discovered tests in serialized form.</summary>
    private static Task<ITestResultMessage> Run(string target) => Run(SerializationHelper.Deserialize<IXunitTestCase>(
        SerializationHelper.Serialize(Discover(typeof(FrayFactTargets), target))));

    private static IXunitTestCase Discover(Type targets, string target)
    {
        var type = Reflector.Wrap(targets);
        var testClass = new TestClass(new TestCollection(new TestAssembly(type.Assembly), null, "targets"), type);
        var testMethod = new TestMethod(testClass, type.GetMethod(target, includePrivateMethod: false));
        var attribute = testMethod.Method.GetCustomAttributes(typeof(FrayFactAttribute)).Single();
        return new FrayFactDiscoverer(new NullMessageSink())
            .Discover(new DefaultOptions(), testMethod, attribute)
            .Single();
    }

    private static async Task<ITestResultMessage> Run(IXunitTestCase testCase)
    {
        using var results = new ResultRecorder();
        await testCase.RunAsync(new NullMessageSink(), results, Array.Empty<object>(),
            new ExceptionAggregator(), new CancellationTokenSource());
        return Assert.Single(results.Messages);
    }

    private sealed class DefaultOptions : ITestFrameworkDiscoveryOptions
    {
        public TValue GetValue<TValue>(string name) => default!;

        public void SetValue<TValue>(string name, TValue value) { }
    }

    private sealed class ResultRecorder : IMessageBus
    {
        public List<ITestResultMessage> Messages { get; } = new();

        public bool QueueMessage(IMessageSinkMessage message)
        {
            if (message is ITestResultMessage result)
            {
                Messages.Add(result);
            }
            return true;
        }

        public void Dispose() { }
    }
}

#pragma warning disable xUnit1000 // Internal, so that xUnit does not run these tests on its own.
#pragma warning disable xUnit1028 // Unsupported return types are the point.
#pragma warning disable CS1998 // This body does not need to await anything.
internal class FrayFactTargets
{
    public const int StepLimit = 300;

    // Relative to the working directory of the test process.
    public const string Reports = "frayfact-reports";
    public const string SavedFailure = Reports + "/Fray.Tests.FrayFactTargets." + nameof(SavesItsFailure) + "/recording_0";

    [FrayFact(Iterations = 1)]
    public async void AsyncVoid()
    {
        await Task.Yield();
        Fail();
    }

    [FrayFact(Iterations = 1)]
    public IEnumerable<int> Iterator()
    {
        Fail();
        yield return 1;
    }

    [FrayFact(Iterations = 1)]
    public async IAsyncEnumerable<int> AsyncIterator()
    {
        Fail();
        yield return 1;
    }

    [FrayFact(Iterations = 500)]
    public void LostUpdate()
    {
        var count = IncrementTwice(out var threads);
        threads.ForEach(t => t.Join());
        if (count.Value != 2)
        {
            throw new InvalidOperationException("Lost update.");
        }
    }

    [FrayFact(Iterations = 3, MaxScheduledSteps = StepLimit)]
    public void EndlessLoop()
    {
        while (true)
        {
            FrayThread.Yield();
        }
    }

    [FrayFact(Iterations = 3, MaxScheduledSteps = StepLimit)]
    public void EndlessLoopInAThread() => FrayThread.StartNew(() =>
    {
        while (true)
        {
            FrayThread.Yield();
        }
    }).Join();

    [FrayFact(Iterations = 200, Seed = 1, MaxScheduledSteps = StepLimit)]
    public void EndlessLoopAfterALostUpdate()
    {
        var count = IncrementTwice(out _);
        while (count.Value != 2)
        {
            FrayThread.Yield();
        }
    }

    [FrayFact(Iterations = 3, MaxScheduledSteps = StepLimit, Scheduler = SchedulerKind.Fifo)]
    public void SpinWaitWithoutAnyExploration() => SpinUntilSetByAnotherThread(FrayThread.Yield);

    [FrayFact(Iterations = 3, MaxScheduledSteps = StepLimit)]
    public void SpinWaitForASleepingThread() =>
        SpinUntilSetByAnotherThread(spin: () => { }, prepare: () => FrayThread.Sleep(1));

    [FrayFact(Iterations = 3, MaxScheduledSteps = StepLimit)]
    public void SpinWaitForATimeout() =>
        SpinUntilSetByAnotherThread(spin: () => { }, prepare: () => new FrayCountdownEvent(1).Wait(1));

    [FrayFact(Iterations = 20, Seed = 1, MaxScheduledSteps = StepLimit)]
    public void SpinWaitForATimeoutInSomeIterations()
    {
        var isFast = new FrayShared<bool>(false);
        FrayThread.StartNew(() => isFast.Value = true);
        if (!isFast.Value)
        {
            SpinWaitForATimeout();
        }
    }

    public const int TimeLimit = 300;

    public static readonly ManualResetEventSlim Something = new();

    // This assembly is not rewritten.
    [FrayFact(Iterations = 1, Timeout = TimeLimit)]
    public void WaitsForSomethingReal() => Something.Wait();

    [FrayFact(Iterations = 1)]
    public void PlainThread()
    {
        // This assembly is not rewritten.
        var thread = new Thread(() => { });
        thread.Start();
        thread.Join();
    }

    [FrayFact(Iterations = 1, AllowUncontrolledThreads = true)]
    public void AllowedPlainThread() => PlainThread();

    // If it were already over when it returns, there would be nothing to wait for.
    [FrayFact(Iterations = 1)]
    public async Task PlainAsyncCode() => await Task.Delay(Timeout.Infinite);

    [FrayFact(Iterations = 1, AllowUncontrolledThreads = true)]
    public async Task AllowedPlainAsyncCode() => await Task.Delay(1);

    [FrayFact(Iterations = 100, Seed = 1)]
    public void CollectionRace()
    {
        var list = new List<int>();
        var threads = Enumerable.Range(0, 2).Select(number => FrayThread.StartNew(() =>
        {
            // The rewriter would insert this.
            CollectionHooks.OnCall(list, CollectionUse.Write, ".Add", isVirtual: false);
            list.Add(number);
        })).ToList();
        threads.ForEach(thread => thread.Join());
    }

    [FrayFact(Iterations = 100, Seed = 1, AllowCollectionRaces = true)]
    public void AllowedCollectionRace() => CollectionRace();

    [FrayFact(Iterations = 1)]
    public void LooksAtTheClock()
    {
        // The rewriter would insert these calls.
        var start = ControlledDateTime.GetUtcNow();
        FrayThread.Sleep(3_600_000);
        if (ControlledDateTime.GetUtcNow() >= start.AddHours(1))
        {
            throw new InvalidOperationException("An hour has passed.");
        }
    }

    [FrayFact(Iterations = 1, RealClocks = true)]
    public void LooksAtTheRealClock() => LooksAtTheClock();

    [FrayFact(Iterations = 1, ReportDirectory = Reports)]
    public void SavesItsFailure()
    {
        LostUpdateIsIgnored();
        throw new InvalidOperationException("Always fails.");
    }

    [FrayFact(Replay = SavedFailure)]
    public void ReplaysTheFailure() => SavesItsFailure();

    [FrayFact(Replay = SavedFailure)]
    public void ReplaysFixedCode() => LostUpdateIsIgnored();

    [FrayFact(Replay = SavedFailure)]
    public void ReplaysOtherCode() => EndlessLoopInAThread();

    [FrayFact(Replay = SavedFailure)]
    public void ReplaysShorterCode() { }

    private static void LostUpdateIsIgnored()
    {
        IncrementTwice(out var threads);
        threads.ForEach(t => t.Join());
    }

    private static FrayShared<int> IncrementTwice(out List<FrayThread> threads)
    {
        var count = new FrayShared<int>(0);
        void Increment() => count.Value = count.Value + 1;
        threads = new List<FrayThread> { FrayThread.StartNew(Increment), FrayThread.StartNew(Increment) };
        return count;
    }

    private static void SpinUntilSetByAnotherThread(Action spin, Action? prepare = null)
    {
        var done = new FrayShared<bool>(false);
        FrayThread.StartNew(() =>
        {
            prepare?.Invoke();
            done.Value = true;
        });
        while (!done.Value)
        {
            spin();
        }
    }

    private static void Fail() => throw new InvalidOperationException("Must not go unnoticed.");
}
