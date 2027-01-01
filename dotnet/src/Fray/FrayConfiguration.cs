using Fray.Core.Randomness;
using Fray.Core.Scheduling;

namespace Fray;

public enum SchedulerKind
{
    /// <summary>Uniformly random choice at every scheduling point.</summary>
    Random,

    /// <summary>Deterministic first-come-first-served execution (no exploration).</summary>
    Fifo,

    /// <summary>Probabilistic Concurrency Testing (random priorities + switch points).</summary>
    Pct,

    /// <summary>Partial Order Sampling (random priorities, which change when operations race).</summary>
    Pos,

    /// <summary>Selectively Uniform Random Walk (uniform sampling of racing-operation interleavings).</summary>
    Surw,
}

/// <summary>
/// Configuration of a Fray test run.
///
/// Plays the role of <c>org.pastalab.fray.core.command.Configuration</c>.
/// </summary>
public sealed class FrayConfiguration
{
    /// <summary>Maximum number of schedules to explore, at least 1.</summary>
    public int Iterations { get; set; } = 100;

    /// <summary>
    /// How to choose the thread that goes on. The default needs the fewest iterations to find most bugs.
    /// </summary>
    public SchedulerKind Scheduler { get; set; } = SchedulerKind.Pos;

    /// <summary>Overrides <see cref="Scheduler"/> with a custom scheduler.</summary>
    public Func<IRandomness, IScheduler>? SchedulerFactory { get; set; }

    /// <summary>Seed for reproducible exploration; random when null.</summary>
    public int? Seed { get; set; }

    /// <summary>
    /// Cuts an iteration off after this many scheduling steps because it may be
    /// stuck in an endless loop; 0 disables the limit. Such iterations are counted
    /// in <see cref="FrayResult.AbortedIterations"/>.
    /// </summary>
    public int MaxScheduledSteps { get; set; } = 100_000;

    /// <summary>
    /// Report an iteration that exceeds <see cref="MaxScheduledSteps"/> as a bug,
    /// unless a thread waits for a timeout that could still end it. Most conclusive
    /// with <see cref="SchedulerKind.Pos"/> and <see cref="SchedulerKind.Random"/>: with the
    /// others, the very thread that a correct spin-wait is waiting for may have to wait for
    /// thousands of steps itself.
    /// </summary>
    public bool ReportLivelocks { get; set; }

    /// <summary>
    /// Do not fail when code of the test runs on threads that Fray does not
    /// control, for example because an assembly was not rewritten. Only meant for
    /// threads that do not matter for the test, such as the one of a logger: Fray
    /// finds no bugs there.
    /// </summary>
    public bool AllowUncontrolledThreads { get; set; }

    /// <summary>
    /// Do not fail when two threads use the same collection at the same time that is
    /// not thread-safe, such as a <c>List&lt;T&gt;</c>, and at least one of them changes
    /// it. The same goes for a <c>StringBuilder</c>, a <c>Random</c>, a stream, and a
    /// reader or writer, and for two threads that read from a channel that was created
    /// for a single reader. Fray then executes both calls one after the other, although
    /// they can get in each other's way in reality.
    /// </summary>
    public bool AllowCollectionRaces { get; set; }

    /// <summary>Do not treat unhandled exceptions in controlled threads as bugs.</summary>
    public bool IgnoreUnhandledExceptions { get; set; }

    /// <summary>
    /// Model <see cref="FrayThread.Sleep"/> as a yield instead of a timed block.
    /// Infinite sleeps still block.
    /// </summary>
    public bool SleepAsYield { get; set; }

    /// <summary>
    /// Lets timeouts that are up to half a second apart elapse in any order,
    /// because threads are not punctual in reality either, and does not wait for
    /// them. Time only passes while no thread has anything else to do, or if the others
    /// do not stop working for a long time.
    /// </summary>
    public bool IgnoreTimedBlock { get; set; } = true;

    /// <summary>
    /// With <see cref="IgnoreTimedBlock"/> disabled, timeouts elapse in their
    /// order: Sleep(50) ends before Sleep(100). This skips the time until the next
    /// one instead of waiting for it.
    /// </summary>
    public bool VirtualClock { get; set; }

    /// <summary>
    /// Do not let the clocks of .NET, such as <see cref="DateTime.UtcNow"/> and
    /// <see cref="System.Diagnostics.Stopwatch"/>, show how much time has passed in the test. They
    /// always show the real time if timeouts take as long as in reality, which is the case if
    /// both <see cref="IgnoreTimedBlock"/> and <see cref="VirtualClock"/> are disabled.
    /// </summary>
    public bool RealClocks { get; set; }

    /// <summary>Explore spurious wakeups of waits, as permitted by monitor semantics.</summary>
    public bool AllowSpuriousWakeups { get; set; } = true;

    /// <summary>
    /// Abort remaining controlled threads once the test body returned. Otherwise, they run to
    /// their end, and so do async methods that are still waiting for something.
    /// </summary>
    public bool AbortThreadsAfterMainExit { get; set; } = true;

    /// <summary>Keep exploring after the first bug instead of stopping.</summary>
    public bool ExploreMode { get; set; }

    /// <summary>
    /// Count distinct thread-ordering behaviors across iterations (see
    /// <see cref="FrayResult.CoveredTimelines"/>). Enables call-site hashing
    /// of racing operations, which adds per-operation stack-walk cost.
    /// </summary>
    public bool TrackTimelineCoverage { get; set; }

    /// <summary>Directory where failing schedules are saved; null disables reports.</summary>
    public string? ReportDirectory { get; set; }

    /// <summary>Watchdog for a single iteration; guards against engine hangs.</summary>
    public int IterationTimeoutMs { get; set; } = 60_000;

    /// <summary>Path of a saved report to replay instead of exploring.</summary>
    public string? ReplayFrom { get; set; }

    public bool IsReplay => ReplayFrom != null;

    /// <summary>Configuration that replays the schedule saved at <paramref name="reportPath"/>.</summary>
    public static FrayConfiguration Replay(string reportPath) => new() { ReplayFrom = reportPath };

    internal IScheduler CreateScheduler(IRandomness randomness)
    {
        if (SchedulerFactory != null)
        {
            return SchedulerFactory(randomness);
        }
        return Scheduler switch
        {
            SchedulerKind.Random => new RandomScheduler(randomness),
            SchedulerKind.Fifo => new FifoScheduler(),
            SchedulerKind.Pct => new PctScheduler(randomness, numSwitchPoints: 3, maxStep: 0),
            SchedulerKind.Pos => new PosScheduler(randomness),
            SchedulerKind.Surw => new SurwScheduler(randomness, new Dictionary<int, int>(), new HashSet<int>()),
            _ => throw new ArgumentOutOfRangeException(nameof(Scheduler)),
        };
    }
}
