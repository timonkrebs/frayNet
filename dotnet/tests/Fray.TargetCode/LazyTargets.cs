using System.Reflection;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code that creates values once they are needed. It is correct unless it says otherwise.</summary>
public static class LazyTargets
{
    private const LazyThreadSafetyMode None = LazyThreadSafetyMode.None;
    private const LazyThreadSafetyMode OneCreates = LazyThreadSafetyMode.ExecutionAndPublication;
    private const LazyThreadSafetyMode OneWins = LazyThreadSafetyMode.PublicationOnly;

    /// <summary>Counts how many objects it creates.</summary>
    private sealed class Factory
    {
        private int _calls;

        public int Calls => _calls;

        public object Create()
        {
            Interlocked.Increment(ref _calls);
            return new object();
        }
    }

    /// <summary>Calls the constructor of the base class, unlike everybody else.</summary>
    private sealed class DerivedLazy : Lazy<object>
    {
        public DerivedLazy(Func<object> factory)
            : base(factory)
        {
        }
    }

    /// <summary>Two threads must get the same value.</summary>
    private static void Share(Func<object> read)
    {
        object? other = null;
        var thread = new Thread(() => other = read());
        thread.Start();
        var value = read();
        thread.Join();
        Expect(value != null && value == other, "Each thread has its own value.");
        Expect(read() == value, "There is another value now.");
    }

    // -----------------------------------------------------------------
    // Lazy
    // -----------------------------------------------------------------

    public static void OneThreadCreatesTheValue()
    {
        foreach (var create in new Func<Func<object>, Lazy<object>>[]
        {
            factory => new Lazy<object>(factory), factory => new Lazy<object>(factory, isThreadSafe: true),
            factory => new Lazy<object>(factory, OneCreates), factory => new DerivedLazy(factory),
        })
        {
            var factory = new Factory();
            var lazy = create(factory.Create);
            Expect(!lazy.IsValueCreated && factory.Calls == 0, "Created too early.");
            Share(() => lazy.Value);
            Expect(lazy.IsValueCreated && factory.Calls == 1, "Not created exactly once.");
        }
    }

    public static void OneThreadCallsTheConstructor()
    {
        foreach (var lazy in new[]
        {
            new Lazy<object>(), new Lazy<object>(isThreadSafe: true), new Lazy<object>(OneCreates),
            new Lazy<object>(OneWins),
        })
        {
            Expect(!lazy.IsValueCreated, "Created too early.");
            Share(() => lazy.Value);
            Expect(lazy.IsValueCreated, "Not created.");
        }
    }

    public static void OneOfTheCreatedValuesWins()
    {
        var factory = new Factory();
        var lazy = new Lazy<object>(factory.Create, OneWins);
        Share(() => lazy.Value);
        Expect(factory.Calls is 1 or 2, $"Created {factory.Calls} times.");
    }

    public static void OneThreadNeedsNoLock()
    {
        foreach (var lazy in new[]
        {
            new Lazy<object>(isThreadSafe: false), new Lazy<object>(None),
            new Lazy<object>(() => new object(), isThreadSafe: false), new Lazy<object>(() => new object(), None),
            new Lazy<object>(new object()),
        })
        {
            Expect(lazy.Value == lazy.Value && lazy.IsValueCreated, "There is another value now.");
        }
    }

    /// <summary>A bug: this mode lets several threads create a value.</summary>
    public static void AssumesThatOnlyOneThreadCreatesTheValue()
    {
        var factory = new Factory();
        var lazy = new Lazy<object>(factory.Create, OneWins);
        Share(() => lazy.Value);
        Expect(factory.Calls == 1, "Created twice.");
    }

    /// <summary>A bug: .NET takes the second thread for a factory that needs its own value.</summary>
    public static void SharesWhatIsNotThreadSafe()
    {
        var lazy = new Lazy<object>(() => new object(), isThreadSafe: false);
        Share(() => lazy.Value);
    }

