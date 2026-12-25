using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code whose threads wait for each other with a <see cref="CountdownEvent"/> or a <see cref="Barrier"/>.</summary>
public static class RendezvousTargets
{
    private static readonly CancellationToken Canceled = new(canceled: true);

    // -----------------------------------------------------------------
    // CountdownEvent
    // -----------------------------------------------------------------

    public static void WaitsForEverySignal()
    {
        using var countdown = new CountdownEvent(1);
        var sum = 0;
        for (var i = 1; i <= 3; i++)
        {
            var number = i;
            countdown.AddCount();
            new Thread(() =>
            {
                Interlocked.Add(ref sum, number);
                countdown.Signal();
            }).Start();
        }
        countdown.Signal();
        countdown.Wait();
        Expect(sum == 6 && countdown is { IsSet: true, CurrentCount: 0 }, $"It continued too early: {sum}.");
    }

    public static void EveryWaitForACountdownEnds()
    {
        using var countdown = new CountdownEvent(2);
        using var source = new CancellationTokenSource();
        Expect(!countdown.Wait(0) && !countdown.Wait(5) && !countdown.Wait(TimeSpan.FromMilliseconds(5)) &&
            !countdown.Wait(5, source.Token), "It is not zero yet.");
        Throws<OperationCanceledException>(() => countdown.Wait(Canceled));
        Run(
            countdown.Wait,
            () => countdown.Wait(source.Token),
            () => Expect(countdown.Wait(60_000), "Gave up."),
            () => Expect(countdown.Wait(TimeSpan.FromMinutes(1), source.Token), "Gave up."),
            () =>
            {
                while (!countdown.IsSet)
                {
                    Thread.Yield();
                }
            },
            () => Expect(countdown.Signal(2), "This was the last signal."));
        // Even though it does not have to wait.
        Throws<OperationCanceledException>(() => countdown.Wait(Canceled));

        countdown.Reset();
        Expect(countdown is { IsSet: false, CurrentCount: 2 }, "It was not reset.");
    }

    /// <param name="beforeCancel">Gets the thread that waits.</param>
    public static void TheWaitForACountdownEndsOnceCanceled(Action<Thread> beforeCancel)
    {
        using var countdown = new CountdownEvent(1);
        using var source = new CancellationTokenSource();
        var waiting = Thread.CurrentThread;
        var canceler = new Thread(() =>
        {
            beforeCancel(waiting);
            source.Cancel();
        });
        canceler.Start();
        var e = Throws<OperationCanceledException>(() => countdown.Wait(source.Token));
        Expect(e.CancellationToken == source.Token, "Wrong token.");
        Expect(countdown is { IsSet: false, CurrentCount: 1 }, "It has changed the count.");
        canceler.Join();
    }

    public static void CountsLikeInDotNet()
    {
        var countdown = new CountdownEvent(1);
        Expect(countdown.TryAddCount() && countdown.TryAddCount(2) && countdown.CurrentCount == 4, "Wrong count.");
        Expect(!countdown.Signal() && !countdown.Signal(2) && countdown.Signal(), "Wrong count.");
        Expect(!countdown.TryAddCount() && !countdown.TryAddCount(5), "It cannot leave zero this way.");
        Throws<InvalidOperationException>(() => countdown.AddCount());
        Throws<InvalidOperationException>(() => countdown.AddCount(1));
        Throws<InvalidOperationException>(() => countdown.Signal());
        Throws<ArgumentOutOfRangeException>(() => countdown.Signal(0));
        Throws<ArgumentOutOfRangeException>(() => countdown.Wait(-2));
        Throws<ArgumentOutOfRangeException>(() => countdown.Wait(TimeSpan.FromDays(100)));
        countdown.Reset(3);
        Expect(countdown is { CurrentCount: 3, InitialCount: 3 }, "Wrong count.");
        Throws<InvalidOperationException>(() => countdown.Signal(4));
        countdown.Dispose();
        Throws<ObjectDisposedException>(() => countdown.Signal());
        Throws<ObjectDisposedException>(() => countdown.Wait(0));
        Throws<ObjectDisposedException>(() => _ = countdown.WaitHandle);
    }

