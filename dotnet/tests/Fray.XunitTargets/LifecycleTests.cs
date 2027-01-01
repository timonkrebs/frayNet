using Fray.Xunit;
using Xunit;
using Xunit.Abstractions;

namespace Fray.XunitTargets;

/// <summary>Everything that xUnit does for a test.</summary>
[Records("C")]
public class LifecycleTests : IAsyncLifetime, IDisposable, IClassFixture<LifecycleTests.Fixture>
{
    private readonly ITestOutputHelper _output;
    private int _count;

    public LifecycleTests(Fixture fixture, ITestOutputHelper output)
    {
        fixture.Uses++;
        _output = output;
        Journal.Add("constructor");
    }

    public async Task InitializeAsync()
    {
        await Task.Yield();
        Journal.Add("InitializeAsync");
    }

    [FrayFact(Iterations = 3), Records("A"), Records("B")]
    public void Synchronous() => Test();

    [FrayFact(Iterations = 3), Records("A"), Records("B")]
    public async Task Asynchronous()
    {
        await Task.Yield();
        await Task.WhenAll(Task.Run(() => { }), Task.Delay(1));
        Test();
    }

    [FrayFact(Iterations = 3), Records("A")]
    public async Task<int> AsynchronousWithResult()
    {
        await Task.Delay(1);
        Test();
        return 1;
    }

    [FrayFact(Iterations = 3), Records("A")]
    public static void Static() => Journal.Add("test");

    private void Test()
    {
        // Another instance would have its own.
        Journal.Add($"test {++_count}");
        _output.WriteLine("Written.");
    }

    public async Task DisposeAsync()
    {
        await Task.Yield();
        Journal.Add("DisposeAsync");
    }

    public void Dispose() => Journal.Add("Dispose");

    public sealed class Fixture : IDisposable
    {
        public int Uses { get; set; }

        public Fixture() => Journal.Add("fixture");

        public void Dispose() => Journal.Add("fixture disposed");
    }
}

/// <summary>xUnit only disposes of an instance that is <see cref="IDisposable"/>.</summary>
public class AsyncDisposableTests : IAsyncDisposable
{
    [FrayFact(Iterations = 3)]
    public void Test() => Journal.Add("test");

    public ValueTask DisposeAsync()
    {
        Journal.Add("DisposeAsync");
        return default;
    }
}

public class AsynchronousConstructionTests
{
    [FrayFact(Iterations = 3)]
    public void Test() => Journal.Add("test");

    public AsynchronousConstructionTests()
    {
        // Synchronously waiting for threads is fine here as well.
        Task.Run(() => Journal.Add("another thread")).Wait();
        Journal.Add("constructor");
    }
}