    /// <summary>A bug: the factory has run, but its value is not in its place yet.</summary>
    public static void AssumesThatTheValueIsThere()
    {
        var factory = new Factory();
        var lazy = new Lazy<object>(factory.Create);
        var thread = new Thread(() => _ = lazy.Value);
        thread.Start();
        Expect(factory.Calls == 0 || lazy.IsValueCreated, "It is not there yet.");
        thread.Join();
    }

    /// <summary>A bug: the other thread still has to call the constructor.</summary>
    public static void AssumesThatTheValueIsCreatedAtOnce()
    {
        var lazy = new Lazy<object>(OneWins);
        var isAsking = false;
        var thread = new Thread(() =>
        {
            var asked = lazy;
            isAsking = true;
            _ = asked.Value;
        });
        thread.Start();
        Expect(!isAsking || lazy.IsValueCreated, "It has not been created yet.");
        thread.Join();
    }

    public static void AnotherThreadCreatesTheValue()
    {
        var lazy = new Lazy<int>(() => 1);
        var thread = new Thread(() => _ = lazy.Value);
        thread.Start();
        while (!lazy.IsValueCreated)
        {
            Thread.Yield();
        }
        Expect(lazy.Value == 1, "Another value.");
        thread.Join();
    }

    public static void SomeModesKeepAnException()
    {
        foreach (var mode in new[] { None, OneCreates, OneWins })
        {
            var calls = 0;
            var lazy = new Lazy<int>(() => ++calls == 1 ? throw new FormatException() : calls, mode);
            var first = Throws<FormatException>(() => _ = lazy.Value);
            if (mode == OneWins)
            {
                Expect(lazy.Value == 2 && lazy.IsValueCreated, "It has not tried again.");
            }
            else
            {
                Expect(Throws<FormatException>(() => _ = lazy.Value) == first, "Another exception.");
                Expect(calls == 1 && !lazy.IsValueCreated, "It has tried again.");
            }
        }
    }

    /// <summary>Both threads get the exception of the only attempt.</summary>
    public static void EverybodyGetsTheException()
    {
        var calls = 0;
        var lazy = new Lazy<int>(() => ++calls > 0 ? throw new FormatException() : 1);
        Share(() => Throws<FormatException>(() => _ = lazy.Value));
        Expect(calls == 1, "It has tried again.");
    }

    public static void AFactoryNeedsItsOwnValue()
    {
        foreach (var mode in new[] { None, OneCreates })
        {
            Lazy<int>? lazy = null;
            lazy = new Lazy<int>(() => lazy!.Value + 1, mode);
            Throws<InvalidOperationException>(() => _ = lazy.Value);
        }

        Lazy<int>? twice = null;
        var calls = 0;
        twice = new Lazy<int>(() => ++calls == 1 ? twice!.Value + 1 : 1, OneWins);
        Expect(twice.Value == 1 && calls == 2, "The inner call was not the first one to end.");
    }

    public static void AnInterruptEndsTheWait()
    {
        using var isCreating = new ManualResetEventSlim();
        using var mayGoOn = new ManualResetEventSlim();
        var lazy = new Lazy<int>(() =>
        {
            isCreating.Set();
            mayGoOn.Wait();
            return 1;
        });
        var creating = new Thread(() => Expect(lazy.Value == 1, "Another value."));
        creating.Start();
        isCreating.Wait();
        var waiting = new Thread(() => Throws<ThreadInterruptedException>(() => _ = lazy.Value));
        waiting.Start();
        waiting.Interrupt();
        waiting.Join();
        mayGoOn.Set();
        Expect(lazy.Value == 1, "Another value.");
        creating.Join();

        // Nobody has to wait here.
        var other = new Lazy<int>(() => 1);
        Thread.CurrentThread.Interrupt();
        Expect(other.Value == 1, "Another value.");
        Throws<ThreadInterruptedException>(() => Thread.Sleep(1));
    }

    public static void LoadsOnlyOnce()
    {
        var loads = 0;
        async Task<object> Load()
        {
            await Task.Delay(1);
            loads++;
            return new object();
        }

        async Task Run()
        {
            var lazy = new Lazy<Task<object>>(Load);
            var other = Task.Run(async () => await lazy.Value);
            Expect(await lazy.Value == await other, "Each one has its own value.");
            Expect(loads == 1, "Loaded twice.");
        }

        Run().Wait();
    }