    public static void TheHandleFollowsTheCountdown()
    {
        using var countdown = new CountdownEvent(1);
        using var never = new ManualResetEvent(false);
        var handle = countdown.WaitHandle;
        Expect(!handle.WaitOne(0), "It is not zero yet.");
        Run(
            () => Expect(WaitHandle.WaitAny(new[] { never, countdown.WaitHandle }) == 1, "Wrong handle."),
            () => countdown.Signal());
        Expect(handle.WaitOne(), "It is zero.");
        countdown.Reset();
        Expect(!handle.WaitOne(0), "It was reset.");
    }

    /// <summary>A bug: the count can reach zero before all threads have been counted.</summary>
    public static void CountsTheOthersTooLate()
    {
        using var countdown = new CountdownEvent(1);
        var done = 0;
        for (var i = 0; i < 2; i++)
        {
            new Thread(() =>
            {
                if (countdown.TryAddCount())
                {
                    Interlocked.Increment(ref done);
                    countdown.Signal();
                }
            }).Start();
        }
        countdown.Signal();
        countdown.Wait();
        Expect(done == 2, $"Only {done} of 2 threads are done.");
    }

    /// <summary>A bug: whoever still waits when the countdown starts again misses the signal.</summary>
    public static void StartsAgainTooEarly()
    {
        using var countdown = new CountdownEvent(1);
        Run(
            countdown.Wait,
            () =>
            {
                countdown.Signal();
                countdown.Reset();
            });
    }

    /// <summary>A bug: a reset is only for a countdown that nobody else uses.</summary>
    public static void ASignalDuringTheResetIsLost()
    {
        using var countdown = new CountdownEvent(1);
        Run(
            () => countdown.Reset(1),
            () => countdown.Signal());
        if (countdown.IsSet)
        {
            // The reset has not ended before the signal, and yet it has undone the end of the countdown.
            countdown.Wait();
        }
    }

    /// <summary>A bug, too.</summary>
    public static void ASignalDuringTheResetEndsTheNextWait()
    {
        using var countdown = new CountdownEvent(1);
        var handle = countdown.WaitHandle;
        Run(
            () => countdown.Reset(3),
            () => countdown.Signal());
        Expect(handle.WaitOne(0) == countdown.Wait(0), "The handle belongs to another event.");
        Expect(!countdown.Wait(0), $"{countdown.CurrentCount} signals are missing.");
    }

    /// <summary>A bug, too.</summary>
    public static void TwoResetsAtTheSameTime()
    {
        using var countdown = new CountdownEvent(1);
        Run(
            countdown.Reset,
            () => countdown.Reset(2));
        Expect(countdown.CurrentCount == countdown.InitialCount,
            $"It starts with {countdown.CurrentCount}, and then with {countdown.InitialCount}.");
    }

    /// <summary>A bug, too: the other thread may have looked up the old count before.</summary>
    public static void AResetBringsBackTheOldCount()
    {
        using var countdown = new CountdownEvent(1);
        Run(
            countdown.Reset,
            () =>
            {
                countdown.Reset(2);
                var count = countdown.CurrentCount;
                Expect(countdown.CurrentCount == count, "It was reset once more.");
            });
    }

    /// <summary>A bug, too: it may also have looked up the new one.</summary>
    public static void AResetForgetsASignal()
    {
        using var countdown = new CountdownEvent(1);
        var isResetting = false;
        Run(
            () =>
            {
                // Otherwise the other thread could also run before the access to the variable.
                var ownReference = countdown;
                isResetting = true;
                ownReference.Reset();
            },
            () =>
            {
                while (!isResetting)
                {
                    Thread.Yield();
                }
                countdown.Reset(2);
                countdown.Signal();
            });
        Expect(countdown.CurrentCount < 2, "The signal has been forgotten.");
    }

    /// <summary>A bug, too: this takes more than one step.</summary>
    public static void ReadsBothCountsDuringAReset()
    {
        using var countdown = new CountdownEvent(1);
        Run(
            () => countdown.Reset(2),
            () =>
            {
                if (countdown.CurrentCount == 2)
                {
                    Expect(countdown.InitialCount == 2, "The next reset would bring back the old count.");
                }
            });
    }

