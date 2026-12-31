using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code that uses a <see cref="ReaderWriterLockSlim"/>.</summary>
public static class ReaderWriterLockTargets
{
    private static readonly ReaderWriterLockSlim SharedLock = new();

    /// <summary>The ways to be inside. Each returns what leaves the lock again.</summary>
    private static readonly (string Name, Func<ReaderWriterLockSlim, bool> TryEnter, Action<ReaderWriterLockSlim> Exit)[] Modes =
    {
        ("read", l => l.TryEnterReadLock(0), l => l.ExitReadLock()),
        ("upgradeable", l => l.TryEnterUpgradeableReadLock(0), l => l.ExitUpgradeableReadLock()),
        ("write", l => l.TryEnterWriteLock(0), l => l.ExitWriteLock()),
    };

    private static void WaitUntil(Func<bool> condition)
    {
        while (!condition())
        {
            Thread.Yield();
        }
    }

    // -----------------------------------------------------------------
    // Exclusion
    // -----------------------------------------------------------------

    public static void ReadersSeeWholeUpdates()
    {
        using var rwLock = new ReaderWriterLockSlim();
        int first = 0, second = 0;
        void Write()
        {
            rwLock.EnterWriteLock();
            try
            {
                first++;
                second++;
            }
            finally
            {
                rwLock.ExitWriteLock();
            }
        }

        Run(
            Write,
            () =>
            {
                Expect(rwLock.TryEnterWriteLock(TimeSpan.FromMinutes(1)), "Gave up.");
                first++;
                second++;
                rwLock.ExitWriteLock();
            },
            () =>
            {
                rwLock.EnterReadLock();
                Expect(first == second, $"Half of an update: {first} {second}.");
                rwLock.ExitReadLock();
            },
            () =>
            {
                rwLock.EnterUpgradeableReadLock();
                var before = first;
                Expect(first == second, $"Half of an update: {first} {second}.");
                Write();
                Expect(first == before + 1, "Another writer was faster.");
                rwLock.ExitUpgradeableReadLock();
            });
        Expect(first == 3 && second == 3, $"Lost update: {first} {second}.");
    }

    /// <summary>Another thread reads all the time. This one calls <paramref name="check"/> while it has the lock, and afterwards.</summary>
    public static void EntersAndLeavesNextToAReader(Action<bool> check)
    {
        using var rwLock = new ReaderWriterLockSlim(LockRecursionPolicy.SupportsRecursion);
        rwLock.EnterReadLock();
        Expect(OnAnotherThread(() =>
        {
            foreach (var (enter, exit) in new (Action, Action)[]
                     {
                         (rwLock.EnterReadLock, rwLock.ExitReadLock),
                         (rwLock.EnterUpgradeableReadLock, rwLock.ExitUpgradeableReadLock),
                     })
            {
                enter();
                rwLock.EnterReadLock();
                check(true);
                exit();
                check(true);
                rwLock.ExitReadLock();
                check(false);
            }
            Expect(!rwLock.TryEnterWriteLock(0), "There is still a reader.");
            check(false);
            return rwLock.CurrentReadCount == 1;
        }), "There is not exactly one reader left.");
        rwLock.ExitReadLock();
        rwLock.EnterWriteLock();
        check(true);
        rwLock.ExitWriteLock();
        check(false);
    }

    public static void ReadersShareTheLock()
    {
        using var rwLock = new ReaderWriterLockSlim();
        using var inside = new Barrier(3);
        void Read()
        {
            rwLock.EnterReadLock();
            inside.SignalAndWait();
            rwLock.ExitReadLock();
        }

        Run(
            Read,
            Read,
            () =>
            {
                rwLock.EnterUpgradeableReadLock();
                Expect(OnAnotherThread(() => !rwLock.TryEnterUpgradeableReadLock(0)), "There can only be one.");
                inside.SignalAndWait();
                // Waits for the others, but not for itself.
                rwLock.EnterWriteLock();
                Expect(rwLock.CurrentReadCount == 0, "There is still a reader.");
                rwLock.ExitWriteLock();
                Expect(OnAnotherThread(() => rwLock.TryEnterReadLock(0)), "It is not exclusive anymore.");
                rwLock.ExitUpgradeableReadLock();
            });
    }

