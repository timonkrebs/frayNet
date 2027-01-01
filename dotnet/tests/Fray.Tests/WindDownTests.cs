using Fray.Core;
using Xunit;

namespace Fray.Tests;

/// <summary>
/// The end of an execution: once a bug was found or the test body returned,
/// Fray unwinds the threads that are still running or waiting. That must not
/// hang, and its side effects must not be reported as findings.
/// </summary>
public class WindDownTests
{
    /// <summary>
    /// Correct programs whose background threads are still busy or waiting when
    /// the test body returns, as is normal for long-lived workers.
    /// </summary>
    private static readonly Dictionary<string, Action> LeftoverPrograms = new()
    {
        ["monitor"] = () =>
        {
            var gate = new object();
            FrayThread.StartNew(() =>
            {
                FrayMonitor.Enter(gate);
                try
                {
                    while (true)
                    {
                        FrayMonitor.Wait(gate);
                    }
                }
                finally
                {
                    FrayMonitor.Exit(gate);
                }
            });
            YieldTimes(3);
        },
        ["monitor-without-finally"] = () =>
        {
            // Unwinding these threads leaves the monitor locked.
            var gate = new object();
            for (var i = 0; i < 2; i++)
            {
                FrayThread.StartNew(() =>
                {
                    FrayMonitor.Enter(gate);
                    while (true)
                    {
                        FrayMonitor.Wait(gate);
                    }
                });
            }
            FrayThread.StartNew(() =>
            {
                FrayMonitor.Enter(gate);
                FrayMonitor.PulseAll(gate);
                YieldTimes(2);
                FrayMonitor.Exit(gate);
            });
            YieldTimes(4);
        },
        ["condition"] = () =>
        {
            var mutex = new FrayLock();
            var changed = mutex.NewCondition();
            FrayThread.StartNew(() => mutex.WithLock(() =>
            {
                while (true)
                {
                    changed.Await();
                }
            }));
            YieldTimes(3);
        },
        ["semaphore"] = () =>
        {
            var semaphore = new FraySemaphore(1);
            for (var i = 0; i < 2; i++)
            {
                FrayThread.StartNew(() =>
                {
                    for (var round = 0; round < 3; round++)
                    {
                        semaphore.Acquire();
                        try
                        {
                            FrayThread.Yield();
                        }
                        finally
                        {
                            semaphore.Release();
                        }
                    }
                });
            }
            FrayThread.Yield();
        },
        ["reader-writer-lock"] = () =>
        {
            var rwLock = new FrayReaderWriterLock();
            FrayThread.StartNew(() =>
            {
                for (var round = 0; round < 3; round++)
                {
                    rwLock.EnterWriteLock();
                    try
                    {
                        FrayThread.Yield();
                    }
                    finally
                    {
                        rwLock.ExitWriteLock();
                    }
                }
            });
            FrayThread.StartNew(() =>
            {
                for (var round = 0; round < 3; round++)
                {
                    rwLock.EnterReadLock();
                    try
                    {
                        FrayThread.Yield();
                    }
                    finally
                    {
                        rwLock.ExitReadLock();
                    }
                }
            });
            YieldTimes(2);
        },
        ["latch"] = () =>
        {
            var latch = new FrayCountdownEvent(1);
            FrayThread.StartNew(latch.Wait);
            FrayThread.StartNew(() =>
            {
                FrayThread.Yield();
                latch.Signal();
            });
            YieldTimes(2);
        },
        ["latch-never-signaled"] = () =>
        {
            // Unwinding the waiter must not look like the latch was opened.
            var latch = new FrayCountdownEvent(1);
            FrayThread.StartNew(() =>
            {
                latch.Wait();
                throw new InvalidOperationException("Passed a latch that nobody opened.");
            });
            YieldTimes(2);
        },
        ["worker-that-wraps-exceptions"] = () =>
        {
            var latch = new FrayCountdownEvent(1);
            FrayThread.StartNew(() =>
            {
                try
                {
                    latch.Wait();
                }
                catch (Exception e)
                {
                    throw new ApplicationException("Worker failed.", e);
                }
            });
            YieldTimes(2);
        },
    };

