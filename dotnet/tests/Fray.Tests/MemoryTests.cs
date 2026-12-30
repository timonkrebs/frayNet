using System.Text;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code whose threads share more than the fields of an object: elements of arrays, for example.</summary>
public class MemoryTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public MemoryTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private TDelegate Target<TDelegate>(string method) where TDelegate : Delegate =>
        _fixture.Assembly.GetType("Fray.TargetCode.MemoryTargets")!.GetMethod(method)!.CreateDelegate<TDelegate>();

    private static FrayResult Explore(Action target) =>
        FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 300, Seed = 42 });

    private static void AssertPasses(Action target)
    {
        var result = Explore(target);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(target);
    }

    [Theory]
    [InlineData("sbyte[]")]
    [InlineData("byte[]")]
    [InlineData("short[]")]
    [InlineData("ushort[]")]
    [InlineData("int[]")]
    [InlineData("long[]")]
    [InlineData("nint[]")]
    [InlineData("float[]")]
    [InlineData("double[]")]
    [InlineData("decimal[]")]
    [InlineData("char[]")]
    [InlineData("enum[]")]
    [InlineData("string[]")]
    [InlineData("int?[]")]
    [InlineData("read and written on its own")]
    [InlineData("int[][]")]
    [InlineData("int[,]")]
    [InlineData("long[,,]")]
    [InlineData("array in a list")]
    [InlineData("static array")]
    [InlineData("struct in an array")]
    [InlineData("struct in a struct in an array")]
    [InlineData("whole struct in an array")]
    [InlineData("tuple in an array")]
    [InlineData("struct")]
    [InlineData("struct in a struct")]
    [InlineData("static struct")]
    [InlineData("property of a struct")]
    [InlineData("method of a struct")]
    [InlineData("nullable in a method of a struct")]
    [InlineData("whole struct")]
    [InlineData("tuple")]
    [InlineData("nullable")]
    [InlineData("inline array")]
    [InlineData("field of a generic class")]
    [InlineData("text in a generic class")]
    [InlineData("array in a generic class")]
    [InlineData("tuple in a generic class")]
    [InlineData("whole array in a generic class")]
    [InlineData("whole tuple in a generic class")]
    [InlineData("property of a generic class")]
    [InlineData("derived from a generic class")]
    [InlineData("ref parameter")]
    [InlineData("ref parameter for an element")]
    [InlineData("ref result")]
    [InlineData("ref variable")]
    [InlineData("out parameter")]
    [InlineData("Span")]
    [InlineData("Memory")]
    [InlineData("pointer")]
    [InlineData("pinned array")]
    [InlineData("volatile")]
    [InlineData("Volatile")]
    [InlineData("Volatile for an element")]
    [InlineData("Volatile for a string")]
    [InlineData("passed to .NET")]
    [InlineData("private field")]
    [InlineData("private method")]
    [InlineData("static field in a constructor")]
    [InlineData("class of .NET")]
    [InlineData("class of another project")]
    [InlineData("static field of another project")]
    [InlineData("struct of another project")]
    [InlineData("class of another project, passed to .NET")]
    public void FindsLostUpdates(string place)
    {
        var result = Explore(() => Target<Action<string>>("Unlocked")(place));
        Assert.Contains("Lost update", result.BugFound?.Message);

        AssertPasses(() => Target<Action<string>>("Locked")(place));
    }

    [Theory]
    [InlineData("bool[]")]
    [InlineData("struct in an array")]
    [InlineData("method of .NET")]
    [InlineData("readonly struct")]
    public void FindsChangesBetweenTwoReads(string place)
    {
        var result = Explore(() => Target<Action<string>>("OnlyReads")(place));
        Assert.Equal("It has changed in between.", result.BugFound?.Message);
    }

    [Fact]
    public void ReadingAReadonlyFieldIsASchedulingPoint()
    {
        // That the threads can also use the dictionary at the same time is another bug.
        var result = FrayTestRunner.Run(Target<Action>("ChecksBeforeItAdds"),
            new FrayConfiguration { Iterations = 300, Seed = 42, AllowCollectionRaces = true });
        Assert.StartsWith("An item with the same key has already been added.", result.BugFound?.Message);
    }

    [Fact]
    public void EveryThreadMayWriteItsOwnElement() => AssertPasses(Target<Action>("WritesEveryElementOnce"));

    [Theory]
    [InlineData("Read", 1, 1)]
    [InlineData("Write", 1, 1)]
    [InlineData("Increment", 2, 0)]
    public void FailsLikeWithoutFray(string method, int steps, int stepsUntilFailure)
    {
        var access = Target<Func<int[], int, int>>(method);
        Assert.Equal(steps, Steps.Count(() => access(new int[3], 1)));
        Assert.Equal(0, Steps.Count(() => Assert.Throws<NullReferenceException>(() => access(null!, 1))));
        Assert.Equal(stepsUntilFailure,
            Steps.Count(() => Assert.Throws<IndexOutOfRangeException>(() => access(new int[3], 5))));
    }

    [Theory]
    [InlineData("read an element")]
    [InlineData("write an element")]
    [InlineData("read a long")]
    [InlineData("write a long")]
    [InlineData("read an object")]
    [InlineData("write an object")]
    [InlineData("read from a grid")]
    [InlineData("write to a grid")]
    [InlineData("read a struct")]
    [InlineData("write a struct")]
    [InlineData("reset a struct")]
    [InlineData("read from a struct")]
    [InlineData("write to a struct")]
    [InlineData("read a field")]
    [InlineData("write a field")]
    [InlineData("reset a field")]
    [InlineData("read a static field")]
    [InlineData("write a static field")]
    [InlineData("generic value that is not null")]
    [InlineData("generic object that is not null")]
    [InlineData("one of two places")]
    [InlineData("one of two places next to a local one")]
    [InlineData("readonly reference")]
    [InlineData("class of .NET")]
    [InlineData("class of another project")]
    [InlineData("readonly field of another project")]
    [InlineData("parameter of a constructor")]
    [InlineData("reference to an element")]
    [InlineData("method of a struct")]
    [InlineData("calculated pointer")]
    public void OneAccessIsOneStep(string kind) =>
        Assert.Equal(1, Steps.Count(() => Target<Action<string>>("AccessesOnce")(kind)));

    [Theory]
    [InlineData("of a try block")]
    [InlineData("of a finally block")]
    [InlineData("of what follows a finally block")]
    [InlineData("of a case")]
    public void AccessesAtTheStartOfABlockAreStepsToo(string kind) =>
        Assert.Equal(1, Steps.Count(() => Target<Action<string>>("AccessesAFieldAtTheStart")(kind)));

    [Fact]
    public void AThreadThatIsEndedAtTheStartOfABlockHasEnteredIt()
    {
        var (entered, left) = (0, 0);
        var target = Target<Action<Action, Action>>("EntersATryBlockAgainAndAgain");
        var result = FrayTestRunner.Run(() => target(() => entered++, () => left++),
            new FrayConfiguration { Iterations = 1, MaxScheduledSteps = 100 });
        Assert.Equal(1, result.AbortedIterations);
        Assert.InRange(entered, 50, 100);
        Assert.Equal(entered, left);
    }

    [Theory]
    [InlineData("to a method", 1)]
    [InlineData("by reference", 1)]
    [InlineData("that or another one", 1)]
    [InlineData("in another variable", 1)]
    [InlineData("to a field", 2)] // which is a step as well
    [InlineData("to a field of an object", 2)]
    [InlineData("from a method", 1)]
    [InlineData("from another project", 1)]
    [InlineData("from there or new", 1)]
    [InlineData("from another variable", 1)]
    [InlineData("not at all", 0)]
    public void AnArrayIsSharedOnceItIsPassedOn(string kind, int steps) =>
        Assert.Equal(steps, Steps.Count(() => Target<Action<string>>("PassesAnArrayOn")(kind)));

    [Theory]
    [InlineData("passes itself on", 1)]
    [InlineData("may pass itself on", 1)]
    [InlineData("passes itself on to a field", 2)]
    [InlineData("passes itself on with an array", 2)]
    [InlineData("passes itself on in a lambda", 2)]
    [InlineData("is derived", 0)]
    [InlineData("is derived from a class of .NET", 0)]
    [InlineData("is derived from a class that passes it on", 2)]
    [InlineData("is derived from a class of another project", 1)]
    [InlineData("calls another constructor", 0)]
    [InlineData("calls another constructor that passes it on", 1)]
    [InlineData("passes its array on", 1)]
    [InlineData("passes its array on by reference", 1)]
    [InlineData("gets its array", 1)]
    [InlineData("gets its array from another constructor", 1)]
    [InlineData("gets its array from its base class", 1)]
    [InlineData("keeps everything to itself", 0)]
    public void AnObjectIsSharedOnceItsConstructorPassesItOn(string kind, int steps) =>
        Assert.Equal(steps, Steps.Count(() => Target<Action<string>>("ConstructsAnObject")(kind)));

    [Theory]
    [InlineData("that starts a thread")]
    [InlineData("of a base class")]
    public void FindsLostUpdatesInAConstructor(string kind)
    {
        var result = Explore(() => Target<Action<string>>("CountsInAConstructor")(kind));
        Assert.Contains("Lost update", result.BugFound?.Message);
    }

    /// <summary>Scheduling points there would only make it harder to find a bug.</summary>
    [Theory]
    [InlineData("array")]
    [InlineData("array with several dimensions")]
    [InlineData("array of LINQ")]
    [InlineData("array of a method of .NET")]
    [InlineData("new array")]
    [InlineData("struct")]
    [InlineData("ref")]
    [InlineData("stackalloc")]
    [InlineData("text")]
    [InlineData("readonly field")]
    [InlineData("new struct")]
    [InlineData("sum")]
    [InlineData("constant of .NET")]
    public void DataOfASingleThreadNeedsNoSchedulingPoints(string kind)
    {
        Assert.Equal(0, Steps.Count(() => Target<Action<string>>("UsesPrivateData")(kind)));
        WithoutFray.Run(() => Target<Action<string>>("UsesPrivateData")(kind));
    }

    [Theory]
    [InlineData("method")]
    [InlineData("local function")]
    [InlineData("lambda")]
    [InlineData("lambda that captures a variable")]
    public void VariablesOfAnAsyncMethodNeedNoSchedulingPoints(string kind)
    {
        int Count(bool update) => Steps.Count(() => Target<Action<string, bool>>("KeepsAStructDuringAnAwait")(kind, update));
        Assert.Equal(Count(update: false), Count(update: true));
    }

    /// <summary>
    /// <see cref="SchedulerKind.Surw"/> only looks at some of the elements if there are many. Which ones
    /// must not depend on anything but the seed.
    /// </summary>
    [Theory]
    [InlineData(SchedulerKind.Random)]
    [InlineData(SchedulerKind.Pct)]
    [InlineData(SchedulerKind.Pos)]
    [InlineData(SchedulerKind.Surw)]
    public void TheSameSeedLeadsToTheSameOrder(SchedulerKind scheduler)
    {
        string Explore()
        {
            var order = new StringBuilder();
            var result = FrayTestRunner.Run(
                () => Target<Action<Action<int>>>("IncrementsManyElements")(thread => order.Append(thread)),
                new FrayConfiguration { Iterations = 20, Seed = 42, Scheduler = scheduler });
            Assert.True(result.BugFound == null, result.ErrorReport);
            return order.ToString();
        }
        Assert.Equal(Explore(), Explore());
    }
}
