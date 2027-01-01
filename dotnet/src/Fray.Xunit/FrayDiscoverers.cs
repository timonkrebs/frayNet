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
        var display = discoveryOptions.MethodDisplayOrDefault();
        var displayOptions = discoveryOptions.MethodDisplayOptionsOrDefault();
        var mistake = testMethod.Method.GetParameters().Any()
            ? "[FrayFact] methods are not allowed to have parameters. Did you mean to use [FrayTheory]?"
            : testMethod.Method.IsGenericMethodDefinition
                ? "[FrayFact] methods are not allowed to be generic."
                : null;
        yield return mistake == null
            ? new FrayTestCase(_diagnosticMessageSink, display, displayOptions, testMethod, factAttribute)
            : new ExecutionErrorTestCase(_diagnosticMessageSink, display, displayOptions, testMethod, mistake);
    }
}

public class FrayTheoryDiscoverer : TheoryDiscoverer
{
    public FrayTheoryDiscoverer(IMessageSink diagnosticMessageSink) : base(diagnosticMessageSink) { }

    public override IEnumerable<IXunitTestCase> Discover(ITestFrameworkDiscoveryOptions discoveryOptions,
        ITestMethod testMethod, IAttributeInfo theoryAttribute)
    {
        var testCases = base.Discover(discoveryOptions, testMethod, theoryAttribute).ToList();
        var rowNumber = 0;
        foreach (var testCase in testCases.Where(t => t is not ExecutionErrorTestCase))
        {
            rowNumber++;
            if (testCase is FrayTestCase row)
            {
                row.RowNumber = rowNumber;
            }
        }
        return testCases;
    }

    protected override IEnumerable<IXunitTestCase> CreateTestCasesForDataRow(
        ITestFrameworkDiscoveryOptions discoveryOptions, ITestMethod testMethod, IAttributeInfo theoryAttribute,
        object[] dataRow)
    {
        yield return new FrayTestCase(DiagnosticMessageSink, discoveryOptions.MethodDisplayOrDefault(),
            discoveryOptions.MethodDisplayOptionsOrDefault(), testMethod, theoryAttribute, dataRow);
    }

    protected override IEnumerable<IXunitTestCase> CreateTestCasesForTheory(
        ITestFrameworkDiscoveryOptions discoveryOptions, ITestMethod testMethod, IAttributeInfo theoryAttribute)
    {
        yield return new FrayTheoryTestCase(DiagnosticMessageSink, discoveryOptions.MethodDisplayOrDefault(),
            discoveryOptions.MethodDisplayOptionsOrDefault(), testMethod, theoryAttribute);
    }
}