    public static TheoryData<string> LeftoverProgramNames
    {
        get
        {
            var names = new TheoryData<string>();
            foreach (var name in LeftoverPrograms.Keys)
            {
                names.Add(name);
            }
            return names;
        }
    }

    [Theory]
    [MemberData(nameof(LeftoverProgramNames))]
    public void ThreadsLeftBehindByACorrectTestAreNotABug(string program)
    {
        foreach (var scheduler in new[] { SchedulerKind.Random, SchedulerKind.Pct, SchedulerKind.Pos })
        {
            for (var seed = 0; seed < 3; seed++)
            {
                var result = FrayTestRunner.Run(LeftoverPrograms[program], new FrayConfiguration
                {
                    Scheduler = scheduler,
                    Iterations = 100,
                    Seed = seed,
                });

                Assert.True(result.BugFound == null, $"{scheduler}, seed {seed}: {result.ErrorReport}");
            }
        }
    }

    [Theory]
    [InlineData(SchedulerKind.Random)]
    [InlineData(SchedulerKind.Pct)]
    [InlineData(SchedulerKind.Pos)]
    [InlineData(SchedulerKind.Surw)]
    public void FailingThreadDoesNotHangTheOnesStillWaiting(SchedulerKind scheduler)
    {
        static void Body()
        {
            var gate = new object();
            var queue = new Queue<int>();
            var failures = new FrayShared<int>(0);

            void Consume()
            {
                FrayMonitor.Enter(gate);
                try
                {
                    while (queue.Count == 0)
                    {
                        FrayMonitor.Wait(gate);
                    }
                    queue.Dequeue();
                }
                finally
                {
                    FrayMonitor.Exit(gate);
                }
            }

            void Fail()
            {
                failures.Value = failures.Value + 1;
                if (failures.Value == 1)
                {
                    throw new InvalidOperationException("expected failure");
                }
            }

            var threads = new List<FrayThread>
            {
                FrayThread.StartNew(Consume),
                FrayThread.StartNew(Consume),
                FrayThread.StartNew(Fail),
                FrayThread.StartNew(Fail),
                FrayThread.StartNew(() =>
                {
                    for (var i = 0; i < 2; i++)
                    {
                        FrayMonitor.Enter(gate);
                        queue.Enqueue(i);
                        FrayMonitor.Pulse(gate);
                        FrayMonitor.Exit(gate);
                    }
                }),
            };
            threads.ForEach(t => t.Join());
        }

        for (var seed = 0; seed < 60; seed++)
        {
            var result = FrayTestRunner.Run(Body, new FrayConfiguration
            {
                Scheduler = scheduler,
                Iterations = 1,
                Seed = seed,
            });

            Assert.True(result.BugFound is null or InvalidOperationException, $"seed {seed}: {result.ErrorReport}");
            AssertEnded(result, $"seed {seed}");
        }
    }

