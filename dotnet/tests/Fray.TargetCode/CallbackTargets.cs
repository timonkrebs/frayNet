using System.Collections.Concurrent;
using System.Diagnostics;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Methods that .NET calls to compare, hash or print something, sometimes while it holds a lock.</summary>
public static class CallbackTargets
{
    private sealed class Item : IComparer<int>
    {
        public int Calls;

        public override bool Equals(object? other) => ++Calls > 0 && this == other;

        public override int GetHashCode() => ++Calls * 0;

        public override string ToString() => $"call {++Calls}";

        public int Compare(int x, int y) => ++Calls * 0 + x.CompareTo(y);
    }

    private static void Use(Item item, string caller)
    {
        switch (caller)
        {
            case "own code": item.ToString(); break;
            case "interpolated string": Expect($"{item}".Length > 0, caller); break;
            case "Array.Sort": Array.Sort(new[] { 2, 1 }, item); break;
            case "HashSet": new HashSet<object>().Add(item); break;
            case "LINQ": Expect(new object[] { item }.Contains(item), caller); break;
            default: throw new ArgumentOutOfRangeException(nameof(caller), caller, null);
        }
    }

    /// <summary>The caller does not hold a lock.</summary>
    public static void CountsCallsOf(string caller)
    {
        var item = new Item();
        Both(() => Use(item, caller));
        Expect(item.Calls == 2, $"Lost update: {item.Calls}");
    }

    public static void ComparesALot() =>
        Array.Sort(Enumerable.Range(0, 1000).Select(i => i * 7919 % 1009).ToArray(), new Item());

    private static class Prepared
    {
        static Prepared() => ComparesALot();

        public static void Prepare()
        {
        }
    }

    public static void ComparesALotOnlyOnce() => Prepared.Prepare();

    public static void ComparesThree() => Array.Sort(new[] { 3, 1, 2 }, new Item());

    private record struct Key(int Id, string Name);

    /// <summary>Whoever calls it holds a lock, so no other thread runs in the meantime.</summary>
    private sealed class SlowComparer : IEqualityComparer<int>
    {
        public bool Equals(int x, int y)
        {
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.ElapsedMilliseconds < 50)
            {
            }
            return x == y;
        }

