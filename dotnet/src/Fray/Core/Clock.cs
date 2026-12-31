using Fray.Core.Contexts;
using Fray.Core.Operations;
using Fray.Core.Randomness;
using Fray.Interception;

namespace Fray.Core;

/// <summary>
/// The time of one execution. Unless the configuration asks for the real one, it
/// stands still while threads can run and then jumps to the next deadline: a test
/// neither has to wait nor depends on the speed of the machine.
///
/// Threads that check for something in a loop never stop running. If that is all
/// they do, a millisecond passes with every round, so that a loop which waits for
/// a timeout ends. A loop that itself ends after some time does not have to do as many
/// rounds as in reality: the longer it runs, the more time passes with each of them.
///
/// Others may work until a thread that sleeps tells them to stop, or until a clock does in a way that
/// the rewriter does not see. Fray cannot know that, so time passes for them as well if they have not
/// come to an end after many steps (see <see cref="StepLimits"/>). But in reality, the threads all run at the same
/// time. So before that, everybody has had a turn, and whoever does something because time has passed
/// is done with it (see <see cref="Reaction"/>).
/// </summary>
internal sealed class Clock
{
    /// <summary>
    /// Threads are not punctual: deadlines that are no further apart can be
    /// reached in any order. This finds tests that put events in order by
    /// sleeping, and still keeps a long timeout from elapsing only because
    /// another thread sleeps for a moment.
    /// </summary>
    private const int DefaultToleranceMs = 500;

    /// <summary>
    /// A timer that ticks again and again would keep an execution going in which all
    /// other threads are stuck. After so many ticks without any of them continuing,
    /// time passes as if there were no such timers. If the callbacks are stuck as well, each needs
    /// a thread, and a process with 32 bits has no space for that many.
    /// </summary>
    private static readonly int MaxTicksInVain = Environment.Is64BitProcess ? 1000 : 250;

    /// <summary>
    /// So many rounds of a loop that only ends after some time are free, so that it does enough of whatever
    /// it does, no matter how short that time is. The time that then passes with a round grows by 5% each: a
    /// loop ends after a hundred rounds if it runs for a second, and after two hundred if it runs for a minute.
    /// </summary>
    private const int FreeRounds = 20;
    private const double QuickGrowth = 1.05;

    /// <summary>
    /// A loop that gives up after some time waits for others, and they need theirs. After so many
    /// milliseconds it probably waits in vain. The time per round grows by 1% each then.
    /// </summary>
    private const int PatientRounds = 1000;
    private const double SlowGrowth = 1.01;

    /// <summary>A thread that only waits for time to pass does not wait any longer for others that do not stop working.</summary>
    private const int RoundsForOthers = 10;

    /// <summary>The most that can pass with a single round.</summary>
    private const int MaxPollTimeMs = 500;

    /// <summary>
    /// A thread that sleeps again and again gives others at least 100 steps in between. If it does not stop after 30
    /// times, they get fewer and fewer. All in all, 500 times only take 11,000 steps.
    /// </summary>
    private const int MinStepsPerPause = 100;
    private const int StepsOfManyPauses = 3_000;

    /// <summary>
    /// While others may do so many steps, every single thread gets at least one turn. A pause that takes 100 steps is long
    /// enough for a round of most loops then.
    /// </summary>
    private const int LimitPerTurn = 5;

    /// <summary>
    /// Others get so many steps to do what a thread waits for that would otherwise miss a pause, or be late. This may be
    /// a signal, or the answer to a request. They may also never do it.
    /// </summary>
    private const int MaxStepsPerAnswer = 100;

    private readonly IRandomness _randomness;
    private readonly Fairness _fairness;
    private readonly Patience _patience;
    private readonly ForeignTasks _foreignTasks;
    private readonly ForeignTimeouts _foreignTimeouts;
    private readonly bool _isReal;
    private readonly List<ModelTimer> _timers = new();
    private long _now;
    private int _ticksInVain;
    private int _looksInVain;
    private int _overdueCount;
    private int _step;
    private int _latestPass;
    private bool _isElapsing;

