using Xunit;
using Xunit.Sdk;

namespace Fray.Xunit;

/// <summary>
/// The same as <see cref="FrayFactAttribute"/> for a test with parameters. Every row of
/// its data, which comes from <see cref="InlineDataAttribute"/>, <see cref="MemberDataAttribute"/>
/// or <see cref="ClassDataAttribute"/>, is a test of its own.
///
/// Every iteration has its own arguments: Fray copies those that can be serialized, and
/// gets the data once more for all others that the test could change.
/// </summary>
[XunitTestCaseDiscoverer("Fray.Xunit.FrayTheoryDiscoverer", "Fray.Xunit")]
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public class FrayTheoryAttribute : TheoryAttribute
{
    /// <inheritdoc cref="FrayFactAttribute.Iterations"/>
    public int Iterations { get; set; } = 100;

    /// <inheritdoc cref="FrayFactAttribute.Seed"/>
    public int Seed { get; set; } = FrayFactAttribute.NoSeed;

    /// <inheritdoc cref="FrayFactAttribute.Scheduler"/>
    public SchedulerKind Scheduler { get; set; } = SchedulerKind.Pos;

    /// <inheritdoc cref="FrayFactAttribute.MaxScheduledSteps"/>
    public int MaxScheduledSteps { get; set; } = 100_000;

    /// <inheritdoc cref="FrayFactAttribute.AllowUncontrolledThreads"/>
    public bool AllowUncontrolledThreads { get; set; }

    /// <inheritdoc cref="FrayFactAttribute.AllowCollectionRaces"/>
    public bool AllowCollectionRaces { get; set; }

    /// <inheritdoc cref="FrayFactAttribute.RealClocks"/>
    public bool RealClocks { get; set; }

    /// <summary>
    /// Saves the failing schedule in a folder named after the test and the number of the
    /// row below this directory, which is relative to the working directory of the test
    /// process.
    /// </summary>
    public string? ReportDirectory { get; set; }

    /// <summary>
    /// Path of a saved schedule to run instead of exploring. The other rows are skipped.
    /// </summary>
    public string? Replay { get; set; }
}
