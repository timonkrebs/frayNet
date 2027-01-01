# Fray.NET

A C# port of [Fray](https://github.com/cmu-pasta/fray), the concurrency
testing framework for the JVM. Fray.NET runs multithreaded .NET code under a
deterministic, exploration-based scheduler: one controlled thread executes at
a time, every synchronization operation is a scheduling point, and a pluggable
scheduler decides which thread runs next. Failing schedules are recorded and
can be [replayed](#reports-and-replay), also on another machine. It supports
.NET 8, 10 and 11 on Linux, Windows and macOS.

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
[FrayFact(Iterations = 500, Seed = 42)]
public void CounterHasNoLostUpdate()
{
    var counter = new FrayShared<int>(0);
    // ... this runs once per explored schedule
}
```

These examples use Fray's own primitives. Code with plain threads, locks, tasks and
fields has to be [rewritten](#testing-plain-code-with-the-il-rewriter) first, which
the build can do, so that Fray gets to see them.

The test can also be an `async` method, or an `async` lambda for `FrayTestRunner.Run`. When it
is over, Fray cuts off the threads and async methods that are still running, so it finds no
bugs in the rest of them. With `FrayTestRunner.Run`, `AbortThreadsAfterMainExit = false` lets
them run to their end.

A found bug fails the test with
`FrayBugFoundException`, carrying the engine's report, the failing schedule and
the seed. With `Seed` set to that value, the test fails in the same way again.
A test also fails if its code runs on threads that Fray does not control, because
Fray finds nothing there. The usual reason is an assembly that was not rewritten.

Fray.NET explores a different thread interleaving on every iteration and
stops at the first one that throws or deadlocks. An iteration that does not
come to an end is cut off, see [Endless loops](#endless-loops). The result
carries the failing schedule; `FrayConfiguration.Replay(path)` re-runs
it deterministically for debugging.

The scheduler decides which thread goes on. The default one, `Pos`, draws a random priority
for the next step of every thread, and a new one whenever somebody else uses the same object
before. So now and then, a thread has to wait for a long time while the others go ahead,
which is what many bugs need. `Random` picks any of the threads at every step instead, so
they all get on at about the same speed: if a thread starts a hundred steps after another
one, it hardly ever catches up with it. Long tests also need more than the default of 100
iterations: `[FrayFact(Iterations = 1000)]`.

## Tests with xUnit

`[FrayFact]` and `[FrayTheory]` take the place of `[Fact]` and `[Theory]` of xUnit v2:

```csharp
public class TransferTests : IAsyncLifetime
{
    private readonly Bank _bank = new(); // your class, with plain locks and tasks

    public Task InitializeAsync() => _bank.OpenAccountsAsync("Anna", "Ben");

    public Task DisposeAsync() => _bank.CloseAsync();

    [FrayTheory(Iterations = 500)]
    [InlineData(10)]
    [InlineData(100)]
    public async Task NoMoneyGetsLost(int amount)
    {
        var total = _bank.Total;
        await Task.WhenAll(
            _bank.TransferAsync("Anna", "Ben", amount),
            _bank.TransferAsync("Ben", "Anna", amount));
        Assert.Equal(total, _bank.Total);
    }
}
```

Every iteration does everything that xUnit does for a test. So none of them sees what an
earlier one has done to the fields of the class, and Fray also finds the bugs that a
constructor or `Dispose` has:

- The iteration has its own instance of the test class. The constructor, `IAsyncLifetime`,
  every `BeforeAfterTestAttribute` and `Dispose` run each time, also after a failure.
  If a thread that was cut off still holds something that the clean-up needs, Fray gives up
  this step and goes on with the next one.
- It also has its own arguments. Fray copies what xUnit can serialize, and gets everything
  else from the `[MemberData]` or `[ClassData]` once more. They have to create new objects for
  that: those of a static field stay the same.
- Fixtures and static fields are the same for all iterations. What the test changes there
  has to be put back, or the next iteration begins with something else.

A test can return `void`, a `Task` or a `ValueTask`, but it cannot be `async void`. Some
things are different from xUnit:

- `Timeout` limits the real time of a single iteration, which is a minute by default.
- The output of a test is that of its last iteration, which is the one that has failed.
- There is no `SynchronizationContext`, so code can go on after an `await` while other code of
  the test is running, as in an application. xUnit v2 has one.
- xUnit waits for `async void` methods that the test has called. Fray cuts them off at the end.

With other test frameworks, such as NUnit, MSTest and xUnit v3, let a normal test call Fray:

```csharp
[Test]
public void NoMoneyGetsLost() => FrayTestRunner.Run(async () =>
{
    var bank = new Bank();
    // ...
}).ThrowIfBugFound();
```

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
  src/Fray.Xunit/         [FrayFact] and [FrayTheory]: xUnit tests run under exploration
  tests/Fray.TargetCode/  plain multithreaded code (no Fray reference) for rewriter tests
  tests/Fray.XunitTargets/ xUnit tests that have to do the same with and without Fray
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
| JUnit `@ConcurrencyTest` (fray-junit)            | `[FrayFact]`, `[FrayTheory]` (Fray.Xunit) |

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
Mono.Cecil, the approach proven by Microsoft Coyote. Plain threads, locks, tasks
and fields are only controlled in assemblies that were rewritten.

The tool for this is `fray-rewrite`. Install it in the directory of your
solution (see [Packages](#packages)). It runs on .NET 8 and all later versions:

```bash
dotnet new tool-manifest
dotnet tool install FrayNet.Rewriter # later, on other machines: dotnet tool restore
```

Then let the test project run it after every build:

```xml
<Target Name="RewriteForFray" AfterTargets="CopyFilesToOutputDirectory">
  <Exec Command="dotnet fray-rewrite --in-place ." WorkingDirectory="$(OutDir)" UseUtf8Encoding="Always" />
</Target>
```

This rewrites the copies of the test project and of all projects it uses in the
output directory of the tests. Packages and the output of the other projects stay
as they are. `UseUtf8Encoding` only matters on Windows, for warnings about files with
an umlaut in their path, for example.

Fray needs .NET 8 or later. If the tests also run on .NET Framework, for example, add
`Condition="'$(TargetFramework)' != 'net48'"` to this target and to the reference to
`FrayNet.Xunit`.

The tests, and the code they test, can then use plain .NET:

```csharp
[FrayFact]
public void NeverSellsTooMuch()
{
    var stock = new Stock(1); // your class, with a plain lock and plain fields
    var first = new Thread(() => stock.TakeOne());
    var second = new Thread(() => stock.TakeOne());
    first.Start();
    second.Start();
    first.Join();
    second.Join();
    Assert.Equal(0, stock.Count);
}
```

### What Fray does not control

`fray-rewrite` lists the concurrency APIs it does not support, with file and line.
They appear as warnings of the build:

| Warning | Meaning |
| ------- | ------- |
| `FRAY001` | Blocks for real or runs code on other threads, such as `AsParallel`, `BackgroundWorker` or `Dispatcher.Invoke`. Tests that use it can take long, fail for no reason or miss bugs. |
| `FRAY002` | Works, but Fray does not switch threads there, such as `IAsyncResult.IsCompleted`. Bugs around it can be missed, and a loop that waits for a change can take long. |
| `FRAY003` | One of your assemblies is used but has not been rewritten. This only happens if you name single assemblies instead of a directory. Or the tests use the `TestServer` of ASP.NET Core without [rewriting](#tasks-of-libraries) it. |

To turn one off, add it to `NoWarn` in the test project. To let it fail the build,
add it to `MSBuildWarningsAsErrors`.

The `runtime-async` feature of .NET 11 has to stay off: Fray cannot control async
methods that are compiled with it, and reports them as `AsyncHelpers`.

At run time, a test fails if any of its code runs on a thread that Fray does not
control, and names your assemblies that were not rewritten. Set
`AllowUncontrolledThreads` if such threads do not matter for the test, for
example the one of a logger. Fray cannot notice such a thread if a library hides the
`ExecutionContext` of the test from it, like `ThreadPool.UnsafeQueueUserWorkItem` does.

Fray does not notice signals from such threads, for example when a callback of a
library sets an event or cancels a `CancellationTokenSource`. A test that waits for one
fails with a deadlock, and a wait with a timeout gives up at once. Every report of a bug
therefore names the APIs of `FRAY001` that the test has used before: the bug may be a
false alarm. Waiting for the *locks* and the *tasks* of a library works, see below.

One mistake stays unnoticed: if the test only starts `FrayThread`s and
`fray-rewrite` never runs, Fray cannot tell that the tested library uses plain
locks. It then treats every call into the library as a single step, and the test
passes although the library may contain bugs.

### Locks of libraries

Packages do not have to be rewritten if they use locks. A dependency injection container,
for example, holds one while it calls your code to create a singleton. If another thread
asks for that singleton meanwhile, it really has to wait, and Fray cannot know for what. But
it notices that this thread does not get on, and lets the others go on without it. As soon
as the thread gets on, it waits for its next turn.

The same goes for everything else that a thread waits for in code that Fray does not
control, such as an event or a static constructor of a library, or a `ReaderWriterLock`
in your own code.

- This takes some milliseconds every time, or up to half a second if the library waits in a
  loop without a pause. The test is faster if you rewrite the library as well, and then it
  also finds bugs in there:

  ```xml
  <Exec Command="dotnet fray-rewrite --in-place . Microsoft.Extensions.DependencyInjection.dll" WorkingDirectory="$(OutDir)" />
  ```

- If nobody gets on anymore, the test fails with a deadlock. That takes up to 15 seconds if it
  looks like a lock. Otherwise, the library may only be slow, so Fray waits until the time
  for the iteration is almost over (`IterationTimeoutMs`, a minute by default).
- Timeouts in the library take as long as in reality. Before one of the test elapses, Fray
  really waits up to ten times as long for threads like these, but not for more than
  5 seconds in one iteration, and less if that has been in vain before.
- A replay lets the others go on at the same places, no matter whether the library is
  faster or slower.

### Tasks of libraries

Packages and .NET itself do not have to be rewritten for a test to wait for their
tasks, either: `HttpClient`, `File`, streams, sockets, `JsonSerializer` or
`await Assert.ThrowsAsync(...)`, for example. Value tasks, async streams and awaiters work
as well.

- If your code completes the task, everything stays under Fray's control. That goes for an
  `HttpClient` whose `HttpMessageHandler` belongs to the test, for example, or for a `Pipe`
  that it writes to: the client goes on where the handler ends, like in .NET, and the
  reader on a thread of its own.
- Otherwise the task depends on something that takes real time, such as a disk. Fray lets
  other threads go on in the meantime, for a different number of steps in every
  iteration, and lets the test notice at some point that the task has completed. If all
  threads have to wait, Fray does so as well, before any of its own [time](#time)
  passes. After 5 seconds it gives up: a timeout elapses, or the test fails
  with a deadlock whose report names the task.
- If a library passes a token on to your code that it cancels after some time, as an
  `HttpClient` does because of its `Timeout`, that happens in Fray's time. Timeouts that you
  cannot see take real time. While a library with such a timeout waits for your code,
  every timeout of the test elapses first, no matter how long it is.

Some things to keep in mind:

- Files and the network make a test slower. A task that never completes costs most, such as
  that of a server without clients: once the test waits for it, every timeout can take as
  long as in reality, up to 5 seconds, and that in every iteration.
- If a library is done before its method returns, Fray takes the method for one that never has
  to wait. .NET 11 often reads small files that fast, above all on a busy machine. Bugs that
  need a slow disk then take more iterations to find.
- A replay is only exact if files and the network do the same again, no matter how
  fast. Every iteration should use files of its own, or leave them like it has found them.
- Code of your own that a library calls on one of its own threads is not controlled, and
  makes the test fail as described above. An example is what a library like Polly repeats
  after a delay. Rewriting the library as well can help: for Polly, add `Polly.Core.dll` to
  the command above.
- The `TestServer` of ASP.NET Core calls the handlers of requests like that as well, but
  Fray cannot notice it. It then finds bugs in them only by chance, and cannot replay them.
  So add `Microsoft.AspNetCore.TestHost.dll` to the command above. These tests are long, so
  they also need more iterations. A `WebApplicationFactory` starts your program on one more
  thread, so tests that use it fail as described above.
- An `IValueTaskSource`, an awaiter or an async method of an assembly of *yours* that was
  not rewritten fails with a `NotSupportedException`: Fray would miss the bugs in there.

### What the rewriter changes

The rewriter redirects calls into the `Fray.Interception` shims and inserts
scheduling points around memory accesses:

- `Monitor.Enter/Exit/TryEnter/IsEntered/Wait/Pulse/PulseAll` — including the
  `Monitor.Enter(object, ref bool)` pattern emitted by the C# `lock`
  statement — become `ControlledMonitor` calls
- `System.Threading.Lock` becomes `ControlledLock`, on .NET 10 and later: the
  `lock` statement, `EnterScope`, `Enter`, `TryEnter`, `Exit` and
  `IsHeldByCurrentThread`
- `new Thread(...)`, `Start`, `Join`, `Interrupt`, `Sleep`, `Yield`, `IsAlive`,
  `ThreadState` become `ControlledThread` calls (the real `Thread` object is kept; its body is
  wrapped with the Fray lifecycle protocol)
- tasks stay real: .NET decides when they run, how they end, and what happens
  then. Instead of the thread pool, Fray runs each of them on a controlled thread of
  its own. That covers all overloads of `Task.Run`, `Task.Factory.StartNew`,
  `new Task(...)`, `Start`, `RunSynchronously` and `ContinueWith`, with children that
  are attached to their parents, and `ThreadPool.QueueUserWorkItem`.
  `Wait`, `WaitAsync`, `Result`, `GetAwaiter().GetResult()`, `WaitAll`, `WaitAny`,
  `WhenAll`, `WhenAny`, `WhenEach`, `Unwrap`, `Task.Delay` and `TaskCompletionSource`
  become model operations, and so do `IsCompleted`, `Status` and the like, so that a loop
  can wait for a change
- a `TaskScheduler` or `SynchronizationContext` that you implement yourself works
  like in .NET once its code is rewritten: async code that was started there also
  continues there. `SynchronizationContext.Post` itself, which uses the thread pool, runs
  its callback on a controlled thread. `ConcurrentExclusiveSchedulerPair` works as well,
  except for `Complete` and `Completion`
- `CancellationTokenSource`, `CancellationToken` and `CancellationTokenRegistration`
  stay real: canceling a source runs the callbacks right there. Fray adds the
  scheduling points, lets `CancelAfter` elapse in its own [time](#time), runs the
  callbacks of `CancelAsync` on a controlled thread, and makes whoever disposes a
  registration wait for a callback that is just running. A canceled token ends the
  waits above, and those for the events and semaphores below
- `Timer`, `System.Timers.Timer` and `PeriodicTimer` tick in Fray's own
  [time](#time), and every callback runs on a controlled thread of its own. As in .NET,
  a callback can overlap with the next one, start after somebody has stopped the timer,
  and still be running after `Dispose`. That covers every way to dispose a timer, and the
  timers of a `TimeProvider` as well. .NET swallows whatever an `Elapsed` handler throws,
  unless the handler is `async void`
- **`async`/`await` is controlled**: calls into the compiler-generated
  machinery (`AsyncTaskMethodBuilder` / `AsyncTaskMethodBuilder<T>` /
  `TaskAwaiter`) are redirected to `ControlledAsync`. The real builder and
  awaiter structs are kept — only their calls are intercepted, so all type
  signatures stay intact. `MoveNext` runs inline up to the first suspension
  exactly as in real .NET, and the rest of the method [goes on where it does in
  .NET](#where-async-code-goes-on). Where that would be the thread pool, it gets a
  controlled thread of its own. Exceptions of an `async void`
  method go to the `SynchronizationContext` of its caller or fail the test, because they
  end the process in reality
- **`async ValueTask` / `ValueTask<T>` are controlled** via
  `ControlledValueTask`: under control the value-task builder is forced onto
  its Task-backed slow path (materialized in place through the `ref`), after
  which the method participates in the same promise machinery; awaiting a
  ValueTask unwraps its backing object (completed → go on immediately,
  Task → wait for it), and `ValueTask<T>.Result` becomes a model join with
  ValueTask exception semantics. Uncontrolled code keeps the allocation-free
  fast path
- async streams work like async methods: async iterators, `await foreach` with
  `WithCancellation` and `ConfigureAwait`, `await using` and `ToBlockingEnumerable`. The
  methods of `System.Linq.AsyncEnumerable`, and of the older package `System.Linq.Async`
  except for `ToEnumerable`, do not have to be rewritten, because they never use a thread
  of their own
- two loops that one thread starts over the same async iterator can get in each other's
  way in .NET itself: C# uses the object of the first one again as soon as it has reached
  its end, even if it is not over yet. Fray finds that, usually as a
  `NotSupportedException` or an `InvalidOperationException` of the iterator. Call the
  method once for each loop
- an `IValueTaskSource` or an awaiter that you implement yourself decides, as in .NET,
  when and where the code goes on. If it uses `ManualResetValueTaskSourceCore`, that
  does the same as in .NET, with a controlled thread instead of one of the thread pool
- `Interlocked` becomes `ControlledInterlocked`, with every overload of .NET 8 and 10,
  such as those for `bool` and enums. That includes subscriptions to an event, which
  the compiler implements with `CompareExchange`
- `SemaphoreSlim` (`Wait`/`WaitAsync`/`Release`/`CurrentCount`) and
  `ManualResetEventSlim` (`Wait`/`Set`/`Reset`/`IsSet`) become model operations
- `Mutex`, `AutoResetEvent`, `ManualResetEvent`, `EventWaitHandle` and `Semaphore`
  become model operations as well, together with `WaitAny`, `WaitAll` and
  `SignalAndWait`. A mutex with a name is shared within the test, but not with
  other processes. Who can open it, whether it can be part of a `WaitAll` and what
  becomes of it if its owner ends without releasing it depends on the operating system
  and the version, exactly as in .NET. Events and semaphores with a name are not supported
- `CountdownEvent`, `Barrier` and `ReaderWriterLockSlim` become model operations, too.
  That includes what hardly ever happens in reality: if more threads use a barrier than
  it has participants, for example, one of them can fail
- `BlockingCollection` and channels of every kind: a real one keeps the items, but
  whoever waits for an item, or for room, does so in the model. That includes the
  methods for several collections, like `TakeFromAny`, and loops over
  `GetConsumingEnumerable` and `ReadAllAsync`
- `Parallel.For`, `ForEach`, `Invoke`, `ForAsync` and `ForEachAsync` run on controlled
  threads and distribute the iterations among them like .NET, also with
  `Partitioner.Create`. In .NET, the number of threads depends on the machine. Fray
  plans with two to four processors, chosen at random for every iteration of the test,
  so that a test does the same everywhere. As in .NET, more threads join if the others
  are waiting, unless `MaxDegreeOfParallelism` forbids it
- `Lazy` and `LazyInitializer` create their values as in .NET, in every mode. A
  thread that needs a value while another one creates it waits in the model
- reads and writes of fields, array elements and other shared memory get
  `MemoryHooks` scheduling points, so plain `counter++` races are explored without
  any wrappers (see [below](#memory-accesses))
- calls on collections get `CollectionHooks` scheduling points, which also find out
  whether two threads use a collection at the same time that is not thread-safe (see
  [below](#collections)). `GetOrAdd` and `AddOrUpdate` of a `ConcurrentDictionary` run
  your code like .NET does: without a lock, so another thread can be faster
- calls on a `StringBuilder`, a `Random`, a stream, or a reader or writer get
  `UnsafeObjectHooks` for the same reason (see [below](#stringbuilder-random-and-streams))
- random numbers without a seed come from Fray, so that a replay gets the same ones
  again (see [below](#random-numbers))
- `DateTime.UtcNow`, `Stopwatch` and the other clocks show Fray's own [time](#time). The
  rewriter also finds the loops that run until a certain time, so that they do not need
  thousands of rounds
- `SpinWait` and `Thread.SpinWait` let other threads run
- release builds run without optimizations, like debug builds: Fray recognizes
  places in the code by their stack traces, where inlined methods would be missing
- static constructors are marked, because the runtime blocks every other thread
  that needs the type while one runs: Fray does not switch threads in there unless
  the thread has to wait itself. The same goes for methods like `Equals` and
  `ToString` if whoever calls them may hold a lock
- a `catch` block for all exceptions does not get the one that Fray ends a thread with,
  for example because the test is over. Otherwise, a background loop that logs every
  exception and goes on would never end

Methods that are passed on as delegates, such as `new Thread(resetEvent.Set)`, are
redirected as well.

The shims check whether the calling thread is controlled, so a rewritten
assembly still runs normally outside of Fray; `Fray.dll` just needs to be
resolvable. `tests/Fray.Tests/RewriterTests.cs` exercises the whole pipeline:
it rewrites `Fray.TargetCode` (plain `Thread`/`lock`/`Monitor`/`Interlocked`
code with no Fray reference), then verifies Fray finds its lost update and
its lock-inversion deadlock — and that its correct code passes and replays
deterministically.

`WaitAny` and `WaitAll` with a handle that Fray does not control, such as
`SemaphoreSlim.AvailableWaitHandle`, next to one that it does, fail with a
`NotSupportedException` instead of stalling the exploration. If the test catches the
exception, or .NET does, as in a `System.Timers.Timer`, the report of a bug still names it.

### Where async code goes on

When a task completes, .NET often runs the code that awaits it right there, before
`SetResult` returns, for example, or at the end of another async method. Rewritten code
does the same, so a test finds the bugs that come from that:

```csharp
lock (_gate)
{
    _next.SetResult(item); // The consumer goes on here, while this thread holds the lock.
}
```

If the consumer waits for something that another thread only does with the same lock, the
test fails with a deadlock. `TaskCreationOptions.RunContinuationsAsynchronously` helps:
then the consumer always goes on elsewhere. Fray also knows the other rules of .NET 8, 10
and 11:

- If several methods await the same task, only the first one goes on there. The others
  get threads of their own, and so does a method after `Task.Yield()`, or if the task
  completes just before the method begins to wait.
- A method goes back to the `SynchronizationContext` or `TaskScheduler` where it has
  begun to wait, unless it uses `ConfigureAwait(false)`.
- A `SemaphoreSlim` never runs the code that waits for it, and neither does whoever
  cancels a `Task.Delay`. A channel only does so with `AllowSynchronousContinuations`,
  and then usually only for its readers.
- For a value task with a source of its own, such as that of an async iterator, it does
  not matter in which context the source completes.

There are two differences. If more than 100 methods go on within each other, the next
one gets a thread of its own, whereas .NET waits until the stack is almost full. And if a
library completes a task in another way than at the end of an async method, for example
with a `TaskCompletionSource`, the test usually goes on elsewhere, because the library may
hold a lock that Fray does not know.

### Memory accesses

Fray can switch threads before every access to memory that threads may share:

- fields of classes and structs, also if they are generic or belong to another project
- elements of arrays
- what `ref` parameters, `Span<T>`, `Memory<T>` and pointers refer to

What only a single thread can access is left out: local variables that no lambda uses,
arrays, collections, streams and the like that never leave the method that creates them,
and new objects until their constructor passes them on.

Each of these accesses is a step. A test that works through large shared arrays or
collections therefore takes longer, and may need a higher
[`MaxScheduledSteps`](#endless-loops). `--no-memory` leaves out the accesses to memory
and the calls on collections and other objects that are not thread-safe.

### Collections

Fray can also switch threads before every call that uses a collection of .NET, or an
array as a whole: `list.Add(1)`, `dictionary[key]`, each step of a `foreach` loop,
`list.Where(...).ToList()` or `string.Join(", ", list)`. The call itself is a single
step, because .NET is not rewritten.

Most collections are not thread-safe. A test therefore fails if two threads can use the
same one at the same time and at least one of them changes it. The report shows where
both of them are:

```
Two threads use the same List<string> at the same time, although it is not thread-safe:
one calls List<string>.Add, and the other one calls List<string>.GetEnumerator.
```

The same goes for a channel that was created with `SingleReader = true`, if two threads
can read from it at the same time.

Fray does not complain about what works in .NET nevertheless:

- Several threads may read a collection, and ask for its `Count` while another one
  changes it.
- They may assign elements of a list, and values for keys that a `Dictionary`,
  `SortedDictionary` or `SortedList` already contains, as long as nobody adds or removes
  anything.
- They may read a `Hashtable` or a `BitArray` while a single thread changes it.
- They may do anything with concurrent and immutable collections, and with what
  methods like `Hashtable.Synchronized` return.

If such calls do not matter for a test, set `AllowCollectionRaces`: Fray then runs one
after the other. `[FrayFact]` has this property, too.

### StringBuilder, Random and streams

The same goes for a `StringBuilder`, a `Random`, a stream such as `MemoryStream` or
`FileStream`, and a reader or writer such as `StreamReader` or `StringWriter`. Each call
is a step, and a test fails if two threads can get in each other's way:

```
Two threads use the same StringBuilder at the same time, although it is not thread-safe:
one calls StringBuilder.Append, and the other one calls StringBuilder.ToString.
```

Fray does not complain about what works in .NET nevertheless:

- Several threads may read a `StringBuilder`, and replace different characters of it.
- They may use `Random.Shared`, and what `Stream.Synchronized`, `TextReader.Synchronized`
  and `TextWriter.Synchronized` return, such as `Console.Out`.
- One of them may read from a connection, such as a `NetworkStream`, an `SslStream` or a
  pipe, while another one writes to it.
- They may ask for the `Length` and `Position` of a `MemoryStream` at any time, and copy
  its content as long as nobody writes to it.
- They may call the async methods of a `FileStream`, `BufferedStream` or `CryptoStream`,
  which wait for each other. The other methods do not.

A class that is derived from one of these may use a lock, for example. Fray looks into the
methods that it overrides. If it belongs to a library that was not rewritten, Fray cannot do
that, and does not complain about them.

What threads print only matters if the test redirects the console, for example with
`Console.SetOut(new StringWriter())`. `Console.Write` is a step as well then. All tests
share the console, so those that redirect it must not run at the same time: put them into
the same `[Collection]`.

A reader or writer uses the stream behind it, so another thread must not use that at the
same time. Fray knows that a `StreamWriter` writes to its stream when you call `Flush` or
`Dispose`, or after each call if `AutoFlush` is set, but not that its buffer is full. And a
`StreamReader` reads from its stream if there is nothing left in its buffer, but Fray does
not know whether the rest is enough.

`AllowCollectionRaces` permits these calls as well.

### Races that can be missed

`fray-rewrite` does not report any of these:

- Whatever happens within .NET is a single step, such as `Array.Copy`. Fray only knows
  whether others can get in the way of that for collections, and for a `StringBuilder`, a
  `Random`, streams, readers and writers. It does not notice that two threads use the same
  `HashAlgorithm`, `XmlWriter` or `Utf8JsonWriter`, for example.
- Assigning an element of a list makes a `foreach` loop of another thread fail, but Fray
  does not find that out if the loop is within .NET, as in `string.Join(", ", list)`.
- If you pass a collection or a stream to a library that was not rewritten, Fray does not
  know that the library uses it. The same goes for what an object of .NET does with a
  stream later on, such as a `ZipArchive`, and for collections that a lambda returns to
  .NET, as in `orders.SelectMany(order => order.Items).ToList()`.
- `Equals`, `GetHashCode`, `Compare`, `CompareTo`, `ToString` and `TryFormat` are a
  single step as well if whoever calls them may hold a lock. That goes for the keys of
  a `ConcurrentDictionary`, for `Console.WriteLine(item)` and for calls by libraries. So
  are the methods of a writer of yours that is behind `Console.Out`, or behind the result
  of `TextWriter.Synchronized`.
- Copying a struct is a single step. In reality, another thread can see a mixture of
  the old and the new value. In a 32-bit process, that goes for a `long` and a `double`
  as well.
- All threads see at once what one of them writes. Fray does not notice that a
  `volatile` is missing. In reality, that is more likely to cause trouble on ARM
  processors, such as those of current Macs, than on others.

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
(the `fray-rewrite` dotnet tool), and `FrayNet.Xunit` (`[FrayFact]` and `[FrayTheory]`).
To use them, add the directory with the packages as a package source:

```bash
dotnet pack -c Release -o "$HOME/fray-packages"
dotnet nuget add source "$HOME/fray-packages" --name fray
```

On Windows, these commands need PowerShell. Use the same version of all three packages.

Intentionally not ported: `StampedLock` and `LockSupport.park/unpark` (JVM
idioms with no BCL counterpart — .NET code uses reader-writer locks and
events, which are covered), NIO/selector support, and the RMI/MCP/IDE
integrations.

## Building and testing

Building needs the SDK of .NET 10 or later:

```bash
cd dotnet
dotnet test
```

This runs the tests on every supported version of .NET that the SDK can build for,
so all of them have to be installed. `dotnet test --framework net10.0` runs them on
a single one. `tests/readme.sh net10.0` does what this file says about
[rewriting](#testing-plain-code-with-the-il-rewriter) and [packages](#packages) in an
empty directory. CI runs both on Linux, Windows and macOS, also on Windows for ARM and
in 32-bit processes.

With `TrackTimelineCoverage` enabled, the runner counts distinct
thread-ordering behaviors across iterations (upstream's timeline coverage):
racing operations are identified by their call sites, and
`FrayResult.CoveredTimelines` reports how many distinct per-thread
event/pair states the exploration reached — useful for judging whether more
iterations still find new behavior.

Three deliberate semantic differences from the JVM implementation follow .NET.
Monitor acquisition (`Monitor.Enter`, the C# `lock` statement,
`FrayMonitor.Enter`) is modeled as *interruptible*, because .NET's
`Monitor.Enter` responds to `Thread.Interrupt` — unlike Java's `synchronized`.
An interrupt that comes after the signal or the timeout usually ends the next wait, not
this one. But as in .NET, the thread can still notice it first, and Fray tries both: as
long as the thread has only just decided to wait, with everything that is based on
`Monitor.Wait` (such as `SemaphoreSlim` or `Task.Wait`, where the thread needs a lock to
go on), and with `WaitHandle.WaitAll` on Windows. And a thread that holds only the read
lock of a `FrayReaderWriterLock` gets a `LockRecursionException` when it asks for the
write lock, as with `ReaderWriterLockSlim`.

Where versions of .NET differ, Fray does what the version does that runs the tests.
Since .NET 11, for example, an interrupt no longer ends a `Thread.Join`, except on
Windows.

The suite checks both directions: seeded explorations *find*
known bugs (lost updates, ABBA deadlocks, lost wakeups, `if`-instead-of-
`while` wait conditions, over-wide semaphores, check-then-act CAS races —
in wrapper-based and in rewritten plain code) and correct implementations
pass hundreds of iterations without false positives, also when they leave
background threads behind. Replay tests verify for every scheduler and many
seeds that a saved failing schedule reproduces the identical bug, and that
seeded runs are deterministic.

## Time

Tests do not wait for timeouts: while threads have something to do, time stands
still, and then it jumps to the next one. Only what a library does elsewhere, such as
reading a file, [takes real time](#tasks-of-libraries), and what a thread waits for [in a
library](#locks-of-libraries).

- Timeouts that are up to half a second apart elapse in any order, because threads
  are not punctual in reality either. So Fray finds tests that rely on `Sleep(50)`
  ending before `Sleep(100)`, but nobody gives up after five seconds only because
  another thread sleeps for a moment.
- A loop that keeps asking for something that has not happened yet, like
  `task.IsCompleted`, `resetEvent.IsSet` or `Monitor.TryEnter(gate)`, has nothing
  else to do, and neither has a loop that calls `Thread.Yield()` or `SpinWait.SpinOnce()`. If
  that goes for all the threads that do not wait, a millisecond passes with every round.
- Some threads work until another one tells them to stop, as in a stress test. If threads
  do not come to an end after 50,000 steps, or half of `MaxScheduledSteps`, time passes
  nevertheless: a thread that sleeps wakes up, a timer ticks, and a token is canceled that
  they look at in their loops and that has a `CancelAfter`. In the following iterations,
  this happens much earlier. The timeout of a thread that waits for something else, as in
  `signal.WaitOne(100)`, only elapses if it keeps one of these from coming to its end, and
  only after 60,000 steps: the others may still be working on what it is for.
- In reality, such threads run next to the others. So before time passes, every thread has had
  a turn, and those that have been woken before finish what they do first, even if they need a
  lock or an answer of another thread for that. A heartbeat that sends something once a second
  does so once a second, and a watchdog has no reason to complain.
- A test that sleeps to give others the time for so many steps fails, so let it wait for
  them instead.
- A timer with a period never stops, but it does not hide a deadlock: if no other
  thread continues for 1,000 ticks, or for 250 in a 32-bit process, Fray assumes that none
  of them waits for a tick. The same goes for a loop that does nothing but wait for a
  `PeriodicTimer`.

With `IgnoreTimedBlock = false`, timeouts always elapse in their order. This takes
as long as in reality, unless `VirtualClock = true`.

A test can also have a `TimeProvider` of its own and pass it to `Task.Delay`,
`Task.WaitAsync` or a `CancellationTokenSource`. If it creates timers of its own, the
timeouts elapse when one of the threads of the test says so.

### Clocks

In [rewritten](#testing-plain-code-with-the-il-rewriter) code, `DateTime`,
`DateTimeOffset`, `Stopwatch`, `Environment.TickCount`, `Environment.TickCount64` and
`TimeProvider.System` show this time. After a `Thread.Sleep(1000)`, a second has
passed on all of them, although it took none in reality. Work takes no time, but every look
at a clock shows a little more than the one before. Only if two threads look one right after
the other, they see the same time, as can happen in .NET.

- A loop like `while (stopwatch.Elapsed < duration)` ends after about 100 rounds if the
  duration is a second, and after 250 if it is a minute: the longer the loop runs, the more
  time passes with every round. If it can also end earlier, as in
  `while (!isDone && stopwatch.Elapsed < timeout)`, or later because something restarts the
  stopwatch, time only passes once the other threads have nothing to do. The rewriter has to
  find such a loop. If it depends on a delegate, for example, time passes after 50,000 steps,
  as above.
- If others work in the meantime without looking at a clock, they get at least one step
  for every millisecond. Such a stress test of a minute takes 60,000 steps. A much
  shorter one finds the same bugs.
- Threads are not punctual here either: a `Sleep(100)` can take up to half a second longer if
  another thread sleeps or waits with a timeout at the same time. A test that does not allow
  for that fails, as it can on a busy machine.
- A replay shows the same times again, except for those that the test only looks at once for
  all iterations: in the constructor of the test class, or for a static field.
- Whatever else has a time takes it from the real clock: files, certificates, databases, and
  libraries that are not rewritten. The clocks of the test begin with the real time, but
  never go back, so they are ahead of it by what the iterations before have slept. Pass
  `TimeProvider.System` to a library if possible, which then has the time of the test. Only if
  it waits in a loop until some time has passed, that takes as long as in reality.
- For a test that has to compare both, set `RealClocks`. Then, a loop that waits for a time
  takes that long, and Fray does not switch threads when somebody looks at a clock.
- `$"{stopwatch}"` is wrong while the stopwatch runs, because .NET itself looks at the clock
  for that. Use `stopwatch.Elapsed` instead.
- In reality, a delay sometimes ends a millisecond too early, and `Environment.TickCount64`
  can lag behind by more than ten. Under Fray, both are exact.

## Random numbers

Code that does not choose a seed gets other random numbers in every iteration, as usual.
But a replay gets the same ones again, and so does a test with the same `Seed`. This works in
[rewritten](#testing-plain-code-with-the-il-rewriter) code, for:

- `new Random()`, also in a static field, `Random.Shared`, and classes of yours that are
  derived from `Random`
- `RandomNumberGenerator`, and `Shuffle()` of LINQ
- the order and the hash codes of what `Guid.NewGuid()` and `Guid.CreateVersion7()` return.
  As a whole, a Guid is still a new one every time, because tests use them as names of
  files or databases that may still be there

The following is different every time, so a replay can diverge if it decides what the test
does:

- what a library draws, unless you rewrite it as well, or pass it one of your `Random`s
- what the test draws only once for all iterations: in the constructor of the test class, or
  for a static field, as in `static readonly int Salt = Random.Shared.Next()`
- `Path.GetRandomFileName()`
- hash codes of strings and `HashCode.Combine`, which .NET changes with every process
- hash codes of objects without a `GetHashCode` of their own, and the ids of threads and
  tasks

## Endless loops

An iteration that takes more than `MaxScheduledSteps` steps (100,000 by
default) is cut off, because it is probably stuck in an endless loop:

- `[FrayFact]` with the default `Pos` scheduler, or with `Random`, fails and shows where
  the loop is. Both let every thread run again and again, so a correct spin-wait ends
  long before the limit.
- With the other schedulers, it ends as well, but maybe not that early. If a thread only
  looks for something in vain, others go first, whatever the scheduler prefers. But if it
  waits by reading a field, Fray does not know that, and the others get their turn
  after 10,000 steps at the latest, or a tenth of the limit. `Thread.Yield()` or a `SpinWait`
  in the loop helps.
- The limit proves nothing while a thread waits for a [time](#time) that has not come yet,
  such as the end of a `Thread.Sleep`: this may be what ends the loop of another one.
- In the last two cases, `[FrayFact]` only fails if no iteration finished. Otherwise, the
  test output says how many were cut off.
- `FrayTestRunner.Run` counts such iterations in `FrayResult.AbortedIterations`,
  and with `ReportLivelocks` it reports them like `[FrayFact]` does.

If the test simply needs more steps, raise the limit.

## Reports and replay

With `ReportDirectory` set, the first failing iteration writes:

- `recording.json` — every scheduling decision up to the bug
- `random.json` — all random values drawn, by the scheduler as well as by the
  engine itself (spurious wakeups, signal choice, [random numbers](#random-numbers) of the
  test), whether the [tasks of libraries](#tasks-of-libraries) had completed whenever
  that mattered, when threads [waited in a library](#locks-of-libraries), and what the
  [clocks](#clocks) showed at the beginning
- `schedule.json` — the scheduler and its state
- `error.txt` — the failure. For a deadlock, it lists the threads that are blocked, and the
  async methods that wait for something

`FrayConfiguration.Replay(reportPath)` restores the saved scheduler and feeds
it the recorded random values, so that it takes the same decisions again. Every
step is compared with the recording; if the execution takes a different path or
ends early, `FrayResult.ReplayDivergence` says where. Without a `schedule.json`,
a `ReplayScheduler` follows the recording instead.

`[FrayFact]` and `[FrayTheory]` have the properties `ReportDirectory`, below which every
test and every row of its data gets its own folder, and `Replay`, which skips the other
rows. A replay that diverges fails the test, because it cannot tell whether the bug is gone.

To see how a bug comes about, replay it in a debugger. A breakpoint can stop the test for
as long as you like. If a property of rewritten code uses a field or a lock, the debugger
says that it needs other threads to show the value: Fray may switch to another thread
there. Look at the fields instead. If you let the debugger go ahead, the replay diverges.

Five things to know when a replay diverges:

- A report belongs to the version of Fray that has written it. Others may take
  different steps.
- The report does not contain the configuration. Set the options that influence
  the execution (such as `AllowSpuriousWakeups` or `IgnoreTimedBlock`) to the
  same values as in the failing run.
- Code that initializes static fields on first use takes extra steps the first
  time it runs in a process. A failure that was found in a later iteration can
  therefore diverge when it is replayed in a new process. Setting `Seed` instead
  avoids that, because it starts over with the first iteration.
- What the test reads from files or the network has to be the same again. It does not
  matter whether that takes more or less time. The same goes for the few
  [random numbers](#random-numbers) that Fray does not control. On another machine, it also
  goes for what the test learns about that, such as `Environment.ProcessorCount`, or the
  time zone with `DateTime.Now`.
- `SchedulerKind.Surw` recognizes places in the code by their stack traces, which
  change when .NET optimizes the code. It does not do that with rewritten code and
  debug builds. Release builds that only use the wrappers can diverge.
