using System.Diagnostics;
using Fray.Core;
using Fray.Core.Observers;
using Fray.Core.Randomness;
using Fray.Core.Scheduling;
using Fray.Interception;

namespace Fray;

/// <summary>Outcome of a Fray test run.</summary>
public sealed class FrayResult
{
    /// <summary>The first bug found, or null when all explored schedules passed.</summary>
    public Exception? BugFound { get; init; }

    /// <summary>Number of executed iterations.</summary>
    public int Iterations { get; init; }

    /// <summary>
    /// Number of iterations that were cut off at <see cref="FrayConfiguration.MaxScheduledSteps"/>:
    /// whatever they would have done afterwards was not checked.
    /// </summary>
    public int AbortedIterations { get; init; }

    /// <summary>
    /// The <see cref="FrayConfiguration.Seed"/> that explores the same schedules
    /// again, also when none was configured; null for a replay.
    /// </summary>
    public int? Seed { get; init; }

    public long ElapsedMilliseconds { get; init; }

    /// <summary>Where the failing schedule was saved, when a report directory is configured.</summary>
    public string? ReportPath { get; init; }

    /// <summary>Human-readable description of the failure.</summary>
    public string? ErrorReport { get; init; }

    /// <summary>Whether <see cref="BugFound"/> is not about the test, but about something that Fray cannot do.</summary>
    internal bool IsRejection { get; init; }

    /// <summary>Schedule of the failing iteration (replayable via <see cref="FrayConfiguration.Replay"/>).</summary>
    public IReadOnlyList<ScheduleRecording>? FailingSchedule { get; init; }

    /// <summary>Set when a replay did not follow the recorded schedule.</summary>
    public string? ReplayDivergence { get; init; }

    /// <summary>Distinct thread-ordering behaviors observed, when
    /// <see cref="FrayConfiguration.TrackTimelineCoverage"/> is enabled.</summary>
    public int? CoveredTimelines { get; init; }

    /// <summary>
    /// Throws when a bug was found, with the engine's report attached, and when
    /// Fray could not check the test (<see cref="UncontrolledThreadException"/>).
    /// </summary>
    public void ThrowIfBugFound()
    {
        if (BugFound is UncontrolledThreadException)
        {
            throw BugFound;
        }
        if (BugFound != null)
        {
            throw new FrayBugFoundException(this);
        }
    }
}

/// <summary>Wraps the bug found by Fray together with its report.</summary>
public sealed class FrayBugFoundException : Exception
{
    public FrayResult Result { get; }

    public FrayBugFoundException(FrayResult result) : base(Describe(result), result.BugFound)
    {
        Result = result;
    }

    private static string Describe(FrayResult result)
    {
        var finding = result.BugFound is LivenessException ? "a possible endless loop" : "a concurrency bug";
        var seed = result.Seed.HasValue ? $" with Seed = {result.Seed}" : "";
        var message = (result.IsRejection ? "" : $"Fray found {finding} after {result.Iterations} iteration(s){seed}:\n") +
            result.ErrorReport;
        if (result.ReportPath != null)
        {
            message += $"\nSaved for replay: {result.ReportPath}";
        }
        if (result.ReplayDivergence != null)
        {
            message += $"\nThe replay did not follow the recorded schedule: {result.ReplayDivergence}";
        }
        return message;
    }
}

/// <summary>
/// Runs a test body under controlled concurrency, exploring one schedule per
/// iteration until a bug is found or the iteration budget is exhausted.
///
/// Plays the role of <c>org.pastalab.fray.core.TestRunner</c>.
/// </summary>
public static class FrayTestRunner
{
    public const string RecordingFileName = "recording.json";
    public const string RandomFileName = "random.json";
    public const string ScheduleFileName = "schedule.json";
    public const string ErrorFileName = "error.txt";

    // Fray controls one execution at a time (the runtime is ambient). This is no lock: whoever waits here must not look like
    // a thread of the test that waits for a lock (see Lookout).
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static FrayResult Run(Action body) => Run(body, new FrayConfiguration());

    public static FrayResult Run(Action body, FrayConfiguration config) => Run(body, Enumerable.Empty<Action>(), config);

    /// <summary>For an async test. Every iteration waits until the task has completed.</summary>
    public static FrayResult Run(Func<Task> body) => Run(body, new FrayConfiguration());

    /// <inheritdoc cref="Run(Func{Task})"/>
    public static FrayResult Run(Func<Task> body, FrayConfiguration config) => Run(() => Wait(body()), config);

    /// <summary>Like <c>await</c>, for code that was not rewritten.</summary>
    internal static void Wait(Task? task)
    {
        if (task != null)
        {
            var awaiter = ControlledTask.GetAwaiter(task);
            ControlledAwaiter.GetResult(ref awaiter);
        }
    }