    /// <summary>A bug, too: the last thing that changes is whether others have to wait.</summary>
    public static void WaitsDuringAReset()
    {
        using var countdown = new CountdownEvent(1);
        countdown.Signal();
        Run(
            () => countdown.Reset(2),
            () =>
            {
                if (countdown.InitialCount == 2)
                {
                    Expect(!countdown.Wait(0), "It did not wait for the signals.");
                }
            });
    }

    /// <summary>A bug: a reset that fails may have changed the count nevertheless.</summary>
    public static void DisposesTheCountdownDuringAReset()
    {
        var countdown = new CountdownEvent(1);
        var hasFailed = false;
        Run(
            () =>
            {
                try
                {
                    countdown.Reset(2);
                }
                catch (ObjectDisposedException)
                {
                    hasFailed = true;
                }
            },
            countdown.Dispose);
        Expect(!hasFailed || countdown.CurrentCount == 1, "It has failed, and yet it has changed the count.");
    }

    /// <summary>A bug: the last signal takes two steps, too.</summary>
    public static void WaitsDuringTheLastSignal()
    {
        using var countdown = new CountdownEvent(1);
        Run(
            () => countdown.Signal(),
            () =>
            {
                if (countdown.IsSet)
                {
                    Expect(countdown.Wait(0), "It is over, and yet others have to wait.");
                }
            });
    }

    /// <param name="signal">Sends a signal from a thread that Fray does not control.</param>
    public static void SomebodyElseSendsTheLastSignal(Action<CountdownEvent> signal)
    {
        using var countdown = new CountdownEvent(1);
        countdown.Signal();
        countdown.Reset();
        signal(countdown);
        countdown.Wait();
    }

    // -----------------------------------------------------------------
    // Barrier
    // -----------------------------------------------------------------

    public static void NobodyIsAheadByMoreThanAPhase()
    {
        const int threads = 3;
        var phases = new int[threads];
        var ended = 0;
        // No other thread runs while this does.
        using var barrier = new Barrier(threads, b =>
        {
            var phase = (int)b.CurrentPhaseNumber;
            Expect(phases.All(p => p == phase + 1), $"Not everybody has arrived: {string.Join(" ", phases)}.");
            ended++;
        });

        void Work(int index)
        {
            for (var phase = 0; phase < 2; phase++)
            {
                phases[index]++;
                barrier.SignalAndWait();
                Expect(ended == phase + 1, $"Phase {phase} is not over.");
            }
        }

        Run(() => Work(0), () => Work(1), () => Work(2));
        Expect(barrier is { CurrentPhaseNumber: 2, ParticipantCount: threads, ParticipantsRemaining: threads },
            "Somebody is still there.");
    }

    public static void EverybodyHearsOfAFailure()
    {
        var fails = true;
        using var barrier = new Barrier(2, _ =>
        {
            if (fails)
            {
                throw new FormatException("Wrong.");
            }
        });
        Both(() =>
        {
            var e = Throws<BarrierPostPhaseException>(barrier.SignalAndWait);
            Expect(e.InnerException is FormatException, "Wrong failure.");
        });
        fails = false;
        Both(barrier.SignalAndWait);
        Expect(barrier.CurrentPhaseNumber == 2, "Wrong phase.");
    }

