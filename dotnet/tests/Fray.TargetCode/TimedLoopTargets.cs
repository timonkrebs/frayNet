using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using static Fray.TargetCode.LoopEnd;

namespace Fray.TargetCode;

/// <summary>What ends a loop that looks at a clock.</summary>
public enum LoopEnd
{
    /// <summary>Nothing but the time.</summary>
    Time,

    /// <summary>The time, unless something else has done so before.</summary>
    TimeOrMore,
}

/// <summary>
/// What ends the loops of a method, in the order in which the code looks at a clock for that. Other looks do not count.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class EndsWithAttribute : Attribute
{
    public EndsWithAttribute(params LoopEnd[] ends) => Ends = ends;

    public LoopEnd[] Ends { get; }
}

public interface IOwnClock
{
    DateTime UtcNow { get; }

    DateTimeOffset GetNow();

    DateTime Convert(DateTime time);

    int Count { get; }
}

/// <summary>
/// Loops that look at a clock in every way that one can think of. They are never run: the tests check what the
/// rewriter knows about them.
/// </summary>
public static class TimedLoopTargets
{
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(1);
    private static readonly DateTime End = DateTime.MaxValue;
    private static volatile bool _isDone;
    private static int _number;
    private static double _tokens;
    private static DateTime _latest;
    private static DateTime _deadline;
    private static DateTime _latestProgress = DateTime.UtcNow;
    private static long _latestTicks = Environment.TickCount64;
    private static Stopwatch _idle = Stopwatch.StartNew();
    private static readonly Stopwatch SinceTheBeginning = new();
    private static long _lastTicks;

    private static void Work() => _number++;

    private static bool TryWork() => _number++ % 3 == 0;

    [DoesNotReturn]
    private static void Fail() => throw new TimeoutException();

    /// <summary>For the loops that something else can also end.</summary>
    public static void Stop() => _isDone = true;

    /// <summary>For the loops that wait until others have done nothing for some time.</summary>
    public static void ReportProgress()
    {
        _latestProgress = DateTime.UtcNow;
        Interlocked.Exchange(ref _latestTicks, Environment.TickCount64);
        _idle.Restart();
    }

    private static DateTime LatestProgress => _latestProgress;

    /// <summary>This is the only place where they change.</summary>
    public static void Begin()
    {
        SinceTheBeginning.Start();
        _deadline = DateTime.UtcNow + Duration;
        _lastTicks = Environment.TickCount64 + 1_000;
    }

    private static void Poll(ref bool isDone) => isDone |= _isDone;

    // -----------------------------------------------------------------
    // Every clock, and what one can calculate with it
    // -----------------------------------------------------------------