    /// <param name="body">The test.</param>
    /// <param name="cleanUp">
    /// What has to be done afterwards, even if the test has failed: one after the other, even if one of them fails. Only
    /// the first exception counts. It is enumerated anew in every iteration, when the test is over.
    /// </param>
    /// <param name="config">How to explore.</param>
    internal static FrayResult Run(Action body, IEnumerable<Action> cleanUp, FrayConfiguration config)
    {
        if (!config.IsReplay)
        {
            // Without any iteration, every test would pass.
            ArgumentOutOfRangeException.ThrowIfLessThan(config.Iterations, 1);
        }
        if (FrayRuntime.IsControlled)
        {
            // The enclosing run holds the gate until this thread is done.
            throw new InvalidOperationException("A Fray run cannot be started from within another Fray run.");
        }
        Gate.Wait();
        try
        {
            // SURW samples by racing-operation call site, so it needs the
            // stack hashes just like timeline coverage does.
            Core.Operations.RacingOperation.ResolveStackTraceHashes =
                config.TrackTimelineCoverage || config.Scheduler == SchedulerKind.Surw;
            return RunInternal(body, cleanUp, config);
        }
        finally
        {
            Core.Operations.RacingOperation.ResolveStackTraceHashes = false;
            Gate.Release();
        }
    }