    [Theory]
    [InlineData(SchedulerKind.Random)]
    [InlineData(SchedulerKind.Pct)]
    [InlineData(SchedulerKind.Pos)]
    public void LockKeptByAFailedTestBodyDoesNotHangItsWaiters(SchedulerKind scheduler)
    {
        static void Body()
        {
            var gate = new object();
            FrayThread.StartNew(() =>
            {
                FrayMonitor.Enter(gate);
                FrayMonitor.Wait(gate);
                FrayMonitor.Exit(gate);
            });
            FrayThread.StartNew(() =>
            {
                FrayMonitor.Enter(gate);
                FrayMonitor.PulseAll(gate);
                FrayMonitor.Exit(gate);
            });
            FrayMonitor.Enter(gate);
            throw new InvalidOperationException("expected failure");
        }

        for (var seed = 0; seed < 100; seed++)
        {
            var result = FrayTestRunner.Run(Body, new FrayConfiguration
            {
                Scheduler = scheduler,
                Iterations = 1,
                Seed = seed,
            });

            Assert.IsType<InvalidOperationException>(result.BugFound);
            AssertEnded(result, $"seed {seed}");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NobodyGoesOnAfterAFailure(bool mainFails)
    {
        for (var seed = 0; seed < 30; seed++)
        {
            var rounds = 0;
            var result = FrayTestRunner.Run(() =>
            {
                var worker = FrayThread.StartNew(() =>
                {
                    for (; rounds < 10_000; rounds++)
                    {
                        FrayThread.Yield();
                    }
                });
                if (mainFails)
                {
                    throw new InvalidOperationException("expected failure");
                }
                FrayThread.StartNew(() => throw new InvalidOperationException("expected failure"));
                worker.Join();
            }, new FrayConfiguration { Iterations = 1, Seed = seed, AbortThreadsAfterMainExit = false });

            Assert.IsType<InvalidOperationException>(result.BugFound);
            Assert.True(rounds < 10_000, $"seed {seed}: The worker has gone on for {rounds} rounds.");
        }
    }

    [Fact]
    public void DeadlockBetweenSemaphoresIsReportedWithItsSchedule()
    {
        static void Body()
        {
            var a = new FraySemaphore(1);
            var b = new FraySemaphore(1);

            static void AcquireBoth(FraySemaphore first, FraySemaphore second)
            {
                first.Acquire();
                try
                {
                    second.Acquire();
                    second.Release();
                }
                finally
                {
                    first.Release();
                }
            }

            var t1 = FrayThread.StartNew(() => AcquireBoth(a, b));
            var t2 = FrayThread.StartNew(() => AcquireBoth(b, a));
            t1.Join();
            t2.Join();
        }

        var reportDirectory = Path.Combine(Path.GetTempPath(), $"fray-report-{Guid.NewGuid():N}");
        try
        {
            for (var seed = 0; seed < 10; seed++)
            {
                var result = FrayTestRunner.Run(Body, new FrayConfiguration
                {
                    Iterations = 500,
                    Seed = seed,
                    ReportDirectory = Path.Combine(reportDirectory, $"seed-{seed}"),
                });

                Assert.IsType<DeadlockException>(result.BugFound);
                // A hang while unwinding would end in the watchdog, which cannot save a report.
                AssertEnded(result, $"seed {seed}");
                Assert.NotNull(result.ReportPath);
            }
        }
        finally
        {
            if (Directory.Exists(reportDirectory))
            {
                Directory.Delete(reportDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void RunThatTimedOutDoesNotDisturbTheNextOne()
    {
        // Real events: they block outside of Fray's control.
        var started = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        Thread? lateThread = null;
        var timedOut = FrayTestRunner.Run(() =>
        {
            lateThread = Thread.CurrentThread;
            started.Set();
            release.Wait();
        }, new FrayConfiguration { Iterations = 1, IterationTimeoutMs = 100 });
        Assert.IsType<FrayInternalException>(timedOut.BugFound);
        started.Wait();

        var stillControlled = false;
        var next = FrayTestRunner.Run(() =>
        {
            release.Set();
            // The late iteration finishes and cleans up in the middle of this run.
            lateThread!.Join();
            stillControlled = FrayRuntime.IsControlled;
        }, new FrayConfiguration { Iterations = 1 });

        Assert.True(next.BugFound == null, next.ErrorReport);
        Assert.True(stillControlled, "The timed-out run took the active run's context with it.");
    }

    /// <summary>The bug that was found before is not all there is to say then.</summary>
    private static void AssertEnded(FrayResult result, string run) =>
        Assert.False(result.ErrorReport?.Contains("did not finish") == true, $"{run}: {result.ErrorReport}");

    private static void YieldTimes(int count)
    {
        for (var i = 0; i < count; i++)
        {
            FrayThread.Yield();
        }
    }
}
