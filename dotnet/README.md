# Fray.NET

A C# port of [Fray](https://github.com/cmu-pasta/fray), the concurrency
testing framework for the JVM. Fray.NET runs multithreaded .NET code under a
deterministic, exploration-based scheduler: one controlled thread executes at
a time, every synchronization operation is a scheduling point, and a pluggable
scheduler decides which thread runs next. Failing schedules are recorded and
can be [replayed](#reports-and-replay).

```csharp
var result = FrayTestRunner.Run(() =>
{
    var counter = new FrayShared<int>(0);
    var t1 = FrayThread.StartNew(() => counter.Value = counter.Value + 1);
    var t2 = FrayThread.StartNew(() => counter.Value = counter.Value + 1);
    t1.Join();
    t2.Join();
    if (counter.Value != 2)
    {
        throw new InvalidOperationException($"Lost update: {counter.Value}");
    }
}, new FrayConfiguration { Iterations = 500, Seed = 42 });

result.ThrowIfBugFound(); // fails the test with the schedule that broke it
```

Or, with the xUnit integration (`Fray.Xunit`, the counterpart of the JVM
implementation's `fray-junit`):

```csharp
[FrayFact(Iterations = 500, Seed = 42, Scheduler = SchedulerKind.Pos)]
public void CounterHasNoLostUpdate()
{
    var counter = new FrayShared<int>(0);
    // ... create state inside the body: it runs once per explored schedule
}
```

The method has to be synchronous and return `void`; it may start controlled
async work and wait for it. A found bug fails the test with
`FrayBugFoundException`, carrying the engine's report, the failing schedule and
the seed. With `Seed` set to that value, the test fails in the same way again.

Fray.NET explores a different thread interleaving on every iteration and
stops at the first one that throws or deadlocks. An iteration that does not
come to an end is cut off, see [Endless loops](#endless-loops). The result
carries the failing schedule; `FrayConfiguration.Replay(path)` re-runs
it deterministically for debugging.

## Layout

```
dotnet/
  src/Fray/
    Core/                 engine: RunContext, ThreadContext, contexts, operations
    Core/Scheduling/      Random, FIFO, PCT, POS, SURW, Replay schedulers
    Core/Observers/       schedule recording, replay verification
    Core/Randomness/      recordable randomness for deterministic replay
    Primitives/           FrayThread, FrayMonitor, FrayLock, FraySemaphore, ...
    Interception/         shims targeted by the IL rewriter (ControlledMonitor, ...)
    FrayTestRunner.cs     iteration loop, report saving, replay
  src/Fray.Rewriter/      Mono.Cecil IL rewriter + `fray-rewrite` CLI
  src/Fray.Xunit/         [FrayFact] attribute: xUnit tests run under exploration
  tests/Fray.TargetCode/  plain multithreaded code (no Fray reference) for rewriter tests
  tests/Fray.Tests/       xUnit suite: known bugs found, correct code passes
```

## Mapping from the JVM implementation

| JVM Fray (`core/`, `runtime/`)                  | Fray.NET                                  |
| ----------------------------------------------- | ----------------------------------------- |
| `RunContext`                                     | `Fray.Core.RunContext`                    |
| `ThreadContext` + `Sync`                         | `Fray.Core.ThreadContext` (semaphore handoff) |
| `concurrency/context/*` (lock/signal/latch/...)  | `Fray.Core.Contexts.*`                    |
| `concurrency/operations/*`                       | `Fray.Core.Operations.*`                  |
| `scheduler/*` (Random, FIFO, PCT, POS, SURW, Replay) | `Fray.Core.Scheduling.*`             |
| `randomness/ControlledRandom`                    | `Fray.Core.Randomness.ControlledRandom`   |
| `observers/ScheduleRecorder` / `ScheduleVerifier`| `Fray.Core.Observers.*`                   |
| `TestRunner` / `Configuration`                   | `FrayTestRunner` / `FrayConfiguration`    |
| `org.pastalab.fray.runtime.Runtime` delegates    | `FrayRuntime` (ambient context + passthrough) |
| JUnit `@ConcurrencyTest` (fray-junit)            | `[FrayFact]` (Fray.Xunit)                 |

### Controlled primitives

| Java / .NET primitive                   | Controlled wrapper        |
| ---------------------------------------- | ------------------------- |
| `synchronized` / `Monitor`               | `FrayMonitor`             |
| `ReentrantLock` + `Condition`            | `FrayLock`, `FrayCondition` |
| `Semaphore`                              | `FraySemaphore`           |
| `CountDownLatch` / `CountdownEvent`      | `FrayCountdownEvent`      |
| `ReentrantReadWriteLock` / `ReaderWriterLockSlim` | `FrayReaderWriterLock` |
| `Thread`                                 | `FrayThread`              |
| `AtomicInteger`                          | `FrayAtomicInt32`         |
| volatile / racy shared field             | `FrayShared<T>`           |

Outside of a Fray run every wrapper falls through to the regular .NET
primitive, so the same code runs normally in production-style tests.

## Testing plain code with the IL rewriter

The JVM implementation instruments real concurrency primitives (Java agent +
JDK instrumentation + JVMTI) so arbitrary existing code can be tested.
Fray.NET provides the same capability through static IL rewriting with
Mono.Cecil, the approach proven by Microsoft Coyote:

```bash
dotnet run --project src/Fray.Rewriter -- MyCode.dll -o MyCode.fray.dll
```

The rewriter redirects calls into the `Fray.Interception` shims and inserts
scheduling points around memory accesses:

- `Monitor.Enter/Exit/TryEnter/Wait/Pulse/PulseAll` — including the
  `Monitor.Enter(object, ref bool)` pattern emitted by the C# `lock`
  statement — become `ControlledMonitor` calls
- `new Thread(...)`, `Start`, `Join`, `Interrupt`, `Sleep`, `Yield` become
  `ControlledThread` calls (the real `Thread` object is kept; its body is
  wrapped with the Fray lifecycle protocol)
- the task-parallel subset of `Task` becomes `ControlledTask`:
  `Task.Run(Action)` / `Task.Run<TResult>(Func<TResult>)` bodies execute on
  controlled carrier threads (user code keeps holding a real `Task`), and
  `Wait`, `Result`, `WaitAll`, `WhenAll`, `ContinueWith` (single-argument
  overloads), `IsCompleted` (a yield point, so spin loops make progress),
  `Task.Delay`, and `TaskCompletionSource` become model operations
- **`async`/`await` is controlled**: calls into the compiler-generated
  machinery (`AsyncTaskMethodBuilder` / `AsyncTaskMethodBuilder<T>` /
  `TaskAwaiter`) are redirected to `ControlledAsync`. The real builder and
  awaiter structs are kept — only their calls are intercepted, so all type
  signatures stay intact. `MoveNext` runs inline up to the first suspension
  exactly as in real .NET; at `AwaitUnsafeOnCompleted` the continuation
  becomes a controlled carrier thread that model-joins the awaited task and
  resumes the state machine, making every async method a schedulable unit of
  the exploration (`Task.Yield` resumptions included)
- **`async ValueTask` / `ValueTask<T>` are controlled** via
  `ControlledValueTask`: under control the value-task builder is forced onto
  its Task-backed slow path (materialized in place through the `ref`), after
  which the method participates in the same promise machinery; awaiting a
  ValueTask unwraps its backing object (completed → resume immediately,
  Task → model join), and `ValueTask<T>.Result` becomes a model join with
  ValueTask exception semantics. Uncontrolled code keeps the allocation-free
  fast path
- `Interlocked.*` becomes `ControlledInterlocked`; the synchronous surfaces
  of `SemaphoreSlim` (`Wait`/`Release`/`CurrentCount`) and
  `ManualResetEventSlim` (`Wait`/`Set`/`Reset`/`IsSet`) become model
  operations; an `async void` suspension is rejected loudly instead of
  escaping to the thread pool
- reads and writes of fields *declared in the rewritten assembly* get
  `MemoryHooks` scheduling points (disable with `--no-memory`), so plain
  `counter++` races are explored without any wrappers

The shims check whether the calling thread is controlled, so a rewritten
assembly still runs normally outside of Fray; `Fray.dll` just needs to be
resolvable. `tests/Fray.Tests/RewriterTests.cs` exercises the whole pipeline:
it rewrites `Fray.TargetCode` (plain `Thread`/`lock`/`Monitor`/`Interlocked`
code with no Fray reference), then verifies Fray finds its lost update and
its lock-inversion deadlock — and that its correct code passes and replays
deterministically.

Known rewriter limitations: accesses to fields of value types (structs) and
generic-typed field *stores* are not instrumented; `ldflda`-based access
(e.g. `ref` arguments) is covered only for the intercepted `Interlocked`
methods; constructors are not memory-instrumented. `async void`, custom
awaiters, `IValueTaskSource`-backed ValueTasks, `ConfigureAwait` awaiters
without an extractable task, and `ContinueWith` overloads taking options/
scheduler/token stay uncontrolled: waiting on (or resuming through) such a
task inside a Fray run fails fast with `NotSupportedException` instead of
stalling the exploration.

## Engine vs. instrumentation

The engine never knows which interception mode is in use: wrappers and
rewritten IL both funnel into the same `RunContext` operations. The previous
proof-of-concept in this repository explored runtime interception via the CLR
Profiling API (`ICorProfiler`); that remains an option for attach-time
instrumentation, but static rewriting covers the testing workflow without
native code.

## Packages

`dotnet pack` produces three packages (CI uploads them as artifacts):
`FrayNet` (engine + primitives + interception shims), `FrayNet.Rewriter`
(the `fray-rewrite` dotnet tool), and `FrayNet.Xunit` (`[FrayFact]`).

Intentionally not ported: `StampedLock` and `LockSupport.park/unpark` (JVM
idioms with no BCL counterpart — .NET code uses reader-writer locks and
events, which are covered), NIO/selector support, and the RMI/MCP/IDE
integrations. `async void`, custom awaiters, and `IValueTaskSource`
backings are rejected loudly under control.

## Building and testing

```bash
cd dotnet
dotnet test
```

Timed operations are deterministic by default (`IgnoreTimedBlock`: timeouts
fire only when nothing else can run). With `IgnoreTimedBlock = false` and
`VirtualClock = true`, a virtual clock advances to the earliest deadline
instead of sleeping, so relative timeout ordering (`Sleep(50)` before
`Sleep(100)`) is preserved deterministically without wall-clock cost.

With `TrackTimelineCoverage` enabled, the runner counts distinct
thread-ordering behaviors across iterations (upstream's timeline coverage):
racing operations are identified by their call sites, and
`FrayResult.CoveredTimelines` reports how many distinct per-thread
event/pair states the exploration reached — useful for judging whether more
iterations still find new behavior.

Two deliberate semantic differences from the JVM implementation follow .NET.
Monitor acquisition (`Monitor.Enter`, the C# `lock` statement,
`FrayMonitor.Enter`) is modeled as *interruptible*, because .NET's
`Monitor.Enter` responds to `Thread.Interrupt` — unlike Java's `synchronized`.
And a thread that holds only the read lock of a `FrayReaderWriterLock` gets a
`LockRecursionException` when it asks for the write lock, as with
`ReaderWriterLockSlim`.

The suite checks both directions: seeded explorations *find*
known bugs (lost updates, ABBA deadlocks, lost wakeups, `if`-instead-of-
`while` wait conditions, over-wide semaphores, check-then-act CAS races —
in wrapper-based and in rewritten plain code) and correct implementations
pass hundreds of iterations without false positives, also when they leave
background threads behind. Replay tests verify for every scheduler and many
seeds that a saved failing schedule reproduces the identical bug, and that
seeded runs are deterministic.

## Endless loops

An iteration that takes more than `MaxScheduledSteps` steps (100,000 by
default) is cut off, because it is probably stuck in an endless loop:

- `[FrayFact]` with the default `Random` scheduler fails and shows where the
  loop is. `Random` lets every thread run sooner or later, so a correct
  spin-wait ends long before the limit.
- The limit proves nothing with a scheduler that can starve the thread a
  spin-wait is waiting for (FIFO always does, PCT and POS sometimes), nor while
  a thread waits for a timeout: timeouts only elapse once no other thread can
  run, so a loop that runs until then never ends. In these cases `[FrayFact]`
  only fails if no iteration finished; otherwise the test output says how many
  were cut off.
- `FrayTestRunner.Run` counts such iterations in `FrayResult.AbortedIterations`,
  and with `ReportLivelocks` it reports them like `[FrayFact]` does.

If the test simply needs more steps, raise the limit. If it uses `Thread.Sleep`
to give a background loop time to work, run it through `FrayTestRunner.Run` with
`SleepAsYield`.

## Reports and replay

With `ReportDirectory` set, the first failing iteration writes:

- `recording.json` — every scheduling decision up to the bug
- `random.json` — all random values drawn, by the scheduler as well as by the
  engine itself (spurious wakeups, signal choice)
- `schedule.json` — the scheduler and its state
- `error.txt` — the failure and the blocked-thread dump

`FrayConfiguration.Replay(reportPath)` restores the saved scheduler and feeds
it the recorded random values, so that it takes the same decisions again. Every
step is compared with the recording; if the execution takes a different path or
ends early, `FrayResult.ReplayDivergence` says where. Without a `schedule.json`,
a `ReplayScheduler` follows the recording instead.

`[FrayFact]` has the properties `ReportDirectory`, below which every test gets
its own folder, and `Replay`. A replay that diverges fails the test, because it
cannot tell whether the bug is gone.

Two things to know when a replay diverges:

- The report does not contain the configuration. Set the options that influence
  the execution (such as `AllowSpuriousWakeups` or `IgnoreTimedBlock`) to the
  same values as in the failing run.
- Code that initializes static fields on first use takes extra steps the first
  time it runs in a process. The compiler generates such a field for a method
  group like `new Thread(StaticMethod)`. A failure of rewritten code that was
  found in a later iteration can therefore diverge when it is replayed in a new
  process. Setting `Seed` instead avoids that, because it starts over with the
  first iteration.
