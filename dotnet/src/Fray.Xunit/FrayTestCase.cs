using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Fray.Xunit;

public class FrayFactDiscoverer : IXunitTestCaseDiscoverer
{
    private readonly IMessageSink _diagnosticMessageSink;

    public FrayFactDiscoverer(IMessageSink diagnosticMessageSink) =>
        _diagnosticMessageSink = diagnosticMessageSink;

    public IEnumerable<IXunitTestCase> Discover(ITestFrameworkDiscoveryOptions discoveryOptions,
        ITestMethod testMethod, IAttributeInfo factAttribute)
    {
        yield return new FrayTestCase(_diagnosticMessageSink,
            discoveryOptions.MethodDisplayOrDefault(),
            discoveryOptions.MethodDisplayOptionsOrDefault(),
            testMethod,
            factAttribute);
    }
}

public class FrayTestCase : XunitTestCase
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

    [EditorBrowsable(EditorBrowsableState.Never)]
    [Obsolete("Called by the de-serializer; should only be called by deriving classes for de-serialization purposes")]
    public FrayTestCase() { }

    public FrayTestCase(IMessageSink diagnosticMessageSink, TestMethodDisplay defaultMethodDisplay,
        TestMethodDisplayOptions defaultMethodDisplayOptions, ITestMethod testMethod, IAttributeInfo factAttribute)
        : base(diagnosticMessageSink, defaultMethodDisplay, defaultMethodDisplayOptions, testMethod)
    {
        _iterations = factAttribute.GetNamedArgument<int>(nameof(FrayFactAttribute.Iterations));
        _seed = factAttribute.GetNamedArgument<int>(nameof(FrayFactAttribute.Seed));
        _scheduler = factAttribute.GetNamedArgument<SchedulerKind>(nameof(FrayFactAttribute.Scheduler));
        _maxScheduledSteps = factAttribute.GetNamedArgument<int>(nameof(FrayFactAttribute.MaxScheduledSteps));
        _allowUncontrolledThreads =
            factAttribute.GetNamedArgument<bool>(nameof(FrayFactAttribute.AllowUncontrolledThreads));
        _allowCollectionRaces = factAttribute.GetNamedArgument<bool>(nameof(FrayFactAttribute.AllowCollectionRaces));
        _realClocks = factAttribute.GetNamedArgument<bool>(nameof(FrayFactAttribute.RealClocks));
        _reportDirectory = factAttribute.GetNamedArgument<string?>(nameof(FrayFactAttribute.ReportDirectory));
        _replay = factAttribute.GetNamedArgument<string?>(nameof(FrayFactAttribute.Replay));
    }

    public override void Serialize(IXunitSerializationInfo data)
    {
        base.Serialize(data);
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

    public override void Deserialize(IXunitSerializationInfo data)
    {
        base.Deserialize(data);
        _iterations = data.GetValue<int>("FrayIterations");
        _seed = data.GetValue<int>("FraySeed");
        _scheduler = (SchedulerKind)data.GetValue<int>("FrayScheduler");
        _maxScheduledSteps = data.GetValue<int>("FrayMaxScheduledSteps");
        _allowUncontrolledThreads = data.GetValue<bool>("FrayAllowUncontrolledThreads");
        _allowCollectionRaces = data.GetValue<bool>("FrayAllowCollectionRaces");
        _realClocks = data.GetValue<bool>("FrayRealClocks");
        _reportDirectory = data.GetValue<string?>("FrayReportDirectory");
        _replay = data.GetValue<string?>("FrayReplay");
    }

    public override Task<RunSummary> RunAsync(IMessageSink diagnosticMessageSink, IMessageBus messageBus,
        object[] constructorArguments, ExceptionAggregator aggregator,
        CancellationTokenSource cancellationTokenSource) =>
        new FrayTestCaseRunner(this, DisplayName, SkipReason, constructorArguments, TestMethodArguments,
            messageBus, aggregator, cancellationTokenSource, CreateConfiguration()).RunAsync();

    private FrayConfiguration CreateConfiguration() => new()
    {
        Iterations = _iterations,
        Seed = _seed == FrayFactAttribute.NoSeed ? null : _seed,
        Scheduler = _scheduler,
        MaxScheduledSteps = _maxScheduledSteps,
        ReportLivelocks = _scheduler is SchedulerKind.Pos or SchedulerKind.Random,
        AllowUncontrolledThreads = _allowUncontrolledThreads,
        AllowCollectionRaces = _allowCollectionRaces,
        RealClocks = _realClocks,
        // Tests may share a directory without overwriting each other's reports.
        ReportDirectory = _reportDirectory == null
            ? null
            : Path.Combine(_reportDirectory, ToFileName($"{TestMethod.TestClass.Class.Name}.{TestMethod.Method.Name}")),
        ReplayFrom = _replay,
    };

    /// <summary>In F#, a test can have a name such as <c>works for 1/2?</c>.</summary>
    private static string ToFileName(string name) => string.Join('_', name.Split(Path.GetInvalidFileNameChars()));
}