    private static FrayResult RunInternal(Action body, IEnumerable<Action> cleanUp, FrayConfiguration config)
    {
        var stopwatch = Stopwatch.StartNew();
        var seed = config.Seed ?? Random.Shared.Next();
        var masterRandom = new Random(seed);

        List<ScheduleRecording>? replayRecordings = null;
        ControlledRandom? replayRandom = null;
        if (config.IsReplay)
        {
            replayRecordings = ScheduleRecordings.FromJson(
                File.ReadAllText(Path.Combine(config.ReplayFrom!, RecordingFileName)));
            var randomPath = Path.Combine(config.ReplayFrom!, RandomFileName);
            replayRandom = File.Exists(randomPath)
                ? ControlledRandom.FromJson(File.ReadAllText(randomPath))
                : new ControlledRandom();
        }

        var coverage = config.TrackTimelineCoverage ? new ThreadOrderingCoverage() : null;
        IScheduler? scheduler = null;
        var iterations = config.IsReplay ? 1 : config.Iterations;
        Exception? bugFound = null;
        string? errorReport = null;
        string? reportPath = null;
        string? replayDivergence = null;
        var isRejection = false;
        IReadOnlyList<ScheduleRecording>? failingSchedule = null;
        var executedIterations = 0;
        var abortedIterations = 0;
        // Shared by all iterations, because a thread may take a while to start.
        var uncontrolled = new UncontrolledCode(config.AllowUncontrolledThreads);
        var patience = new Patience(config);
        var lookout = new Lookout(config.IterationTimeoutMs);

        for (var iteration = 0; iteration < iterations; iteration++)
        {
            IRandomness randomness;
            if (config.IsReplay)
            {
                randomness = replayRandom!;
                scheduler = LoadReplayScheduler(config.ReplayFrom!, randomness, replayRecordings!);
                Core.Operations.RacingOperation.ResolveStackTraceHashes |= scheduler is SurwScheduler;
            }
            else
            {
                randomness = new ControlledRandom(masterRandom.Next());
                scheduler = scheduler == null ? config.CreateScheduler(randomness) : scheduler.NextIteration(randomness);
            }

            var recorder = new ScheduleRecorder();
            var verifier = config.IsReplay ? new ScheduleVerifier(replayRecordings!) : null;
            var observers = new List<IScheduleObserver> { recorder };
            if (verifier != null)
            {
                observers.Add(verifier);
            }
            if (coverage != null)
            {
                observers.Add(coverage);
            }

            var context = new RunContext(config, scheduler, randomness, observers, patience, lookout)
            {
                Verifier = verifier,
            };
            Exception? harnessError = null;
            var iterationThread = new Thread(() =>
            {
                byte local = 0;
                OwnStack.StartsBelow(ref local);
                try
                {
                    context.Start();
                    uncontrolled.Watch();
                    Try(body, context);
                    foreach (var action in cleanUp)
                    {
                        context.BeginCleanUp();
                        Try(action, context);
                    }
                    context.WaitForAllThreadsToFinish();
                    context.MainExit();
                }
                catch (Exception e)
                {
                    harnessError = e;
                }
                finally
                {
                    FrayRuntime.Uninstall(context);
                    FrayRuntime.CurrentThreadContext = null;
                }
            }, ControlledThreadLifecycle.StackSize)
            {
                IsBackground = true,
                Name = $"fray-iteration-{iteration}",
            };
            if (OperatingSystem.IsWindows() && Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            {
                // The code of a user interface does not work without.
                iterationThread.SetApartmentState(ApartmentState.STA);
            }
            // Not left to the thread itself: if it got to run only after the
            // timeout, it would replace the context of a later run.
            FrayRuntime.Install(context);
            lookout.Begin();
            iterationThread.Start();
            executedIterations = iteration + 1;

            bool hasEnded;
            try
            {
                hasEnded = lookout.WaitForEnd(iterationThread, context);
            }
            catch
            {
                LeaveBehind(context);
                throw;
            }
            if (!hasEnded)
            {
                LeaveBehind(context);
                var hang = new FrayInternalException(
                    $"Iteration {iteration} did not finish within {config.IterationTimeoutMs}ms. " +
                    "Either it takes more time than that, or a thread waits for something in code that Fray does not control.\n" +
                    uncontrolled.Explain(null) + (uncontrolled.HasThreads ? "" : UncontrolledCode.RewritingHint()));
                // Prefer a bug the engine already found over the watchdog error.
                bugFound = context.BugFound ?? hang;
                errorReport = (context.ErrorReport ?? "") + hang.Message + DumpThreads(context);
                failingSchedule = recorder.RecordingsAtError ?? recorder.CopyRecordings();
                break;
            }
            if (harnessError != null)
            {
                LeaveBehind(context);
                bugFound = new FrayInternalException($"Fray harness error: {harnessError}");
                errorReport = bugFound.Message;
                break;
            }

            replayDivergence ??= verifier?.Divergence;
            if (context.StepLimitReached)
            {
                abortedIterations++;
            }

            if (context.BugFound != null)
            {
                if (bugFound == null)
                {
                    bugFound = context.BugFound;
                    errorReport = context.ErrorReport;
                    var explanation = uncontrolled.Explain(errorReport);
                    isRejection = uncontrolled.IsRejection(bugFound);
                    if (isRejection || explanation != "")
                    {
                        errorReport = (isRejection ? "Fray cannot check this test. " : "This may be a false alarm. ") +
                            explanation + errorReport;
                    }
                    failingSchedule = recorder.RecordingsAtError ?? recorder.Recordings.ToList();
                    if (!config.IsReplay && config.ReportDirectory != null)
                    {
                        try
                        {
                            reportPath = SaveReport(config, context, scheduler, failingSchedule, errorReport, iteration);
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                        {
                            // The bug matters more.
                            errorReport += $"\nThe report could not be saved: {e.Message}\n";
                        }
                    }
                }
                if (!config.ExploreMode)
                {
                    break;
                }
            }
            else if (uncontrolled.HasThreads)
            {
                bugFound ??= new UncontrolledThreadException(
                    $"Fray cannot check this test. {uncontrolled}" +
                    "If these threads do not matter for the test, set AllowUncontrolledThreads to true.");
                errorReport ??= bugFound.Message;
                if (!config.ExploreMode)
                {
                    break;
                }
            }
        }

        return new FrayResult
        {
            BugFound = bugFound,
            Iterations = executedIterations,
            AbortedIterations = abortedIterations,
            Seed = config.IsReplay ? null : seed,
            ElapsedMilliseconds = stopwatch.ElapsedMilliseconds,
            ReportPath = reportPath,
            ErrorReport = errorReport,
            IsRejection = isRejection,
            FailingSchedule = failingSchedule,
            ReplayDivergence = replayDivergence,
            CoveredTimelines = coverage?.Coverage,
        };
    }

    private static void Try(Action code, RunContext context)
    {
        try
        {
            code();
        }
        catch (Exception e)
        {
            context.ReportFailure(e);
        }
    }

    /// <summary>The threads of an iteration that has not ended may never do so. The process has to end all the same.</summary>
    private static void LeaveBehind(RunContext context)
    {
        FrayRuntime.Uninstall(context);
        // Some may still be going on, and start others.
        for (var i = 0; i < context.RegisteredThreads.Count; i++)
        {
            context.RegisteredThreads[i].LetProcessEnd();
        }
    }

    /// <summary>
    /// Restores the scheduler of the failing iteration. Fed with the recorded
    /// random values it takes the same decisions again, and the engine's own
    /// draws (spurious wakeups, signal choice) stay aligned with them because
    /// both come from the same recorded sequence.
    /// </summary>
    private static IScheduler LoadReplayScheduler(string reportPath, IRandomness randomness,
        IReadOnlyList<ScheduleRecording> recordings)
    {
        var schedulePath = Path.Combine(reportPath, ScheduleFileName);
        return File.Exists(schedulePath)
            ? SchedulerSerialization.FromJson(File.ReadAllText(schedulePath)).NextIteration(randomness)
            : new ReplayScheduler(recordings);
    }

    private static string DumpThreads(RunContext context)
    {
        var lines = context.RunningThreads.Select(t => $"  {t}");
        return "Threads that have not ended:\n" + string.Join("\n", lines);
    }

    private static string SaveReport(FrayConfiguration config, RunContext context, IScheduler scheduler,
        IReadOnlyList<ScheduleRecording> failingSchedule, string? errorReport, int iteration)
    {
        var directory = Path.GetFullPath(Path.Combine(config.ReportDirectory!, $"recording_{iteration}"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, RecordingFileName), ScheduleRecordings.ToJson(failingSchedule));
        var randomSnapshot = context.RandomSnapshotAtError;
        if (randomSnapshot != null)
        {
            File.WriteAllText(Path.Combine(directory, RandomFileName), randomSnapshot.ToJson());
        }
        if (scheduler is not ReplayScheduler)
        {
            File.WriteAllText(Path.Combine(directory, ScheduleFileName), SchedulerSerialization.ToJson(scheduler));
        }
        File.WriteAllText(Path.Combine(directory, ErrorFileName),
            $"{errorReport}\nIteration: {iteration}\nStep: {context.Step}\n");
        return directory;
    }
}
