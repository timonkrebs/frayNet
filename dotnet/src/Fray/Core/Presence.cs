namespace Fray.Core;

/// <summary>
/// Where the code of a thread is, as far as others can tell: is it still doing something, or does it really wait
/// somewhere without Fray? In the second case, others can take its turn (see <see cref="Absences"/>). They
/// have nothing to rely on but this: before the code does anything that matters to them, it gets to Fray. If it no
/// longer is its turn then, it has to wait there.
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

    /// <summary>It is its turn again, although its code has not got to Fray yet. It does not have to wait there.</summary>
    private const int Returning = 4;

    /// <summary>Nobody waits for the thread anymore.</summary>
    private const int Forgotten = 5;

    /// <summary>What <see cref="VisitsBeforeAbsence"/> is if the thread has not come back since the absence before.</summary>
    private const int NotBack = -1;

    private readonly object _monitor = new();
    private int _state;
    private int _stateBeforeAbsence;
    private int _depthInFray;
    private int _visits;
    private int _visitsOfTurn;
    private int _visitsUntilAbsence = int.MaxValue;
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

    /// <summary>From now on, the thread does something for Fray, until <see cref="LeaveFray"/>. It may really wait meanwhile.</summary>
    public void EnterFray() => Interlocked.Increment(ref _depthInFray);

    public void LeaveFray() => Interlocked.Decrement(ref _depthInFray);

    // -----------------------------------------------------------------
    // For the thread itself
    // -----------------------------------------------------------------

    /// <summary>
    /// Has to be called when its code may come from anywhere, before it touches anything of the execution. If it is
    /// not the turn of the thread, it waits for that.
    /// </summary>
    public void Arrive()
    {
        if (!TryArrive())
        {
            throw RunContext.Abort(Thread, new TargetTerminateException());
        }
    }

    /// <summary>The same. Returns whether the thread still belongs to the execution.</summary>
    public bool TryArrive()
    {
        if (System.Threading.Thread.CurrentThread != Thread.Thread)
        {
            // Somebody does something on behalf of it.
            return true;
        }
        // In this order: see TryTakeTurn.
        Volatile.Write(ref _visits, _visits + 1);
        if (Thread.StaticConstructorDepth == 0)
        {
            Volatile.Write(ref _visitsOfTurn, _visitsOfTurn + 1);
        }
        return Volatile.Read(ref _state) == Present || WaitForTurn(canLeave: true);
    }

    /// <summary>
    /// The same for a place where the engine is in the middle of something. In a replay, the thread does not leave here.
    /// </summary>
    public void ArriveInEngine()
    {
        if (System.Threading.Thread.CurrentThread != Thread.Thread)
        {
            return;
        }
        Volatile.Write(ref _visits, _visits + 1);
        if (Volatile.Read(ref _state) != Present && !WaitForTurn(canLeave: false))
        {
            throw RunContext.Abort(Thread, new TargetTerminateException());
        }
    }

    private bool WaitForTurn(bool canLeave)
    {
        while (true)
        {
            switch (Volatile.Read(ref _state))
            {
                case Leaving when canLeave && _visitsOfTurn > _visitsUntilAbsence:
                    Leave();
                    break;
                case Away:
                    if (Interlocked.CompareExchange(ref _state, Back, Away) == Away)
                    {
                        Thread.RunContext.Absences.OnReturn();
                        Thread.Block();
                        FindInterrupt();
                    }
                    break;
                case Returning:
                    if (Interlocked.CompareExchange(ref _state, StateInTurn, Returning) == Returning)
                    {
                        _visitsOfTurn = 0;
                    }
                    break;
                case Forgotten:
                    return false;
                default:
                    return true;
            }
        }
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

    /// <summary>
    /// Takes the turn from the thread if its code has not got anywhere since. From then on, nobody but the caller has it.
    /// </summary>
    /// <param name="visits">The <see cref="Visits"/> of the thread by the time that the caller thinks of.</param>
    public bool TryTakeTurn(int visits)
    {
        _stateBeforeAbsence = Interlocked.Exchange(ref _state, Away);
        VisitsBeforeAbsence = _stateBeforeAbsence == Returning ? NotBack : Volatile.Read(ref _visitsOfTurn);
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
        if (Interlocked.CompareExchange(ref _state, _stateBeforeAbsence, Away) == Back)
        {
            Volatile.Write(ref _state, _stateBeforeAbsence);
            Thread.Unblock();
        }
    }

    /// <summary>It is the turn of the thread. Returns whether it is parked. Otherwise, it goes on by itself.</summary>
    /// <param name="visitsUntilAbsence">
    /// In a replay: how often its code gets to Fray until others go on without it. Null if they do not.
    /// </param>
    public bool BeginTurn(int? visitsUntilAbsence)
    {
        _visitsUntilAbsence = visitsUntilAbsence ?? int.MaxValue;
        if (Volatile.Read(ref _state) == Away && Interlocked.CompareExchange(ref _state, Returning, Away) == Away)
        {
            return false;
        }
        _visitsOfTurn = 0;
        Volatile.Write(ref _state, StateInTurn);
        return true;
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
