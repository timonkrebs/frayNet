namespace Fray.Core;

/// <summary>
/// Where the code of a thread is, as far as others can tell: is it still doing something, or does it really wait
/// somewhere without Fray? In the second case, others can take its turn (see <see cref="Absences"/>). They
/// have nothing to rely on but this: before the code does anything that matters to them, it gets to Fray. If it no
/// longer is its turn then, it has to wait there. As long as it is in Fray, nobody takes its turn.
/// </summary>
internal sealed class Presence
{
    /// <summary>It is the turn of the thread, or the thread is parked.</summary>
    private const int Present = 0;

    /// <summary>In a replay: it is the turn of the thread, but others are going to take it soon.</summary>
    private const int Leaving = 1;

    /// <summary>Others have taken its turn, and its code has not got to Fray since.</summary>
    private const int Away = 2;

    /// <summary>The code has got to Fray, and waits there until it is its turn again.</summary>
    private const int Back = 3;

    /// <summary>Nobody waits for the thread anymore.</summary>
    private const int Forgotten = 4;

    private readonly object _monitor = new();
    private int _state;
    private int _depthInFray;
    private int _visits;
    private int _visitsOfTurn;
    private int _visitsUntilAbsence = int.MaxValue;
    private long _formerContentions;
    private volatile bool _hasInterrupt;

    public Presence(ThreadContext thread) => Thread = thread;

    public ThreadContext Thread { get; }

    /// <summary>
    /// How often its code has got to Fray. As long as this does not change, it has been in between all the time.
    /// </summary>
    public int Visits => Volatile.Read(ref _visits);

    /// <summary>
    /// How often that has happened in the turn that others have taken from the thread. Static constructors do not count: they
    /// run only once per process, so that a replay may not find anything in there.
    /// </summary>
    public int VisitsBeforeAbsence { get; private set; }

    /// <summary>
    /// How often the thread has had to wait here because others had gone on without it. Only the thread itself may look at this.
    /// </summary>
    public int Returns { get; private set; }

    /// <summary>
    /// How often anybody had to wait for a lock in this process before the code of the thread went on. If .NET has counted
    /// one more since, it was most likely the thread itself.
    /// </summary>
    public long FormerContentions => Volatile.Read(ref _formerContentions);

    /// <summary>Whether .NET lets the thread wait for something at the moment.</summary>
    public bool ReallyWaits => (Thread.Thread.ThreadState & ThreadState.WaitSleepJoin) != 0;

    /// <summary>Whether the thread does something for Fray at the moment, or is parked.</summary>
    public bool IsInFray => Volatile.Read(ref _depthInFray) > 0;

    public bool IsAway => Volatile.Read(ref _state) == Away;

    public bool IsBack => Volatile.Read(ref _state) == Back;

    /// <summary>Whether others still have to take the turn of the thread, because they have done so in the original execution.</summary>
    public bool IsLeaving => Volatile.Read(ref _state) == Leaving;

    /// <summary>Whether others have just taken its turn at the same place as in the original execution.</summary>
    public bool HasLeftLikeBefore => VisitsBeforeAbsence == _visitsUntilAbsence;

    // -----------------------------------------------------------------
    // For the thread itself
    // -----------------------------------------------------------------

    /// <summary>Otherwise, somebody does something on behalf of the thread.</summary>
    private bool IsCurrent => System.Threading.Thread.CurrentThread == Thread.Thread;

    /// <summary>From now on, the thread does something for Fray, until <see cref="LeaveFray"/>. It may really wait meanwhile.</summary>
    public void EnterFray()
    {
        if (IsCurrent)
        {
            Volatile.Write(ref _depthInFray, _depthInFray + 1);
        }
    }

    public void LeaveFray()
    {
        if (IsCurrent)
        {
            Volatile.Write(ref _depthInFray, Math.Max(0, _depthInFray - 1));
        }
    }

    /// <summary>
    /// Has to be called when its code may come from anywhere, before it touches anything of the execution. If it is
    /// not the turn of the thread, it waits for that.
    /// </summary>
    public void Arrive()
    {
        if (IsCurrent && _depthInFray == 0 && !WaitForTurn())
        {
            throw RunContext.Abort(Thread, new TargetTerminateException());
        }
    }

    /// <summary>The same as <see cref="Arrive"/> and <see cref="EnterFray"/> together. There is nothing in between.</summary>
    public void ArriveInFray()
    {
        if (!TryArriveInFray())
        {
            throw RunContext.Abort(Thread, new TargetTerminateException());
        }
    }

    /// <summary>The same. Returns whether the thread still belongs to the execution.</summary>
    public bool TryArriveInFray()
    {
        // In this order: from now on, nobody takes the turn from the thread. Before, somebody may have done so.
        EnterFray();
        if (!IsCurrent || _depthInFray > 1 || WaitForTurn())
        {
            return true;
        }
        // It may try again on its way out.
        LeaveFray();
        return false;
    }

    /// <summary>
    /// In the middle of what the thread does for Fray, it calls other code. If it really waits in there, others can go on
    /// without it.
    /// </summary>
    /// <returns>What to pass to <see cref="ReturnToFray"/> afterwards.</returns>
    public int LeaveFrayForNow()
    {
        if (!IsCurrent)
        {
            return 0;
        }
        var depth = _depthInFray;
        Volatile.Write(ref _depthInFray, 0);
        return depth;
    }