    /// <summary>How many steps others have made since then only because time stood still for them.</summary>
    private int _stepsOfOthers;

    /// <summary>In which step the latest <see cref="Reaction"/> has stopped because others have to do something first.</summary>
    private int _latestWaitOfReaction = -MaxStepsPerAnswer;

    /// <summary>Time does not stand still any longer for those that have begun before this step.</summary>
    private int _oldestReaction;

    /// <summary>In which step time has passed for the last time because nobody could or did stop working.</summary>
    private int _latestWait;
    private int _period = 1;
    private int _round;
    private readonly StepLimits _limitsAtStart;
    private StepLimits _limits;

    public Clock(FrayConfiguration config, IRandomness randomness, Fairness fairness, Patience patience,
        ForeignTasks foreignTasks, ForeignTimeouts foreignTimeouts)
    {
        _randomness = randomness;
        _fairness = fairness;
        _patience = patience;
        _foreignTasks = foreignTasks;
        _foreignTimeouts = foreignTimeouts;
        _isReal = !config.IgnoreTimedBlock && !config.VirtualClock;
        ToleranceMs = config.IgnoreTimedBlock ? DefaultToleranceMs : 0;
        var recording = randomness as ControlledRandom;
        _limits = _limitsAtStart = recording?.Limits ?? patience.Steps;
        if (recording != null)
        {
            recording.Limits = _limits;
        }
    }

    /// <summary>Deadlines that are no further apart than this can be reached in any order.</summary>
    public int ToleranceMs { get; }

    /// <summary>In milliseconds.</summary>
    public long Now => _isReal ? Environment.TickCount64 : _now;

    /// <summary>Whether it is not up to Fray how fast time passes.</summary>
    public bool IsReal => _isReal;

    public int TimerCount => _timers.Count;

    /// <summary>What threads do that are woken or started right now. Null if time is not the reason.</summary>
    public Reaction? CurrentReaction => _isElapsing ? new Reaction(_step, _limits.Reaction) : null;

    /// <summary>Whether no time has passed since this step.</summary>
    public bool HasStoodStillSince(int step) => _latestPass <= step;

    /// <summary>Whether no thread waits for a tick, as far as one can tell.</summary>
    public bool IgnoresTicks => _ticksInVain >= MaxTicksInVain;

    /// <summary>A thread continues that does more than what timers have started.</summary>
    public void OnProgress() => _ticksInVain = 0;

    public bool HasPassed(long deadline) => deadline != BlockedOperation.NotTimed && deadline <= Now;

    /// <summary>Calls <paramref name="elapsed"/> at the deadline, if any thread still waits for something then.</summary>
    /// <param name="isTick">Whether it belongs to a timer that can start itself again.</param>
    /// <param name="kind">What the deadline is for by now. By default, everything but a tick is a timeout.</param>
    public ModelTimer StartTimer(long deadline, Action elapsed, bool isTick = false, Func<WaitKind>? kind = null)
    {
        var timer = new ModelTimer(this, deadline, elapsed, isTick,
            kind ?? (() => isTick ? WaitKind.Pause : WaitKind.Timeout), _step);
        _timers.Add(timer);
        return timer;
    }

    /// <summary>For a timer that is not needed anymore.</summary>
    public void Stop(ModelTimer timer) => _timers.Remove(timer);

    /// <summary>A thread continues that could not do so before <paramref name="time"/>.</summary>
    public void MoveTo(long time)
    {
        if (time > _now)
        {
            _foreignTimeouts.Update();
            _now = time;
            BeginPeriod();
        }
    }

    private void BeginPeriod()
    {
        _latestPass = _step;
        _stepsOfOthers = 0;
        _oldestReaction = Math.Min(_oldestReaction, _step);
        _period++;
    }

    /// <summary>The threads could not go on without that, or have not stopped working for too long.</summary>
    private void OnWait()
    {
        _latestWait = _step;
        _looksInVain = 0;
        _fairness.OnTimePassed();
    }

    /// <summary>Code has to wait for one of the others.</summary>
    /// <param name="reaction">What it wants to do.</param>
    /// <param name="step">See <see cref="Advance"/>.</param>
    public void OnWait(Reaction reaction, int step)
    {
        if (IsPending(reaction))
        {
            _latestWaitOfReaction = step;
        }
    }