    /// <summary>A bug: a thread that has the lock needs the value, whose factory needs the lock.</summary>
    public static void TheFactoryNeedsALock()
    {
        var gate = new object();
        var lazy = new Lazy<int>(() =>
        {
            lock (gate)
            {
                return 1;
            }
        });
        var thread = new Thread(() => _ = lazy.Value);
        thread.Start();
        lock (gate)
        {
            _ = lazy.Value;
        }
        thread.Join();
    }

    private abstract class WithoutConstructor
    {
    }

    private sealed class FailingConstructor
    {
        public FailingConstructor() => throw new FormatException();
    }

    public static void LazyRejectsWhatDotNetRejects()
    {
        const LazyThreadSafetyMode unknown = (LazyThreadSafetyMode)3;
        foreach (var create in new Func<Lazy<int>>[]
        {
            () => new Lazy<int>(null!), () => new Lazy<int>(null!, true), () => new Lazy<int>(null!, OneWins),
        })
        {
            Expect(Throws<ArgumentNullException>(() => create()).ParamName == "valueFactory", "Another argument.");
        }
        foreach (var create in new[] { () => new Lazy<int>(unknown), () => new Lazy<int>(() => 1, unknown) })
        {
            Expect(Throws<ArgumentOutOfRangeException>(() => create()).ParamName == "mode", "Another argument.");
        }

        var none = new Lazy<WithoutConstructor>();
        var failing = new Lazy<FailingConstructor>();
        for (var i = 0; i < 2; i++)
        {
            Throws<MissingMemberException>(() => _ = none.Value);
            Expect(Throws<TargetInvocationException>(() => _ = failing.Value).InnerException is FormatException,
                "Another reason.");
        }
    }

    // -----------------------------------------------------------------
    // LazyInitializer
    // -----------------------------------------------------------------

    private sealed class Holder
    {
        public readonly Factory Factory = new();
        public object? Value;
        public bool HasValue;
        public object? Lock;
    }

    public static void OneThreadInitializes()
    {
        foreach (var get in new Func<Holder, object>[]
        {
            holder => LazyInitializer.EnsureInitialized(ref holder.Value!, ref holder.HasValue, ref holder.Lock),
            holder => LazyInitializer.EnsureInitialized(ref holder.Value!, ref holder.HasValue, ref holder.Lock,
                holder.Factory.Create),
            holder => LazyInitializer.EnsureInitialized(ref holder.Value, ref holder.Lock, holder.Factory.Create),
        })
        {
            var holder = new Holder();
            Share(() => get(holder));
            Expect(holder.Lock != null && holder.Factory.Calls <= 1, "Created twice.");
        }
    }

    public static void OneOfTheInitialValuesWins()
    {
        foreach (var get in new Func<Holder, object>[]
        {
            holder => LazyInitializer.EnsureInitialized(ref holder.Value),
            holder => LazyInitializer.EnsureInitialized(ref holder.Value, holder.Factory.Create),
        })
        {
            var holder = new Holder();
            Share(() => get(holder));
            Expect(holder.Factory.Calls <= 2, "Created more than twice.");
        }
    }

    /// <summary>A bug: there is no lock, so each thread can create a value.</summary>
    public static void AssumesThatOnlyOneThreadInitializes()
    {
        var holder = new Holder();
        Share(() => LazyInitializer.EnsureInitialized(ref holder.Value, holder.Factory.Create));
        Expect(holder.Factory.Calls == 1, "Created twice.");
    }

    /// <summary>A bug: the factory has run, but its value is not in its place yet.</summary>
    public static void AssumesThatItIsInitialized()
    {
        var holder = new Holder();
        var thread = new Thread(() => LazyInitializer.EnsureInitialized(ref holder.Value, holder.Factory.Create));
        thread.Start();
        Expect(holder.Factory.Calls == 0 || holder.Value != null, "It is not there yet.");
        thread.Join();
    }

