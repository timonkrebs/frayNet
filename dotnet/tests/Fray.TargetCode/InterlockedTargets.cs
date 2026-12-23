using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code that uses the overloads of <see cref="Interlocked"/>.</summary>
public static class InterlockedTargets
{
    private enum State : byte
    {
        Idle,
        Busy,
    }

    private sealed class Publisher
    {
        public event Action? Changed;

        public void Publish() => Changed?.Invoke();
    }

    /// <summary>The overload is chosen by a type parameter of the class.</summary>
    private sealed class Box<T> where T : class
    {
        private T? _content;

        public T? Swap(T content) => Interlocked.Exchange(ref _content, content);
    }

    public static void ReturnsWhatDotNetReturns()
    {
        var (i, l, ui, ul) = (5, 5L, 5u, 5ul);
        Expect(Interlocked.Increment(ref i) == 6 && Interlocked.Decrement(ref i) == 5 &&
            Interlocked.Add(ref i, 2) == 7 && Interlocked.And(ref i, 6) == 7 && Interlocked.Or(ref i, 8) == 6 &&
            Interlocked.Exchange(ref i, 3) == 14 && Interlocked.CompareExchange(ref i, 4, 3) == 3 &&
            Interlocked.CompareExchange(ref i, 9, 3) == 4 && i == 4, "int");
        Expect(Interlocked.Increment(ref l) == 6 && Interlocked.Decrement(ref l) == 5 &&
            Interlocked.Add(ref l, 2) == 7 && Interlocked.And(ref l, 6) == 7 && Interlocked.Or(ref l, 8) == 6 &&
            Interlocked.Exchange(ref l, 3) == 14 && Interlocked.CompareExchange(ref l, 4, 3) == 3 &&
            Interlocked.CompareExchange(ref l, 9, 3) == 4 && Interlocked.Read(ref l) == 4, "long");
        Expect(Interlocked.Increment(ref ui) == 6 && Interlocked.Decrement(ref ui) == 5 &&
            Interlocked.Add(ref ui, 2) == 7 && Interlocked.And(ref ui, 6) == 7 && Interlocked.Or(ref ui, 8) == 6 &&
            Interlocked.Exchange(ref ui, 3) == 14 && Interlocked.CompareExchange(ref ui, 4, 3) == 3 &&
            Interlocked.CompareExchange(ref ui, 9, 3) == 4 && ui == 4, "uint");
        Expect(Interlocked.Increment(ref ul) == 6 && Interlocked.Decrement(ref ul) == 5 &&
            Interlocked.Add(ref ul, 2) == 7 && Interlocked.And(ref ul, 6) == 7 && Interlocked.Or(ref ul, 8) == 6 &&
            Interlocked.Exchange(ref ul, 3) == 14 && Interlocked.CompareExchange(ref ul, 4, 3) == 3 &&
            Interlocked.CompareExchange(ref ul, 9, 3) == 4 && Interlocked.Read(ref ul) == 4, "ulong");

        var (n, nu, f, d) = ((nint)1, (nuint)1, 1f, 1d);
        Expect(Interlocked.Exchange(ref n, 2) == 1 && Interlocked.CompareExchange(ref n, 3, 2) == 2 &&
            Interlocked.CompareExchange(ref n, 9, 2) == 3 && n == 3, "nint");
        Expect(Interlocked.Exchange(ref nu, 2) == 1 && Interlocked.CompareExchange(ref nu, 3, 2) == 2 &&
            Interlocked.CompareExchange(ref nu, 9, 2) == 3 && nu == 3, "nuint");
        Expect(Interlocked.Exchange(ref f, 2) == 1 && Interlocked.CompareExchange(ref f, 3, 2) == 2 &&
            Interlocked.CompareExchange(ref f, 9, 2) == 3 && f == 3, "float");
        Expect(Interlocked.Exchange(ref d, 2) == 1 && Interlocked.CompareExchange(ref d, 3, 2) == 2 &&
            Interlocked.CompareExchange(ref d, 9, 2) == 3 && d == 3, "double");

        var (a, b, c) = ("a", "b", "c");
        object? o = a;
        string? s = a;
        var box = new Box<string>();
        Expect(Interlocked.Exchange(ref o, b) == (object)a && Interlocked.CompareExchange(ref o, c, b) == (object)b &&
            Interlocked.CompareExchange(ref o, a, b) == (object)c && o == (object)c, "object");
        Expect(Interlocked.Exchange(ref s, b) == a && Interlocked.CompareExchange(ref s, c, b) == b &&
            Interlocked.CompareExchange(ref s, a, b) == c && s == c, "string");
        Expect(box.Swap(a) == null && box.Swap(b) == a, "type parameter");
#if NET9_0_OR_GREATER
        var (sb, by, sh, us) = ((sbyte)1, (byte)1, (short)1, (ushort)1);
        Expect(Interlocked.Exchange(ref sb, (sbyte)2) == 1 &&
            Interlocked.CompareExchange(ref sb, (sbyte)3, (sbyte)2) == 2 &&
            Interlocked.CompareExchange(ref sb, (sbyte)9, (sbyte)2) == 3 && sb == 3, "sbyte");
        Expect(Interlocked.Exchange(ref by, (byte)2) == 1 &&
            Interlocked.CompareExchange(ref by, (byte)3, (byte)2) == 2 &&
            Interlocked.CompareExchange(ref by, (byte)9, (byte)2) == 3 && by == 3, "byte");
        Expect(Interlocked.Exchange(ref sh, (short)2) == 1 &&
            Interlocked.CompareExchange(ref sh, (short)3, (short)2) == 2 &&
            Interlocked.CompareExchange(ref sh, (short)9, (short)2) == 3 && sh == 3, "short");
        Expect(Interlocked.Exchange(ref us, (ushort)2) == 1 &&
            Interlocked.CompareExchange(ref us, (ushort)3, (ushort)2) == 2 &&
            Interlocked.CompareExchange(ref us, (ushort)9, (ushort)2) == 3 && us == 3, "ushort");

        var (bo, ch, st, da) = (false, 'a', State.Idle, default(DateTime));
        Expect(!Interlocked.Exchange(ref bo, true) && Interlocked.CompareExchange(ref bo, false, true) &&
            !Interlocked.CompareExchange(ref bo, true, true) && !bo, "bool");
        Expect(Interlocked.Exchange(ref ch, 'b') == 'a' && Interlocked.CompareExchange(ref ch, 'c', 'b') == 'b' &&
            Interlocked.CompareExchange(ref ch, 'd', 'b') == 'c' && ch == 'c', "char");
        Expect(Interlocked.Exchange(ref st, State.Busy) == State.Idle &&
            Interlocked.CompareExchange(ref st, State.Idle, State.Busy) == State.Busy &&
            Interlocked.CompareExchange(ref st, State.Busy, State.Busy) == State.Idle && st == State.Idle, "enum");
        Throws<NotSupportedException>(() => Interlocked.Exchange(ref da, default));
#endif
    }