    [EndsWith(Time)]
    public static void Elapsed()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void ElapsedMilliseconds()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds < 100)
        {
        }
    }

    [EndsWith(Time)]
    public static void ElapsedTicks()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.ElapsedTicks < 5 * Stopwatch.Frequency)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void TotalSeconds()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed.TotalSeconds < 0.5)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void SecondsOfATimeSpan()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed.TotalSeconds / 2 <= 5)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void UtcNow()
    {
        var end = DateTime.UtcNow.AddSeconds(1);
        while (DateTime.UtcNow < end)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void UtcNowOnTheOtherSide()
    {
        var end = DateTime.UtcNow.AddSeconds(1);
        while (end > DateTime.UtcNow)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void Now()
    {
        var end = DateTime.Now + Duration;
        while (DateTime.Now <= end)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void Offset()
    {
        var end = DateTimeOffset.Now.AddSeconds(1);
        while (!(DateTimeOffset.UtcNow >= end))
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void UnixTime()
    {
        var end = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 100;
        while (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < end)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void Difference()
    {
        var start = DateTime.UtcNow;
        while (DateTime.UtcNow - start < Duration)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void DifferenceInMilliseconds()
    {
        var start = DateTime.Now;
        while (DateTime.Now.Subtract(start).TotalMilliseconds <= 200)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void Remaining()
    {
        while (End - DateTime.UtcNow > TimeSpan.Zero)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void Negated()
    {
        while (-(DateTime.UtcNow - End) > TimeSpan.Zero)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void CompareTo()
    {
        while (DateTime.UtcNow.CompareTo(End) < 0)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void Compare()
    {
        while (DateTime.Compare(End, DateTime.UtcNow) > 0)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void TickCount64()
    {
        var end = Environment.TickCount64 + 100;
        while (Environment.TickCount64 < end)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void TickCount()
    {
        var start = Environment.TickCount;
        while (Environment.TickCount - start < 100)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void TickCountWithoutASign()
    {
        var start = Environment.TickCount;
        while (unchecked((uint)(Environment.TickCount - start)) < 100u)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void Timestamp()
    {
        var start = Stopwatch.GetTimestamp();
        while ((Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency < 20)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void ElapsedSinceATimestamp()
    {
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < Duration)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void ElapsedBetweenTimestamps()
    {
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start, Stopwatch.GetTimestamp()) < Duration)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void RemainingUntilATimestamp()
    {
        var end = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
        while (Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), end) > TimeSpan.Zero)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void RemainingTicks()
    {
        var end = Environment.TickCount64 + 1_000;
        while (end - Environment.TickCount64 > 0)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void LimitOnTheLeft()
    {
        var stopwatch = Stopwatch.StartNew();
        while (1_000 > stopwatch.ElapsedMilliseconds)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void Rounded()
    {
        var start = DateTime.UtcNow;
        while (Math.Floor((DateTime.UtcNow - start).TotalSeconds) < 3)
        {
            Work();
        }
    }

    /// <summary>Until the next millisecond, for example to get a number that nobody else has.</summary>
    [EndsWith(Time)]
    public static void SameMillisecond()
    {
        var start = Environment.TickCount64;
        while (Environment.TickCount64 == start)
        {
        }
    }

    [EndsWith(Time)]
    public static void SameTime()
    {
        var start = DateTime.UtcNow;
        while (DateTime.UtcNow.Equals(start))
        {
        }
    }

    // -----------------------------------------------------------------
    // Clocks that the test does not get directly from .NET
    // -----------------------------------------------------------------

    [EndsWith(Time)]
    public static void Provider(TimeProvider time)
    {
        var end = time.GetUtcNow() + Duration;
        while (time.GetUtcNow() < end)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void ProviderSinceATimestamp(TimeProvider time)
    {
        var start = time.GetTimestamp();
        while (time.GetElapsedTime(start) < Duration)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void ProviderBetweenTimestamps(TimeProvider time)
    {
        var start = time.GetTimestamp();
        while (time.GetElapsedTime(start, time.GetTimestamp()) < Duration)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void OwnClock(IOwnClock clock)
    {
        while (clock.UtcNow < End)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void OwnClockWithOffset(IOwnClock clock)
    {
        var end = clock.GetNow() + Duration;
        while (clock.GetNow() < end)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void Delegate(Func<DateTime> now)
    {
        while (now() < End)
        {
            Work();
        }
    }

    /// <summary>One of them may be no clock at all.</summary>
    [EndsWith(TimeOrMore, TimeOrMore)]
    public static void OneOfTwoClocks(IOwnClock one, IOwnClock other)
    {
        while ((_isDone ? one.UtcNow : other.UtcNow) < End)
        {
            Work();
        }
    }

    /// <summary>If there is a provider that is no clock at all, nobody ever looks at the other one.</summary>
    [EndsWith(Time, TimeOrMore)]
    public static void ProviderOrClock(TimeProvider? time)
    {
        while (true)
        {
            DateTimeOffset now;
            if (time != null)
            {
                now = time.GetUtcNow();
            }
            else
            {
                now = DateTimeOffset.UtcNow;
            }
            if (now >= End)
            {
                break;
            }
            Work();
        }
    }

    [EndsWith(Time)]
    public static void OwnMethod()
    {
        static long GetMilliseconds() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var end = GetMilliseconds() + 100;
        while (GetMilliseconds() < end)
        {
            Work();
        }
    }

    private static bool IsOver => DateTime.UtcNow >= End;

    [EndsWith(Time)]
    public static void OwnProperty()
    {
        while (!IsOver)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void OwnMethodOfAnotherOne()
    {
        static bool IsReallyOver() => IsOver;
        while (!IsReallyOver())
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void OwnMethodThatIsTrueForAWhile()
    {
        var stopwatch = Stopwatch.StartNew();
        bool IsEarly() => stopwatch.Elapsed < Duration;
        while (IsEarly())
        {
            Work();
        }
    }

    // -----------------------------------------------------------------
    // Every kind of loop
    // -----------------------------------------------------------------

    [EndsWith(Time)]
    public static void DoWhile()
    {
        var stopwatch = Stopwatch.StartNew();
        do
        {
            Work();
        }
        while (stopwatch.Elapsed < Duration);
    }

    [EndsWith(Time)]
    public static int For()
    {
        var rounds = 0;
        for (var stopwatch = Stopwatch.StartNew(); stopwatch.Elapsed < Duration; rounds++)
        {
            Work();
        }
        return rounds;
    }

    [EndsWith(Time)]
    public static void Break()
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            if (stopwatch.Elapsed > Duration)
            {
                break;
            }
            Work();
        }
        Work();
    }

    [EndsWith(Time)]
    public static void BreakInTheEnd()
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            Work();
            if (stopwatch.Elapsed >= Duration)
            {
                break;
            }
        }
        Work();
    }

    [EndsWith(Time)]
    public static void Return()
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            Work();
            if (stopwatch.Elapsed >= Duration)
            {
                return;
            }
        }
    }

    [EndsWith(Time)]
    public static int ReturnOrFail()
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            Work();
            if (stopwatch.Elapsed > Duration)
            {
                return _number > 0 ? _number : throw new InvalidOperationException("It has done nothing.");
            }
        }
    }

    [EndsWith(Time)]
    public static void Continue()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            if (TryWork())
            {
                continue;
            }
            Work();
        }
    }

    [EndsWith(Time)]
    public static void Variable()
    {
        var remaining = Duration;
        while (remaining > TimeSpan.Zero)
        {
            Work();
            remaining = End - DateTime.UtcNow;
        }
    }

    [EndsWith(Time)]
    public static void VariableThatIsTrueForAWhile()
    {
        var stopwatch = Stopwatch.StartNew();
        var goesOn = true;
        while (goesOn)
        {
            Work();
            goesOn = stopwatch.Elapsed < Duration;
        }
    }

    [EndsWith(Time)]
    public static void Flag()
    {
        var stopwatch = Stopwatch.StartNew();
        var isOver = false;
        while (!isOver)
        {
            Work();
            if (stopwatch.Elapsed > Duration)
            {
                isOver = true;
            }
        }
    }

    [EndsWith(Time)]
    public static void FlagOrWork()
    {
        var stopwatch = Stopwatch.StartNew();
        var goesOn = true;
        do
        {
            if (stopwatch.Elapsed >= Duration)
            {
                goesOn = false;
            }
            else
            {
                Work();
            }
        }
        while (goesOn);
    }

    [EndsWith(Time)]
    public static void FlagWithinAnotherCondition()
    {
        var stopwatch = Stopwatch.StartNew();
        var isOver = false;
        while (!isOver)
        {
            var isLate = stopwatch.Elapsed > Duration;
            if (isLate | TryWork())
            {
                Work();
                if (isLate)
                {
                    isOver = true;
                }
            }
        }
    }

    [EndsWith(Time, Time)]
    public static void TwoClocksInOneCondition()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration && DateTime.UtcNow < End)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void AnotherLoopInside()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            for (var i = 0; i < 10; i++)
            {
                Work();
            }
        }
    }

    /// <summary>In an optimized build, both go back to the condition of the inner loop.</summary>
    [EndsWith(Time)]
    public static void BeginsWithAnotherLoop()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            while (TryWork())
            {
                Work();
            }
            Work();
        }
    }

    [EndsWith(Time)]
    public static void BeginsWithTwoLoops()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            while (TryWork())
            {
                while (TryWork())
                {
                    Work();
                }
            }
            Work();
        }
    }

    [EndsWith(Time)]
    public static void AnotherLoopAround()
    {
        for (var i = 0; i < 10; i++)
        {
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.Elapsed < Duration)
            {
                Work();
            }
        }
    }

    /// <summary>Only an exception ends the other one.</summary>
    [EndsWith(Time)]
    public static void EndlessLoopAround()
    {
        while (true)
        {
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.Elapsed < Duration)
            {
                Work();
            }
            if (_isDone)
            {
                throw new InvalidOperationException();
            }
        }
    }

    [EndsWith(Time, Time)]
    public static void TwoTimedLoops()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            var inner = Stopwatch.StartNew();
            while (inner.ElapsedMilliseconds < 10)
            {
                Work();
            }
        }
    }

    [EndsWith(Time, Time)]
    public static void TwoClocks()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            Work();
            if (DateTime.UtcNow > End)
            {
                break;
            }
        }
    }

    /// <summary>The other one starts again and again, but this has nothing to do with the end.</summary>
    [EndsWith(Time)]
    public static void AnotherStopwatchThatStartsAgain()
    {
        var stopwatch = Stopwatch.StartNew();
        var another = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            if (another.ElapsedMilliseconds > 10)
            {
                Work();
                another.Restart();
            }
        }
    }

    [EndsWith(Time)]
    public static void FieldThatIsSetOnce()
    {
        while (DateTime.UtcNow < _deadline)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void TicksOfAFieldThatIsSetOnce()
    {
        while (DateTime.UtcNow.Ticks < _deadline.Ticks)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void NumberThatIsSetOnce()
    {
        while (Environment.TickCount64 < Volatile.Read(ref _lastTicks))
        {
            Work();
        }
    }

    [EndsWith(Time)]
    public static void StopwatchThatStartsOnce()
    {
        while (SinceTheBeginning.Elapsed < Duration)
        {
            Work();
        }
    }

    /// <summary>It is the same time in every round.</summary>
    [EndsWith(Time)]
    public static void LimitThatIsCalculatedAgain()
    {
        var start = DateTime.UtcNow;
        while (true)
        {
            var end = start + Duration;
            if (DateTime.UtcNow > end)
            {
                break;
            }
            Work();
        }
    }

    [EndsWith(Time)]
    public static void Lock(object gate)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            lock (gate)
            {
                Work();
            }
        }
    }

    [EndsWith(Time)]
    public static void TryCatch()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            try
            {
                Work();
            }
            catch (InvalidOperationException)
            {
                _number = 0;
            }
        }
    }

    /// <summary>A failure is nothing that a loop waits for.</summary>
    [EndsWith(Time)]
    public static void MayFail()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            if (!TryWork())
            {
                throw new InvalidOperationException($"{_number} is wrong.");
            }
        }
    }

    [EndsWith(Time)]
    public static void Switch()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            switch (_number % 5)
            {
                case 0:
                    Work();
                    break;
                case 1:
                    _number += 2;
                    break;
                case 2:
                    _number += 3;
                    break;
                case 3:
                    _number += 9;
                    break;
                default:
                    _number--;
                    break;
            }
        }
    }

    [EndsWith(Time)]
    public static async Task Async()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            await Task.Delay(1);
            Work();
        }
    }

    [EndsWith(Time)]
    public static async Task<int> AsyncWithResult()
    {
        var end = DateTime.UtcNow + Duration;
        var rounds = 0;
        while (DateTime.UtcNow < end)
        {
            await Task.Yield();
            rounds++;
        }
        return rounds;
    }

    [EndsWith(Time)]
    public static async Task AsyncWithinTry()
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            while (stopwatch.Elapsed < Duration)
            {
                await Task.Delay(1);
                Work();
            }
        }
        finally
        {
            _number = 1;
        }
    }

    [EndsWith(Time)]
    public static async Task AsyncVariable()
    {
        var remaining = Duration;
        while (remaining > TimeSpan.Zero)
        {
            await Task.Delay(1);
            remaining = End - DateTime.UtcNow;
        }
    }

    [EndsWith(Time)]
    public static async Task AsyncFlag()
    {
        var stopwatch = Stopwatch.StartNew();
        var isOver = false;
        while (!isOver)
        {
            await Task.Delay(1);
            if (stopwatch.Elapsed > Duration)
            {
                isOver = true;
            }
        }
    }

    [EndsWith(Time)]
    public static async Task AsyncWithAnotherAwait()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            Work();
        }
        await Task.Yield();
    }

    [EndsWith(Time)]
    public static async Task AsyncWithSeveralAwaits()
    {
        await Task.Yield();
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            await Task.Delay(1);
            Work();
            await Task.Yield();
        }
        await Task.Yield();
    }

    /// <summary>The compiler does not say that the variables have to be zero in the beginning.</summary>
    [EndsWith(Time)]
    [SkipLocalsInit]
    public static void WithoutInit()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            Work();
        }
    }

    [EndsWith(Time)]
    [SkipLocalsInit]
    public static async Task AsyncWithoutInit()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            Work();
            await Task.Yield();
        }
    }

    [EndsWith(Time)]
    public static async ValueTask<T> AsyncGeneric<T>(T result)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            await Task.Delay(1);
        }
        return result;
    }

    // -----------------------------------------------------------------
    // Loops that something else can also end
    // -----------------------------------------------------------------

    [EndsWith(TimeOrMore)]
    public static void UntilDone()
    {
        var stopwatch = Stopwatch.StartNew();
        while (!_isDone && stopwatch.Elapsed < Duration)
        {
            Work();
        }
    }

    [EndsWith(TimeOrMore)]
    public static void UntilDoneTheOtherWayAround()
    {
        var stopwatch = Stopwatch.StartNew();
        while (!(stopwatch.Elapsed > Duration || _isDone))
        {
            Work();
        }
    }

    [EndsWith(TimeOrMore)]
    public static void WithoutAShortCircuit()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration & !_isDone)
        {
            Work();
        }
    }

    [EndsWith(TimeOrMore)]
    public static void ReturnBeforeATry()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            if (TryWork())
            {
                Work();
                return;
            }
            try
            {
                Work();
            }
            catch (InvalidOperationException)
            {
                Work();
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static void BreakIfDone()
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            if (stopwatch.Elapsed > Duration || _isDone)
            {
                break;
            }
            Work();
        }
    }

    [EndsWith(TimeOrMore)]
    public static void FlagWithTwoReasons()
    {
        var stopwatch = Stopwatch.StartNew();
        var isOver = false;
        while (!isOver)
        {
            Work();
            isOver = stopwatch.Elapsed > Duration || _isDone;
        }
    }

    [EndsWith(TimeOrMore)]
    public static void FlagAfterAnother()
    {
        var stopwatch = Stopwatch.StartNew();
        var isOver = false;
        while (!isOver)
        {
            var isLate = stopwatch.Elapsed > Duration;
            if (TryWork())
            {
                isLate = true;
            }
            if (isLate)
            {
                isOver = true;
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static void FlagThatSomethingElseSetsToo()
    {
        var stopwatch = Stopwatch.StartNew();
        var isOver = false;
        while (!isOver)
        {
            if (stopwatch.Elapsed > Duration)
            {
                isOver = true;
            }
            else if (TryWork())
            {
                isOver = true;
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static void FlagInCaseOfAnException()
    {
        var stopwatch = Stopwatch.StartNew();
        var isOver = false;
        while (!isOver)
        {
            try
            {
                Work();
                if (stopwatch.Elapsed > Duration)
                {
                    isOver = true;
                }
            }
            catch (InvalidOperationException)
            {
                isOver = true;
            }
        }
    }

    /// <summary>It only begins anew if something goes wrong, no matter how long it takes.</summary>
    [EndsWith(TimeOrMore)]
    public static bool ReturnInATryBlock()
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                if (stopwatch.Elapsed > Duration)
                {
                    return false;
                }
                Work();
                return true;
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    /// <summary>If the last call failed, it would go on.</summary>
    [EndsWith(Time)]
    public static void WorkBeforeABreakInATryBlock()
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                Work();
                if (stopwatch.Elapsed > Duration)
                {
                    Work();
                    break;
                }
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static void ExceptionInATryBlock()
    {
        var stopwatch = Stopwatch.StartNew();
        while (!_isDone)
        {
            try
            {
                Work();
                if (stopwatch.Elapsed > Duration)
                {
                    throw new TimeoutException();
                }
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    /// <summary>Only the other way out has anything to do with the time.</summary>
    [EndsWith(TimeOrMore)]
    public static void BreakOrAnException()
    {
        var stopwatch = Stopwatch.StartNew();
        var hasFailed = false;
        while (!hasFailed)
        {
            try
            {
                Work();
                if (stopwatch.Elapsed > Duration)
                {
                    break;
                }
            }
            catch (InvalidOperationException)
            {
                hasFailed = true;
            }
        }
    }

    /// <summary>Normally, there is none.</summary>
    [EndsWith(Time)]
    public static void NothingMoreAfterAnException()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            try
            {
                Work();
            }
            catch (InvalidOperationException)
            {
                break;
            }
        }
    }

    /// <summary>The same, but this one goes on.</summary>
    [EndsWith(Time)]
    public static void AnotherRoundAfterAnException()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            try
            {
                Work();
            }
            catch (InvalidOperationException)
            {
                Work();
            }
            finally
            {
                Work();
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static int Retry()
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                Work();
                return 1;
            }
            catch (InvalidOperationException)
            {
                if (stopwatch.Elapsed > Duration)
                {
                    return 0;
                }
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static void RetryOrThrow()
    {
        var stopwatch = Stopwatch.StartNew();
        for (var isDone = false; !isDone;)
        {
            try
            {
                Work();
                isDone = true;
            }
            catch (InvalidOperationException) when (Duration > TimeSpan.Zero)
            {
                if (stopwatch.Elapsed > Duration)
                {
                    throw;
                }
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static async Task AsyncRetry()
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await Task.Yield();
                return;
            }
            catch (InvalidOperationException) when (Duration > TimeSpan.Zero)
            {
                if (stopwatch.Elapsed > Duration)
                {
                    throw;
                }
                await Task.Yield();
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static void FlagWithAnotherCondition()
    {
        var stopwatch = Stopwatch.StartNew();
        var isOver = false;
        while (!isOver)
        {
            if (stopwatch.Elapsed > Duration)
            {
                if (TryWork())
                {
                    isOver = true;
                }
            }
        }
    }

    [EndsWith(TimeOrMore, TimeOrMore)]
    public static void OneAfterTheOther()
    {
        var stopwatch = Stopwatch.StartNew();
        while (!_isDone && stopwatch.Elapsed < Duration)
        {
            Thread.Yield();
        }
        while (_number < 10 && stopwatch.Elapsed < Duration)
        {
            Thread.Yield();
        }
    }

    [EndsWith(Time, TimeOrMore)]
    public static void AfterATimedLoop()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            Work();
        }
        stopwatch.Restart();
        while (!_isDone && stopwatch.Elapsed < Duration)
        {
            Thread.Yield();
        }
    }

    [EndsWith(Time, TimeOrMore)]
    public static void FlagAfterATimedLoop()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            Work();
        }
        var isOver = false;
        while (!isOver)
        {
            if (_isDone)
            {
                isOver = true;
            }
            else if (DateTime.UtcNow > End)
            {
                isOver = true;
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static void AfterACheck()
    {
        if (DateTime.UtcNow < End)
        {
            return;
        }
        var stopwatch = Stopwatch.StartNew();
        while (!_isDone && stopwatch.Elapsed < Duration)
        {
            Thread.Yield();
        }
    }

    [EndsWith(TimeOrMore)]
    public static void UntilSomethingIsNewer()
    {
        var start = DateTime.UtcNow;
        var end = start + Duration;
        while (DateTime.UtcNow < end && _latestProgress <= start)
        {
            Thread.Yield();
        }
    }

    [EndsWith(TimeOrMore)]
    public static void FlagWithTwoLimits()
    {
        var stopwatch = Stopwatch.StartNew();
        var isOver = false;
        while (!isOver)
        {
            var elapsed = stopwatch.Elapsed;
            if (elapsed > Duration)
            {
                isOver = true;
            }
            else if (elapsed > Duration / 2 && _isDone)
            {
                isOver = true;
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static void FlagByReference()
    {
        var stopwatch = Stopwatch.StartNew();
        var isOver = false;
        while (!isOver)
        {
            if (stopwatch.Elapsed > Duration)
            {
                isOver = true;
            }
            else
            {
                Poll(ref isOver);
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static void FlagInAFinallyBlock()
    {
        var stopwatch = Stopwatch.StartNew();
        var isOver = false;
        while (!isOver)
        {
            if (stopwatch.Elapsed > Duration)
            {
                isOver = true;
            }
            try
            {
                Work();
            }
            finally
            {
                if (_isDone)
                {
                    isOver = true;
                }
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static void WithinAFinallyBlock()
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            Work();
        }
        finally
        {
            while (!_isDone && stopwatch.Elapsed < Duration)
            {
                Thread.Yield();
            }
        }
    }

    /// <summary>The first value never decides.</summary>
    [EndsWith(Time)]
    public static void VariableWithinAFinallyBlock()
    {
        var end = DateTime.UtcNow + Duration;
        try
        {
            Work();
        }
        finally
        {
            DateTime now;
            do
            {
                now = DateTime.MinValue;
                Work();
                now = DateTime.UtcNow;
            }
            while (now < end);
        }
    }

    [EndsWith(TimeOrMore)]
    public static void UntilCanceled(CancellationToken token)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            token.ThrowIfCancellationRequested();
            Work();
        }
    }

    // -----------------------------------------------------------------
    // Loops that something else can prolong
    // -----------------------------------------------------------------

    /// <summary>But not if it has done so before.</summary>
    [EndsWith(Time)]
    public static void DeadlineFromAnotherLoop()
    {
        var end = DateTime.UtcNow;
        for (var i = 0; i < 3; i++)
        {
            end += Duration;
        }
        while (DateTime.UtcNow < end)
        {
            Work();
        }
    }

    [EndsWith(TimeOrMore)]
    public static void StopwatchThatStartsAgain()
    {
        var idle = Stopwatch.StartNew();
        while (idle.Elapsed < Duration)
        {
            if (TryWork())
            {
                idle.Restart();
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static void NewStopwatch()
    {
        var idle = Stopwatch.StartNew();
        while (idle.Elapsed < Duration)
        {
            if (TryWork())
            {
                idle = Stopwatch.StartNew();
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static void SinceTheLatestTime()
    {
        var latest = DateTime.UtcNow;
        while (DateTime.UtcNow - latest < Duration)
        {
            if (TryWork())
            {
                latest = DateTime.UtcNow;
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static void LaterDeadline()
    {
        var end = DateTime.UtcNow + Duration;
        while (DateTime.UtcNow < end)
        {
            if (TryWork())
            {
                end += Duration;
            }
        }
    }

    /// <summary>This one makes the loop shorter.</summary>
    [EndsWith(TimeOrMore)]
    public static void NoTimeLeft()
    {
        var end = End;
        while (DateTime.UtcNow < end)
        {
            if (TryWork())
            {
                end = default;
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static void DeadlineByReference()
    {
        static void Extend(ref DateTime end) => end += Duration;
        var end = End;
        while (DateTime.UtcNow < end)
        {
            Extend(ref end);
        }
    }

    [EndsWith(TimeOrMore)]
    public static void FieldThatOthersChange()
    {
        while (DateTime.UtcNow - _latestProgress < Duration)
        {
            Thread.Yield();
        }
    }

    [EndsWith(TimeOrMore)]
    public static void PropertyThatOthersChange()
    {
        while (DateTime.UtcNow - LatestProgress < Duration)
        {
            Thread.Yield();
        }
    }

    [EndsWith(TimeOrMore)]
    public static void CopyOfAFieldThatOthersChange()
    {
        while (true)
        {
            var latest = _latestProgress;
            if (DateTime.UtcNow - latest > Duration)
            {
                return;
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static void NumberThatOthersChange()
    {
        while (Environment.TickCount64 - Interlocked.Read(ref _latestTicks) < 1_000)
        {
            Thread.Yield();
        }
    }

    [EndsWith(TimeOrMore)]
    public static void StopwatchThatOthersStart()
    {
        while (_idle.Elapsed < Duration)
        {
            Thread.Yield();
        }
    }

    [EndsWith(TimeOrMore)]
    public static void OwnMethodWithAFieldThatOthersChange()
    {
        static bool IsIdle() => DateTime.UtcNow - _latestProgress > Duration;
        while (!IsIdle())
        {
            Thread.Yield();
        }
    }

    [EndsWith(TimeOrMore)]
    public static async Task AsyncSinceTheLatestTime()
    {
        var latest = DateTime.UtcNow;
        while (DateTime.UtcNow - latest < Duration)
        {
            await Task.Delay(1);
            if (TryWork())
            {
                latest = DateTime.UtcNow;
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static async Task AsyncStopwatchThatStartsAgain()
    {
        var idle = Stopwatch.StartNew();
        while (idle.Elapsed < Duration)
        {
            await Task.Delay(1);
            if (TryWork())
            {
                idle.Restart();
            }
        }
    }

    // -----------------------------------------------------------------
    // More loops that something else can also end
    // -----------------------------------------------------------------

    [EndsWith(TimeOrMore)]
    public static bool UntilDoneOrTooLate()
    {
        var stopwatch = Stopwatch.StartNew();
        while (!_isDone)
        {
            if (stopwatch.Elapsed > Duration)
            {
                return false;
            }
        }
        return true;
    }

    [EndsWith(TimeOrMore)]
    public static void UntilDoneOrAnException()
    {
        var stopwatch = Stopwatch.StartNew();
        while (!_isDone)
        {
            if (stopwatch.Elapsed > Duration)
            {
                throw new TimeoutException();
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static void UntilDoneOrAFailure()
    {
        var stopwatch = Stopwatch.StartNew();
        while (!_isDone)
        {
            if (stopwatch.Elapsed > Duration)
            {
                Fail();
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static void UntilAFailure()
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            Work();
            if (stopwatch.Elapsed > Duration)
            {
                Environment.FailFast("Too late");
            }
        }
    }

    /// <summary>It never ends in another way, but nobody waits for an exception.</summary>
    [EndsWith(TimeOrMore)]
    public static void UntilAnException()
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            if (stopwatch.Elapsed > Duration)
            {
                throw new TimeoutException();
            }
            Work();
        }
    }

    [EndsWith(TimeOrMore)]
    public static void UntilItWorks()
    {
        var end = DateTime.UtcNow + Duration;
        while (DateTime.UtcNow < end)
        {
            if (TryWork())
            {
                return;
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static void ALimitedNumberOfTimes()
    {
        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; i < 100 && stopwatch.Elapsed < Duration; i++)
        {
            Work();
        }
    }

    [EndsWith(TimeOrMore)]
    public static bool WaitWithADeadline(object gate)
    {
        var end = DateTime.UtcNow + Duration;
        lock (gate)
        {
            while (!_isDone)
            {
                var remaining = end - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    return false;
                }
                Monitor.Wait(gate, remaining);
            }
        }
        return true;
    }

    [EndsWith(TimeOrMore)]
    public static async Task<bool> AsyncUntilDone()
    {
        var stopwatch = Stopwatch.StartNew();
        while (!_isDone)
        {
            if (stopwatch.Elapsed > Duration)
            {
                return false;
            }
            await Task.Delay(10);
        }
        return true;
    }

    /// <summary>The way out of the loop leads to the last one, which has nothing to do with that.</summary>
    [EndsWith(TimeOrMore)]
    public static async Task AsyncUntilDoneWithAnotherAwait()
    {
        var stopwatch = Stopwatch.StartNew();
        while (!_isDone && stopwatch.Elapsed < Duration)
        {
            await Task.Yield();
        }
        await Task.Yield();
    }

    [EndsWith(TimeOrMore)]
    public static async Task<bool> AsyncReturnWithAnAwait()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            if (_isDone)
            {
                await Task.Yield();
                return true;
            }
            await Task.Yield();
        }
        return false;
    }

    [EndsWith(TimeOrMore, TimeOrMore)]
    public static async Task AsyncOneAfterTheOther()
    {
        var stopwatch = Stopwatch.StartNew();
        while (!_isDone && stopwatch.Elapsed < Duration)
        {
            await Task.Yield();
        }
        while (_number < 10 && stopwatch.Elapsed < Duration)
        {
            await Task.Yield();
        }
    }

    [EndsWith(TimeOrMore)]
    public static async Task AsyncUntilCanceled(CancellationToken token)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!token.IsCancellationRequested && stopwatch.Elapsed < Duration)
        {
            await Task.Delay(10);
        }
    }

    /// <summary>Whoever gets an element can leave it at that.</summary>
    [EndsWith(TimeOrMore)]
    public static async IAsyncEnumerable<int> AsyncIterator()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            await Task.Yield();
            if (TryWork())
            {
                yield return _number;
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static void OwnMethodThatKnowsMore()
    {
        static bool IsOverOrDone() => _isDone || DateTime.UtcNow > End;
        while (!IsOverOrDone())
        {
            Work();
        }
    }

    /// <summary>It goes on until nothing has happened for some time.</summary>
    [EndsWith(TimeOrMore)]
    public static void OwnMethodThatWaits()
    {
        while (UntilDoneOrTooLate())
        {
            Work();
        }
    }

    /// <summary>It would end just as well if it had started with more.</summary>
    [EndsWith(TimeOrMore)]
    public static void Total()
    {
        var total = TimeSpan.Zero;
        while (total < Duration)
        {
            var stopwatch = Stopwatch.StartNew();
            Work();
            total += stopwatch.Elapsed;
        }
    }

    /// <summary>It ends sooner if somebody else has done something.</summary>
    [EndsWith(TimeOrMore)]
    public static void ElapsedTimeAndMore()
    {
        var stopwatch = Stopwatch.StartNew();
        var total = 0L;
        while (total < 1_000)
        {
            total = stopwatch.ElapsedMilliseconds;
            if (_isDone)
            {
                total += 1_000;
            }
        }
    }

    [EndsWith(TimeOrMore)]
    public static void OwnMethodWithAnotherReason()
    {
        static bool IsOver()
        {
            if (_isDone)
            {
                return true;
            }
            return DateTime.UtcNow > End;
        }

        while (!IsOver())
        {
            Work();
        }
    }

    /// <summary>In a method, nobody looks any further than that.</summary>
    [EndsWith(TimeOrMore)]
    public static void OwnMethodWithSeveralResults()
    {
        static bool IsOver()
        {
            if (DateTime.UtcNow > End)
            {
                return true;
            }
            Work();
            return false;
        }

        while (!IsOver())
        {
            Work();
        }
    }

    /// <summary>The inner loop also ends after ten rounds.</summary>
    [EndsWith(TimeOrMore)]
    public static void ReturnFromAnotherLoop()
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            for (var i = 0; i < 10; i++)
            {
                Work();
                if (stopwatch.Elapsed > Duration)
                {
                    return;
                }
            }
        }
    }

    // -----------------------------------------------------------------
    // Looks that do not end a loop as soon as it is late enough
    // -----------------------------------------------------------------

    [EndsWith]
    public static long Once()
    {
        var stopwatch = Stopwatch.StartNew();
        Work();
        return stopwatch.ElapsedMilliseconds;
    }

    [EndsWith]
    public static void AfterALoop()
    {
        while (!_isDone)
        {
            Work();
        }
        _number = Environment.TickCount;
    }

    [EndsWith]
    public static void Log(List<DateTime> log)
    {
        for (var i = 0; i < 100; i++)
        {
            log.Add(DateTime.UtcNow);
        }
    }

    /// <summary>It goes on because it is late.</summary>
    [EndsWith]
    public static void CatchUp()
    {
        var next = End;
        while (next <= DateTime.UtcNow)
        {
            next += Duration;
        }
    }

    [EndsWith]
    public static void CatchUpWithABreak()
    {
        var next = End;
        while (true)
        {
            if (DateTime.UtcNow < next)
            {
                break;
            }
            next += Duration;
        }
    }

    [EndsWith]
    public static void ReportEverySecond()
    {
        var stopwatch = Stopwatch.StartNew();
        while (!_isDone)
        {
            Work();
            if (stopwatch.Elapsed > Duration)
            {
                _number = 7;
                stopwatch.Restart();
            }
        }
    }

    [EndsWith]
    public static void SlowDown()
    {
        var stopwatch = Stopwatch.StartNew();
        var pause = 1;
        while (!_isDone)
        {
            if (stopwatch.Elapsed > Duration)
            {
                pause = 10;
            }
            Thread.Sleep(pause);
        }
    }

    [EndsWith]
    public static void MoreRounds()
    {
        var stopwatch = Stopwatch.StartNew();
        var rounds = 10;
        for (var i = 0; i < rounds; i++)
        {
            if (stopwatch.Elapsed > Duration)
            {
                rounds = 100;
            }
        }
    }

    [EndsWith]
    public static void Expire(Queue<DateTime> queue)
    {
        while (queue.Count > 0 && queue.Peek() < DateTime.UtcNow)
        {
            queue.Dequeue();
        }
    }

    [EndsWith]
    public static void ExpireSome(List<DateTime> times)
    {
        foreach (var time in times)
        {
            if (DateTime.UtcNow - time > Duration)
            {
                Work();
            }
        }
    }

    [EndsWith]
    public static void Refill()
    {
        static bool TryTake()
        {
            var now = DateTime.UtcNow;
            _tokens = Math.Min(10, _tokens + (now - _latest).TotalSeconds);
            _latest = now;
            if (_tokens < 1)
            {
                return false;
            }
            _tokens--;
            return true;
        }

        while (TryTake())
        {
            Work();
        }
    }

    /// <summary>Time is not enough, whatever it is that has to come after that.</summary>
    [EndsWith]
    public static void AtLeastForSomeTime()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration || _number > 1)
        {
            Work();
        }
    }

    [EndsWith]
    public static void AtLeastForSomeTimeAndUntilDone()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration || !_isDone)
        {
            Work();
        }
    }

    /// <summary>The rewriter does not look that closely at numbers.</summary>
    [EndsWith]
    public static void LastRound()
    {
        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; i < 1_000; i++)
        {
            Work();
            if (stopwatch.Elapsed > Duration)
            {
                i = 1_000;
            }
        }
    }

    /// <summary>It comes again every minute.</summary>
    [EndsWith]
    public static void AtACertainSecond()
    {
        while (DateTime.UtcNow.Second != 30)
        {
            Work();
        }
    }

    [EndsWith]
    public static void InTheFirstHalfOfAMinute()
    {
        while (DateTime.UtcNow.Second < 30)
        {
            Work();
        }
    }

    /// <summary>Nobody can say what it means.</summary>
    [EndsWith]
    public static void OwnMethodWithOppositeResults()
    {
        static bool Ask()
        {
            if (_isDone)
            {
                return DateTime.UtcNow < End;
            }
            return DateTime.UtcNow > End;
        }

        while (Ask())
        {
            Work();
        }
    }

    [EndsWith]
    public static void CheckTheTime()
    {
        var stopwatch = Stopwatch.StartNew();
        while (!_isDone)
        {
            Check.Expect(stopwatch.Elapsed < Duration, "It takes too long.");
        }
    }

    [EndsWith]
    public static void AnswerThatHasNothingToDoWithTheTime(IOwnClock clock)
    {
        var time = End;
        while (clock.Count < 10 && clock.Convert(time) < End)
        {
            Work();
        }
    }

    /// <summary>Such a method ends whenever it has another element.</summary>
    [EndsWith]
    public static IEnumerable<int> Iterator()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Duration)
        {
            yield return _number;
        }
    }
}