    /// <summary>A bug: somebody else can be faster, even though this thread has told them not to try anymore.</summary>
    public static void AssumesThatNobodyElseInitializes()
    {
        var holder = new Holder();
        var isTaken = false;
        var thread = new Thread(() =>
        {
            if (isTaken)
            {
                LazyInitializer.EnsureInitialized(ref holder.Value, () => new object());
            }
        });
        var own = holder;
        Func<object> create = own.Factory.Create;
        thread.Start();
        isTaken = true;
        LazyInitializer.EnsureInitialized(ref own.Value, create);
        Expect(holder.Factory.Calls == 1, "Somebody else was faster.");
        thread.Join();
    }

    /// <summary>The factory runs within a lock of the test.</summary>
    public static void InitializesWithinALock()
    {
        foreach (var get in new Action<Holder, Func<object>>[]
        {
            (holder, create) => LazyInitializer.EnsureInitialized(ref holder.Value!, ref holder.HasValue,
                ref holder.Lock, create),
            (holder, create) => LazyInitializer.EnsureInitialized(ref holder.Value, ref holder.Lock, create),
        })
        {
            var gate = new object();
            var holder = new Holder { Lock = gate };
            var number = 0;
            var thread = new Thread(() => get(holder, () => ++number));
            thread.Start();
            lock (gate)
            {
                number++;
            }
            thread.Join();
            Expect(number == 2 && holder.Lock == gate, "Lost update.");
        }
    }

    public static void InitializerRejectsWhatDotNetRejects()
    {
        object? value = null;
        object? gate = null;
        WithoutConstructor? none = null;
        var hasValue = false;
        var number = 0;
        Func<object> missing = null!;

        Throws<InvalidOperationException>(() => LazyInitializer.EnsureInitialized(ref value, () => null!));
        Throws<InvalidOperationException>(() => LazyInitializer.EnsureInitialized(ref value, ref gate, () => null!));
        Throws<MissingMemberException>(() => LazyInitializer.EnsureInitialized(ref none));
        Throws<MissingMemberException>(() => LazyInitializer.EnsureInitialized(ref none!, ref hasValue, ref gate));
        Throws<NullReferenceException>(() => LazyInitializer.EnsureInitialized(ref value, missing));
        Throws<NullReferenceException>(() => LazyInitializer.EnsureInitialized(ref value, ref gate, missing));
        Throws<FormatException>(() => LazyInitializer.EnsureInitialized(ref number, ref hasValue, ref gate,
            () => throw new FormatException()));
        Expect(value == null && !hasValue, "It has a value now.");

        // Here, null and 0 are values like any other.
        Expect(LazyInitializer.EnsureInitialized(ref value!, ref hasValue, ref gate, () => null!) == null && hasValue,
            "It has no value.");
        hasValue = false;
        Expect(LazyInitializer.EnsureInitialized(ref number, ref hasValue, ref gate, () => 1) == 1, "Another value.");
        Expect(LazyInitializer.EnsureInitialized(ref number, ref hasValue, ref gate) == 1, "Another value.");
        value = "";
        Expect(LazyInitializer.EnsureInitialized(ref value, missing) is "", "It has asked for another value.");
    }

    // -----------------------------------------------------------------
    // Values that outlive an iteration
    // -----------------------------------------------------------------

    /// <summary>Fails while another thread creates the value.</summary>
    public static Action EndsTooEarly(LazyThreadSafetyMode mode, out Action afterwards)
    {
        var isCreating = false;
        var mayGoOn = false;
        var lazy = new Lazy<int>(() =>
        {
            isCreating = true;
            while (!mayGoOn)
            {
                Thread.Yield();
            }
            return 1;
        }, mode);
        afterwards = () =>
        {
            mayGoOn = true;
            Expect(lazy.Value == 1 && lazy.IsValueCreated && lazy.Value == 1, "Another value.");
        };
        return () =>
        {
            new Thread(() => _ = lazy.Value).Start();
            while (!isCreating)
            {
                Thread.Yield();
            }
            Expect(false, "Too early.");
        };
    }
}