    private static bool OnAnotherThread(Func<bool> function)
    {
        var result = false;
        Run(() => result = function());
        return result;
    }

    public static void EveryKindOfWaitTimesOut()
    {
        using var rwLock = new ReaderWriterLockSlim();
        rwLock.EnterWriteLock();
        var soon = TimeSpan.FromMilliseconds(5);
        Run(
            () => Expect(!rwLock.TryEnterReadLock(0) && !rwLock.TryEnterReadLock(5) && !rwLock.TryEnterReadLock(soon),
                "There is a writer."),
            () => Expect(!rwLock.TryEnterUpgradeableReadLock(0) && !rwLock.TryEnterUpgradeableReadLock(5) &&
                !rwLock.TryEnterUpgradeableReadLock(soon), "There is a writer."),
            () => Expect(!rwLock.TryEnterWriteLock(0) && !rwLock.TryEnterWriteLock(5) &&
                !rwLock.TryEnterWriteLock(soon), "There is a writer."));
        rwLock.ExitWriteLock();
        Run(
            () => Expect(rwLock.TryEnterReadLock(60_000), "Gave up."),
            () => Expect(rwLock.TryEnterUpgradeableReadLock(60_000), "Gave up."));
        Throws<ArgumentOutOfRangeException>(() => rwLock.TryEnterReadLock(-2));
        Throws<ArgumentOutOfRangeException>(() => rwLock.TryEnterWriteLock(TimeSpan.FromDays(100)));
    }

    // -----------------------------------------------------------------
    // Order
    // -----------------------------------------------------------------

    public static void NewReadersWaitBehindAWriter()
    {
        using var rwLock = new ReaderWriterLockSlim();
        var written = false;
        rwLock.EnterReadLock();
        var writer = new Thread(() =>
        {
            rwLock.EnterWriteLock();
            written = true;
            rwLock.ExitWriteLock();
        });
        writer.Start();
        WaitUntil(() => rwLock.WaitingWriteCount == 1);
        var readers = new[] { new Thread(Read), new Thread(Upgrade) };
        void Read()
        {
            rwLock.EnterReadLock();
            Expect(written, "It has overtaken the writer.");
            rwLock.ExitReadLock();
        }

        void Upgrade()
        {
            Expect(rwLock.TryEnterUpgradeableReadLock(60_000), "Gave up.");
            Expect(written, "It has overtaken the writer.");
            rwLock.ExitUpgradeableReadLock();
        }

        foreach (var reader in readers)
        {
            reader.Start();
        }
        WaitUntil(() => rwLock is { WaitingReadCount: 1, WaitingUpgradeCount: 1 });
        Expect(OnAnotherThread(() => !rwLock.TryEnterReadLock(0)), "It has overtaken the writer.");
        Expect(rwLock is { CurrentReadCount: 1, IsReadLockHeld: true }, "This is the only reader.");
        rwLock.ExitReadLock();
        writer.Join();
        foreach (var reader in readers)
        {
            reader.Join();
        }
    }

    public static void AWriterThatGivesUpLetsReadersIn()
    {
        using var rwLock = new ReaderWriterLockSlim();
        rwLock.EnterReadLock();
        var interrupted = new Thread(() => Throws<ThreadInterruptedException>(rwLock.EnterWriteLock));
        interrupted.Start();
        var impatient = new Thread(() => Expect(!rwLock.TryEnterWriteLock(100), "There is a reader."));
        impatient.Start();
        WaitUntil(() => rwLock.WaitingWriteCount >= 1);
        interrupted.Interrupt();
        // This thread stays inside until the others have been there.
        Both(() =>
        {
            rwLock.EnterReadLock();
            rwLock.ExitReadLock();
        });
        interrupted.Join();
        impatient.Join();
        rwLock.ExitReadLock();
    }

