using Xunit.Abstractions;
using Xunit.Sdk;

namespace Fray.Xunit;

/// <summary>What is set at a <see cref="FrayFactAttribute"/> or a <see cref="FrayTheoryAttribute"/>.</summary>
internal sealed class FrayTestOptions
{
    private int _iterations;
    private int _seed;
    private SchedulerKind _scheduler;
    private int _maxScheduledSteps;
    private bool _allowUncontrolledThreads;
    private bool _allowCollectionRaces;
    private bool _realClocks;
    private string? _reportDirectory;
    private string? _replay;

    public static FrayTestOptions Of(IAttributeInfo attribute) => new()
    {
        _iterations = attribute.GetNamedArgument<int>(nameof(FrayFactAttribute.Iterations)),
        _seed = attribute.GetNamedArgument<int>(nameof(FrayFactAttribute.Seed)),
        _scheduler = attribute.GetNamedArgument<SchedulerKind>(nameof(FrayFactAttribute.Scheduler)),
        _maxScheduledSteps = attribute.GetNamedArgument<int>(nameof(FrayFactAttribute.MaxScheduledSteps)),
        _allowUncontrolledThreads = attribute.GetNamedArgument<bool>(nameof(FrayFactAttribute.AllowUncontrolledThreads)),
        _allowCollectionRaces = attribute.GetNamedArgument<bool>(nameof(FrayFactAttribute.AllowCollectionRaces)),
        _realClocks = attribute.GetNamedArgument<bool>(nameof(FrayFactAttribute.RealClocks)),
        _reportDirectory = attribute.GetNamedArgument<string?>(nameof(FrayFactAttribute.ReportDirectory)),
        _replay = attribute.GetNamedArgument<string?>(nameof(FrayFactAttribute.Replay)),
    };

    public static FrayTestOptions Deserialize(IXunitSerializationInfo data) => new()
    {
        _iterations = data.GetValue<int>("FrayIterations"),
        _seed = data.GetValue<int>("FraySeed"),
        _scheduler = (SchedulerKind)data.GetValue<int>("FrayScheduler"),
        _maxScheduledSteps = data.GetValue<int>("FrayMaxScheduledSteps"),
        _allowUncontrolledThreads = data.GetValue<bool>("FrayAllowUncontrolledThreads"),
        _allowCollectionRaces = data.GetValue<bool>("FrayAllowCollectionRaces"),
        _realClocks = data.GetValue<bool>("FrayRealClocks"),
        _reportDirectory = data.GetValue<string?>("FrayReportDirectory"),
        _replay = data.GetValue<string?>("FrayReplay"),
    };

    public void Serialize(IXunitSerializationInfo data)
    {
        data.AddValue("FrayIterations", _iterations);
        data.AddValue("FraySeed", _seed);
        data.AddValue("FrayScheduler", (int)_scheduler);
        data.AddValue("FrayMaxScheduledSteps", _maxScheduledSteps);
        data.AddValue("FrayAllowUncontrolledThreads", _allowUncontrolledThreads);
        data.AddValue("FrayAllowCollectionRaces", _allowCollectionRaces);
        data.AddValue("FrayRealClocks", _realClocks);
        data.AddValue("FrayReportDirectory", _reportDirectory);
        data.AddValue("FrayReplay", _replay);
    }

    /// <param name="testCase">The test.</param>
    /// <param name="row">Which row of the data of a theory it is, beginning with 1. 0 if it is none.</param>
    public FrayConfiguration CreateConfiguration(IXunitTestCase testCase, int row)
    {
        var configuration = new FrayConfiguration
        {
            Iterations = _iterations,
            Seed = _seed == FrayFactAttribute.NoSeed ? null : _seed,
            Scheduler = _scheduler,
            MaxScheduledSteps = _maxScheduledSteps,
            // The others can let the very thread wait for a long time that the loop is waiting for.
            ReportLivelocks = _scheduler is SchedulerKind.Pos or SchedulerKind.Random,
            AllowUncontrolledThreads = _allowUncontrolledThreads,
            AllowCollectionRaces = _allowCollectionRaces,
            RealClocks = _realClocks,
            // Tests may share a directory without overwriting each other's reports.
            ReportDirectory = _reportDirectory == null
                ? null
                : Path.Combine(_reportDirectory, GetFolder(testCase.TestMethod, row)),
            ReplayFrom = _replay,
        };
        if (testCase.Timeout > 0)
        {
            configuration.IterationTimeoutMs = testCase.Timeout;
        }
        return configuration;
    }

    /// <summary>
    /// Why there is nothing to do for a row, because it is another one that is replayed. Null if nobody can tell, because
    /// the recording is no longer where Fray has saved it.
    /// </summary>
    public string? GetSkipReason(ITestMethod testMethod, int row)
    {
        var recorded = Path.GetFileName(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(_replay ?? "")));
        return row > 0 && recorded?.StartsWith(GetFolder(testMethod, 0) + RowSuffix, StringComparison.Ordinal) == true &&
            recorded != GetFolder(testMethod, row)
                ? $"Only the row that was recorded is replayed: {recorded}"
                : null;
    }

    private const string RowSuffix = "-row";

    /// <summary>In F#, a test can have a name such as <c>works for 1/2?</c>.</summary>
    private static string GetFolder(ITestMethod testMethod, int row) =>
        string.Join('_', $"{testMethod.TestClass.Class.Name}.{testMethod.Method.Name}".Split(Path.GetInvalidFileNameChars())) +
        (row == 0 ? "" : $"{RowSuffix}{row}");
}