    /// <summary>Something that only one thread may take: looks first and then takes it, or does both at once.</summary>
    private sealed record Token(Func<bool> IsTaken, Action Take, Func<bool> TryTake);

    private static Token TokenOf(string type)
    {
        var (i, l, ui, ul, n, d, s) = (0, 0L, 0u, 0ul, (nint)0, 0d, (string?)null);
#if NET9_0_OR_GREATER
        var (by, bo, st) = ((byte)0, false, State.Idle);
#endif
        return type switch
        {
            "int" => new(() => Interlocked.CompareExchange(ref i, 0, 0) != 0, () => Interlocked.Exchange(ref i, 1),
                () => Interlocked.CompareExchange(ref i, 1, 0) == 0),
            "long" => new(() => Interlocked.Read(ref l) != 0, () => Interlocked.Increment(ref l),
                () => Interlocked.Increment(ref l) == 1),
            "uint" => new(() => Interlocked.And(ref ui, 1) != 0, () => Interlocked.Or(ref ui, 1),
                () => Interlocked.Or(ref ui, 1) == 0),
            "ulong" => new(() => Interlocked.Read(ref ul) != 0, () => Interlocked.Add(ref ul, 1),
                () => Interlocked.Add(ref ul, 1) == 1),
            "nint" => new(() => Interlocked.CompareExchange(ref n, 0, 0) != 0, () => Interlocked.Exchange(ref n, 1),
                () => Interlocked.CompareExchange(ref n, 1, 0) == 0),
            "double" => new(() => Interlocked.CompareExchange(ref d, 0, 0) != 0, () => Interlocked.Exchange(ref d, 1),
                () => Interlocked.CompareExchange(ref d, 1, 0) == 0),
            "string" => new(() => Interlocked.CompareExchange(ref s, null, null) != null,
                () => Interlocked.Exchange(ref s, "taken"),
                () => Interlocked.CompareExchange(ref s, "taken", null) == null),
#if NET9_0_OR_GREATER
            "byte" => new(() => Interlocked.CompareExchange(ref by, (byte)0, (byte)0) != 0,
                () => Interlocked.Exchange(ref by, (byte)1),
                () => Interlocked.CompareExchange(ref by, (byte)1, (byte)0) == 0),
            "bool" => new(() => Interlocked.CompareExchange(ref bo, false, false),
                () => Interlocked.Exchange(ref bo, true), () => !Interlocked.Exchange(ref bo, true)),
            "enum" => new(() => Interlocked.CompareExchange(ref st, State.Idle, State.Idle) != State.Idle,
                () => Interlocked.Exchange(ref st, State.Busy),
                () => Interlocked.CompareExchange(ref st, State.Busy, State.Idle) == State.Idle),
#endif
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };
    }