    private bool IsPending(Reaction reaction) => !reaction.IsOver && reaction.Since >= _oldestReaction;

    /// <summary>What had to wait for too long is over now.</summary>
    private void OnOverdue(WaitKind kind)
    {
        _overdueCount++;
        LoseSteps(kind);
        if (kind == WaitKind.Timeout)
        {
            // It has held up somebody else, who still has to wait.
            LoseSteps(WaitKind.Pause);
        }
        OnWait();
    }

    /// <summary>Threads have worked for longer than they were allowed to.</summary>
    private void LoseSteps(WaitKind kind)
    {
        if (_limits.For(kind) == _limitsAtStart.For(kind))
        {
            // This is the first time.
            _patience.LoseSteps(kind);
        }
        _limits = _limits.Lower(kind, Math.Min(MinStepsPerPause, StepsOfManyPauses / Math.Max(1, _overdueCount)));
    }

    /// <summary>A thread looks at a clock of .NET. If it does so in order to wait, time has to pass.</summary>
    /// <param name="thread">The thread.</param>
    /// <param name="loop">What the rewriter knows about the place.</param>
    /// <param name="canWait">Whether others can run before the thread looks again.</param>
    public void OnLook(ThreadContext thread, TimedLoop loop, bool canWait)
    {
        var time = loop switch
        {
            { Round: 0 } => TimeOfUnknownLook(),
            { EndsOtherwise: true } => PollTimeOf(loop.Round),
            _ => loop.Round <= FreeRounds ? 0 : Grow(QuickGrowth, loop.Round - FreeRounds),
        };
        thread.Polls.GivesUp = loop.EndsOtherwise;
        if (time > 0 && canWait)
        {
            Poll(thread, time, onlyTimeHelps: !loop.EndsOtherwise);
        }
        else if (time > 0)
        {
            Pass(time);
        }
    }

    /// <summary>
    /// How many milliseconds pass with a look that belongs to no loop, as far as the rewriter knows. If the threads
    /// still have not stopped working after many steps, it probably does.
    /// </summary>
    private int TimeOfUnknownLook()
    {
        if (_looksInVain == 0)
        {
            if (_step - _latestWait <= _limits.For(WaitKind.EndOfLoops))
            {
                return 0;
            }
            LoseSteps(WaitKind.EndOfLoops);
        }
        return Grow(SlowGrowth, _looksInVain++);
    }

    /// <summary>A thread has looked for something in vain.</summary>
    /// <param name="thread">The thread.</param>
    /// <param name="time">How many milliseconds pass if no thread does anything else.</param>
    /// <param name="onlyTimeHelps">Whether nothing that another thread does can end this.</param>
    public void Poll(ThreadContext thread, int time = 1, bool onlyTimeHelps = false)
    {
        _fairness.OnPoll(thread);
        if (time > 0)
        {
            var polls = PollsOf(thread);
            polls.Count++;
            polls.Time = Math.Max(polls.Time, time);
            polls.OnlyTimeHelps |= onlyTimeHelps;
        }
    }

    /// <summary>What it has done since time has passed for the last time: now it has to look again.</summary>
    private Polls PollsOf(ThreadContext thread)
    {
        var polls = thread.Polls;
        if (polls.Period != _period)
        {
            polls.Period = _period;
            polls.Count = 0;
            polls.Time = 0;
            polls.OnlyTimeHelps = false;
        }
        return polls;
    }

    /// <summary>How many milliseconds pass with this round of a loop that gives up after some time.</summary>
    public static int PollTimeOf(int round) => Grow(SlowGrowth, round - PatientRounds);

    private static int Grow(double rate, int rounds) => (int)Math.Clamp(Math.Pow(rate, rounds), 1, MaxPollTimeMs);