    /// <summary>Older versions of .NET leave out a thread that waits for an upgrade.</summary>
    public static void CountsWaitingWriters()
    {
        using var rwLock = new ReaderWriterLockSlim();
        rwLock.EnterReadLock();
        var isInside = new ManualResetEventSlim();
        var upgrade = new Thread(() =>
        {
            rwLock.EnterUpgradeableReadLock();
            isInside.Set();
            rwLock.EnterWriteLock();
            rwLock.ExitWriteLock();
            rwLock.ExitUpgradeableReadLock();
        });
        upgrade.Start();
        isInside.Wait();
        var writer = new Thread(() =>
        {
            rwLock.EnterWriteLock();
            rwLock.ExitWriteLock();
        });
        writer.Start();
        var expected = Environment.Version.Major < 10 ? 1 : 2;
        WaitUntil(() => rwLock.WaitingWriteCount == expected);
        Thread.Sleep(50);
        Expect(rwLock is { CurrentReadCount: 1, WaitingUpgradeCount: 0 } && rwLock.WaitingWriteCount == expected,
            $"{rwLock.WaitingWriteCount} of them wait.");
        rwLock.ExitReadLock();
        upgrade.Join();
        writer.Join();
    }

    // -----------------------------------------------------------------
    // Rules
    // -----------------------------------------------------------------

    /// <summary>What a thread may do that is already inside, once or twice.</summary>
    public static void DescribeRecursion(List<string> log)
    {
        foreach (var policy in new[] { LockRecursionPolicy.NoRecursion, LockRecursionPolicy.SupportsRecursion })
        {
            foreach (var first in Modes)
            {
                foreach (var second in Modes)
                {
                    foreach (var third in Modes)
                    {
                        using var rwLock = new ReaderWriterLockSlim(policy);
                        log.Add($"{policy}, {first.Name} {second.Name} {third.Name}: " +
                            $"{Try(() => first.TryEnter(rwLock))} {Try(() => second.TryEnter(rwLock))} " +
                            $"{Try(() => third.TryEnter(rwLock))}, {Describe(rwLock)}");
                        foreach (var mode in new[] { first, second, third, first })
                        {
                            log.Add($"  {Try(() => Leave(rwLock, mode.Exit))}: {Describe(rwLock)}");
                        }
                        log.Add($"  dispose: {Try(() => Leave(rwLock, l => l.Dispose()))}");
                        while (Modes.Any(mode => Try(() => Leave(rwLock, mode.Exit)) == "True"))
                        {
                        }
                    }
                }
            }
        }
    }

    private static bool Leave(ReaderWriterLockSlim rwLock, Action<ReaderWriterLockSlim> exit)
    {
        exit(rwLock);
        return true;
    }

