using System.Reflection;
using System.Text.RegularExpressions;
using Fray.Core;
using Fray.Core.Operations;
using Fray.Core.Randomness;
using Fray.Core.Scheduling;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code whose threads share collections of .NET.</summary>
public class CollectionTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public CollectionTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private TDelegate Target<TDelegate>(string method, Assembly? assembly = null) where TDelegate : Delegate =>
        (assembly ?? _fixture.Assembly).GetType("Fray.TargetCode.CollectionTargets")!.GetMethod(method)!
            .CreateDelegate<TDelegate>();

    private static FrayResult Explore(Action target, bool allowRaces = false) => FrayTestRunner.Run(target, new FrayConfiguration
    {
        Iterations = 300,
        Seed = 42,
        AllowCollectionRaces = allowRaces,
    });

    private static void AssertPasses(Action target)
    {
        var result = Explore(target);
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(0, result.AbortedIterations);

        WithoutFray.Run(target);
    }

    // -----------------------------------------------------------------
    // Simultaneous calls
    // -----------------------------------------------------------------

    [Theory]
    [InlineData("List<int>.Add and List<int>.Add")]
    [InlineData("List<int>.Add and List<int>.Contains")]
    [InlineData("List<int>.Insert and List<int>.get_Item")]
    [InlineData("List<int>.Clear and List<int>.set_Item")]
    [InlineData("List<int>.Sort and List<int>.GetEnumerator")]
    [InlineData("List<int>.Reverse and List<int>.Enumerator.MoveNext")]
    [InlineData("List<int>.Add and List<int>.Add (through an interface)")]
    [InlineData("List<string>.Add and List<string>.Add (in a generic method)")]
    [InlineData("List<int>.Add and List<int>.Add (of a type parameter)")]
    [InlineData("List<int>.Add and List<int>.Add (as a delegate)")]
    [InlineData("List<int>.Add and List<int>.Add (as a delegate of an interface)")]
    [InlineData("List<int>.Clear and List<int>.Clear (as the start of a thread)")]
    [InlineData("ArrayList.Add and ArrayList.get_Item")]
    [InlineData("LinkedList<int>.RemoveFirst and LinkedList<int>.get_Last")]
    [InlineData("LinkedList<int>.RemoveFirst and LinkedListNode<int>.get_Next")]
    [InlineData("Collection<int>.Add and List<int>.Add")]
    [InlineData("ObservableCollection<int>.Add and ObservableCollection<int>.Contains")]
    [InlineData("List<int>.Add and ReadOnlyCollection<int>.get_Item")]
    [InlineData("StringCollection.Add and StringCollection.Contains")]
    [InlineData("ImmutableList<int>.Builder.Add and ImmutableList<int>.Builder.Add")]
    [InlineData("CollectionTargets.Names.Add and CollectionTargets.Names.Add")]
    [InlineData("CollectionTargets.Words.Add and CollectionTargets.Words.Contains")]
    [InlineData("CollectionTargets.Observed.Add and CollectionTargets.Observed.Clear")]
    [InlineData("CollectionTargets.Positives.InsertItem and CollectionTargets.Positives.InsertItem")]
    [InlineData("CollectionTargets.Positives.InsertItem and CollectionTargets.Positives.Contains")]
    [InlineData("Dictionary<int, int>.TryAdd and Dictionary<int, int>.TryGetValue")]
    [InlineData("Dictionary<int, int>.set_Item and Dictionary<int, int>.set_Item")]
    [InlineData("Dictionary<int, int>.set_Item and Dictionary<int, int>.Remove")]
    [InlineData("Dictionary<int, int>.set_Item and Dictionary<int, int>.ContainsKey (through interfaces)")]
    [InlineData("Dictionary<int, int>.Remove and Dictionary<int, int>.KeyCollection.GetEnumerator")]
    [InlineData("Dictionary<int, int>.Remove and Enumerable.Sum")]
    [InlineData("Dictionary<int, int>.Clear and CollectionExtensions.GetValueOrDefault")]
    [InlineData("Dictionary<int, int>.Add and ReadOnlyDictionary<int, int>.ContainsKey")]
    [InlineData("SortedDictionary<int, int>.Add and SortedDictionary<int, int>.KeyCollection.GetEnumerator")]
    [InlineData("SortedList<int, int>.Add and SortedList<int, int>.IndexOfKey")]
    [InlineData("Hashtable.set_Item and Hashtable.set_Item")]
    [InlineData("NameValueCollection.set_Item and NameValueCollection.get_Item")]
    [InlineData("StringDictionary.Add and StringDictionary.Remove")]
    [InlineData("OrderedDictionary.Add and OrderedDictionary.Contains")]
    [InlineData("HybridDictionary.Add and HybridDictionary.get_Item")]
    [InlineData("ImmutableDictionary<int, int>.Builder.set_Item and ImmutableDictionary<int, int>.Builder.set_Item")]
    [InlineData("CollectionTargets.Registry.set_Item and CollectionTargets.Registry.set_Item")]
    [InlineData("CollectionTargets.Ages.Add and CollectionTargets.Ages.Add")]
