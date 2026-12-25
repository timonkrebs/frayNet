using System.Reflection;
using System.Text.RegularExpressions;
using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code whose threads share a StringBuilder, a Random, a stream, or a reader or writer.</summary>
public class UnsafeObjectTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public UnsafeObjectTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private TDelegate Target<TDelegate>(string method, Assembly? assembly = null) where TDelegate : Delegate =>
        (assembly ?? _fixture.Assembly).GetType("Fray.TargetCode.UnsafeObjectTargets")!.GetMethod(method)!
            .CreateDelegate<TDelegate>();

    private static FrayResult Explore(Action target, bool allowRaces = false) => FrayTestRunner.Run(target, new FrayConfiguration
    {
        Iterations = 300,
        Seed = 42,
        AllowCollectionRaces = allowRaces,
        IterationTimeoutMs = 10_000,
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
    [InlineData("StringBuilder.Append and StringBuilder.Append")]
    [InlineData("StringBuilder.AppendLine and StringBuilder.ToString")]
    [InlineData("StringBuilder.Insert and StringBuilder.get_Length")]
    [InlineData("StringBuilder.Append and StringBuilder.Append (in an interpolated string)")]
    [InlineData("StringBuilder.Append and StringBuilder.ToString (in an interpolated string)")]
    [InlineData("StringBuilder.Append and StringBuilder.ToString (in a sum)")]
    [InlineData("StringBuilder.Append and StringBuilder.Append (of the other one)")]
    [InlineData("StringBuilder.Remove and StringBuilder.get_Chars")]
    [InlineData("StringBuilder.Replace and StringBuilder.set_Chars")]
    [InlineData("StringBuilder.EnsureCapacity and StringBuilder.set_Chars")]
    [InlineData("StringBuilder.set_Length and StringBuilder.GetChunks")]
    [InlineData("StringBuilder.Clear and StringBuilder.Clear (as a delegate)")]
    [InlineData("StringWriter.WriteLine and StringWriter.ToString")]
    [InlineData("StringWriter.Write and StringBuilder.ToString")]
    [InlineData("StringWriter.WriteLine and StringWriter.WriteLine (as a delegate)")]
    [InlineData("StringWriter.WriteLine and StringWriter.ToString (in a generic method)")]
    [InlineData("TextWriter.SyncTextWriter.WriteLine and StringWriter.ToString")]
    [InlineData("TextWriter.SyncTextWriter.WriteLine and TextWriter.SyncTextWriter.WriteLine (of another one)")]
    [InlineData("UnsafeObjectTargets.Utf8Writer.Write and UnsafeObjectTargets.Utf8Writer.ToString")]
    [InlineData("Random.Next and Random.Next")]
    [InlineData("Random.Next and Random.Next (without a seed)")]
    [InlineData("Random.NextBytes and Random.NextDouble")]
    [InlineData("Random.Shuffle and Random.GetItems")]
    [InlineData("MemoryStream.Write and MemoryStream.WriteByte")]
    [InlineData("MemoryStream.Write and MemoryStream.ToArray")]
    [InlineData("MemoryStream.WriteAsync and MemoryStream.WriteAsync")]
    [InlineData("MemoryStream.Read and MemoryStream.ReadByte")]
    [InlineData("MemoryStream.ReadExactly and MemoryStream.set_Position")]
    [InlineData("MemoryStream.Seek and MemoryStream.CopyTo")]
    [InlineData("MemoryStream.SetLength and MemoryStream.Read")]
    [InlineData("MemoryStream.set_Capacity and MemoryStream.Write")]
    [InlineData("MemoryStream.Write and Stream.CopyTo")]
    [InlineData("MemoryStream.Write and MemoryStream.WriteTo")]
    [InlineData("MemoryStream.Write and JsonSerializer.Serialize")]
    [InlineData("MemoryStream.ReadByte and SHA256.HashData")]
    [InlineData("MemoryStream.Write and XElement.Save")]
    [InlineData("UnsafeObjectTargets.CountingStream.Write and UnsafeObjectTargets.CountingStream.ToArray")]
    [InlineData("StreamReader.ReadLine and StreamReader.ReadLine")]
    [InlineData("StreamReader.Peek and StreamReader.get_EndOfStream")]
    [InlineData("StreamReader.ReadLine and MemoryStream.ReadByte")]
    [InlineData("StreamReader.ReadToEnd and MemoryStream.set_Position")]
    [InlineData("StreamReader.ReadLineAsync and StreamReader.ReadToEndAsync")]
    [InlineData("StringReader.ReadLine and StringReader.ReadToEnd")]
    [InlineData("BinaryReader.ReadInt32 and BinaryReader.ReadChar")]
    [InlineData("BinaryReader.PeekChar and MemoryStream.ReadByte")]
    [InlineData("StreamWriter.Write and StreamWriter.WriteLine")]
    [InlineData("StreamWriter.Write and StreamWriter.Flush")]
    [InlineData("StreamWriter.WriteAsync and StreamWriter.Dispose")]
    [InlineData("StreamWriter.Write and StreamWriter.Dispose (at the end of a block)")]
    [InlineData("StreamWriter.WriteLine and MemoryStream.ToArray")]
    [InlineData("StreamWriter.Flush and MemoryStream.ToArray")]
    [InlineData("BinaryWriter.Write and BinaryWriter.Write")]
    [InlineData("BinaryWriter.Seek and MemoryStream.Write")]
    [InlineData("IndentedTextWriter.Write and IndentedTextWriter.WriteLine")]
    [InlineData("IndentedTextWriter.Write and StringWriter.Write")]
    [InlineData("BufferedStream.Write and BufferedStream.WriteAsync")]
    [InlineData("BufferedStream.get_Length and BufferedStream.get_Position")]
    [InlineData("DeflateStream.Write and DeflateStream.WriteAsync")]
    [InlineData("CryptoStream.Write and CryptoStream.FlushFinalBlock")]
    [InlineData("AnonymousPipeServerStream.Write and AnonymousPipeServerStream.WriteByte")]
    [InlineData("FileStream.Write and FileStream.Write")]
    [InlineData("FileStream.Write and FileStream.Flush")]
    [InlineData("FileStream.Write and FileStream.get_Length")]
    [InlineData("FileStream.ReadByte and FileStream.get_Position")]
    [InlineData("FileStream.Write and FileStream.Close")]
    [InlineData("FileStream.ReadByte and FileStream.CopyTo")]
    public void FindsSimultaneousCalls(string calls)
    {
        var result = Explore(() => Target<Action<string>>("CallsAtTheSameTime")(calls));

        var methods = calls.Split(" (")[0].Split(" and ");
        AssertReports(result, methods[0], methods[1]);
    }

    private static void AssertReports(FrayResult result, string first, string second)
    {
        Assert.True(result.BugFound is CollectionRaceException, result.ErrorReport ?? "There was no report.");
        Assert.True(
            result.BugFound.Message.Contains($"one calls {first}, and the other one calls {second}.") ||
            result.BugFound.Message.Contains($"one calls {second}, and the other one calls {first}."), result.BugFound.Message);
    }

    [Theory]
    [InlineData("StringBuilder.Append and StringBuilder.Append", "StringBuilder",
        "text can get lost or mixed up, and this call or a later one can fail or never return")]
    [InlineData("Random.Next and Random.Next", "Random",
        "both can get the same numbers, and a Random with a seed may only return 0 from then on")]
    [InlineData("MemoryStream.Write and MemoryStream.WriteByte", "MemoryStream",
        "data can get lost or mixed up, and this call or a later one can fail")]
    public void TheReportSaysWhatCanHappen(string calls, string type, string consequences)
    {
        var result = Explore(() => Target<Action<string>>("CallsAtTheSameTime")(calls));

        var methods = calls.Split(" and ");
        Assert.Contains(result.BugFound?.Message, new[] { (0, 1), (1, 0) }.Select(order =>
            $"Two threads use the same {type} at the same time, although it is not thread-safe: " +
            $"one calls {methods[order.Item1]}, and the other one calls {methods[order.Item2]}. In reality, {consequences}. " +
            "If this does not matter for the test, set AllowCollectionRaces to true."));
    }

    /// <summary>One of the threads may use it through another object.</summary>
    [Theory]
    [InlineData("StringWriter.WriteLine and StringWriter.ToString", "StringWriter")]
    [InlineData("StringWriter.Write and StringBuilder.ToString", "StringBuilder")]
    [InlineData("TextWriter.SyncTextWriter.WriteLine and StringWriter.ToString", "StringWriter")]
    [InlineData("StreamWriter.WriteLine and MemoryStream.ToArray", "MemoryStream")]
    [InlineData("BinaryWriter.Write and BinaryWriter.Write", "BinaryWriter")]
    [InlineData("MemoryStream.Write and JsonSerializer.Serialize", "MemoryStream")]
    public void TheReportNamesWhatBothThreadsUse(string calls, string type)
    {
        var result = Explore(() => Target<Action<string>>("CallsAtTheSameTime")(calls));
        Assert.StartsWith($"Two threads use the same {type} at the same time, ", result.BugFound?.Message);
    }

    [Fact]
    public void TheReportShowsWhereBothThreadsAre()
    {
        var result = Explore(Target<Action>("ForgetsTheLock"));

        Assert.IsType<CollectionRaceException>(result.BugFound);
        foreach (var (thread, method) in new[] { ("writer", "Write"), ("fray-main", "Read") })
        {
            // The exception stands between both lines for the thread that has come second.
            Assert.Matches($@"\nThread: {thread}\n(.*\n)?   at Fray\.TargetCode\.UnsafeObjectTargets\.{method}\(StringBuilder log\)" +
                @" in .*UnsafeObjectTargets\.cs:line \d+\n", result.ErrorReport);
        }
    }

    [Theory]
    [InlineData("StringBuilder.Append and StringBuilder.Append")]
    [InlineData("Random.Next and Random.Next")]
    [InlineData("StreamWriter.Write and StreamWriter.Flush")]
    public void RacesCanBeReplayed(string calls)
    {
        var directory = Directory.CreateTempSubdirectory("fray-unsafe-object-").FullName;
        try
        {
            var target = () => Target<Action<string>>("CallsAtTheSameTime")(calls);
            var first = FrayTestRunner.Run(target,
                new FrayConfiguration { Iterations = 300, Seed = 42, ReportDirectory = directory });
            var second = FrayTestRunner.Run(target, FrayConfiguration.Replay(first.ReportPath!));

            Assert.IsType<CollectionRaceException>(second.BugFound);
            Assert.Equal(first.ErrorReport, second.ErrorReport);
            Assert.True(second.ReplayDivergence == null, second.ReplayDivergence);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("StringBuilder.Append and StringBuilder.Append")]
    [InlineData("Random.Next and Random.Next")]
    [InlineData("MemoryStream.Write and MemoryStream.WriteByte")]
    public void RacesCanBeAllowed(string calls)
    {
        var result = Explore(() => Target<Action<string>>("CallsAtTheSameTime")(calls), allowRaces: true);
        Assert.True(result.BugFound == null, result.ErrorReport);
    }

    // -----------------------------------------------------------------
    // Sharing that works
    // -----------------------------------------------------------------

    [Theory]
    [InlineData("with a lock")]
    [InlineData("one after the other")]
    [InlineData("Random.Shared")]
    [InlineData("readers of a text")]
    [InlineData("different characters")]
    [InlineData("readers of a stream")]
    [InlineData("the stream of a reader that has read ahead")]
    [InlineData("the length of a stream while another one writes")]
    [InlineData("a stream that ignores Flush")]
    [InlineData("async methods of a file")]
    [InlineData("the length of a file that nobody writes to")]
    [InlineData("a pipe with a reader and a writer")]
    [InlineData("synchronized writers")]
    [InlineData("synchronized streams")]
    [InlineData("several calls with the lock of a synchronized writer")]
    [InlineData("a stream with the lock of a synchronized one")]
    [InlineData("a synchronized writer of the test")]
    [InlineData("a synchronized writer of the test that uses another one")]
    [InlineData("a synchronized writer of the test with a lock of its own")]
    [InlineData("a synchronized reader of the test")]
    [InlineData("a synchronized stream of the test")]
    [InlineData("the console with a writer of the test")]
    [InlineData("several calls with the lock of the console")]
    [InlineData("the input of the console")]
    [InlineData("null objects")]
    [InlineData("a stream that others have closed already")]
    [InlineData("writers that leave the stream open")]
    [InlineData("a class with a lock")]
    [InlineData("a class with a lock behind two writers")]
    [InlineData("a Random with a lock")]
    [InlineData("a class of its own")]
    [InlineData("one per thread")]
    public void ObjectsCanBeShared(string how) => AssertPasses(() => Target<Action<string>>("SharesAnObject")(how));

    // -----------------------------------------------------------------
    // Between two calls
    // -----------------------------------------------------------------

    [Theory]
    [InlineData("a StringBuilder with a lock for each call")]
    [InlineData("a synchronized stream")]
    public void FindsChangesBetweenTwoCalls(string what)
    {
        var result = Explore(() => Target<Action<string>>("ChecksBeforeItActs")(what));
        Assert.Equal("Somebody else was faster.", result.BugFound?.Message);
    }

    // -----------------------------------------------------------------
    // Synchronized writers
    // -----------------------------------------------------------------

    [Fact]
    public void FindsOutputInAnotherOrder()
    {
        var result = Explore(Target<Action>("PrintsWithoutALock"));
        Assert.Equal("xzy", result.BugFound?.Message);
    }

    [Fact]
    public void FindsWhoReadsTheOutputTooEarly()
    {
        var result = Explore(Target<Action>("ReadsTheOutputTooEarly"));
        AssertReports(result, "Console.WriteLine", "StringWriter.ToString");
        Assert.StartsWith("Two threads use the same StringWriter at the same time, ", result.BugFound!.Message);
    }

    [Fact]
    public void FindsDeadlocksWithTheLockOfAWriter()
    {
        var result = Explore(Target<Action>("WritesUnderAnotherLock"));
        Assert.True(result.BugFound is DeadlockException, result.ErrorReport ?? "There was no report.");
    }

    // -----------------------------------------------------------------
    // Scheduling points
    // -----------------------------------------------------------------

    [Theory]
    [InlineData("Append", 1)]
    [InlineData("Append twice", 2)]
    [InlineData("interpolated string", 3)]
    [InlineData("interpolated line", 2)]
    [InlineData("ToString", 1)]
    [InlineData("ToString of a text that is null", 0)]
    [InlineData("text in an interpolated string", 1)]
    [InlineData("text in a sum", 1)]
    [InlineData("characters", 2)]
    [InlineData("chunks", 3)]
#if NET11_0_OR_GREATER
    [InlineData("runes", 6)]
#endif
    [InlineData("largest capacity", 0)]
    [InlineData("text in an array", 1)]
    [InlineData("text in a list", 0)]
    [InlineData("text as an object", 2)]
    [InlineData("text behind a reference", 1)]
    [InlineData("name of a stream", 0)]
    [InlineData("Next", 1)]
    [InlineData("Random.Shared", 0)]
    [InlineData("Write", 1)]
    [InlineData("Flush", 0)]
    [InlineData("properties", 0)]
    [InlineData("Position", 2)]
    [InlineData("using block", 2)]
    [InlineData("using block for any object", 0)]
    [InlineData("wrapper", 3)]
    [InlineData("writer that flushes", 3)]
    [InlineData("writer of numbers", 1)]
    [InlineData("StringWriter", 1)]
    [InlineData("StringWriter that is null", 0)]
    [InlineData("encoding", 0)]
    [InlineData("text behind a writer", 0)]
    [InlineData("synchronized writer", 2)]
    [InlineData("synchronized writer of the test", 1)]
    [InlineData("console", 0)]
    [InlineData("console that writes to a text", 2)]
    [InlineData("console that ignores the text", 0)]
    [InlineData("argument", 1)]
    [InlineData("argument of the test", 1)]
    [InlineData("delegate", 2)]
    [InlineData("stream of the test", 1)]
    public void CountsTheStepsOfASharedObject(string how, int steps) =>
        Assert.Equal(steps, Steps.Count(() => Target<Action<string>>("UsesASharedObject")(how)));

    [Theory]
    [InlineData("text")]
    [InlineData("chain")]
    [InlineData("interpolated string")]
    [InlineData("loop")]
    [InlineData("random numbers")]
    [InlineData("stream")]
    [InlineData("reader and writer")]
    [InlineData("file")]
    [InlineData("StringWriter")]
    [InlineData("arguments")]
    [InlineData("null at first")]
    public void PrivateObjectsNeedNoSteps(string kind) =>
        Assert.Equal(0, Steps.Count(() => Target<Action<string>>("UsesItsOwnObject")(kind)));

    [Theory]
    [InlineData("text")]
    [InlineData("stream")]
    [InlineData("random numbers")]
    [InlineData("list")]
    [InlineData("array")]
    public void PrivateObjectsOfAsyncMethodsNeedNoSteps(string kind) => Assert.Equal(0, Steps.Count(() =>
        Assert.True(Target<Func<string, Task>>("UsesItsOwnObjectWhileItWaits")(kind).IsCompletedSuccessfully)));

    [Theory]
    [InlineData("argument", 2)]
    [InlineData("result of a method", 2)]
    [InlineData("passed on in between", 2)]
    public void AsyncMethodsCanShareObjects(string how, int steps) => Assert.Equal(steps, Steps.Count(() =>
        Assert.True(Target<Func<string, Task>>("SharesAnObjectWhileItWaits")(how).IsCompletedSuccessfully)));

    [Fact]
    public void AnAsyncIteratorOnlySharesWhatItReturns()
    {
        int Count(string what) => Steps.Count(() =>
            Assert.True(Target<Func<string, Task>>("EnumeratesObjects")(what).IsCompletedSuccessfully));

        var steps = Count("a constant");
        Assert.Equal(steps, Count("the content of a text"));
        // Both changes, and the length that the loop looks at.
        Assert.Equal(steps + 3, Count("a text"));
    }

    [Theory]
    [InlineData("to a method", 1)]
    [InlineData("at the end of a chain", 2)]
    [InlineData("with an interpolated string", 2)]
    [InlineData("in another list", 1)]
    [InlineData("in a writer", 1)]
    [InlineData("with one of its methods", 1)]
    [InlineData("through its buffer", 2)]
    [InlineData("to another object", 1)]
    [InlineData("not at all", 0)]
    public void AnObjectIsOnlyPrivateUntilOthersMayKnowIt(string how, int steps) =>
        Assert.Equal(steps, Steps.Count(() => Target<Action<string>>("UsesWhatItPassedOn")(how)));
}