    private static string TryElsewhere(ReaderWriterLockSlim rwLock, Func<ReaderWriterLockSlim, bool> tryEnter,
        Action<ReaderWriterLockSlim> exit) => $"{OnAnotherThread(() =>
        {
            var entered = tryEnter(rwLock);
            if (entered)
            {
                exit(rwLock);
            }
            return entered;
        })}";

    private static string Describe(ReaderWriterLockSlim l) =>
        $"{l.CurrentReadCount} {l.IsReadLockHeld} {l.IsUpgradeableReadLockHeld} {l.IsWriteLockHeld} " +
        $"{l.RecursiveReadCount} {l.RecursiveUpgradeCount} {l.RecursiveWriteCount}, " +
        $"others: {string.Join(" ", Modes.Select(mode => TryElsewhere(l, mode.TryEnter, mode.Exit)))}";

    private static string Try(Func<bool> function)
    {
        try
        {
            return $"{function()}";
        }
        catch (Exception e)
        {
            return $"{e.GetType().Name} ({e.Message})";
        }
    }

    public static void NobodyMayUseADisposedLock()
    {
        var rwLock = new ReaderWriterLockSlim();
        rwLock.EnterReadLock();
        Throws<SynchronizationLockException>(rwLock.Dispose);
        var writer = new Thread(rwLock.EnterWriteLock);
        writer.Start();
        WaitUntil(() => rwLock.WaitingWriteCount == 1);
        IDisposable disposable = rwLock;
        Throws<SynchronizationLockException>(() => disposable.Dispose());
        // Not even if this is up to another thread.
        Run(() =>
        {
            Throws<SynchronizationLockException>(rwLock.Dispose);
            Expect(rwLock is { IsReadLockHeld: false, RecursiveReadCount: 0 }, "It has not entered the lock.");
        });
        rwLock.ExitReadLock();
        writer.Join();
        rwLock.Dispose();
        rwLock.Dispose();
        Throws<ObjectDisposedException>(rwLock.EnterReadLock);
        Throws<ObjectDisposedException>(() => rwLock.TryEnterWriteLock(0));
        Throws<SynchronizationLockException>(rwLock.ExitReadLock);

        var other = new ReaderWriterLockSlim();
        other.EnterReadLock();
        Run(other.Dispose);
        // It is too late to complain now.
        other.Dispose();
    }

    /// <summary>Not in .NET, where the lock stays locked forever.</summary>
    public static void AStaticLockIsFreeAtTheBeginning()
    {
        Expect(SharedLock.TryEnterWriteLock(0), "A thread of the last iteration still has it.");
        SharedLock.ExitWriteLock();
        new Thread(() =>
        {
            SharedLock.EnterWriteLock();
            Thread.Sleep(Timeout.Infinite);
        }) { IsBackground = true }.Start();
        WaitUntil(() => !OnAnotherThread(() => SharedLock.TryEnterReadLock(0)));
    }

    // -----------------------------------------------------------------
    // Bugs
    // -----------------------------------------------------------------

    /// <summary>A bug: nobody notices that a thread is about to wait.</summary>
    public static void DisposesTheLockTooEarly()
    {
        var rwLock = new ReaderWriterLockSlim();
        var isDisposed = false;
        var hasEntered = false;
        rwLock.EnterReadLock();
        var writer = new Thread(() =>
        {
            try
            {
                rwLock.EnterWriteLock();
                hasEntered = true;
                rwLock.ExitWriteLock();
            }
            catch (ObjectDisposedException)
            {
            }
        });
        writer.Start();
        Run(() =>
        {
            try
            {
                rwLock.Dispose();
                isDisposed = true;
            }
            catch (SynchronizationLockException)
            {
            }
        });
        rwLock.ExitReadLock();
        writer.Join();
        Expect(!isDisposed || !hasEntered, "It has entered a disposed lock.");
    }

    /// <summary>A bug: somebody else can add the value between the two locks.</summary>
    public static void AddsWhatWasMissingBefore()
    {
        using var rwLock = new ReaderWriterLockSlim();
        var values = 0;
        Both(() =>
        {
            rwLock.EnterReadLock();
            var isMissing = values == 0;
            rwLock.ExitReadLock();
            if (isMissing)
            {
                rwLock.EnterWriteLock();
                values++;
                rwLock.ExitWriteLock();
            }
        });
        Expect(values == 1, $"It was added {values} times.");
    }

    /// <summary>A bug that only a writer reveals: the second reader waits behind it, and the first one for the second.</summary>
    public static void AReaderWaitsForAnotherOne()
    {
        using var rwLock = new ReaderWriterLockSlim();
        Run(
            () =>
            {
                rwLock.EnterReadLock();
                Run(() =>
                {
                    rwLock.EnterReadLock();
                    rwLock.ExitReadLock();
                });
                rwLock.ExitReadLock();
            },
            () =>
            {
                rwLock.EnterWriteLock();
                rwLock.ExitWriteLock();
            });
    }

    /// <summary>A bug: two threads that did this would wait for each other.</summary>
    public static void UpgradesAReadLock()
    {
        var rwLock = new ReaderWriterLockSlim(LockRecursionPolicy.SupportsRecursion);
        rwLock.EnterReadLock();
        rwLock.EnterWriteLock();
    }
}