public class FrayTestCaseRunner : XunitTestCaseRunner
{
    private readonly FrayConfiguration _configuration;

    public FrayTestCaseRunner(IXunitTestCase testCase, string displayName, string? skipReason,
        object[] constructorArguments, object[] testMethodArguments, IMessageBus messageBus,
        ExceptionAggregator aggregator, CancellationTokenSource cancellationTokenSource,
        FrayConfiguration configuration)
        : base(testCase, displayName, skipReason, constructorArguments, testMethodArguments, messageBus,
            aggregator, cancellationTokenSource)
    {
        _configuration = configuration;
    }

    protected override Task<RunSummary> RunTestAsync() =>
        new FrayXunitTestRunner(new XunitTest(TestCase, DisplayName), MessageBus, TestClass,
            ConstructorArguments, TestMethod, TestMethodArguments, SkipReason, BeforeAfterAttributes,
            new ExceptionAggregator(Aggregator), CancellationTokenSource, _configuration).RunAsync();
}

public class FrayXunitTestRunner : XunitTestRunner
{
    private readonly FrayConfiguration _configuration;
    private string? _note;

    public FrayXunitTestRunner(ITest test, IMessageBus messageBus, Type testClass,
        object[] constructorArguments, MethodInfo testMethod, object[] testMethodArguments,
        string? skipReason, IReadOnlyList<BeforeAfterTestAttribute> beforeAfterAttributes,
        ExceptionAggregator aggregator, CancellationTokenSource cancellationTokenSource,
        FrayConfiguration configuration)
        : base(test, messageBus, testClass, constructorArguments, testMethod, testMethodArguments,
            skipReason, beforeAfterAttributes, aggregator, cancellationTokenSource)
    {
        _configuration = configuration;
    }

    protected override async Task<Tuple<decimal, string>> InvokeTestAsync(ExceptionAggregator aggregator)
    {
        var (executionTime, output) = await base.InvokeTestAsync(aggregator);
        return Tuple.Create(executionTime, output + _note);
    }

    protected override async Task<decimal> InvokeTestMethodAsync(ExceptionAggregator aggregator)
    {
        var invoker = new FrayTestInvoker(Test, MessageBus, TestClass, ConstructorArguments, TestMethod,
            TestMethodArguments, BeforeAfterAttributes, aggregator, CancellationTokenSource, _configuration);
        var executionTime = await invoker.RunAsync();
        _note = invoker.Note;
        return executionTime;
    }
}

public class FrayTestInvoker : XunitTestInvoker
{
    private readonly FrayConfiguration _configuration;

    public FrayTestInvoker(ITest test, IMessageBus messageBus, Type testClass,
        object[] constructorArguments, MethodInfo testMethod, object[] testMethodArguments,
        IReadOnlyList<BeforeAfterTestAttribute> beforeAfterAttributes, ExceptionAggregator aggregator,
        CancellationTokenSource cancellationTokenSource,
        FrayConfiguration configuration)
        : base(test, messageBus, testClass, constructorArguments, testMethod, testMethodArguments,
            beforeAfterAttributes, aggregator, cancellationTokenSource)
    {
        _configuration = configuration;
    }

    /// <summary>Something worth knowing about a test that passed; shown in its output.</summary>
    internal string? Note { get; private set; }

    protected override object? CallTestMethod(object testClassInstance)
    {
        // Async methods and iterators return before they are done, so what they
        // do after that would go unnoticed. That includes any type that can be
        // awaited, hence no list of unsupported types.
        if (TestMethod.ReturnType != typeof(void) || TestMethod.IsDefined(typeof(AsyncStateMachineAttribute)))
        {
            throw new NotSupportedException(
                "[FrayFact] only supports synchronous test methods that return void. Use a synchronous test " +
                "body (it may start controlled async work and Wait for it).");
        }

        var result = FrayTestRunner.Run(() =>
        {
            try
            {
                TestMethod.Invoke(testClassInstance, TestMethodArguments);
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            }
        }, _configuration);

        result.ThrowIfBugFound();
        if (result.ReplayDivergence != null)
        {
            throw new InvalidOperationException(
                "The replay did not follow the recorded schedule, so it cannot tell whether the bug is gone: " +
                result.ReplayDivergence);
        }
        if (result.AbortedIterations == result.Iterations)
        {
            throw new InvalidOperationException(
                $"None of the {result.Iterations} iterations finished within {_configuration.MaxScheduledSteps} " +
                "scheduling steps, so the test checked nothing beyond that point. Typical causes are a loop that " +
                "runs until a timeout of another thread elapses (which only happens once no other thread can " +
                "run), an endless loop (the Random scheduler shows where), or a test that needs a higher " +
                "MaxScheduledSteps.");
        }
        if (result.AbortedIterations > 0)
        {
            Note = $"Fray cut off {result.AbortedIterations} of {result.Iterations} iterations after " +
                   $"{_configuration.MaxScheduledSteps} scheduling steps.\n";
        }
        return null;
    }
}
