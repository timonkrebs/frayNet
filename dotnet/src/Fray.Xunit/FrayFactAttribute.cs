using Xunit;
using Xunit.Sdk;

namespace Fray.Xunit;

/// <summary>
/// Marks a test that runs under Fray's controlled concurrency exploration:
/// it is executed once per iteration with a different schedule until a bug is
/// found or the iteration budget is exhausted. On failure the thrown
/// <see cref="FrayBugFoundException"/> carries the engine's report and the seed
/// that finds the same bug again.
///
/// The method may return void, a <see cref="Task"/> or a <see cref="ValueTask"/>.
/// Every iteration has its own instance of the test class. Creating it and
/// everything else that xUnit does before and after a test is a part of the
/// iteration, such as <see cref="IAsyncLifetime"/> and <see cref="IDisposable.Dispose"/>.
/// Fixtures are shared. For a test with parameters, see <see cref="FrayTheoryAttribute"/>.
///
/// The xUnit counterpart of the JVM implementation's
/// <c>@ConcurrencyTest</c> (fray-junit).
/// </summary>
[XunitTestCaseDiscoverer("Fray.Xunit.FrayFactDiscoverer", "Fray.Xunit")]
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public class FrayFactAttribute : FactAttribute
{
    /// <summary>Sentinel for "no seed configured" (attributes cannot hold int?).</summary>
    public const int NoSeed = int.MinValue;

    /// <summary>Maximum number of schedules to explore.</summary>
    public int Iterations { get; set; } = 100;

    /// <summary>Seed for reproducible exploration; random when left unset.</summary>
    public int Seed { get; set; } = NoSeed;

    /// <summary>How to choose which thread runs next.</summary>
    public SchedulerKind Scheduler { get; set; } = SchedulerKind.Pos;

    /// <summary>
    /// Cuts an iteration off after this many scheduling steps; 0 disables the
    /// limit. This fails the test as a possible endless loop. With
    /// <see cref="SchedulerKind.Pct"/>, <see cref="SchedulerKind.Surw"/> and
    /// <see cref="SchedulerKind.Fifo"/>, or while a thread waits for a timeout, the
    /// test only fails if no iteration finished, and otherwise its output says how
    /// many were cut off.
    /// </summary>
    public int MaxScheduledSteps { get; set; } = 100_000;

    /// <summary>
    /// Do not fail when code of the test runs on threads that Fray does not
    /// control. Only meant for threads that do not matter for the test, such as
    /// the one of a logger: Fray finds no bugs there.
    /// </summary>
    public bool AllowUncontrolledThreads { get; set; }

    /// <summary>
    /// Do not fail when two threads use the same collection at the same time that is
    /// not thread-safe, such as a <c>List&lt;T&gt;</c>, and at least one of them changes
    /// it. The same goes for a <c>StringBuilder</c>, a <c>Random</c>, a stream, and a
    /// reader or writer, and for two threads that read from a channel that was created
    /// for a single reader.
    /// </summary>
    public bool AllowCollectionRaces { get; set; }

    /// <summary>
    /// Do not let the clocks of .NET, such as <see cref="DateTime.UtcNow"/> and
    /// <see cref="System.Diagnostics.Stopwatch"/>, show how much time has passed in the test.
    /// Timeouts still take no real time.
    /// </summary>
    public bool RealClocks { get; set; }

    /// <summary>
    /// Saves the failing schedule in a folder named after the test below this
    /// directory, which is relative to the working directory of the test process.
    /// </summary>
    public string? ReportDirectory { get; set; }

    /// <summary>Path of a saved schedule to run instead of exploring.</summary>
    public string? Replay { get; set; }
}