    /// <summary>Wakes the threads whose timeouts have elapsed. Time passes if it has to.</summary>
    /// <param name="hasSuspendedCode">Whether there is code that waits without a thread.</param>
    /// <param name="step">Counts the scheduling points.</param>
    public void Advance(IReadOnlyList<ThreadContext> threads, bool hasSuspendedCode, int step)
    {
        _step = step;
        var isLate = _step - _latestWait > _limits.Pause;
        var timeLeft = FindOverdue(threads, out var overdue);
        var pollTime = FindPollTime(threads, isOverdue: timeLeft != null, out var othersWork);
        // Whoever waits for something at a certain time must not be late because of a loop.
        var time = pollTime == 0 ? timeLeft : Math.Min(pollTime, NextDeadline(threads, after: Now) - Now ?? long.MaxValue);
        if (time is null or <= 0 || pollTime == 0 && threads.Any(MayGiveUp))
        {
            // No time passes. But maybe the others only wait for what somebody does who has been woken before.
            if (isLate)
            {
                _fairness.TakeTurns(FindUnfinished(threads, _ => false));
            }
        }
        else if (othersWork && StandsStill(threads, Now + time.Value))
        {
            // No time passes yet.
        }
        else if (pollTime > 0)
        {
            PassUnlessTaskCompletes(time.Value);
            if (pollTime >= timeLeft)
            {
                OnOverdue(overdue);
            }
            else if (!othersWork)
            {
                _fairness.OnTimePassed();
            }
        }
        else
        {
            PassUnlessTaskCompletes(time.Value);
            OnOverdue(overdue);
        }
        Elapse(threads, Now);
        while (HasToWait(threads, hasSuspendedCode))
        {
            _foreignTimeouts.Update();
            var deadline = NextDeadline(threads);
            if (_foreignTasks.WaitUntil(deadline) || deadline is not { } next)
            {
                return;
            }
            _now = Math.Max(_now, next);
            BeginPeriod();
            OnWait();
            // The real clock is coarse and may lag behind the sleep.
            while (_isReal && Now < next)
            {
                Thread.Sleep((int)Math.Clamp(next - Now, 1, int.MaxValue));
            }
            Elapse(threads, Now + ToleranceMs);
        }
    }

    /// <summary>
    /// Whether others have to do something before time can pass for those that do not stop working. If so, it is their
    /// turn now.
    /// </summary>
    /// <param name="threads">All threads.</param>
    /// <param name="until">How late it is going to be.</param>
    private bool StandsStill(IReadOnlyList<ThreadContext> threads, long until)
    {
        var since = Math.Max(_latestWait, LatestWait(threads, until));
        var turns = Math.Clamp(_limits.Pause / LimitPerTurn, 1, Turns.Max);
        bool HasHadFewTurns(ThreadContext thread) => thread.Turns.AreFewerThan(turns, since);

        var next = FindUnfinished(threads, HasHadFewTurns);
        if (next.Count == 0)
        {
            next = FindReady(threads, thread => thread.ReadySince <= since && HasHadFewTurns(thread));
        }
        _fairness.TakeTurns(next);
        return next.Count > 0;
    }

    /// <summary>
    /// Who has to do something so that all that began before comes to its end, or at least gets on. But time does not
    /// wait for that forever.
    /// </summary>
    /// <param name="threads">All threads.</param>
    /// <param name="hasHadFewTurns">Whether a thread has hardly done anything while others waited for a time.</param>
    private List<ThreadContext> FindUnfinished(IReadOnlyList<ThreadContext> threads, Predicate<ThreadContext> hasHadFewTurns)
    {
        var next = _stepsOfOthers > _limits.Reaction ? new List<ThreadContext>() : FindNext(threads, hasHadFewTurns);
        if (next.Count > 0 && ++_stepsOfOthers > _limits.Reaction)
        {
            // This does not come to an end, either.
            LoseSteps(WaitKind.Reaction);
            _stepsOfOthers = int.MaxValue;
            _oldestReaction = int.MaxValue;
            next = new List<ThreadContext>();
        }
        return next;
    }