    public static void WhoeverGivesUpHasNotArrived()
    {
        using var barrier = new Barrier(2);
        using var source = new CancellationTokenSource();
        Expect(!barrier.SignalAndWait(0) && !barrier.SignalAndWait(5) &&
            !barrier.SignalAndWait(TimeSpan.FromMilliseconds(5)) && !barrier.SignalAndWait(5, source.Token) &&
            !barrier.SignalAndWait(TimeSpan.FromMilliseconds(5), source.Token), "There is nobody else.");
        Throws<OperationCanceledException>(() => barrier.SignalAndWait(Canceled));
        Expect(barrier.ParticipantsRemaining == 2, "It has given up.");
        Run(
            () =>
            {
                var e = Throws<OperationCanceledException>(() => barrier.SignalAndWait(source.Token));
                Expect(e.CancellationToken == source.Token, "Wrong token.");
            },
            () =>
            {
                while (barrier.ParticipantsRemaining == 2)
                {
                    Thread.Yield();
                }
                source.Cancel();
            });
        Expect(barrier is { ParticipantsRemaining: 2, CurrentPhaseNumber: 0 }, "It has given up.");
        Both(() => Expect(barrier.SignalAndWait(60_000), "Gave up."));
        Expect(barrier.CurrentPhaseNumber == 1, "Wrong phase.");
    }

    public static void AnInterruptedThreadHasArrived()
    {
        using var barrier = new Barrier(2);
        var thread = new Thread(() => Throws<ThreadInterruptedException>(barrier.SignalAndWait));
        thread.Start();
        while (barrier.ParticipantsRemaining == 2)
        {
            Thread.Yield();
        }
        thread.Interrupt();
        thread.Join();
        Expect(barrier.ParticipantsRemaining == 1, "It has arrived.");
        barrier.SignalAndWait();
    }

    public static void ParticipantsComeAndGo()
    {
        using var barrier = new Barrier(2);
        Expect(barrier.AddParticipant() == 0 && barrier.AddParticipants(2) == 0, "Wrong phase.");
        Expect(barrier is { ParticipantCount: 5, ParticipantsRemaining: 5 }, "Wrong number of participants.");
        barrier.RemoveParticipants(2);
        Run(
            barrier.SignalAndWait,
            barrier.SignalAndWait,
            // The others do not have to wait for it anymore.
            barrier.RemoveParticipant);
        Expect(barrier is { ParticipantCount: 2, CurrentPhaseNumber: 1 }, "Wrong phase.");
        Expect(barrier.AddParticipant() == 1, "Wrong phase.");
    }

    /// <summary>What others do while the threads have arrived, but the action has not ended yet.</summary>
    public static void OthersWaitForTheEndOfTheAction()
    {
        var actionRuns = new ManualResetEventSlim();
        var othersAreThere = new CountdownEvent(1);
        var hasEnded = false;
        using var barrier = new Barrier(1, b =>
        {
            Throws<InvalidOperationException>(() => b.SignalAndWait());
            Throws<InvalidOperationException>(() => b.AddParticipant());
            Throws<InvalidOperationException>(() => b.RemoveParticipant());
            actionRuns.Set();
            othersAreThere.Wait();
            Thread.Sleep(1);
            hasEnded = true;
        });
        Run(
            barrier.SignalAndWait,
            () =>
            {
                actionRuns.Wait();
                Throws<InvalidOperationException>(barrier.SignalAndWait);
                Throws<ArgumentOutOfRangeException>(() => barrier.AddParticipants(0));
                Throws<ArgumentOutOfRangeException>(() => barrier.AddParticipants(short.MaxValue));
                Expect(!hasEnded, "It waits for this thread.");
                othersAreThere.Signal();
                Expect(barrier.AddParticipants(2) == 1, "It participates from the next phase on.");
                Expect(hasEnded && barrier is { CurrentPhaseNumber: 1, ParticipantCount: 3 }, "It joined too early.");
            });
    }

    public static void ItIsTooLateToGiveUpDuringTheAction()
    {
        using var source = new CancellationTokenSource();
        using var barrier = new Barrier(2, _ =>
        {
            source.Cancel();
            Thread.Sleep(50);
        });
        Run(
            () => barrier.SignalAndWait(source.Token),
            () =>
            {
                while (barrier.ParticipantsRemaining == 2)
                {
                    Thread.Yield();
                }
                barrier.SignalAndWait();
            });
        Expect(barrier.CurrentPhaseNumber == 1, "Wrong phase.");
    }