    /// <summary>The thread does the rest of what it has been doing for Fray before.</summary>
    public void ReturnToFray(int depth)
    {
        // In this order: see TryArriveInFray.
        Volatile.Write(ref _depthInFray, depth);
        if (!WaitForTurn())
        {
            // It must not do the rest either. Whatever it tries on its way out fails as well.
            Volatile.Write(ref _depthInFray, 0);
            throw RunContext.Abort(Thread, new TargetTerminateException());
        }
    }

    private bool WaitForTurn()
    {
        // In this order: see TryTakeTurn.
        Volatile.Write(ref _visits, _visits + 1);
        if (Thread.StaticConstructorDepth == 0)
        {
            Volatile.Write(ref _visitsOfTurn, _visitsOfTurn + 1);
        }
        while (Volatile.Read(ref _state) != Present || _hasInterrupt)
        {
            switch (Volatile.Read(ref _state))
            {
                case Leaving when _visitsOfTurn > _visitsUntilAbsence:
                    Leave();
                    break;
                case Away:
                    if (Interlocked.CompareExchange(ref _state, Back, Away) == Away)
                    {
                        Thread.RunContext.Absences.OnReturn();
                        Thread.Block();
                        Returns++;
                    }
                    break;
                case Forgotten:
                    return false;
                default:
                    FindInterrupt();
                    return true;
            }
        }
        return true;
    }

    /// <summary>
    /// In a replay: its code did not have to wait for as long as originally, but others have to go on without it all
    /// the same. At the latest, this has to be the case before its next step.
    /// </summary>
    public void Leave()
    {
        VisitsBeforeAbsence = _visitsUntilAbsence;
        Volatile.Write(ref _state, Back);
        Thread.RunContext.GoOnWithout(Thread, new AbsenceReason());
        Thread.Block();
        Returns++;
    }

    /// <summary>
    /// If a real interrupt has not ended a wait of its code, it does that as soon as the thread waits for something that Fray
    /// knows.
    /// </summary>
    private void FindInterrupt()
    {
        if (!_hasInterrupt)
        {
            return;
        }
        try
        {
            lock (_monitor)
            {
                Monitor.Wait(_monitor, 0);
            }
            _hasInterrupt = false;
        }
        catch (ThreadInterruptedException)
        {
            TryKeepInterrupt();
        }
    }

    /// <summary>To be called after a real interrupt. Returns whether it came from <see cref="Interrupt"/>.</summary>
    public bool TryKeepInterrupt()
    {
        if (!_hasInterrupt)
        {
            return false;
        }
        _hasInterrupt = false;
        Thread.InterruptSignaled = true;
        return true;
    }

    // -----------------------------------------------------------------
    // For others
    // -----------------------------------------------------------------

    private int StateInTurn => _visitsUntilAbsence == int.MaxValue ? Present : Leaving;

    /// <summary>To be called before the code of the thread goes on. See <see cref="FormerContentions"/>.</summary>
    public void CountContentions() => Volatile.Write(ref _formerContentions, LockContentions.Latest);

    /// <summary>
    /// Takes the turn from the thread if its code has not got anywhere since. From then on, nobody but the caller has it.
    /// </summary>
    /// <param name="visits">The <see cref="Visits"/> of the thread by the time that the caller thinks of.</param>
    public bool TryTakeTurn(int visits)
    {
        Interlocked.Exchange(ref _state, Away);
        VisitsBeforeAbsence = Volatile.Read(ref _visitsOfTurn);
        // The thread writes first and then reads, too. So either it knows about this, or the caller knows about its visit.
        Interlocked.MemoryBarrierProcessWide();
        if (Visits == visits && !IsInFray)
        {
            return true;
        }
        GiveTurnBack();
        return false;
    }

    /// <summary>The thread goes on as if nothing had happened, as soon as it can.</summary>
    public void GiveTurnBack()
    {
        if (Interlocked.CompareExchange(ref _state, StateInTurn, Away) == Back)
        {
            Volatile.Write(ref _state, StateInTurn);
            Thread.Unblock();
        }
    }

    /// <summary>It is the turn of the thread, which is parked or goes on anyway.</summary>
    /// <param name="visitsUntilAbsence">
    /// In a replay: how often its code gets to Fray until others go on without it. Null if they do not.
    /// </param>
    public void BeginTurn(int? visitsUntilAbsence)
    {
        _visitsUntilAbsence = visitsUntilAbsence ?? int.MaxValue;
        // If it is back, its code has already got to Fray. So it makes no difference if it came back somewhere else before,
        // in a static constructor that the original execution did not run.
        _visitsOfTurn = IsBack && Thread.StaticConstructorDepth == 0 ? 1 : 0;
        Volatile.Write(ref _state, StateInTurn);
    }

    /// <summary>Nobody waits for the thread anymore, unless it is back.</summary>
    public bool TryForget() => Interlocked.CompareExchange(ref _state, Forgotten, Away) == Away;

    /// <summary>Ends whatever the thread really waits for.</summary>
    public void Interrupt()
    {
        _hasInterrupt = true;
        Thread.Thread.Interrupt();
    }

    /// <summary>To be called if the execution is not active anymore. Then forgotten threads come to their end as well.</summary>
    public void ThrowIfForgotten()
    {
        if (Volatile.Read(ref _state) == Forgotten)
        {
            throw RunContext.Abort(Thread, new TargetTerminateException());
        }
    }
}
