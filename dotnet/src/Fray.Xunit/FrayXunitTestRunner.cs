using System.Reflection;
using System.Runtime.CompilerServices;
using Fray.Interception;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Fray.Xunit;

/// <summary>
/// Executes a test in every iteration the way xUnit does it once: creates an instance of the test class, calls everything
/// that wants to be called before the test, the test itself, and everything that wants to be called afterwards, which
/// happens even if the test has failed.
/// </summary>
internal sealed class FrayXunitTestRunner : XunitTestRunner
{
    private readonly FrayConfiguration _configuration;

    /// <summary>Null if all iterations can have the same arguments.</summary>
    private readonly Func<object?[]>? _getRow;

    private string? _note;

    // Of the current iteration.
    private object? _instance;
    private object?[] _ownArguments = [];
    private bool _isInitialized;
    private readonly Stack<BeforeAfterTestAttribute> _toCallAfterwards = new();

    public FrayXunitTestRunner(ITest test, IMessageBus messageBus, Type testClass,
        object[] constructorArguments, MethodInfo testMethod, object[] testMethodArguments,
        string? skipReason, IReadOnlyList<BeforeAfterTestAttribute> beforeAfterAttributes,
        ExceptionAggregator aggregator, CancellationTokenSource cancellationTokenSource,
        FrayConfiguration configuration, Func<object?[]>? getRow)
        : base(test, messageBus, testClass, constructorArguments, testMethod, testMethodArguments,
            skipReason, beforeAfterAttributes, aggregator, cancellationTokenSource)
    {
        _configuration = configuration;
        _getRow = getRow;
    }

    protected override async Task<Tuple<decimal, string>> InvokeTestAsync(ExceptionAggregator aggregator)
    {
        var (executionTime, output) = await base.InvokeTestAsync(aggregator);
        return Tuple.Create(executionTime, output + _note);
    }

    protected override Task<decimal> InvokeTestMethodAsync(ExceptionAggregator aggregator)
    {
        var executionTime = 0m;
        aggregator.Run(() =>
        {
            if (CancellationTokenSource.IsCancellationRequested)
            {
                return;
            }
            if (TestCase.InitializationException != null)
            {
                throw TestCase.InitializationException;
            }
            CheckReturnType();
            TestMethodArguments = TestMethod.ResolveMethodArguments(TestMethodArguments);
            CheckArguments(TestMethodArguments);

            var result = FrayTestRunner.Run(RunTest, CleanUp(), _configuration);
            executionTime = result.ElapsedMilliseconds / 1000m;
            Check(result);
        });
        return Task.FromResult(executionTime);
    }

    private void RunTest()
    {
        _instance = null;
        _ownArguments = [];
        _isInitialized = false;
        _toCallAfterwards.Clear();

        // What counts is what the last iteration has written, which is the one that has failed.
        foreach (var output in ConstructorArguments.OfType<TestOutputHelper>())
        {
            output.Initialize(MessageBus, Test);
        }
        var arguments = TestMethodArguments;
        if (_getRow != null)
        {
            arguments = _ownArguments = DataRow.Convert(TestMethod, _getRow());
        }
        if (!TestMethod.IsStatic)
        {
            _instance = Activator.CreateInstance(TestClass, BindingFlags.DoNotWrapExceptions, null, ConstructorArguments, null);
        }
        if (_instance is IAsyncLifetime lifetime)
        {
            FrayTestRunner.Wait(lifetime.InitializeAsync());
            _isInitialized = true;
        }
        foreach (var attribute in BeforeAfterAttributes)
        {
            attribute.Before(TestMethod);
            _toCallAfterwards.Push(attribute);
        }
        FrayTestRunner.Wait(ToTask(TestMethod.Invoke(_instance, BindingFlags.DoNotWrapExceptions, null, arguments, null)));
    }

    private IEnumerable<Action> CleanUp()
    {
        foreach (var attribute in _toCallAfterwards)
        {
            yield return () => attribute.After(TestMethod);
        }
        if (_isInitialized)
        {
            yield return () => FrayTestRunner.Wait(((IAsyncLifetime)_instance!).DisposeAsync());
        }
        if (_instance is IDisposable disposable)
        {
            yield return disposable.Dispose;
        }
        foreach (var argument in _ownArguments.OfType<IDisposable>())
        {
            yield return argument.Dispose;
        }
    }

    /// <summary>
    /// A method that returns before it is done must return something to wait for, because nobody would notice what it does
    /// after that. Hence a list of what is supported.
    /// </summary>
    private void CheckReturnType()
    {
        var type = TestMethod.ReturnType;
        if (type == typeof(void) && TestMethod.IsDefined(typeof(AsyncStateMachineAttribute)))
        {
            throw new NotSupportedException(
                "Fray does not support tests that are async void. Use async Task instead, so that Fray can wait for the test.");
        }
        if (type != typeof(void) && !typeof(Task).IsAssignableFrom(type) && type != typeof(ValueTask) && !IsValueTaskOfT(type))
        {
            throw new NotSupportedException(
                $"Fray does not support tests that return {type.Name}. Return void, Task or ValueTask instead.");
        }
    }

    private static bool IsValueTaskOfT(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueTask<>);

    private static Task? ToTask(object? result)
    {
        switch (result)
        {
            case null or Task:
                return (Task?)result;
            case ValueTask valueTask:
                return ControlledValueTask.AsTask(ref valueTask);
            default:
                return (Task?)new Func<ValueTask<int>, Task>(ToTask).Method.GetGenericMethodDefinition()
                    .MakeGenericMethod(result.GetType().GetGenericArguments())
                    .Invoke(null, BindingFlags.DoNotWrapExceptions, null, [result], null);
        }
    }

    private static Task ToTask<T>(ValueTask<T> valueTask) => ControlledValueTask.AsTask(ref valueTask);

    private void CheckArguments(object?[] arguments)
    {
        var expected = TestMethod.GetParameters().Length;
        if (arguments.Length != expected)
        {
            throw new InvalidOperationException(
                $"The test method expected {expected} parameter value{(expected == 1 ? "" : "s")}, but {arguments.Length} " +
                $"parameter value{(arguments.Length == 1 ? " was" : "s were")} provided.");
        }
    }

    private void Check(FrayResult result)
    {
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
                "run), an endless loop (the Pos and Random schedulers show where), or a test that needs a higher " +
                "MaxScheduledSteps.");
        }
        if (result.AbortedIterations > 0)
        {
            _note = $"Fray cut off {result.AbortedIterations} of {result.Iterations} iterations after " +
                    $"{_configuration.MaxScheduledSteps} scheduling steps.\n";
        }
    }
}