    public static void ABarrierRejectsWhatDotNetRejects()
    {
        var barrier = new Barrier(0);
        Throws<InvalidOperationException>(() => barrier.SignalAndWait());
        Throws<ArgumentOutOfRangeException>(() => barrier.SignalAndWait(-2));
        Throws<ArgumentOutOfRangeException>(() => barrier.SignalAndWait(TimeSpan.FromDays(100)));
        Throws<ArgumentOutOfRangeException>(() => barrier.AddParticipants(0));
        Throws<ArgumentOutOfRangeException>(() => barrier.RemoveParticipant());
        barrier.AddParticipants(short.MaxValue);
        Throws<ArgumentOutOfRangeException>(() => barrier.AddParticipants(1));
        Throws<InvalidOperationException>(() => barrier.AddParticipant());
        barrier.Dispose();
        Throws<ObjectDisposedException>(() => barrier.SignalAndWait());
        Throws<ObjectDisposedException>(() => barrier.AddParticipant());
    }

    public static void NobodyWaitsForADisposedBarrier()
    {
        foreach (var timeout in new[] { Timeout.Infinite, 60_000 })
        {
            var barrier = new Barrier(2);
            Run(
                () =>
                {
                    var failure = Throws<ObjectDisposedException>(() => barrier.SignalAndWait(timeout));
                    Expect(failure.ObjectName == typeof(ManualResetEventSlim).FullName, "It did not wait.");
                },
                () =>
                {
                    while (barrier.ParticipantsRemaining == 2)
                    {
                        Thread.Yield();
                    }
                    using IDisposable disposable = barrier;
                });
            Expect(barrier.ParticipantsRemaining == 1, "Its signal is gone.");
            barrier.Dispose();
        }

        // Whoever already waits, but only for a moment, does not notice it.
        var brief = new Barrier(2);
        var waiting = new Thread(() =>
        {
            try
            {
                Expect(!brief.SignalAndWait(50), "There is nobody else.");
            }
            catch (ObjectDisposedException e) when (e.ObjectName == typeof(Barrier).FullName)
            {
                // It was still waiting for something else. In reality, .NET can do that when a thread begins.
            }
        });
        waiting.Start();
        while ((waiting.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) == 0)
        {
            Thread.Yield();
        }
        brief.Dispose();
        waiting.Join();
        Expect(brief.ParticipantsRemaining == 2, "Its signal is still there.");
    }

    /// <summary>Only those who take part in the last phase have to pay for it.</summary>
    public static void DisposesOfTheBarrierInTheLastPhase()
    {
        using var actionRuns = new ManualResetEventSlim();
        using var isDisposed = new ManualResetEventSlim();
        var barrier = new Barrier(2, b =>
        {
            if (b.CurrentPhaseNumber == 1)
            {
                actionRuns.Set();
                isDisposed.Wait();
            }
        });
        Run(
            // It may hear of the end of its phase only after the last one.
            barrier.SignalAndWait,
            () =>
            {
                barrier.SignalAndWait();
                barrier.RemoveParticipant();
                Throws<ObjectDisposedException>(barrier.SignalAndWait);
            },
            () =>
            {
                actionRuns.Wait();
                barrier.Dispose();
                Throws<ObjectDisposedException>(() => barrier.AddParticipant());
                Expect(barrier is { ParticipantCount: 1, CurrentPhaseNumber: 1 }, "It has joined nevertheless.");
                isDisposed.Set();
            });
        Expect(barrier.CurrentPhaseNumber == 2, "Wrong phase.");
    }

    /// <summary>A bug: a thread that comes too late to wait has arrived nevertheless.</summary>
    public static void DisposesOfTheBarrierBeforeAThreadWaits()
    {
        var barrier = new Barrier(2);
        Run(
            () =>
            {
                try
                {
                    barrier.SignalAndWait(0);
                }
                catch (ObjectDisposedException)
                {
                }
            },
            barrier.Dispose);
        Expect(barrier.ParticipantsRemaining == 2, "Its signal is still there.");
    }

