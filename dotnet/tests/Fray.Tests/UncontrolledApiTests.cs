using Fray.Rewriter;
using Xunit;

namespace Fray.Tests;

/// <summary>What the rewriter says about concurrency APIs that Fray does not control.</summary>
public class UncontrolledApiTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public UncontrolledApiTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    /// <summary>
    /// The whole list for the target code: nothing is missing, and none of the
    /// APIs the other targets use is reported by mistake.
    /// </summary>
    [Fact]
    public void ListsExactlyWhatFrayDoesNotControl()
    {
        Assert.Equal(new[]
        {
            "Unsupported Fray.TargetCode.UncontrolledTargets/CustomAwaitable: await",
            "Unsupported GetAwaiter().GetResult(): UncontrolledTargets.ReadsAnAwaiterLater",
            "Unsupported System.IAsyncResult: AsyncWaitHandle",
            "Unsupported System.Lazy: Value",
#if NET11_0_OR_GREATER
            "Unsupported System.Runtime.CompilerServices.AsyncHelpers: Await",
#endif
            "Unsupported System.Threading.CancellationToken: WaitHandle",
            "Unsupported System.Threading.CancellationTokenSource: constructor",
            "Unsupported System.Threading.EventWaitHandle: constructor(bool, EventResetMode, string)",
            "Unsupported System.Threading.Monitor: Wait(object, int, bool)",
            "Unsupported System.Threading.Semaphore: constructor(int, int, string)",
            "Unsupported System.Threading.SemaphoreSlim: Wait(TimeSpan)",
            "Unsupported System.Threading.Tasks.TaskFactory: StartNew",
            "Unsupported System.Threading.ThreadPool: QueueUserWorkItem, UnsafeQueueUserWorkItem",
            "Unsupported System.Threading.Timer: constructor",
            "Unsupported System.Threading.WaitHandle: SafeWaitHandle, WaitOne()",
            "Unsupported [MethodImpl(MethodImplOptions.Synchronized)]: UncontrolledTargets.LocksTheType",
            "Unsupported await in an async iterator: UncontrolledTargets.Iterator",
            "Unsupported await in an async void method: HardeningTargets.EventHandlingThreadOutlivesTheTest, " +
                "SlimTargets.AsyncVoidUsage",
            "Unsupported class derived from System.Threading.EventWaitHandle: CountingEvent",
            "NoSchedulingPoint System.Collections.Concurrent.ConcurrentDictionary: TryAdd",
#if NET9_0_OR_GREATER
            "NoSchedulingPoint System.Collections.Concurrent.ConcurrentDictionary/AlternateLookup: TryAdd",
#endif
            "NoSchedulingPoint System.Threading.CancellationToken: ThrowIfCancellationRequested",
            "NoSchedulingPoint System.Threading.CancellationTokenSource: Cancel",
            "NoSchedulingPoint System.Threading.Interlocked: CompareExchange(ref T, T, T)",
            "NoSchedulingPoint System.Threading.Tasks.Task: Exception, IsCanceled, IsCompletedSuccessfully, " +
                "IsFaulted, Status",
            "NoSchedulingPoint System.Threading.Volatile: Read",
        }, _fixture.Result.UncontrolledApis.Select(Describe));
    }

    private static string Describe(UncontrolledApi api) =>
        $"{api.Kind} {api.Name}: {string.Join(", ", api.Members)}";

    [Fact]
    public void SaysWhereAndHowOften()
    {
        UncontrolledApi Find(string name) => _fixture.Result.UncontrolledApis.Single(api => api.Name == name);
        var threadPool = Find("System.Threading.ThreadPool");
        Assert.Matches(@"UncontrolledTargets\.cs\(\d+\)$", threadPool.Location);
        Assert.Equal("UncontrolledTargets.RunsElsewhere", threadPool.Caller);
        Assert.Equal(2, threadPool.Count);
        // Not counting the event, which the compiler implements in the same way.
        Assert.Equal(1, Find("System.Threading.Interlocked").Count);
    }

    [Fact]
    public void ListsTheSameForAnAssemblyRewrittenEarlier()
    {
        var copy = Path.Combine(Path.GetDirectoryName(_fixture.Result.OutputPath)!, "again.dll");
        var again = AssemblyRewriter.Rewrite(new RewriterOptions
        {
            InputPath = _fixture.Result.OutputPath,
            OutputPath = copy,
        });
        Assert.True(again.AlreadyRewritten);
        Assert.Equal(_fixture.Result.UncontrolledApis.Select(Describe), again.UncontrolledApis.Select(Describe));
    }
}
