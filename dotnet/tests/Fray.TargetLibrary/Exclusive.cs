namespace Fray.TargetLibrary;

/// <summary>
/// Calls somebody while it keeps others out, like a library that is not rewritten. If they come nevertheless, their
/// threads really have to wait.
/// </summary>
public abstract class Exclusive
{
    /// <summary>What a library can use for that.</summary>
    public static Exclusive With(string kind) => kind switch
    {
        "Monitor" => new WithMonitor(),
        "SemaphoreSlim" => new WithSemaphoreSlim(),
        "Semaphore" => new WithSemaphore(),
        "Mutex" => new WithMutex(),
        "ReaderWriterLockSlim" => new WithReaderWriterLockSlim(),
        "AutoResetEvent" => new WithAutoResetEvent(),
        "SpinLock" => new WithSpinLock(),
        "Task" => new WithTask(),
        "Sleep" => new WithSleep(),
        "Undisturbed" => new WithPatience(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public abstract void Enter();

    public abstract void Exit();

    /// <summary>Returns false if it takes longer. This is the real time.</summary>
    public virtual bool TryEnter(int milliseconds) => throw new NotSupportedException();

    /// <summary>Throws if somebody cancels this meanwhile.</summary>
    public virtual void Enter(CancellationToken token) => throw new NotSupportedException();

    public void Run(Action action)
    {
        Enter();
        try
        {
            action();
        }
        finally
        {
            Exit();
        }
    }

    public T Get<T>(Func<T> function)
    {
        Enter();
        try
        {
            return function();
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Does the same as soon as the task has completed, on the thread that has completed it.</summary>
    public Task RunAfter(Task task, Action action) => task.ContinueWith(_ => Run(action), CancellationToken.None,
        TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private sealed class WithMonitor : Exclusive
    {
        private readonly object _gate = new();

        public override void Enter() => Monitor.Enter(_gate);

        public override void Exit() => Monitor.Exit(_gate);

        public override bool TryEnter(int milliseconds) => Monitor.TryEnter(_gate, milliseconds);
    }

    private sealed class WithSemaphoreSlim : Exclusive
    {
        private readonly SemaphoreSlim _gate = new(1);

        public override void Enter() => _gate.Wait();

        public override void Exit() => _gate.Release();

        public override bool TryEnter(int milliseconds) => _gate.Wait(milliseconds);

        public override void Enter(CancellationToken token) => _gate.Wait(token);
    }

    private sealed class WithSemaphore : Exclusive
    {
        private readonly Semaphore _gate = new(1, 1);

        public override void Enter() => _gate.WaitOne();

        public override void Exit() => _gate.Release();
    }

    private sealed class WithMutex : Exclusive
    {
        private readonly Mutex _gate = new();

        public override void Enter() => _gate.WaitOne();

        public override void Exit() => _gate.ReleaseMutex();
    }

    private sealed class WithReaderWriterLockSlim : Exclusive
    {
        private readonly ReaderWriterLockSlim _gate = new(LockRecursionPolicy.SupportsRecursion);

        public override void Enter() => _gate.EnterWriteLock();

        public override void Exit() => _gate.ExitWriteLock();
    }

    private sealed class WithAutoResetEvent : Exclusive
    {
        private readonly AutoResetEvent _gate = new(true);

        public override void Enter() => _gate.WaitOne();

        public override void Exit() => _gate.Set();
    }

    private sealed class WithSpinLock : Exclusive
    {
        // Not readonly: it is a struct that changes itself.
        private SpinLock _gate = new(enableThreadOwnerTracking: false);

        public override void Enter()
        {
            var isTaken = false;
            _gate.Enter(ref isTaken);
        }

        public override void Exit() => _gate.Exit();
    }

    private sealed class WithTask : Exclusive
    {
        private TaskCompletionSource? _end;

        public override void Enter()
        {
            var end = new TaskCompletionSource();
            while (Interlocked.CompareExchange(ref _end, end, null) is { } other)
            {
                other.Task.Wait();
            }
        }

        public override void Exit() => Interlocked.Exchange(ref _end, null)!.SetResult();
    }

    /// <summary>An interrupt does not end the wait.</summary>
    private sealed class WithPatience : Exclusive
    {
        private readonly SemaphoreSlim _gate = new(1);

        public override void Enter() => Undisturbed.Wait(() => _gate.Wait());

        public override void Exit() => _gate.Release();
    }

    private sealed class WithSleep : Exclusive
    {
        private int _isTaken;

        public override void Enter()
        {
            while (Interlocked.Exchange(ref _isTaken, 1) == 1)
            {
                Thread.Sleep(1);
            }
        }

        public override void Exit() => Volatile.Write(ref _isTaken, 0);
    }
}

/// <summary>Does not let an interrupt disturb it. The next wait of the thread fails instead.</summary>
public static class Undisturbed
{
    public static void Wait(Action wait)
    {
        var isInterrupted = false;
        while (true)
        {
            try
            {
                wait();
                break;
            }
            catch (ThreadInterruptedException)
            {
                isInterrupted = true;
            }
        }
        if (isInterrupted)
        {
            Thread.CurrentThread.Interrupt();
        }
    }
}

/// <summary>Several threads can read at the same time, but only one can write.</summary>
public sealed class Shared
{
    private readonly ReaderWriterLockSlim _gate = new();

    public void Read(Action action)
    {
        _gate.EnterReadLock();
        try
        {
            action();
        }
        finally
        {
            _gate.ExitReadLock();
        }
    }

    public void Write(Action action)
    {
        _gate.EnterWriteLock();
        try
        {
            action();
        }
        finally
        {
            _gate.ExitWriteLock();
        }
    }
}

/// <summary>Whoever takes something out has to wait until there is anything.</summary>
public sealed class Store<T>
{
    private readonly Queue<T> _items = new();

    public void Put(T item)
    {
        lock (_items)
        {
            _items.Enqueue(item);
            Monitor.Pulse(_items);
        }
    }

    public T Take()
    {
        lock (_items)
        {
            while (_items.Count == 0)
            {
                Monitor.Wait(_items);
            }
            return _items.Dequeue();
        }
    }
}

/// <summary>Creates each of its objects as soon as somebody needs it, like a library for dependency injection.</summary>
public sealed class Services
{
    private readonly Dictionary<Type, Func<Services, object>> _factories = new();
    private readonly Dictionary<Type, object> _objects = new();

    public Services Add<T>(Func<Services, T> create) where T : class
    {
        _factories.Add(typeof(T), create);
        return this;
    }

    public T Get<T>() where T : class
    {
        // One thread can enter this several times, so an object can need others.
        lock (_objects)
        {
            if (!_objects.TryGetValue(typeof(T), out var service))
            {
                service = _factories[typeof(T)](this);
                _objects.Add(typeof(T), service);
            }
            return (T)service;
        }
    }
}