    private List<ThreadContext> FindNext(IReadOnlyList<ThreadContext> threads, Predicate<ThreadContext> hasHadFewTurns)
    {
        var reacting = FindReady(threads, thread => IsPending(thread.Reaction) && !thread.Polls.OnlyTimeHelps);
        if (reacting.FindAll(thread => !_fairness.HasToWait(thread)) is { Count: > 0 } busy)
        {
            return busy;
        }
        // Whatever they look for or have asked for, only the others can do it.
        var locks = FindLocksOfWaitingThreads(threads);
        if (reacting.Count > 0 || _oldestReaction <= _step && MayBeAnsweredSoon(_latestWaitOfReaction) ||
            threads.Any(thread => IsPending(thread.Reaction) && NeedsWhatOthersUse(thread, locks)))
        {
            return FindAnybody(threads);
        }
        var starving = FindReady(threads, hasHadFewTurns);
        return starving.Count == 0 && threads.Any(thread => hasHadFewTurns(thread) &&
                (NeedsWhatOthersUse(thread, locks) || IsBlockedByOthers(thread) && MayBeAnsweredSoon(thread.BlockedSince)))
            ? FindAnybody(threads)
            : starving;
    }

    private static List<ThreadContext> FindReady(IReadOnlyList<ThreadContext> threads, Predicate<ThreadContext> condition) =>
        threads.Where(thread => thread.State == FrayThreadState.Runnable && condition(thread)).ToList();

    /// <summary>
    /// One of the threads has to do something, but nobody knows which. So it is the turn of the one that has waited for that
    /// for the longest time, whatever the scheduler prefers.
    /// </summary>
    private List<ThreadContext> FindAnybody(IReadOnlyList<ThreadContext> threads) => FindReady(threads, _ => true)
        .OrderBy(thread => (_fairness.HasToWait(thread), thread.WaitsForTurnSince)).Take(1).ToList();

    /// <summary>Whether the others have not had much time since then to do what code waits for.</summary>
    private bool MayBeAnsweredSoon(int since) => _step - since < Math.Min(MaxStepsPerAnswer, _limits.Pause);

    private static bool IsBlockedByOthers(ThreadContext thread) =>
        thread is { State: FrayThreadState.Blocked, PendingOperation: BlockedOperation { IsPause: false } };

    /// <summary>
    /// Whether the thread has to wait for a lock, or for something else that others need again and again, and can get
    /// it as soon as they have done something, as far as one can tell.
    /// </summary>
    /// <param name="thread">The thread.</param>
    /// <param name="locksOfWaitingThreads">These do not get free that soon.</param>
    private static bool NeedsWhatOthersUse(ThreadContext thread, HashSet<int> locksOfWaitingThreads) =>
        LockFor(thread) is { } id
            ? !locksOfWaitingThreads.Contains(id)
            : thread is { State: FrayThreadState.Blocked, HasTriedInVain: true };

    /// <summary>The locks of threads that have to wait for something else than another lock.</summary>
    private static HashSet<int> FindLocksOfWaitingThreads(IReadOnlyList<ThreadContext> threads) => threads
        .Where(thread => thread.State == FrayThreadState.Blocked && LockFor(thread) == null)
        .SelectMany(thread => thread.AcquiredResources, (_, resource) => resource.ResourceInfo.Id).ToHashSet();

    /// <summary>The lock that the thread has to wait for, if that is the reason why it cannot run.</summary>
    private static int? LockFor(ThreadContext thread) =>
        thread is { State: FrayThreadState.Blocked, PendingOperation: BlockedOperation { IsForLock: true } operation }
            ? operation.ResourceInfo.Id
            : null;

    /// <summary>In which step the latest one of the waits has begun that end by then.</summary>
    private int LatestWait(IReadOnlyList<ThreadContext> threads, long until) => threads
        .Where(thread => thread is { State: FrayThreadState.Blocked, PendingOperation: BlockedOperation { IsTimed: true } operation } &&
            operation.BlockedUntil <= until)
        .Select(thread => thread.Limit?.Since ?? thread.BlockedSince)
        .Concat(_timers.Where(timer => timer.Deadline <= until).Select(timer => timer.Since))
        .DefaultIfEmpty().Max();

    private void PassUnlessTaskCompletes(long time)
    {
        if (_foreignTasks.WaitUntil(Now + time))
        {
            BeginPeriod();
        }
        else
        {
            Pass(time);
        }
    }

