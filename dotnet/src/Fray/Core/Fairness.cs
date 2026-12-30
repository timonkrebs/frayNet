namespace Fray.Core;

/// <summary>
/// Sees to it that every thread gets its turn. A scheduler like PCT prefers a thread as long as it can run. If
/// this one waits in a loop for something that only another thread can do, that would never end.
/// </summary>
internal sealed class Fairness
{
    /// <summary>So often a thread may look for something in vain before it lets others go first. From then on, it does so every time.</summary>
    private const int MaxPollsInVain = 10;

    /// <summary>
    /// So many steps can pass before a thread that could run gets its turn, no matter what the scheduler wants. If the
    /// others still do not stop working, it does not have to wait that long the next time.
    /// </summary>
    private const int MaxPatience = 10_000;
    private const int MinPatience = 10;

    /// <summary>If it takes more steps until the next poll, these are not two rounds of a loop that waits.</summary>
    public const int MaxStepsPerRound = 100;

    /// <summary>
    /// After so many steps, a loop is allowed to look for something again as soon as another thread has done anything. If a
    /// round takes longer, the others can do as much as the loop has done. They would hardly get anywhere otherwise.
    /// </summary>
    private const int MaxStepsPerLook = 10;

    private readonly List<ThreadContext> _preferred = new();
    private ThreadContext? _next;
    private int _patience;

    /// <summary>Counts what may have changed something for threads that look for it.</summary>
    private long _progress;

    /// <param name="maxSteps">After so many steps, the execution is cut off. If this is 0, it never is.</param>
    public Fairness(int maxSteps) =>
        _patience = maxSteps >= 1 ? Math.Min(MaxPatience, maxSteps / 10) : MaxPatience;

    /// <summary>The current thread has looked for something in vain.</summary>
    public void OnPoll(ThreadContext thread)
    {
        var polls = thread.Polls;
        polls.StepsPerRound = polls.StepsInRound > MaxStepsPerRound ? 0 : Math.Max(polls.StepsPerRound, polls.StepsInRound);
        polls.StepsOfOthers = polls.StepsInRound > MaxStepsPerLook ? polls.StepsInRound : 1;
        polls.StepsInRound = 0;
        var progressOfOthers = _progress - polls.OwnProgress;
        if (polls.ProgressOfOthers != progressOfOthers)
        {
            polls.ProgressOfOthers = progressOfOthers;
            polls.CountInVain = 0;
        }
        polls.CountInVain++;
    }

    /// <summary>The thread does something, now that it is its turn.</summary>
    public void OnStep(ThreadContext thread)
    {
        thread.Reaction = thread.Reaction.AfterStep();
        var polls = thread.Polls;
        polls.StepsInRound++;
        if (polls.StepsInRound > polls.StepsPerRound)
        {
            // It does more than look for something.
            polls.HasWaited = false;
            polls.OwnProgress++;
            _progress++;
        }
    }

    public void OnTimePassed() => _progress++;

    /// <summary>
    /// No matter what the scheduler wants, it is the turn of one of these threads now, if there are any: of the one that
    /// has waited for that for the longest time.
    /// </summary>
    public void TakeTurns(IEnumerable<ThreadContext> threads) =>
        _next = threads.MinBy(thread => (HasToWait(thread), thread.WaitsForTurnSince));

    /// <summary>Which of the threads the scheduler can choose from.</summary>
    /// <param name="threads">All that could run.</param>
    /// <param name="decision">Counts how often Fray has chosen a thread.</param>
    public IReadOnlyList<ThreadContext> Choose(IReadOnlyList<ThreadContext> threads, int decision)
    {
        var next = _next;
        _next = null;
        if (threads.Count == 1)
        {
            return threads;
        }
        _preferred.Clear();
        if (next != null && threads.Contains(next))
        {
            // Otherwise, the execution has been cut off since.
            _preferred.Add(next);
            return _preferred;
        }
        foreach (var thread in threads)
        {
            if (decision - thread.WaitsForTurnSince > _patience)
            {
                _preferred.Add(thread);
            }
        }
        if (_preferred.Count > 0)
        {
            _patience = Math.Max(MinPatience + 2 * threads.Count, _patience / 2);
            return _preferred;
        }
        foreach (var thread in threads)
        {
            if (!HasToWait(thread))
            {
                _preferred.Add(thread);
            }
        }
        return _preferred.Count == 0 ? threads : _preferred;
    }

    /// <summary>Whether the thread waits in a loop, and the others have not done enough yet for it to look again.</summary>
    public bool HasToWait(ThreadContext thread)
    {
        var polls = thread.Polls;
        if (polls.CountInVain < (polls.HasWaited ? 1 : MaxPollsInVain) ||
            _progress - polls.OwnProgress >= polls.ProgressOfOthers + polls.StepsOfOthers)
        {
            return false;
        }
        polls.HasWaited = true;
        return true;
    }
}

/// <summary>
/// The latest steps of code. If it goes on on another thread, as an async method can do, it takes this along.
/// </summary>
internal sealed class Turns
{
    /// <summary>So many of them are known.</summary>
    public const int Max = 100;

    private readonly int[] _latest;
    private int _count;

    public Turns() : this(new int[Max], count: 0)
    {
    }

    private Turns(int[] latest, int count) => (_latest, _count) = (latest, count);

    public void Add(int step) => _latest[_count++ % Max] = step;

    /// <summary>Whether the code has made fewer steps since then.</summary>
    /// <param name="count">Up to <see cref="Max"/>.</param>
    /// <param name="step">See <see cref="RunContext.Step"/>.</param>
    public bool AreFewerThan(int count, int step) => _count < count || _latest[(_count - count) % Max] <= step;

    public Turns Copy() => new((int[])_latest.Clone(), _count);
}

/// <summary>
/// What code has looked for in vain. If it goes on on another thread, as an async method can do, it takes this along.
/// </summary>
internal sealed class Polls
{
    // -----------------------------------------------------------------
    // For the Clock
    // -----------------------------------------------------------------

    /// <summary>Tells how often time has passed before.</summary>
    public int Period { get; set; }

    /// <summary>How many there were in this period.</summary>
    public int Count { get; set; }

    /// <summary>How many milliseconds pass if nobody does anything else.</summary>
    public int Time { get; set; }

    /// <summary>Whether nothing that another thread does can end this.</summary>
    public bool OnlyTimeHelps { get; set; }

    /// <summary>Whether the code gives up after some time that only a clock of .NET tells it.</summary>
    public bool GivesUp { get; set; }

    // -----------------------------------------------------------------
    // For Fairness
    // -----------------------------------------------------------------

    /// <summary>How many there were since another thread has done something.</summary>
    public int CountInVain { get; set; }

    /// <summary>How many steps the code has made since the latest one.</summary>
    public int StepsInRound { get; set; }

    /// <summary>How many it makes between two of them if it is a loop.</summary>
    public int StepsPerRound { get; set; }

    /// <summary>How many others can make until the code looks for something again.</summary>
    public int StepsOfOthers { get; set; }

    /// <summary>What the code itself has done apart from that.</summary>
    public long OwnProgress { get; set; }

    /// <summary>What others had done by the latest one.</summary>
    public long ProgressOfOthers { get; set; }

    /// <summary>Whether it already had to let others go first.</summary>
    public bool HasWaited { get; set; }

    public Polls Copy() => (Polls)MemberwiseClone();
}
