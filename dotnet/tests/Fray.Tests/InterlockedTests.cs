using Fray.Interception;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code that uses the overloads of <see cref="Interlocked"/>.</summary>
public class InterlockedTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public InterlockedTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private TDelegate Target<TDelegate>(string method) where TDelegate : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.InterlockedTargets")!.GetMethod(method)!.CreateDelegate<TDelegate>();

    private static FrayResult Explore(Action target) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 200, Seed = 42 });

    public static TheoryData<string> Types => new()
    {
        "int", "long", "uint", "ulong", "nint", "double", "string",
#if NET9_0_OR_GREATER
        "byte", "bool", "enum",
#endif
    };

    [Theory]
    [InlineData("ReturnsWhatDotNetReturns")]
    [InlineData("SpinsUntilItIsFree")]
    [InlineData("AddsToAnEvent")]
    public void BehavesLikeInDotNet(string method)
    {
        var result = Explore(Target<Action>(method));
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(Target<Action>(method));
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void FindsOutThatTwoStepsAreNotAtomic(string type)
    {
        var result = Explore(() => Target<Action<string>>("LooksBeforeItTakes")(type));
        Assert.Contains("Both have taken it.", result.BugFound?.Message);

        result = Explore(() => Target<Action<string>>("TakesItAtOnce")(type));
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    /// <summary>If other threads did not get a turn there, bugs would be missed.</summary>
    [Fact]
    public void EveryOverloadIsASchedulingPoint()
    {
        var result = FrayTestRunner.Run(() =>
        {
            foreach (var overload in typeof(ControlledInterlocked).GetMethods().Where(method => method.IsStatic))
            {
                var method = overload.IsGenericMethod ? overload.MakeGenericMethod(typeof(string)) : overload;
                var type = method.ReturnType;
                var arguments = method.GetParameters()
                    .Select(_ => type.IsValueType ? Activator.CreateInstance(type) : null).ToArray();

                var run = FrayRuntime.CurrentThreadContext!.RunContext;
                var before = run.Step;
                method.Invoke(null, arguments);
                Assert.True(run.Step == before + 1, $"{method} counts as {run.Step - before} steps.");
            }
        }, new FrayConfiguration { Iterations = 1 });
        Assert.True(result.BugFound == null, result.ErrorReport);
    }
}
