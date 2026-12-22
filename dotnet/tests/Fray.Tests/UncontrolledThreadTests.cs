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
        Assert.StartsWith("This may be a false alarm: code of this test ran on 1 thread(s)", result.ErrorReport);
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

    private static void UsePlainThread()
    {
        var thread = new Thread(() => { });
        thread.Start();
        thread.Join();
    }
}
