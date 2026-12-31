using Fray.Core;
using Xunit;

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

    private static FrayResult Explore(Action target, SchedulerKind scheduler = SchedulerKind.Random, int iterations = 200) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = iterations, Seed = 42, Scheduler = scheduler });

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
    public void GoesOnWithoutThreadsThatWait(string method)
    {
        foreach (var scheduler in Enum.GetValues<SchedulerKind>())
        {
            var result = Explore(Target(method), scheduler, iterations: 100);
            Assert.True(result.BugFound == null, $"{scheduler}: {result.ErrorReport}");
            Assert.Equal(0, result.AbortedIterations);
        }
        if (method != "AMinuteUnderTheLock")
        {
            WithoutFray.Run(Target(method));
        }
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
    [MemberData(nameof(Kinds))]
    public void FindsWhatHappensAfterALock(string kind)
    {
        foreach (var (method, message) in new[]
        {
            ("TwoLibrariesDoNotKnowEachOther", "An update was lost."),
            ("TheOtherOneIsFaster", "The other one was faster."),
            ("TheFirstOneGoesOn", "The first one was faster."),
        })
        {
            var result = Explore(Target(method, kind), iterations: 500);
            Assert.True(result.BugFound != null, method);
            Assert.Equal(message, result.BugFound.Message);
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void FindsDeadlocksWithALibrary(string kind)
    {
        var result = Explore(Target("DeadlockWithALibrary", kind), iterations: 500);
        Assert.IsType<DeadlockException>(result.BugFound);
    }
}
