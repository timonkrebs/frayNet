namespace Fray.TargetLibrary;

/// <summary>Calls somebody under its lock, like a library that is not rewritten. One can pass each method to .NET.</summary>
public sealed class Guarded : IDisposable, IAsyncDisposable, IThreadPoolWorkItem
{
    private readonly object _gate = new();
    private readonly Action _action;

    public Guarded(Action action) => _action = action;

    public void Run()
    {
        lock (_gate)
        {
            _action();
        }
    }

    public void RunWith(object? argument)
    {
        lock (_gate)
        {
            _action();
        }
    }

    public void RunWithToken(object? argument, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _action();
        }
    }

    public void RunFor(int number)
    {
        lock (_gate)
        {
            _action();
        }
    }

    public bool Get()
    {
        lock (_gate)
        {
            _action();
            return true;
        }
    }

    public string GetText()
    {
        lock (_gate)
        {
            _action();
            return "";
        }
    }

    public string GetTextFor(int number)
    {
        lock (_gate)
        {
            _action();
            return "";
        }
    }

    public Task RunAsync()
    {
        lock (_gate)
        {
            _action();
            return Task.CompletedTask;
        }
    }

    public ValueTask RunForAsync(int number, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _action();
            return ValueTask.CompletedTask;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _action();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _action();
            return ValueTask.CompletedTask;
        }
    }

    void IThreadPoolWorkItem.Execute()
    {
        lock (_gate)
        {
            _action();
        }
    }

    // Here, .NET calls the library. If that vanishes in the stack trace, it looks as if .NET had called the test.

    public void RunOnCancellation(CancellationToken token) => token.Register(Run);

    public Task RunAfter(Task task) => After(task, RunWith);

    public static void OnCancellation(CancellationToken token, Action action) => token.Register(action);

    public static Task After(Task task, Action<Task> action) => task.ContinueWith(action, CancellationToken.None,
        TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}

/// <summary>Counts something that Fray does not notice.</summary>
public static class Counter
{
    private static int _value;

    public static int Value => Volatile.Read(ref _value);

    public static void Increment() => Interlocked.Increment(ref _value);
}
