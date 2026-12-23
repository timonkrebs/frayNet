#if NET10_0_OR_GREATER
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code with what C# 13 and 14 have added to the language.</summary>
public static class LanguageTargets
{
    internal sealed class Counter
    {
        public int Count { get; set => field = value; }

        public void operator +=(int by) => Count += by;
    }

    extension(Counter counter)
    {
        internal int Doubled
        {
            get => counter.Count * 2;
            set => counter.Count = value / 2;
        }
    }

    private interface IUpdate
    {
        void Run();
    }

    private readonly ref struct Update(Counter counter) : IUpdate
    {
        public void Run() => counter.Count++;
    }

    private static void Apply<T>(T update) where T : IUpdate, allows ref struct => update.Run();

    private static int Sum(params ReadOnlySpan<int> numbers)
    {
        var sum = 0;
        foreach (var number in numbers)
        {
            sum += number;
        }
        return sum;
    }

    private static void Increment(Counter counter, string feature)
    {
        switch (feature)
        {
            case "compound assignment operator":
                counter += 1;
                break;
            case "conditional assignment":
                Counter? maybe = counter;
                maybe?.Count += 1;
                break;
            case "extension property":
                counter.Doubled += 2;
                break;
            case "ref struct as type argument":
                Apply(new Update(counter));
                break;
            case "params span":
                counter.Count = Sum(counter.Count, 1);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(feature));
        }
    }

    public static void Unlocked(string feature) => IncrementTwice(feature, isLocked: false);

    public static void Locked(string feature) => IncrementTwice(feature, isLocked: true);

    private static void IncrementTwice(string feature, bool isLocked)
    {
        var counter = new Counter();
        var gate = new Lock();
        async Task Run()
        {
            await Task.Yield();
            if (isLocked)
            {
                using (gate.EnterScope()) // A ref struct in an async method.
                {
                    Increment(counter, feature);
                }
            }
            else
            {
                Increment(counter, feature);
            }
            await Task.Yield();
        }
        Task.WaitAll(Run(), Run());
        Expect(counter.Count == 2, $"Lost update: {counter.Count}");
    }
}
#endif