    private static void OnTwoThreads(Action action)
    {
        var threads = new[] { new Thread(() => action()), new Thread(() => action()) };
        foreach (var thread in threads)
        {
            thread.Start();
        }
        foreach (var thread in threads)
        {
            thread.Join();
        }
    }

    public static void LooksBeforeItTakes(string type)
    {
        var token = TokenOf(type);
        var taken = 0;
        OnTwoThreads(() =>
        {
            if (LookAndTake(token.IsTaken, token.Take))
            {
                Interlocked.Increment(ref taken);
            }
        });
        Expect(taken == 1, "Both have taken it.");
    }

    /// <summary>Reads no fields, which would give the other thread a turn as well.</summary>
    private static bool LookAndTake(Func<bool> isTaken, Action take)
    {
        if (isTaken())
        {
            return false;
        }
        take();
        return true;
    }

    public static void TakesItAtOnce(string type)
    {
        var token = TokenOf(type);
        var taken = 0;
        OnTwoThreads(() =>
        {
            if (token.TryTake())
            {
                Interlocked.Increment(ref taken);
            }
        });
        Expect(taken == 1, $"{taken} have taken it.");
    }

    /// <summary>The loop ends only if the other thread gets a turn in it.</summary>
    public static void SpinsUntilItIsFree()
    {
        string? owner = null;
        var updates = 0;
        OnTwoThreads(() =>
        {
            while (Interlocked.CompareExchange(ref owner, "taken", null) != null)
            {
            }
            updates++;
            Interlocked.Exchange(ref owner, null);
        });
        Expect(updates == 2, "Lost update");
    }

    /// <summary>The compiler adds to an event with CompareExchange, until nobody else was faster.</summary>
    public static void AddsToAnEvent()
    {
        var publisher = new Publisher();
        var called = 0;
        OnTwoThreads(() => publisher.Changed += () => called++);
        publisher.Publish();
        Expect(called == 2, $"{called} were called.");
    }
}
