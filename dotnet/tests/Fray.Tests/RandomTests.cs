using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using Fray.Core;
using Fray.Interception;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code that depends on random numbers without a seed.</summary>
public class RandomTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public RandomTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private TDelegate Target<TDelegate>(string method, Assembly? assembly = null) where TDelegate : Delegate =>
        (assembly ?? _fixture.Assembly).GetType("Fray.TargetCode.RandomTargets")!.GetMethod(method)!
            .CreateDelegate<TDelegate>();

    /// <summary>Loads the assembly once more, with static fields of its own, as in another process.</summary>
    private Assembly LoadAgain() =>
        new AssemblyLoadContext("another process").LoadFromAssemblyPath(_fixture.Result.OutputPath);

    /// <summary>Returns what the action returns in the only iteration.</summary>
    private static T Run<T>(Func<T> action, FrayConfiguration? configuration = null)
    {
        T? result = default;
        configuration ??= new FrayConfiguration { Seed = 42 };
        configuration.Iterations = 1;
        var run = FrayTestRunner.Run(() => { result = action(); }, configuration);
        Assert.True(run.BugFound == null, run.ErrorReport);
        return result!;
    }

    public static TheoryData<string> Sources { get; } = new()
    {
        "new Random()", "a static field", "Random.Shared", "Random.Shared in a static field", "a derived class",
        "a derived class in a static field", "a derived class with its own Sample", "one per thread",
        "a library that gets the object", "a library that gets Random.Shared", "a library that creates the object",
        "a library that has created the object", "Guid.NewGuid", "the order of Guids", "a Guid as a seed",
        "RandomNumberGenerator", "RandomNumberGenerator.Create", "delegates",
#if NET10_0_OR_GREATER
        "Guid.CreateVersion7", "the order of Guids of version 7", "Shuffle", "Shuffle of an async stream",
#endif
    };

    // -----------------------------------------------------------------
    // Replays
    // -----------------------------------------------------------------

    /// <summary>The message of the exception contains the numbers.</summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public void FailuresReplayExactly(string source)
    {
        var directory = Directory.CreateTempSubdirectory("fray-random-").FullName;
        try
        {
            for (var seed = 0; seed < 3; seed++)
            {
                void Explore() => Target<Action<string>>("DependsOn")(source);
                var failure = FrayTestRunner.Run(Explore, new FrayConfiguration
                {
                    Iterations = 200,
                    Seed = seed,
                    ReportDirectory = Path.Combine(directory, $"{seed}"),
                });
                Assert.IsType<InvalidOperationException>(failure.BugFound);

                var again = LoadAgain();
                foreach (var target in new Action[] { Explore, () => Target<Action<string>>("DependsOn", again)(source) })
                {
                    var replay = FrayTestRunner.Run(target, FrayConfiguration.Replay(failure.ReportPath!));

                    Assert.True(replay.ReplayDivergence == null, $"Seed {seed}: {replay.ReplayDivergence}");
                    Assert.Equal(failure.BugFound.Message, replay.BugFound?.Message);
                }
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public void TheSameSeedLeadsToTheSameFailure(string source)
    {
        FrayResult Explore(Assembly assembly) => FrayTestRunner.Run(
            () => Target<Action<string>>("DependsOn", assembly)(source), new FrayConfiguration { Iterations = 200, Seed = 7 });

        var first = Explore(_fixture.Assembly);
        var second = Explore(LoadAgain());

        Assert.IsType<InvalidOperationException>(first.BugFound);
        Assert.Equal(first.BugFound.Message, second.BugFound?.Message);
        Assert.Equal(first.Iterations, second.Iterations);
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public void EveryIterationGetsOtherNumbers(string source)
    {
        var numbers = new HashSet<string>();
        var result = FrayTestRunner.Run(() => { numbers.Add(Target<Func<string, string>>("Draws")(source)); },
            new FrayConfiguration { Iterations = 20, Seed = 42 });

        Assert.True(result.BugFound == null, result.ErrorReport);
        // Nine numbers from 0 to 3. The order of only a few Guids is not always different.
        Assert.InRange(numbers.Count, 10, 20);
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public void NumbersAreRandomOutsideOfFray(string source)
    {
        var numbers = new HashSet<string>();
        WithoutFray.Run(() =>
        {
            for (var i = 0; i < 20; i++)
            {
                numbers.Add(Target<Func<string, string>>("Draws")(source));
            }
        });
        Assert.InRange(numbers.Count, 10, 20);
    }

    /// <summary>
    /// A static constructor only runs once in a process. If it took numbers from the recording, all
    /// others would be different in a replay.
    /// </summary>
    [Fact]
    public void StaticFieldsKeepTheirNumbers()
    {
        var numbers = new HashSet<string>();
        for (var i = 0; i < 2; i++)
        {
            var assembly = LoadAgain();
            var inFray = Run(() => Target<Func<string>>("DrewOnce", assembly)());
            Assert.Equal(inFray, Target<Func<string>>("DrewOnce", assembly)());
            numbers.Add(inFray);
        }
        Assert.Equal(2, numbers.Count);
    }

    // -----------------------------------------------------------------
    // All methods
    // -----------------------------------------------------------------

    [Theory]
    [InlineData("new Random()")]
    [InlineData("Random.Shared")]
    [InlineData("a derived class")]
    [InlineData("a library")]
    public void AllMethodsOfRandomAreRepeatable(string kind)
    {
        var results = AssertRepeatable(Target<Func<string, IEnumerable<object>>>("CallsAllMethodsOfRandom"), kind);
        // There may be others in a newer version of .NET.
        Assert.Equal(typeof(Random).GetMethods(OwnMethods | BindingFlags.Instance).Length, results.Length);
    }

    [Fact]
    public void AllMethodsOfRandomNumberGeneratorAreRepeatable()
    {
        AssertRepeatable(_ => Target<Func<IEnumerable<object>>>("CallsAllMethodsOfRandomNumberGenerator")(), "");
        static IEnumerable<string?> Names(Type type) => type.GetMethods(OwnMethods | BindingFlags.Static)
            .Where(method => !method.IsDefined(typeof(ObsoleteAttribute))).Select(method => method.ToString()).Order();
        Assert.Equal(Names(typeof(RandomNumberGenerator)), Names(typeof(ControlledRandomNumberGenerator)));
    }

    private const BindingFlags OwnMethods = BindingFlags.Public | BindingFlags.DeclaredOnly;

    private static object[] AssertRepeatable(Func<string, IEnumerable<object>> draw, string kind)
    {
        var first = Run(() => draw(kind).ToArray());
        Assert.Equal(first, Run(() => draw(kind).ToArray()));
        var other = Run(() => draw(kind).ToArray(), new FrayConfiguration { Seed = 43 });
        Assert.All(first.Zip(other), pair => Assert.NotEqual(pair.First, pair.Second));
        return first;
    }

    /// <summary>Whoever chooses a seed gets the numbers that belong to it.</summary>
    [Fact]
    public void ASeedDecidesAboutTheNumbers()
    {
        var target = Target<Func<int[]>>("DrawsWithSeed");
        var expected = new Random(5).Next();
        foreach (var numbers in new[] { target(), Run(target), Run(target, new FrayConfiguration { Seed = 43 }) })
        {
            Assert.All(numbers, number => Assert.Equal(expected, number));
        }
    }

    /// <summary>A class that only replaces <c>Sample</c> decides about most of the numbers, as in .NET.</summary>
    [Fact]
    public void DerivedClassesStillDecideAboutTheirNumbers()
    {
        for (var seed = 0; seed < 50; seed++)
        {
            Assert.All(Run(() => Target<Func<int[]>>("DrawsFromLowerHalf")(), new FrayConfiguration { Seed = seed }),
                number => Assert.InRange(number, 0, 49));
        }
    }

    // -----------------------------------------------------------------
    // Guids
    // -----------------------------------------------------------------

    /// <summary>Tests use them for the names of files and databases, for example. Often it is only a part of one.</summary>
    [Fact]
    public void GuidsStayUnique()
    {
        var runs = Enumerable.Range(0, 3).Select(_ => Run(() => Target<Func<int, Guid[]>>("CreatesGuids")(1_000))).ToArray();
        var all = runs.SelectMany(guids => guids).Select(guid => guid.ToString("N")).ToArray();

        Assert.Equal(all.Length, all.Distinct().Count());
        // Many only use the first eight digits, or the last twelve. A few of them can be the same by chance.
        foreach (var start in new[] { 4, 20, 24, 28 })
        {
            Assert.InRange(runs[0].Zip(runs[1]).Count(pair =>
                $"{pair.First:N}".Substring(start, 4) == $"{pair.Second:N}".Substring(start, 4)), 0, 3);
        }
        Assert.All(all, guid => Assert.Matches("^.{12}4.{3}[89ab].{15}$", guid));
        // Every other digit can have any value.
        for (var i = 0; i < 32; i++)
        {
            Assert.Equal(i switch { 12 => 1, 16 => 4, _ => 16 }, all.Select(guid => guid[i]).Distinct().Count());
        }
    }

    [Fact]
    public void TheOrderAndTheHashCodesOfGuidsAreRepeatable()
    {
        Guid[] Create() => Run(() => Target<Func<int, Guid[]>>("CreatesGuids")(5_000));
        var first = Create();
        var second = Create();

        Assert.Equal(first.Select(guid => guid.GetHashCode()), second.Select(guid => guid.GetHashCode()));
        Assert.Equal(first.Length, first.Select(guid => guid.GetHashCode()).Distinct().Count());
        int[] Order<T>(Guid[] guids, Func<Guid, T> key) =>
            Enumerable.Range(0, guids.Length).OrderBy(i => key(guids[i]), Comparer<T>.Default).ToArray();
        Assert.Equal(Order(first, guid => guid), Order(second, guid => guid));
        Assert.NotEqual(Enumerable.Range(0, first.Length), Order(first, guid => guid));
    }

    /// <summary>There are not enough different beginnings for all of them.</summary>
    [Fact]
    public void ThereAreEnoughGuids()
    {
        var guids = Run(() => Target<Func<int, Guid[]>>("CreatesGuids")(100_000));
        Assert.Equal(guids.Length, guids.Distinct().Count());
    }

#if NET10_0_OR_GREATER
    [Fact]
    public void GuidsWithATimeAreRepeatableAsWell()
    {
        var before = Run(CurrentTime);
        Guid[] Create() => Run(() => Target<Func<int, Guid[]>>("CreatesGuidsOfVersion7")(100));
        var first = Create();
        var second = Create();
        var after = Run(CurrentTime);
        static long CurrentTime() => ControlledDateTimeOffset.GetUtcNow().ToUnixTimeMilliseconds();
        long TimeOf(Guid guid) => Convert.ToInt64($"{guid:N}"[..12], 16);

        Assert.Equal(200, first.Concat(second).Distinct().Count() - 2);
        Assert.All(first.Concat(second), guid => Assert.Matches("^.{12}7.{3}[89ab].{15}$", $"{guid:N}"));
        Assert.Equal(first.Select(guid => guid.GetHashCode()), second.Select(guid => guid.GetHashCode()));
        int[] Order(Guid[] guids) => Enumerable.Range(0, guids.Length).OrderBy(i => guids[i]).ToArray();
        Assert.Equal(Order(first), Order(second));
        Assert.NotEqual(Enumerable.Range(0, first.Length), Order(first));
        // The threads need no time for what they do, but sleeping takes some.
        Assert.InRange(TimeOf(first[0]), before, TimeOf(second[0]) - 1_000);
        Assert.InRange(TimeOf(second[^1]), before, after);
        Assert.All(first[..100], guid => Assert.Equal(TimeOf(first[0]), TimeOf(guid)));
        Assert.Equal(TimeOf(first[0]) + 1_000, TimeOf(first[100]));

        var time = DateTimeOffset.FromUnixTimeMilliseconds(0x123456789ABC);
        Assert.StartsWith("12345678-9abc-7", Run(() => Target<Func<DateTimeOffset, Guid>>("CreatesGuidOfVersion7")(time)).ToString());
    }

    // -----------------------------------------------------------------
    // Shuffle
    // -----------------------------------------------------------------

    [Fact]
    public void ShuffledElementsHaveAnotherOrderEveryTime()
    {
        var target = Target<Func<string[]>>("ShufflesAgain");
        foreach (var orders in new[] { Run(target), target() })
        {
            Assert.Equal("1, 2, 3, 4, 5, 6, 7, 8, 9", orders[3]);
            var others = orders.Where((_, i) => i != 3).ToArray();
            Assert.Equal(4, others.Distinct().Count());
            Assert.All(others, order => Assert.Equal(orders[3], string.Join(", ", order.Split(", ").Order())));
        }
        Assert.Equal(Run(target), Run(target));
    }
#endif

    // -----------------------------------------------------------------
    // Threads that Fray does not control
    // -----------------------------------------------------------------

    /// <summary>They still get random numbers, but do not take any from the recording.</summary>
    [Fact]
    public void LibrariesCanUseThemOnTheirOwnThreads()
    {
        var results = Enumerable.Range(0, 20).Select(_ => Run(() =>
        {
            var before = Target<Func<int, int[]>>("DrawsFromField")(3);
            var rolled = Target<Func<int[]>>("RollsElsewhere")();
            return (Numbers: before.Concat(Target<Func<int, int[]>>("DrawsFromField")(3)).ToArray(), Rolled: rolled);
        }, new FrayConfiguration { Seed = 42, AllowUncontrolledThreads = true })).ToArray();

        Assert.All(results, result => Assert.Equal(results[0].Numbers, result.Numbers));
        Assert.All(results.SelectMany(result => result.Rolled), number => Assert.InRange(number, 1, 6));
        Assert.InRange(results.Select(result => string.Join(", ", result.Rolled)).Distinct().Count(), 10, 20);
    }

    /// <summary>Without the hooks for memory accesses, there are none for the calls on such an object either.</summary>
    [Theory]
    [InlineData("new Random()")]
    [InlineData("a static field")]
    [InlineData("Random.Shared")]
    [InlineData("a derived class")]
    [InlineData("the order of Guids")]
    [InlineData("RandomNumberGenerator")]
    public void NumbersAreRepeatableWithoutControlOverMemory(string source)
    {
        string Draw() => Run(() => Target<Func<string, string>>("Draws", _fixture.CallsOnlyAssembly)(source));
        Assert.Equal(Draw(), Draw());
    }
}