#if NET10_0_OR_GREATER
    [InlineData("OrderedDictionary<int, int>.Add and OrderedDictionary<int, int>.IndexOf")]
    [InlineData("Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>>.set_Item and Dictionary<string, int>.ContainsKey")]
#endif
    [InlineData("HashSet<int>.Add and HashSet<int>.Contains")]
    [InlineData("HashSet<int>.Add and HashSet.UnionWith")]
    [InlineData("SortedSet<int>.Add and SortedSet<int>.TreeSubSet.Contains")]
    [InlineData("Queue<int>.Enqueue and Queue<int>.TryDequeue")]
    [InlineData("Stack<int>.Push and Stack<int>.Pop")]
    [InlineData("PriorityQueue<string, int>.Enqueue and " +
        "PriorityQueue<string, int>.UnorderedItemsCollection.GetEnumerator")]
    [InlineData("Queue.Enqueue and Queue.Contains")]
    [InlineData("BitArray.set_Item and BitArray.Set")]
    [InlineData("List<Task>.Add and Task.WhenAll")]
    [InlineData("List<int>.Add and Enumerable.ToList")]
    [InlineData("List<int>.Add and Enumerable.Count")]
    [InlineData("List<int>.Add and Enumerable.Any")]
    [InlineData("List<int>.Add and Enumerable.ToArray")]
    [InlineData("List<int>.Add and IEnumerable<int>.GetEnumerator")]
    [InlineData("List<int>.Add and IEnumerator<int>.MoveNext")]
    [InlineData("List<int>.Add and String.Join")]
    [InlineData("List<int>.Add and String.Join (while .NET holds a lock)")]
    [InlineData("List<int>.Add and new List")]
    [InlineData("List<int>.Add and List.AddRange")]
    [InlineData("List<int>.Add and JsonSerializer.Serialize")]
    [InlineData("List<int>.Add and CollectionsMarshal.AsSpan")]
    public void FindsSimultaneousCalls(string calls)
    {
        var result = Explore(() => Target<Action<string>>("CallsAtTheSameTime")(calls));

        var race = Assert.IsType<CollectionRaceException>(result.BugFound);
        var methods = calls.Split(" (")[0].Split(" and ");
        Assert.True(
            race.Message.Contains($"one calls {methods[0]}, and the other one calls {methods[1]}.") ||
            race.Message.Contains($"one calls {methods[1]}, and the other one calls {methods[0]}."), race.Message);
        // The first method always changes the collection. The other one may only read it, through a query for example.
        var changed = methods.Take(calls == "Collection<int>.Add and List<int>.Add" ? 2 : 1);
        Assert.Contains(race.Message.Split(" at the same time")[0], changed.Select(method =>
            $"Two threads use the same {method[..method.LastIndexOf('.')]}"));
    }

    [Fact]
    public void FindsAllMethodsThatChangeACollection()
    {
        var number = 0;
        for (var exists = true; exists; number++)
        {
            var result = Explore(() => exists = Target<Func<int, bool>>("ReadsWhatOthersChange")(number));
            Assert.True(result.BugFound is CollectionRaceException || !exists,
                $"The method with the number {number} was not found: {result.ErrorReport}");
        }
        Assert.InRange(number, 80, 100);
    }

    [Fact]
    public void TheReportShowsWhereBothThreadsAre()
    {
        var result = Explore(Target<Action>("ForgetsTheLock"));

        const string add = "List<string>.Add";
        const string enumerate = "List<string>.GetEnumerator";
        Assert.Contains(result.BugFound?.Message, new[] { (add, enumerate), (enumerate, add) }.Select(calls =>
            "Two threads use the same List<string> at the same time, although it is not thread-safe: " +
            $"one calls {calls.Item1}, and the other one calls {calls.Item2}. In reality, elements can get lost, and this " +
            "call or a later one can fail or never return. If this does not matter for the test, set AllowCollectionRaces to true."));
        foreach (var (thread, method) in new[] { ("writer", "Write"), ("fray-main", "Read") })
        {
            // The exception stands between both lines for the thread that has come second.
            Assert.Matches($@"\nThread: {thread}\n(.*\n)?   at Fray\.TargetCode\.CollectionTargets\.{method}\(List`1 names\)" +
                @" in .*CollectionTargets\.cs:line \d+\n", result.ErrorReport);
        }
    }

    [Fact]
    public void TheReportShowsNoOtherThreads()
    {
        for (var seed = 0; seed < 20; seed++)
        {
            var result = FrayTestRunner.Run(Target<Action>("ForgetsTheLock"),
                new FrayConfiguration { Iterations = 300, Seed = seed });

            Assert.IsType<CollectionRaceException>(result.BugFound);
            Assert.Equal(new[] { "fray-main", "writer" },
                Regex.Matches(result.ErrorReport!, "^Thread: (.*)$", RegexOptions.Multiline)
                    .Select(match => match.Groups[1].Value).Order());
        }
    }

    [Fact]
    public void TheReportShowsNoCodeOfFray()
    {
        var result = Explore(Target<Action>("AddsAsADelegate"));

        Assert.IsType<CollectionRaceException>(result.BugFound);
        var frames = result.ErrorReport!.Split('\n').Where(line => line.StartsWith("   at ")).ToList();
        Assert.Equal(4, frames.Count);
        Assert.Equal(2, frames.Count(frame => frame.StartsWith("   at Fray.TargetCode.CollectionTargets.")));
        Assert.Equal(2, frames.Count(frame => frame.StartsWith("   at System.Collections.Generic.List`1.ForEach(")));
    }

    [Fact]
    public void RacesCanBeReplayed()
    {
        var directory = Directory.CreateTempSubdirectory("fray-collection-race-").FullName;
        try
        {
            var first = FrayTestRunner.Run(Target<Action>("ForgetsTheLock"),
                new FrayConfiguration { Iterations = 300, Seed = 42, ReportDirectory = directory });
            var second = FrayTestRunner.Run(Target<Action>("ForgetsTheLock"), FrayConfiguration.Replay(first.ReportPath!));

            Assert.IsType<CollectionRaceException>(second.BugFound);
            Assert.Equal(first.ErrorReport, second.ErrorReport);
            Assert.True(second.ReplayDivergence == null, second.ReplayDivergence);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void RacesCanBeAllowed()
    {
        var target = Target<Action>("AddsTwice");
        Assert.IsType<CollectionRaceException>(Explore(target).BugFound);

        var result = Explore(target, allowRaces: true);
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    [Fact]
    public void WhatHappensAfterABugDoesNotCount()
    {
        for (var seed = 0; seed < 50; seed++)
        {
            var result = FrayTestRunner.Run(Target<Action>("FailsWhileOthersWait"),
                new FrayConfiguration { Iterations = 1, Seed = seed });

            Assert.Equal("The first bug", result.BugFound?.Message);
            Assert.Single(Regex.Matches(result.ErrorReport!, "^Thread: ", RegexOptions.Multiline));
        }
    }

    /// <summary>It would not run again, so a replay could not find the race.</summary>
    [Fact]
    public void RacesInAStaticConstructorAreNotReported()
    {
        var argument = typeof(int);
        for (var seed = 0; seed < 50; seed++)
        {
            argument = argument.MakeArrayType();
            var result = FrayTestRunner.Run(() => Target<Action<Type>>("AddsInAStaticConstructor")(argument),
                new FrayConfiguration { Iterations = 1, Seed = seed });
            Assert.True(result.BugFound == null, result.ErrorReport);
        }
    }

    // -----------------------------------------------------------------
    // Sharing that works
    // -----------------------------------------------------------------

    [Theory]
    [InlineData("with a lock")]
    [InlineData("one after the other")]
    [InlineData("through a queue")]
    [InlineData("counting while another one adds")]
    [InlineData("different elements of a list")]
    [InlineData("different elements of a linked list")]
    [InlineData("different keys of a dictionary")]
    [InlineData("different keys of a sorted dictionary")]
    [InlineData("different keys of a sorted list")]
    [InlineData("different keys with a comparer of the test")]
    [InlineData("readers")]
    [InlineData("a hashtable with one writer")]
    [InlineData("bits with one writer")]
    [InlineData("the first node while another one adds")]
    [InlineData("synchronized collections")]
    [InlineData("several calls with the lock of a synchronized collection")]
    [InlineData("concurrent collections")]
    [InlineData("a query that has read the first list")]
    [InlineData("an ordered copy")]
    [InlineData("immutable collections")]
    [InlineData("a class with a lock")]
    [InlineData("a class that also reads with a lock")]
    [InlineData("a class of another project")]
    [InlineData("a class that implements an interface again")]
    [InlineData("a class with a collection")]
    [InlineData("one collection per thread")]
    public void CollectionsCanBeShared(string how) =>
        AssertPasses(() => Target<Action<string>>("SharesACollection")(how));

    // -----------------------------------------------------------------
    // Between two calls
    // -----------------------------------------------------------------

    [Theory]
    [InlineData("ConcurrentDictionary")]
    [InlineData("ConcurrentQueue")]
    [InlineData("ConcurrentStack")]
    [InlineData("ConcurrentBag")]
    [InlineData("IProducerConsumerCollection")]
    [InlineData("Hashtable.Synchronized")]
    [InlineData("a Hashtable.Synchronized without its lock")]
    [InlineData("a list with a lock for each call")]
    [InlineData("a whole array")]
    [InlineData("the factory of GetOrAdd")]
    [InlineData("the factory of AddOrUpdate")]
    public void FindsChangesBetweenTwoCalls(string what)
    {
        var result = Explore(() => Target<Action<string>>("ChecksBeforeItActs")(what));
        Assert.Equal("Somebody else was faster.", result.BugFound?.Message);
    }

    /// <summary>They are there to be shared, unlike other collections.</summary>
    [Fact]
    public void ConcurrentCollectionsAreAlwaysControlled()
    {
        var assembly = _fixture.CallsOnlyAssembly;
        var result = Explore(() => Target<Action<string>>("ChecksBeforeItActs", assembly)("ConcurrentDictionary"));
        Assert.Equal("Somebody else was faster.", result.BugFound?.Message);

        result = Explore(Target<Action>("AddsTwice", assembly));
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    /// <summary>Looks for threads that are about to do something whose order matters.</summary>
    private sealed class RaceFinder : IScheduler
    {
        private readonly RandomScheduler _scheduler;

        public RaceFinder(IRandomness randomness) => _scheduler = new RandomScheduler(randomness);

        public bool HasFoundRace { get; private set; }

        public ThreadContext ScheduleNextOperation(IReadOnlyList<ThreadContext> threads,
            IReadOnlyCollection<ThreadContext> allThreads)
        {
            HasFoundRace |= threads.Any(thread => thread.PendingOperation is RacingOperation operation &&
                threads.Any(other => other != thread && operation.IsRacing(other.PendingOperation)));
            return _scheduler.ScheduleNextOperation(threads, allThreads);
        }

        public IScheduler NextIteration(IRandomness randomness) => this;
    }

    [Theory]
    [InlineData("two writes", true)]
    [InlineData("a write and a read", true)]
    [InlineData("a write and an enumerator", true)]
#if NET10_0_OR_GREATER
    [InlineData("a write through a lookup and a read", true)]
#endif
    [InlineData("two reads", false)]
    [InlineData("different dictionaries", false)]
    public void SchedulersKnowWhenTheOrderMatters(string calls, bool matters)
    {
        RaceFinder scheduler = null!;
        var result = FrayTestRunner.Run(() => Target<Action<string>>("SharesAConcurrentDictionary")(calls), new FrayConfiguration
        {
            Iterations = 100,
            Seed = 42,
            SchedulerFactory = randomness => scheduler = new RaceFinder(randomness),
        });
        Assert.True(result.BugFound == null, result.ErrorReport);
        Assert.Equal(matters, scheduler.HasFoundRace);
    }

    [Fact]
    public void FactoriesWorkLikeWithoutFray() => AssertPasses(Target<Action>("CallsFactories"));

    // -----------------------------------------------------------------
    // Scheduling points
    // -----------------------------------------------------------------

    [Theory]
    [InlineData("Add", 1)]
    [InlineData("Count", 1)]
    [InlineData("elements", 2)]
    [InlineData("foreach", 5)]
    [InlineData("foreach over an interface", 5)]
    [InlineData("foreach over a query", 5)]
    [InlineData("foreach over an ordered query", 2)]
    [InlineData("foreach over a query of an array", 5)]
#if NET10_0_OR_GREATER
    [InlineData("foreach over groups", 2)]
#else
    [InlineData("foreach over groups", 1)] // GetEnumerator reads all elements.
#endif
    [InlineData("query", 1)]
    [InlineData("query that nobody reads", 0)]
    [InlineData("query over two lists", 2)]
    [InlineData("query over the same list twice", 1)]
    [InlineData("query over a shared query", 2)]
    [InlineData("argument", 2)]
    [InlineData("argument of a constructor", 1)]
    [InlineData("argument of a method of .NET", 1)]
    [InlineData("argument of another project", 0)]
    [InlineData("part of a list", 1)]
    [InlineData("wrapper", 1)]
    [InlineData("copy", 1)]
    [InlineData("GetOrAdd", 1)]
    [InlineData("GetOrAdd with a factory", 2)]
    [InlineData("GetOrAdd with a factory it does not need", 1)]
    [InlineData("AddOrUpdate", 2)]
    [InlineData("delegate", 2)]
    [InlineData("delegate of an interface", 1)]
    [InlineData("delegate of a covariant interface", 1)]
    [InlineData("delegate of a generic method", 2)]
    [InlineData("delegate of a method with a constraint", 3)] // It also reads the whole array.
    [InlineData("delegate of a struct", 1)]
    [InlineData("whole array", 1)]
    [InlineData("array as an argument", 1)]
    [InlineData("array as an argument of the test", 0)]
    [InlineData("array as an argument of another project", 1)]
    [InlineData("length of an array", 0)]
    [InlineData("span of an array", 0)]
    [InlineData("comparer", 0)]
    [InlineData("immutable list", 0)]
    [InlineData("frozen set", 0)]
    [InlineData("text", 0)]
    [InlineData("class of the test", 0)]
    [InlineData("class of another project", 1)]
    [InlineData("null", 0)]
#if NET10_0_OR_GREATER
    [InlineData("lookup", 1)]
    [InlineData("delegate with a span", 2)]
#endif
    public void CountsTheStepsOfASharedCollection(string how, int steps) =>
        Assert.Equal(steps, Steps.Count(() => Target<Action<string>>("UsesASharedCollection")(how)));

    [Theory]
    [InlineData("list")]
    [InlineData("dictionary")]
    [InlineData("queries")]
    [InlineData("enumerator")]
    [InlineData("enumerator of an array")]
    [InlineData("wrapper")]
    [InlineData("result")]
    [InlineData("field of a new object")]
    [InlineData("null at first")]
    public void PrivateCollectionsNeedNoSteps(string kind) =>
        Assert.Equal(0, Steps.Count(() => Target<Action<string>>("UsesItsOwnCollection")(kind)));

    [Theory]
    [InlineData("to a method", 1)]
    [InlineData("to a method if it is empty", 2)]
    [InlineData("through another variable", 1)]
    [InlineData("by reference", 1)]
    [InlineData("in another list", 1)]
    [InlineData("in an array", 1)]
    [InlineData("in a tuple", 1)]
    [InlineData("in a wrapper", 1)]
    [InlineData("in a query", 1)]
    [InlineData("with an enumerator", 2)]
    [InlineData("with one of its methods", 1)]
    [InlineData("from a method", 1)]
    [InlineData("from a method or new", 1)]
    [InlineData("not at all", 0)]
    public void ACollectionIsOnlyPrivateUntilOthersMayKnowIt(string how, int steps) =>
        Assert.Equal(steps, Steps.Count(() => Target<Action<string>>("AddsToAListThatItPassedOn")(how)));
}