    /// <summary>Time passes although threads can run.</summary>
    private void Pass(long time) => MoveTo(_now + time);

    /// <summary>
    /// Whether the thread is in a loop that gives up after some time. Fray does not know after how much, so not
    /// more must pass at once than with a round of the loop.
    /// </summary>
    private static bool MayGiveUp(ThreadContext thread) =>
        thread is { State: FrayThreadState.Runnable, Polls: { GivesUp: true, StepsInRound: <= Fairness.MaxStepsPerRound } };

    /// <summary>How much time passes now because threads wait for that, although they can run.</summary>
    /// <param name="threads">All threads.</param>
    /// <param name="isOverdue">Whether something else has waited for too long.</param>
    /// <param name="othersWork">Whether at least one of them does more than wait.</param>
    private long FindPollTime(IReadOnlyList<ThreadContext> threads, bool isOverdue, out bool othersWork)
    {
        othersWork = false;
        var isUrgent = false;
        long time = 0;
        foreach (var thread in threads)
        {
            if (thread.State == FrayThreadState.Runnable)
            {
                var polls = PollsOf(thread);
                othersWork |= polls.Count == 0;
                isUrgent |= polls.OnlyTimeHelps ? polls.Count >= RoundsForOthers
                    : isOverdue && polls.GivesUp && polls.Count > 0;
                time = Math.Max(time, polls.Time);
            }
        }
        // They may do so forever. Otherwise, they need a millisecond for every step at the most.
        return !othersWork ? time : isUrgent ? Math.Min(time, _step - _latestPass) : 0;
    }

    /// <summary>
    /// How much time is left until the next deadline if threads have worked for too long while somebody has waited for
    /// one. Null otherwise, and as long as a timeout keeps time from passing.
    /// </summary>
    /// <param name="threads">All threads.</param>
    /// <param name="overdue">What has waited for too long.</param>
    private long? FindOverdue(IReadOnlyList<ThreadContext> threads, out WaitKind overdue)
    {
        overdue = WaitKind.Timeout;
        var steps = _step - _latestWait;
        if (steps <= _limits.Pause && steps <= _limits.EndOfLoops)
        {
            return null;
        }
        WaitKind? overduePause = null;
        var pause = long.MaxValue;
        var overdueTimeout = long.MaxValue;
        var timeout = long.MaxValue;
        foreach (var thread in threads)
        {
            var blocked = thread.State == FrayThreadState.Blocked ? thread.PendingOperation as BlockedOperation : null;
            if (blocked is { IsTimed: true, IsPause: true })
            {
                Add(blocked.BlockedUntil, thread.BlockedSince, WaitKind.Pause);
            }
            else if ((blocked?.IsTimed ?? thread.State == FrayThreadState.Runnable) && thread.Limit is { } limit &&
                limit.Deadline > Now)
            {
                Add(limit.Deadline, limit.Since, WaitKind.Timeout);
            }
        }
        foreach (var timer in _timers)
        {
            Add(timer.Deadline, timer.Since, timer.Kind());
        }
        var next = Math.Min(pause, overdueTimeout);
        if (overduePause is not { } kind || next > timeout)
        {
            return null;
        }
        overdue = next == pause ? kind : WaitKind.Timeout;
        return next - Now;

        void Add(long deadline, int since, WaitKind kind)
        {
            var isOverdue = _step - Math.Max(since, _latestWait) > _limits.For(kind);
            if (kind != WaitKind.Timeout)
            {
                pause = Math.Min(pause, deadline);
                overduePause = isOverdue ? kind : overduePause;
            }
            else if (isOverdue)
            {
                overdueTimeout = Math.Min(overdueTimeout, deadline);
            }
            else
            {
                timeout = Math.Min(timeout, deadline);
            }
        }
    }

    /// <summary>Whether no thread can run, although not everything has come to an end.</summary>
    private static bool HasToWait(IReadOnlyList<ThreadContext> threads, bool hasSuspendedCode)
    {
        var anyWaits = hasSuspendedCode;
        foreach (var thread in threads)
        {
            if (thread.State == FrayThreadState.Runnable)
            {
                return false;
            }
            anyWaits |= thread.State == FrayThreadState.Blocked;
        }
        return anyWaits;
    }

