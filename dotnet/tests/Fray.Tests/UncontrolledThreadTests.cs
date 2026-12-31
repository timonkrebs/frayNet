using System.Runtime.Loader;
using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>
/// Fray finds no bugs on threads that it does not control, so a test that uses
/// some must not simply pass. The usual reason is an assembly that was not
/// rewritten, like this one: its plain threads and tasks are not controlled.
/// </summary>
public class UncontrolledThreadTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public UncontrolledThreadTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private T Target<T>(string method) where T : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.ElsewhereTargets")!.GetMethod(method)!.CreateDelegate<T>();

    [Theory]
    [InlineData("thread", "1 thread(s) that Fray does not control (unnamed)")]
    [InlineData("named thread", "1 thread(s) that Fray does not control ('worker')")]
    [InlineData("task", "1 thread(s) that Fray does not control (thread pool)")]
    [InlineData("work item", "1 thread(s) that Fray does not control (thread pool)")]
    [InlineData("timer", "1 thread(s) that Fray does not control (thread pool)")]
    public void TestThatRunsCodeElsewhereFails(string where, string description)
    {
        Timer? timer = null;
        var result = FrayTestRunner.Run(() =>
        {
            var done = new ManualResetEventSlim();
            switch (where)
            {
                case "thread":
                    new Thread(done.Set).Start();
                    break;
                case "named thread":
                    new Thread(done.Set) { Name = "worker" }.Start();
                    break;
                case "task":
                    Task.Run(done.Set);
                    break;
                case "work item":
                    ThreadPool.QueueUserWorkItem(_ => done.Set());
                    break;
                case "timer":
                    timer = new Timer(_ => done.Set(), null, 0, Timeout.Infinite);
                    break;
            }
            done.Wait();
        });
        timer?.Dispose();

        Assert.IsType<UncontrolledThreadException>(result.BugFound);
        Assert.Equal(1, result.Iterations);
        Assert.Contains(description, result.ErrorReport);
        Assert.Throws<UncontrolledThreadException>(result.ThrowIfBugFound);
    }

    [Fact]
    public void NoticesCodeThatOnlyRunsInALaterIteration()
    {
        Timer? timer = null;
        var result = FrayTestRunner.Run(() =>
        {
            timer ??= new Timer(_ => { }, null, 100, Timeout.Infinite);
            Thread.Sleep(5);
        }, new FrayConfiguration { Iterations = 1_000 });
        timer!.Dispose();

        Assert.IsType<UncontrolledThreadException>(result.BugFound);
    }

    [Fact]
    public void NamesTheAssembliesThatWereNotRewritten()
    {
        // Loaded, so it would be named if it did not count as rewritten.
        Assert.True(File.Exists(Path.ChangeExtension(_fixture.Assembly.Location, ".pdb")));

        var result = FrayTestRunner.Run(UsePlainThread);

        var names = result.ErrorReport!.Split('\n').Single(line => line.StartsWith("Not rewritten: "));
        Assert.Contains("Fray.Tests.dll", names);
        Assert.DoesNotContain(Path.GetFileName(_fixture.Assembly.Location), names);
        Assert.DoesNotContain("Fray.dll", names);
        Assert.DoesNotContain("Fray.Xunit.dll", names);
    }

    [Fact]
    public void AssemblyWhoseDirectoryIsGoneDoesNotHideTheFinding()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Loaded assemblies cannot be deleted there.
        }
        var directory = Directory.CreateTempSubdirectory("fray-gone-").FullName;
        var path = Path.Combine(directory, "Fray.TargetCode.dll");
        File.Copy(_fixture.Assembly.Location, path);
        new AssemblyLoadContext("gone").LoadFromAssemblyPath(path);
        Directory.Delete(directory, recursive: true);

        Assert.IsType<UncontrolledThreadException>(FrayTestRunner.Run(UsePlainThread).BugFound);
    }

    [Fact]
    public void UncontrolledThreadsCanBeAllowed()
    {
        var result = FrayTestRunner.Run(UsePlainThread,
            new FrayConfiguration { Iterations = 3, AllowUncontrolledThreads = true });

        Assert.Null(result.BugFound);
        Assert.Equal(3, result.Iterations);
    }

    [Fact]
    public void ExploreModeContinues()
    {
        var result = FrayTestRunner.Run(UsePlainThread,
            new FrayConfiguration { Iterations = 3, ExploreMode = true });

        Assert.IsType<UncontrolledThreadException>(result.BugFound);
        Assert.Equal(3, result.Iterations);
    }

    [Fact]
    public void ReportOfABugWarnsAboutUncontrolledThreads()
    {
        var result = FrayTestRunner.Run(() =>
        {
            UsePlainThread();
            throw new InvalidOperationException("The bug");
        });

        Assert.Equal("The bug", result.BugFound?.Message);
        Assert.StartsWith("This may be a false alarm. Code of this test ran on 1 thread(s)", result.ErrorReport);
        Assert.Contains("Error: InvalidOperationException: The bug", result.ErrorReport);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReportOfAHangExplainsRewriting(bool uncontrolledThread)
    {
        var never = new ManualResetEventSlim();
        var result = FrayTestRunner.Run(() =>
        {
            if (uncontrolledThread)
            {
                UsePlainThread();
            }
            never.Wait();
        }, new FrayConfiguration { IterationTimeoutMs = 500 });
        never.Set();

        Assert.IsType<FrayInternalException>(result.BugFound);
        Assert.Contains("Not rewritten: ", result.ErrorReport);
        Assert.Equal(uncontrolledThread, result.ErrorReport!.Contains("ran on 1 thread(s)"));
    }

    /// <summary>What is left of the test goes on without Fray. But its threads still wait until it is their turn.</summary>
    [Fact]
    public void ATestDoesNoHarmAfterItsTimeLimit()
    {
        using var release = new ManualResetEventSlim();
        Thread? leftBehind = null;
        var target = Target<Action<Func<Thread, bool>>>("DoesNotGetToAnEnd");
        var result = FrayTestRunner.Run(() => target(thread =>
        {
            leftBehind = thread;
            return release.Wait(1);
        }), new FrayConfiguration { Iterations = 1, IterationTimeoutMs = 500 });
        Assert.IsType<FrayInternalException>(result.BugFound);
        Assert.True(leftBehind!.IsBackground, "It would keep the process from ending.");

        // An exception that nobody catches would end the process.
        for (var i = 0; i < 3; i++)
        {
            leftBehind.Interrupt();
            Assert.False(leftBehind.Join(50));
        }
        release.Set();
        Assert.True(leftBehind.Join(10_000));
    }

    /// <summary>This call is not under Fray's control. Nobody could repeat at which moment it interrupts the other thread.</summary>
    [Fact]
    public void ReportOfADeadlockNamesInterruptsFromElsewhere()
    {
        var waits = Target<Action<Action<Thread>>>("WaitsForAnInterrupt");
        static void Interrupt(Thread thread)
        {
            // Fray only notices it if the thread is waiting for its turn by then.
            for (var i = 0; i < 3; i++)
            {
                Thread.Sleep(30);
                thread.Interrupt();
            }
        }
        var result = FrayTestRunner.Run(() => waits(Interrupt), new FrayConfiguration { Seed = 42 });
        Assert.IsType<DeadlockException>(result.BugFound);
        Assert.Contains("Code that Fray does not control has called Thread.Interrupt().", result.ErrorReport);

        WithoutFray.Run(() => waits(Interrupt));
    }

    /// <summary>One of them waits for the lock, but one in an assembly that was not rewritten would look the same.</summary>
    [Fact]
    public void ReportOfADeadlockNamesAllPossibleReasons()
    {
        var share = Target<Action<Action>>("SharesALock");
        using var release = new ManualResetEventSlim();
        var result = FrayTestRunner.Run(() => share(release.Wait),
            new FrayConfiguration { Seed = 42, IterationTimeoutMs = 1_000 });
        release.Set();

        Assert.IsType<DeadlockException>(result.BugFound);
        Assert.Contains("The test has used System.Threading.ReaderWriterLock (AcquireWriterLock), " +
            "which Fray does not control.", result.ErrorReport);
        Assert.Contains("Not rewritten: ", result.ErrorReport);

        // If the lock is released sooner or later, nothing hangs.
        Assert.Null(FrayTestRunner.Run(() => share(() => { }), new FrayConfiguration { Seed = 42 }).BugFound);
        WithoutFray.Run(() => share(() => { }));
    }

    /// <summary>The code is correct, but Fray does not notice the signal.</summary>
    [Theory]
    [InlineData("WaitsForTheThreadPool", typeof(DeadlockException))]
    [InlineData("WaitsForTheThreadPoolWithATimeout", typeof(InvalidOperationException))]
    public void ReportOfABugNamesWhatFrayDoesNotControl(string method, Type exception)
    {
        var target = Target<Action>(method);
        var result = FrayTestRunner.Run(target);

        Assert.IsType(exception, result.BugFound);
        Assert.StartsWith("This may be a false alarm. The test has used System.Threading.ThreadPool " +
            "(RegisterWaitForSingleObject), which Fray does not control.", result.ErrorReport);

        WithoutFray.Run(target);
    }

    /// <summary>A callback only knows the context in which its timer was created.</summary>
    [Fact]
    public void NoticesWhatAnOlderTimerUses()
    {
        using var ticked = new ManualResetEventSlim();
        using var timer = Target<Func<ManualResetEventSlim, Timer>>("CreateTimer")(ticked);
        var test = Target<Action<Timer, ManualResetEventSlim>>("FailsAfterATick");
        var result = FrayTestRunner.Run(() => test(timer, ticked));

        Assert.Equal("Something is wrong.", result.BugFound?.Message);
        Assert.StartsWith("This may be a false alarm. The test has used System.Threading.ThreadPool " +
            "(RegisterWaitForSingleObject), which Fray does not control.", result.ErrorReport);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoticesAnApiHoweverTheCodeGetsThere(bool first)
    {
        var target = Target<Action<bool>>("FailsWithEitherLock");
        var result = FrayTestRunner.Run(() => target(first));

        Assert.Equal("It is not held.", result.BugFound?.Message);
        Assert.StartsWith("This may be a false alarm. The test has used System.Threading.ReaderWriterLock " +
            "(IsWriterLockHeld)", result.ErrorReport);
    }

    /// <summary>
    /// Fray gives up waiting at once, so the test disposes what the thread pool
    /// is going to signal. An exception in there would end this process.
    /// </summary>
    [Theory]
    [InlineData("EventIsSetByTheThreadPool")]
    [InlineData("SemaphoreIsReleasedByTheThreadPool")]
    [InlineData("SlimSemaphoreIsReleasedByTheThreadPool")]
    public void SignalMayComeAfterTheEndOfTheTest(string method)
    {
        using var signaled = new ManualResetEventSlim();
        var target = Target<Action<Action>>(method);
        Assert.IsType<DeadlockException>(FrayTestRunner.Run(() => target(signaled.Set)).BugFound);
        Assert.True(signaled.Wait(TimeSpan.FromSeconds(30)));

        WithoutFray.Run(() => target(() => { }));
    }

    private static void UsePlainThread()
    {
        var thread = new Thread(() => { });
        thread.Start();
        thread.Join();
    }
}
