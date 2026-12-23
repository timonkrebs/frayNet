using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code that uses <see cref="Lazy{T}"/> and <see cref="LazyInitializer"/>.</summary>
public class LazyTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public LazyTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private T Target<T>(string method) where T : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.LazyTargets")!.GetMethod(method)!.CreateDelegate<T>();

    private static FrayResult Explore(Action target) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 300, Seed = 42 });

    [Theory]
    [InlineData("OneThreadCreatesTheValue")]
    [InlineData("OneThreadCallsTheConstructor")]
    [InlineData("OneOfTheCreatedValuesWins")]
    [InlineData("OneThreadNeedsNoLock")]
    [InlineData("AnotherThreadCreatesTheValue")]
    [InlineData("SomeModesKeepAnException")]
    [InlineData("EverybodyGetsTheException")]
    [InlineData("AFactoryNeedsItsOwnValue")]
    [InlineData("AnInterruptEndsTheWait")]
    [InlineData("LoadsOnlyOnce")]
    [InlineData("LazyRejectsWhatDotNetRejects")]
    [InlineData("OneThreadInitializes")]
    [InlineData("OneOfTheInitialValuesWins")]
    [InlineData("InitializesWithinALock")]
    [InlineData("InitializerRejectsWhatDotNetRejects")]
    public void BehavesLikeInDotNet(string method)
    {
        var target = Target<Action>(method);
        var result = Explore(target);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(target);
    }

    [Theory]
    [InlineData("AssumesThatOnlyOneThreadCreatesTheValue", "Created twice.")]
    [InlineData("SharesWhatIsNotThreadSafe", "ValueFactory attempted to access the Value property")]
    [InlineData("AssumesThatTheValueIsThere", "It is not there yet.")]
    [InlineData("AssumesThatTheValueIsCreatedAtOnce", "It has not been created yet.")]
    [InlineData("AssumesThatOnlyOneThreadInitializes", "Created twice.")]
    [InlineData("AssumesThatItIsInitialized", "It is not there yet.")]
    [InlineData("AssumesThatNobodyElseInitializes", "Somebody else was faster.")]
    public void FindsBugs(string method, string message) =>
        Assert.Contains(message, Explore(Target<Action>(method)).BugFound?.Message);

    [Fact]
    public void FindsDeadlocks() =>
        Assert.IsType<DeadlockException>(Explore(Target<Action>("TheFactoryNeedsALock")).BugFound);

    private delegate Action TwoParts(LazyThreadSafetyMode mode, out Action afterwards);

    /// <summary>
    /// Fray ends the thread that creates the value. .NET would keep that as an
    /// exception of the factory.
    /// </summary>
    [Theory]
    [InlineData(LazyThreadSafetyMode.None)]
    [InlineData(LazyThreadSafetyMode.PublicationOnly)]
    [InlineData(LazyThreadSafetyMode.ExecutionAndPublication)]
    public void TheValueCanStillBeCreatedInTheNextIteration(LazyThreadSafetyMode mode)
    {
        var first = Target<TwoParts>("EndsTooEarly")(mode, out var afterwards);
        Assert.Equal("Too early.", Explore(first).BugFound?.Message);

        var result = Explore(afterwards);
        Assert.True(result.BugFound == null, result.ErrorReport);
        afterwards();
    }
}