        public int GetHashCode(int number) => 0;
    }

    public static void WaitsForAClockInAComparison()
    {
        var dictionary = new ConcurrentDictionary<int, int>(1, 1, new SlowComparer());
        Both(() =>
        {
            dictionary.TryAdd(1, 1);
            dictionary.TryRemove(1, out _);
        });
        Expect(dictionary.IsEmpty, "Not empty.");
    }

    private sealed class Message
    {
        private int _printed;

        public override string ToString() => $"printed {++_printed}";
    }

    private sealed class Parity : IEqualityComparer<int>
    {
        private int _calls;

        public bool Equals(int x, int y) => ++_calls > 0 && x % 2 == y % 2;

        public int GetHashCode(int number) => ++_calls * 0;
    }

    public static void KeysOfAConcurrentDictionary()
    {
        var dictionary = new ConcurrentDictionary<Key, int>(concurrencyLevel: 1, capacity: 1);
        Both(() =>
        {
            for (var i = 0; i < 3; i++)
            {
                dictionary.TryAdd(new Key(i, "x"), i);
                dictionary.TryUpdate(new Key(i, "x"), i + 1, i);
                dictionary.TryRemove(new Key(i, "x"), out _);
            }
        });
        Expect(dictionary.IsEmpty, "Not empty.");
    }

    public static void ComparerOfAConcurrentDictionary()
    {
        var dictionary = new ConcurrentDictionary<int, int>(1, 1, new Parity());
        Both(() =>
        {
            dictionary.TryAdd(1, 1);
            dictionary.TryAdd(3, 3);
            dictionary.TryRemove(5, out _);
        });
        Expect(dictionary.Count <= 1, "Too many.");
    }

    public static void PrintsObjects()
    {
        var console = Console.Out;
        Console.SetOut(TextWriter.Null);
        try
        {
            var text = new StringWriter();
            var writer = TextWriter.Synchronized(text);
            var message = new Message();
            Both(() =>
            {
                writer.WriteLine(message);
                writer.WriteLine("{0} {1}", message, new Key(1, "x"));
                Console.WriteLine(message);
            });
            Expect(text.ToString().Contains("printed 1"), "Nothing printed.");
        }
        finally
        {
            Console.SetOut(console);
        }
    }

    private sealed class Log
    {
        private readonly TextWriter _writer = TextWriter.Synchronized(new StringWriter());
        private readonly Message _message = new();
        private int _entries;

        public override string ToString()
        {
            _entries++;
            _writer.WriteLine(_message);
            return $"{++_entries}";
        }
    }

    /// <summary>Only the inner one of two such methods is called while .NET holds a lock.</summary>
    public static void PrintsWhilePrinting()
    {
        var log = new Log();
        Both(() => Expect($"{log}".Length > 0, "Nothing printed."));
    }

    /// <summary>Such a method may still have to wait for another thread.</summary>
    public static void WaitsInAComparison()
    {
        var gate = new object();
        var item = new Guarded(gate);
        var entered = false;
        var other = new Thread(() =>
        {
            lock (gate)
            {
                entered = true;
                Thread.Yield();
                item.Value++;
            }
        });
        other.Start();
        Expect(item.Equals(item) && item.GetHashCode() is 0 or 1, "Not equal to itself.");
        other.Join();
        Expect(entered && item.GetHashCode() == 1, "Not incremented.");
    }

    /// <summary>It is called under a lock of the dictionary, but does not interrupt itself for its own one.</summary>
    public static void LocksInAComparison()
    {
        var gate = new object();
        var dictionary = new ConcurrentDictionary<Guarded, int>(concurrencyLevel: 1, capacity: 1);
        Both(() =>
        {
            dictionary.TryAdd(new Guarded(gate), 1);
            dictionary.TryAdd(new Guarded(gate), 2);
        });
        Expect(dictionary.Count == 1, "Added twice.");
    }

    /// <summary>
    /// Like that of WPF, it takes part whenever .NET lets its thread wait. That is also the case where Fray does it.
    /// </summary>
    internal sealed class WaitingContext : SynchronizationContext
    {
        private readonly List<int> _waits = new();

        public WaitingContext() => SetWaitNotificationRequired();

        public override int Wait(IntPtr[] waitHandles, bool waitAll, int millisecondsTimeout)
        {
            lock (_waits)
            {
                _waits.Add(waitHandles.Length);
            }
            return base.Wait(waitHandles, waitAll, millisecondsTimeout);
        }

        public static Action Around(Action action) => () =>
        {
            SetSynchronizationContext(new WaitingContext());
            action();
        };
    }

    public static void WaitsWithAContext()
    {
        var gate = new object();
        var sum = 0;
        Both(WaitingContext.Around(() =>
        {
            for (var i = 1; i <= 3; i++)
            {
                var item = Task.Run(() => i);
                lock (gate)
                {
                    sum += item.Result;
                }
            }
            using var ready = new AutoResetEvent(false);
            new Thread(() => ready.Set()).Start();
            ready.WaitOne();
        }));
        Expect(sum == 12, $"The sum is {sum}.");
    }

    public static void CountsWithAContext()
    {
        var count = 0;
        Both(WaitingContext.Around(() => count++));
        Expect(count == 2, $"Lost update: {count}");
    }

    private sealed class Guarded
    {
        private readonly object _gate;
        public int Value;

        public Guarded(object gate) => _gate = gate;

        public override bool Equals(object? obj)
        {
            lock (_gate)
            {
                return obj is Guarded other && other.Value == Value;
            }
        }

        public override int GetHashCode()
        {
            lock (_gate)
            {
                return Value;
            }
        }
    }
}
