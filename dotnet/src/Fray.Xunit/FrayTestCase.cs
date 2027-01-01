using System.ComponentModel;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Fray.Xunit;

/// <summary>A test without parameters, or a single row of the data of a theory.</summary>
public class FrayTestCase : XunitTestCase
{
    private FrayTestOptions _options = new();

    /// <summary>The arguments as they are in the data. <see cref="ITestCase.TestMethodArguments"/> are converted.</summary>
    private object?[]? _row;

    [EditorBrowsable(EditorBrowsableState.Never)]
    [Obsolete("Called by the de-serializer; should only be called by deriving classes for de-serialization purposes")]
    public FrayTestCase() { }

    public FrayTestCase(IMessageSink diagnosticMessageSink, TestMethodDisplay defaultMethodDisplay,
        TestMethodDisplayOptions defaultMethodDisplayOptions, ITestMethod testMethod, IAttributeInfo factAttribute,
        object[]? testMethodArguments = null)
        : base(diagnosticMessageSink, defaultMethodDisplay, defaultMethodDisplayOptions, testMethod, testMethodArguments)
    {
        _options = FrayTestOptions.Of(factAttribute);
        _row = (object?[]?)testMethodArguments?.Clone();
    }

    /// <summary>Which row it is, beginning with 1. 0 if it is none.</summary>
    internal int RowNumber { get; set; }

    public override void Serialize(IXunitSerializationInfo data)
    {
        base.Serialize(data);
        _options.Serialize(data);
        data.AddValue("FrayRow", _row);
        data.AddValue("FrayRowNumber", RowNumber);
    }

    public override void Deserialize(IXunitSerializationInfo data)
    {
        base.Deserialize(data);
        _options = FrayTestOptions.Deserialize(data);
        _row = data.GetValue<object?[]?>("FrayRow");
        RowNumber = data.GetValue<int>("FrayRowNumber");
    }

    public override Task<RunSummary> RunAsync(IMessageSink diagnosticMessageSink, IMessageBus messageBus,
        object[] constructorArguments, ExceptionAggregator aggregator,
        CancellationTokenSource cancellationTokenSource) =>
        new FrayTestCaseRunner(this, DisplayName, SkipReason ?? _options.GetSkipReason(TestMethod, RowNumber),
            constructorArguments, TestMethodArguments, messageBus, aggregator, cancellationTokenSource,
            _options.CreateConfiguration(this, RowNumber), _row == null ? null : DataRow.Copy(_row)).RunAsync();
}

/// <summary>A theory with data that only exists while it runs, because it cannot be serialized.</summary>
public class FrayTheoryTestCase : XunitTheoryTestCase
{
    private FrayTestOptions _options = new();

    [EditorBrowsable(EditorBrowsableState.Never)]
    [Obsolete("Called by the de-serializer; should only be called by deriving classes for de-serialization purposes")]
    public FrayTheoryTestCase() { }

    public FrayTheoryTestCase(IMessageSink diagnosticMessageSink, TestMethodDisplay defaultMethodDisplay,
        TestMethodDisplayOptions defaultMethodDisplayOptions, ITestMethod testMethod, IAttributeInfo theoryAttribute)
        : base(diagnosticMessageSink, defaultMethodDisplay, defaultMethodDisplayOptions, testMethod) =>
        _options = FrayTestOptions.Of(theoryAttribute);

    public override void Serialize(IXunitSerializationInfo data)
    {
        base.Serialize(data);
        _options.Serialize(data);
    }

    public override void Deserialize(IXunitSerializationInfo data)
    {
        base.Deserialize(data);
        _options = FrayTestOptions.Deserialize(data);
    }

    public override Task<RunSummary> RunAsync(IMessageSink diagnosticMessageSink, IMessageBus messageBus,
        object[] constructorArguments, ExceptionAggregator aggregator,
        CancellationTokenSource cancellationTokenSource) =>
        new FrayTheoryTestCaseRunner(this, DisplayName, SkipReason, constructorArguments, diagnosticMessageSink, messageBus,
            aggregator, cancellationTokenSource, _options).RunAsync();
}