    /// <summary>Null if there is none.</summary>
    private long? NextDeadline(IReadOnlyList<ThreadContext> threads, long after = long.MinValue)
    {
        long? next = null;
        foreach (var thread in threads)
        {
            if (thread is { State: FrayThreadState.Blocked, PendingOperation: BlockedOperation { IsTimed: true } operation } &&
                operation.BlockedUntil > after)
            {
                next = Math.Min(next ?? long.MaxValue, operation.BlockedUntil);
            }
        }
        foreach (var timer in _timers)
        {
            if (timer.Deadline > after && (!timer.IsTick || !IgnoresTicks))
            {
                next = Math.Min(next ?? long.MaxValue, timer.Deadline);
            }
        }
        return next;
    }

    private void Elapse(IReadOnlyList<ThreadContext> threads, long until)
    {
        _isElapsing = true;
        try
        {
            WakeThreads(threads, until);
            RunTimers(threads, until);
        }
        finally
        {
            _isElapsing = false;
        }
    }

    private void WakeThreads(IReadOnlyList<ThreadContext> threads, long until)
    {
        foreach (var thread in threads)
        {
            if (thread.State == FrayThreadState.Blocked &&
                thread.PendingOperation is BlockedOperation { IsTimed: true } operation &&
                operation.BlockedUntil <= until)
            {
                thread.WakesAt = operation.BlockedUntil;
                operation.Unblock(thread, InterruptionType.Timeout);
                // Even if it has to wait for a lock first.
                thread.Reaction = CurrentReaction!.Value;
            }
        }
    }

    private void RunTimers(IReadOnlyList<ThreadContext> threads, long until)
    {
        if (_timers.Count == 0)
        {
            return;
        }
        var now = _now;
        _round++;
        // A timer that ticks has a new deadline, which may have been reached as well.
        while (_timers.Where(timer => timer.Deadline <= until && timer.Round != _round).ToList() is { Count: > 0 } due)
        {
            foreach (var timer in due.OrderBy(timer =>
                ToleranceMs > 0 && due.Count > 1 ? _randomness.NextInt() : timer.Deadline))
            {
                timer.Round = _round;
                // The threads that were woken run in any order, and so do they with regard to timers.
                var isLate = ToleranceMs > 0 && threads.Any(thread => thread.State == FrayThreadState.Runnable) &&
                    _randomness.NextInt() % 2 == 0;
                if (!isLate && _timers.Remove(timer))
                {
                    // Whatever it wakes cannot continue at an earlier time.
                    _now = Math.Max(now, timer.Deadline);
                    _ticksInVain += timer.IsTick ? 1 : 0;
                    timer.Elapsed();
                }
            }
        }
        _now = now;
    }
}

/// <summary>
/// A loop that ends as soon as a clock shows that it is late enough, as in
/// <c>while (stopwatch.Elapsed &lt; duration)</c>.
/// </summary>
/// <param name="Round">How often it has got to the clock since it began. For any other place, this is 0.</param>
/// <param name="EndsOtherwise">Whether it can also end earlier.</param>
internal readonly record struct TimedLoop(int Round, bool EndsOtherwise);

/// <summary>Something that happens at a certain time without a thread that waits for it.</summary>
internal sealed class ModelTimer
{
    private readonly Clock _clock;

    public ModelTimer(Clock clock, long deadline, Action elapsed, bool isTick, Func<WaitKind> kind, int since)
    {
        _clock = clock;
        Deadline = deadline;
        Elapsed = elapsed;
        IsTick = isTick;
        Kind = kind;
        Since = since;
    }

    public long Deadline { get; }

    public Action Elapsed { get; }

    public bool IsTick { get; }

    public Func<WaitKind> Kind { get; }

    /// <summary>In which step it was started.</summary>
    public int Since { get; }

    /// <summary>When the clock has last looked at it.</summary>
    public int Round { get; set; }

    public void Stop() => _clock.Stop(this);
}
