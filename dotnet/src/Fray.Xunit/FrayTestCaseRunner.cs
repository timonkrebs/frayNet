using System.Reflection;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Fray.Xunit;

internal sealed class FrayTestCaseRunner : XunitTestCaseRunner
{
    private readonly FrayConfiguration _configuration;
    private readonly DataRowSource? _getRow;

    public FrayTestCaseRunner(IXunitTestCase testCase, string displayName, string? skipReason,
        object[] constructorArguments, object[] testMethodArguments, IMessageBus messageBus,
        ExceptionAggregator aggregator, CancellationTokenSource cancellationTokenSource,
        FrayConfiguration configuration, DataRowSource? getRow)
        : base(testCase, displayName, skipReason, constructorArguments, testMethodArguments, messageBus,
            aggregator, cancellationTokenSource)
    {
        _configuration = configuration;
        _getRow = getRow;
    }

    protected override XunitTestRunner CreateTestRunner(ITest test, IMessageBus messageBus, Type testClass,
        object[] constructorArguments, MethodInfo testMethod, object[] testMethodArguments, string skipReason,
        IReadOnlyList<BeforeAfterTestAttribute> beforeAfterAttributes, ExceptionAggregator aggregator,
        CancellationTokenSource cancellationTokenSource) =>
        new FrayXunitTestRunner(test, messageBus, testClass, constructorArguments, testMethod, testMethodArguments,
            skipReason, beforeAfterAttributes, new ExceptionAggregator(aggregator), cancellationTokenSource,
            _configuration, _getRow);
}

internal sealed class FrayTheoryTestCaseRunner : XunitTheoryTestCaseRunner
{
    private readonly FrayTestOptions _options;
    private readonly HashSet<object> _values = new(ReferenceEqualityComparer.Instance);
    private int _rowNumber;

    public FrayTheoryTestCaseRunner(IXunitTestCase testCase, string displayName, string? skipReason,
        object[] constructorArguments, IMessageSink diagnosticMessageSink, IMessageBus messageBus,
        ExceptionAggregator aggregator, CancellationTokenSource cancellationTokenSource, FrayTestOptions options)
        : base(testCase, displayName, skipReason, constructorArguments, diagnosticMessageSink, messageBus, aggregator,
            cancellationTokenSource) =>
        _options = options;

    /// <summary>xUnit calls this for one row after the other before it runs the first one.</summary>
    protected override XunitTestRunner CreateTestRunner(ITest test, IMessageBus messageBus, Type testClass,
        object[] constructorArguments, MethodInfo testMethod, object[] testMethodArguments, string skipReason,
        IReadOnlyList<BeforeAfterTestAttribute> beforeAfterAttributes, ExceptionAggregator aggregator,
        CancellationTokenSource cancellationTokenSource)
    {
        _rowNumber++;
        _values.UnionWith(testMethodArguments.Where(value => value != null));
        return new FrayXunitTestRunner(test, messageBus, testClass, constructorArguments, testMethod, testMethodArguments,
            skipReason ?? _options.GetSkipReason(TestCase.TestMethod, _rowNumber), beforeAfterAttributes,
            new ExceptionAggregator(aggregator), cancellationTokenSource, _options.CreateConfiguration(TestCase, _rowNumber),
            testMethodArguments.All(DataRow.IsImmutable)
                ? null
                : DataRow.GetAgain(TestCase.TestMethod, _rowNumber, _values, DiagnosticMessageSink));
    }
}