    /// <summary>A bug: this can hit the very end of a phase, and then nobody wakes the thread that waits for it.</summary>
    public static void DisposesOfTheBarrierAtTheEndOfAPhase()
    {
        using var everybodyIsThere = new ManualResetEventSlim();
        var barrier = new Barrier(2, _ => everybodyIsThere.Set());

        void Work()
        {
            try
            {
                barrier.SignalAndWait();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        Run(
            Work,
            Work,
            () =>
            {
                everybodyIsThere.Wait();
                barrier.Dispose();
            });
    }

    /// <summary>
    /// A bug, too. Returns what happens to somebody who wants to add a participant, unless that never ends.
    /// </summary>
    public static string DisposesOfTheBarrierDuringTheAction()
    {
        using var actionRuns = new ManualResetEventSlim();
        var barrier = new Barrier(1, _ => actionRuns.Set());
        var result = "added";
        Run(
            () =>
            {
                try
                {
                    barrier.SignalAndWait();
                }
                catch (ObjectDisposedException)
                {
                }
            },
            () =>
            {
                actionRuns.Wait();
                try
                {
                    barrier.AddParticipant();
                }
                catch (ObjectDisposedException e)
                {
                    result = e.ObjectName;
                }
            },
            () =>
            {
                actionRuns.Wait();
                barrier.Dispose();
            });
        return $"{result}: {barrier.ParticipantCount}";
    }

    /// <summary>
    /// A bug: a thread that adds a participant during the action waits for the end of the phase. It misses that if the
    /// next phase ends right afterwards.
    /// </summary>
    public static void AddsAParticipantDuringTheAction()
    {
        using var actionRuns = new ManualResetEventSlim();
        using var barrier = new Barrier(1, b =>
        {
            actionRuns.Set();
            while (b.CurrentPhaseNumber == 0 && b.ParticipantCount == 1)
            {
                Thread.Yield();
            }
        });
        Run(
            () =>
            {
                barrier.SignalAndWait();
                // It does not wait for the new one.
                barrier.RemoveParticipant();
                barrier.SignalAndWait();
            },
            () =>
            {
                actionRuns.Wait();
                barrier.AddParticipant();
            });
    }

    /// <summary>A bug: the thread that leaves can end the first phase, and then hear of the failure of the second one.</summary>
    public static void LeavesBeforeAPhaseFails()
    {
        using var barrier = new Barrier(2, b =>
        {
            if (b.CurrentPhaseNumber == 1)
            {
                throw new FormatException("Wrong.");
            }
        });
        Run(
            barrier.RemoveParticipant,
            () =>
            {
                barrier.SignalAndWait();
                Throws<BarrierPostPhaseException>(barrier.SignalAndWait);
            });
    }

    /// <summary>A bug: the phase ends a moment later than its action.</summary>
    public static void LooksAtThePhaseAfterTheAction()
    {
        var hasEnded = false;
        using var barrier = new Barrier(1, _ => hasEnded = true);
        Run(
            barrier.SignalAndWait,
            () =>
            {
                if (hasEnded)
                {
                    Expect(barrier.CurrentPhaseNumber == 1, "The next phase has not begun yet.");
                }
            });
    }

    /// <summary>A bug: there are more threads than participants. They hardly ever get in each other's way.</summary>
    public static void OneThreadTooMany()
    {
        using var barrier = new Barrier(1);
        Both(barrier.SignalAndWait);
    }

    /// <summary>A bug: for a moment, somebody who does not wait for the others has arrived, too.</summary>
    public static void CountsSomebodyWhoGivesUp()
    {
        using var barrier = new Barrier(2);
        Run(
            () => barrier.SignalAndWait(0),
            () => Expect(barrier.ParticipantsRemaining == 2, "Somebody has arrived."));
    }

    public static void TheActionNeverEnds()
    {
        using var barrier = new Barrier(1, _ =>
        {
            while (true)
            {
                Thread.Yield();
            }
        });
        barrier.SignalAndWait();
    }

    /// <summary>A bug: one of the threads leaves without a word.</summary>
    public static void OneThreadLeavesEarly()
    {
        using var barrier = new Barrier(2);
        var hasFailed = 0;
        Both(() =>
        {
            if (Interlocked.Exchange(ref hasFailed, 1) == 0)
            {
                return;
            }
            barrier.SignalAndWait();
        });
    }
}
