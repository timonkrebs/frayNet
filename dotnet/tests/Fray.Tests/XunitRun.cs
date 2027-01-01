using System.Reflection;
using Fray.Rewriter;
using Fray.Xunit;
using Fray.XunitTargets;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Fray.Tests;

/// <summary>What a test has done, and what xUnit says about it.</summary>
internal sealed record TestRun(string Name)
{
    public List<string> Steps { get; } = new();

    public ITestResultMessage Result { get; set; } = null!;

    public bool HasFailed => Result is ITestFailed;

    /// <summary>The exceptions of the test itself, each with its message, no matter who has run it.</summary>
    public string[] Failures
    {
        get
        {
            var failure = (ITestFailed)Result;
            return failure.ExceptionTypes.Zip(failure.Messages, (type, message) => $"{type}: {message}")
                .Where(f => !f.StartsWith(typeof(FrayBugFoundException).FullName!) && !f.StartsWith(typeof(AggregateException).FullName!))
                .ToArray();
        }
    }

    public override string ToString() => $"{Name}: {Result.GetType().Name}\n  {string.Join("\n  ", Steps)}" +
        (HasFailed ? "\n  " + string.Join("\n  ", ((ITestFailed)Result).Messages) : "");
}

/// <summary>
/// Runs the tests of a class in Fray.XunitTargets like xUnit, including its fixtures: either as they are, without Fray, or
/// rewritten and with Fray. Only one at a time.
/// </summary>
internal sealed class XunitRun : IMessageBus, ITestFrameworkDiscoveryOptions, ITestCaseOrderer
{
    private static readonly Lazy<Assembly> Rewritten = new(() =>
    {
        const string name = "Fray.XunitTargets.Rewritten";
        // The next run overwrites it.
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "rewritten")).FullName;
        return Assembly.LoadFrom(AssemblyRewriter.Rewrite(new RewriterOptions
        {
            InputPath = Path.Combine(AppContext.BaseDirectory, "Fray.XunitTargets.dll"),
            OutputPath = Path.Combine(directory, $"{name}.dll"),
            NewAssemblyName = name,
        }).OutputPath);
    });

    private readonly bool _withFray;
    private readonly bool _preEnumerate;
    private readonly Type _journal;
    private TestRun? _current;

    public List<TestRun> Tests { get; } = new();

    /// <summary>What was done for all tests together.</summary>
    public List<string> OtherSteps { get; } = new();

    public TestRun Test => Assert.Single(Tests);

    private XunitRun(bool withFray, bool preEnumerate)
    {
        _withFray = withFray;
        _preEnumerate = preEnumerate;
        _journal = Of(typeof(Journal));
    }

    private Type Of(Type type) => _withFray ? Rewritten.Value.GetType(type.FullName!, throwOnError: true)! : type;

    /// <param name="testClass">The class.</param>
    /// <param name="method">The only method to run.</param>
    /// <param name="withFray">Whether Fray is used.</param>
    /// <param name="preEnumerate">Whether every row of a theory is a test case of its own if that is possible.</param>
    /// <param name="serialize">Whether the test cases are serialized in between, as some runners do it.</param>
    /// <param name="failing">The step that fails.</param>
    public static XunitRun Of(Type testClass, string? method = null, bool withFray = true, bool preEnumerate = true,
        bool serialize = false, string? failing = null)
    {
        var run = new XunitRun(withFray, preEnumerate);
        run.TakeSteps();
        run._journal.GetProperty(nameof(Journal.Failing))!.SetValue(null, failing);

        var type = Reflector.Wrap(run.Of(testClass));
        var xunitClass = new TestClass(new TestCollection(new TestAssembly(type.Assembly), null, "targets"), type);
        var testCases = type.GetMethods(includePrivateMethods: false)
            .Where(m => m.Name == (method ?? m.Name) && m.GetCustomAttributes(typeof(FactAttribute)).Any())
            .SelectMany(m => run.Discover(new TestMethod(xunitClass, m)));
        if (serialize)
        {
            testCases = testCases.Select(t => SerializationHelper.Deserialize<IXunitTestCase>(SerializationHelper.Serialize(t)));
        }
        // Not on a thread of xUnit, which has a SynchronizationContext.
        Task.Run(() => new XunitTestClassRunner(xunitClass, type, testCases.ToList(), new NullMessageSink(), run, run,
            new ExceptionAggregator(), new CancellationTokenSource(), new Dictionary<Type, object>()).RunAsync())
            .GetAwaiter().GetResult();
        run.OtherSteps.AddRange(run.TakeSteps());
        return run;
    }

    private IEnumerable<IXunitTestCase> Discover(ITestMethod method)
    {
        var attribute = method.Method.GetCustomAttributes(typeof(FactAttribute)).Single();
        var isTheory = ((IReflectionAttributeInfo)attribute).Attribute is TheoryAttribute;
        var sink = new NullMessageSink();
        IXunitTestCaseDiscoverer discoverer = (_withFray, isTheory) switch
        {
            (true, true) => new FrayTheoryDiscoverer(sink),
            (true, false) => new FrayFactDiscoverer(sink),
            (false, true) => new TheoryDiscoverer(sink),
            (false, false) => new FactDiscoverer(sink),
        };
        return discoverer.Discover(this, method, attribute);
    }

    private string[] TakeSteps() => (string[])_journal.GetMethod(nameof(Journal.TakeAll))!.Invoke(null, null)!;

    TValue ITestFrameworkOptions.GetValue<TValue>(string name) =>
        name == "xunit.discovery.PreEnumerateTheories" ? (TValue)(object)_preEnumerate : default!;

    void ITestFrameworkOptions.SetValue<TValue>(string name, TValue value) { }

    IEnumerable<TTestCase> ITestCaseOrderer.OrderTestCases<TTestCase>(IEnumerable<TTestCase> testCases) => testCases;

    bool IMessageBus.QueueMessage(IMessageSinkMessage message)
    {
        switch (message)
        {
            case ITestStarting starting:
                OtherSteps.AddRange(TakeSteps());
                _current = new TestRun(starting.Test.DisplayName);
                Tests.Add(_current);
                break;
            case ITestResultMessage result:
                _current!.Result = result;
                _current.Steps.AddRange(TakeSteps());
                break;
        }
        return true;
    }

    void IDisposable.Dispose() { }
}
