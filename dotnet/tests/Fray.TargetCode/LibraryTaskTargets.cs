using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Threading.Tasks.Sources;
using Fray.TargetLibrary;
using static Fray.TargetCode.Check;

namespace Fray.TargetCode;

/// <summary>Plain code that waits for tasks of .NET itself, which is not rewritten.</summary>
public static class LibraryTaskTargets
{
    private const string Address = "http://localhost/";

    private const int LargeLength = 100_000;

    // -----------------------------------------------------------------
    // Threads of the test complete the tasks
    // -----------------------------------------------------------------

    /// <summary>What tests usually pass to an <see cref="HttpClient"/> instead of using the network.</summary>
    private sealed class Handler : HttpMessageHandler
    {
        private readonly Func<CancellationToken, Task<string>> _answer;

        public Handler(Func<CancellationToken, Task<string>> answer) => _answer = answer;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            new(HttpStatusCode.OK) { Content = new StringContent(await _answer(cancellationToken)) };
    }

    /// <summary>Has only something to read once somebody lets it.</summary>
    internal sealed class SlowStream : MemoryStream
    {
        private readonly Func<Task> _wait;

        public SlowStream(string content, Func<Task> wait) : base(Encoding.UTF8.GetBytes(content)) => _wait = wait;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await _wait();
            return Read(buffer.Span);
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await _wait();
            return Read(buffer, offset, count);
        }

        public override async ValueTask DisposeAsync()
        {
            await _wait();
            await base.DisposeAsync();
        }
    }

    public static void EveryWayToWaitForAnAnswer()
    {
        foreach (var wait in new Func<Task<string>, Task<string>>[]
        {
            async answer => await answer,
            async answer => await answer.ConfigureAwait(false),
            async answer => await answer.ConfigureAwait(ConfigureAwaitOptions.ForceYielding),
            async answer =>
            {
                await ((Task)answer).ConfigureAwait(false);
                return answer.Result;
            },
            async answer => await new ValueTask<string>(answer),
            async answer => (await Task.WhenAll(answer, Task.Run(() => "no")))[0],
            async answer => await await Task.WhenAny(answer, new TaskCompletionSource<string>().Task),
            async answer => await answer.WaitAsync(TimeSpan.FromSeconds(10)),
            async answer => await answer.ContinueWith(completed => completed == answer ? completed.Result : "no"),
            async answer => await Task.Run(() => answer),
            async answer => await Task.FromResult(answer).ContinueWith(outer => outer.Result).Unwrap(),
            async answer => (await JsonSerializer.DeserializeAsync<string[]>(new SlowStream("[\"yes\"]", () => answer)))![0],
            answer => Task.FromResult(answer.Result),
            answer => Task.FromResult(answer.GetAwaiter().GetResult()),
            answer => Task.FromResult(answer.Wait(10_000) ? answer.Result : "no"),
            answer =>
            {
                Task.WaitAll(answer, Task.Run(() => { }));
                return answer;
            },
            answer => Task.WaitAny(new TaskCompletionSource().Task, answer) == 1 ? answer : Task.FromResult("no"),
            answer =>
            {
                while (!answer.IsCompleted)
                {
                    Thread.Yield();
                }
                return answer;
            },
#if NET9_0_OR_GREATER
            answer =>
            {
                Task.WhenAny(answer).Wait();
                var source = new TaskCompletionSource<string>();
                source.SetFromTask(answer);
                return source.Task;
            },
#endif
        })
        {
            var knows = new TaskCompletionSource<string>();
            using var client = new HttpClient(new Handler(_ => knows.Task));
            var answer = client.GetStringAsync(Address);
            Expect(!answer.IsCompleted, "Nobody has answered yet.");
            var thread = new Thread(() => knows.SetResult("yes"));
            thread.Start();
            Expect(wait(answer).Result == "yes", "This is not the answer.");
            Expect(answer is { IsCompletedSuccessfully: true, Exception: null }, "Nobody has to wait anymore.");
            thread.Join();
        }
    }

    public static void AnAnswerKeepsItsFailure()
    {
        var failure = new NotSupportedException("There is no answer.");
        using var client = new HttpClient(new Handler(async _ =>
        {
            await Task.Yield();
            throw failure;
        }));
        async Task<Exception?> Ask()
        {
            try
            {
                await client.GetStringAsync(Address);
                return null;
            }
            catch (NotSupportedException e)
            {
                return e;
            }
        }
        Expect(Ask().Result == failure, "The exception is the one of the handler.");
        var answer = client.GetStringAsync(Address);
        Expect(Throws<AggregateException>(answer.Wait).InnerException == failure, "Wait() wraps the exception.");
        Expect(answer is { IsFaulted: true, Status: TaskStatus.Faulted }, "The answer has failed.");
        Expect(answer.Exception!.InnerExceptions.Single() == failure, "It keeps the exception.");
    }

    public static void AnAnswerCanBeCanceled()
    {
        using var source = new CancellationTokenSource();
        using var client = new HttpClient(new Handler(async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return "This never happens.";
        }));
        var answer = client.GetStringAsync(Address, source.Token);
        source.CancelAfter(20);
        var canceled = Throws<AggregateException>(answer.Wait).InnerException as TaskCanceledException;
        Expect(canceled?.CancellationToken == source.Token, "The exception names the token of the caller.");
        Expect(answer.IsCanceled, "The answer is canceled.");
    }

    /// <summary>The client gives up by itself.</summary>
    public static void AnAnswerTakesTooLong()
    {
        var isCanceled = false;
        using var client = new HttpClient(new Handler(async token =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            finally
            {
                isCanceled = token.IsCancellationRequested;
            }
            return "This never happens.";
        }));
        client.Timeout = TimeSpan.FromMilliseconds(20);
        async Task<Exception?> Ask()
        {
            try
            {
                await client.GetStringAsync(Address);
                return null;
            }
            catch (TaskCanceledException e)
            {
                return e.InnerException;
            }
        }
        Expect(Ask().Result is TimeoutException, "The exception names the reason.");
        Expect(isCanceled, "The handler knows it as well.");

        using var patient = new HttpClient(new Handler(async token =>
        {
            await Task.Delay(20, token);
            return "yes";
        }));
        Expect(patient.GetStringAsync(Address).Result == "yes", "There is enough time.");
    }

    /// <param name="start">Returns a token that will be canceled after so many milliseconds.</param>
    public static void SleepsUntilTheTimeIsUp(Func<int, CancellationToken> start)
    {
        var token = start(20);
        // Long enough, even if nobody looks at the token in the meantime.
        Thread.Sleep(1000);
        Expect(token.IsCancellationRequested, "The time is not up yet.");
    }

    /// <param name="start">Does the same, but one only sees the token when one takes it out of the array.</param>
    public static void EveryWayToNoticeATimeout(Func<int, CancellationToken[]> start)
    {
        var channel = Channel.CreateUnbounded<int>();
        foreach (var wait in new Action<CancellationToken[]>[]
        {
            tokens =>
            {
                while (!tokens[0].IsCancellationRequested)
                {
                    Thread.Sleep(1);
                }
            },
            tokens =>
            {
                while (true)
                {
                    tokens[0].ThrowIfCancellationRequested();
                    Thread.Sleep(1);
                }
            },
            tokens => tokens[0].WaitHandle.WaitOne(),
            tokens =>
            {
                var isCanceled = new ManualResetEventSlim();
                using var registration = tokens[0].Register(isCanceled.Set);
                isCanceled.Wait();
            },
            tokens =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(tokens[0], new CancellationTokenSource().Token);
                linked.Token.WaitHandle.WaitOne();
            },
            tokens => new ManualResetEventSlim().Wait(tokens[0]),
            tokens => new SemaphoreSlim(0).WaitAsync(tokens[0]).Wait(CancellationToken.None),
            tokens => Task.Delay(Timeout.Infinite, tokens[0]).Wait(CancellationToken.None),
            tokens => Task.Delay(TimeSpan.FromDays(1), new ManualTime(), tokens[0]).Wait(CancellationToken.None),
            tokens => new PeriodicTimer(TimeSpan.FromDays(1)).WaitForNextTickAsync(tokens[0]).AsTask()
                .Wait(CancellationToken.None),
            tokens => new TaskCompletionSource().Task.WaitAsync(tokens[0]).Wait(CancellationToken.None),
            tokens => Task.WaitAll(new[] { new TaskCompletionSource().Task }, tokens[0]),
            tokens => channel.Reader.ReadAsync(tokens[0]).AsTask().Wait(CancellationToken.None),
            tokens => Parallel.For(0, 1, new ParallelOptions { CancellationToken = tokens[0] }, _ => tokens[0].WaitHandle.WaitOne()),
        })
        {
            var tokens = start(20);
            try
            {
                wait(tokens);
            }
            catch (AggregateException e) when (e.InnerException is TaskCanceledException)
            {
            }
            catch (OperationCanceledException)
            {
            }
            Expect(tokens[0].IsCancellationRequested, "The time is not up yet.");
        }
    }

    /// <param name="timeout">Belongs to somebody else, and has 500 milliseconds left.</param>
    /// <param name="set">Changes that to so many milliseconds.</param>
    public static void TimeoutsCanChange(CancellationToken timeout, Action<int> set)
    {
        set(2000);
        Thread.Sleep(1000);
        Expect(!timeout.IsCancellationRequested, "It should take longer than that.");
        set(Timeout.Infinite);
        Thread.Sleep(2000);
        Expect(!timeout.IsCancellationRequested, "There is no timeout anymore.");
        set(100);
        // Time also passes for a thread that waits in a loop.
        var end = Task.Delay(1000);
        while (!timeout.IsCancellationRequested)
        {
            Expect(!end.IsCompleted, "The time is up.");
            Thread.Yield();
        }
    }

    /// <param name="work">Takes longer than the timeout in reality, but no thread of the test has to wait.</param>
    public static void WorksHard(CancellationToken timeout, Action work)
    {
        work();
        Expect(!timeout.IsCancellationRequested, "The time should not be up yet.");
    }

    /// <param name="isFinished">Whether the time was not up when the owner of the timeout has asked.</param>
    public static void FinishesInTime(CancellationToken timeout, Func<bool> isFinished)
    {
        Thread.Sleep(100);
        var isInTime = isFinished();
        Thread.Sleep(1000);
        Expect(isInTime != timeout.IsCancellationRequested, "It is either finished or canceled.");
        Expect(isInTime, "It has taken too long.");
    }

    public static void AReaderWaitsForItsStream()
    {
        static async Task Read(bool continueOnCapturedContext)
        {
            using var mayRead = new SemaphoreSlim(0);
            using var reader = new StreamReader(new SlowStream("one\ntwo\n", () => mayRead.WaitAsync()));
            var first = reader.ReadLineAsync(CancellationToken.None);
            Expect(!first.IsCompleted, "There is nothing to read yet.");
            _ = Task.Run(() => mayRead.Release());
            Expect(await first.ConfigureAwait(continueOnCapturedContext) == "one", "This is not the first line.");
            Expect(await reader.ReadLineAsync() == "two", "The reader already knows the second line.");
            var end = reader.ReadToEndAsync();
            mayRead.Release();
            Expect(await end == "", "There is nothing left.");
        }
        Read(true).Wait();
        Read(false).Wait();
    }

    /// <summary>A writer closes it once it is flushed.</summary>
    private sealed class FlushedStream : MemoryStream
    {
        private readonly Func<Task> _flush;
        private readonly Action _closed;

        public FlushedStream(Func<Task> flush, Action closed) => (_flush, _closed) = (flush, closed);

        public override Task FlushAsync(CancellationToken cancellationToken) => _flush();

        protected override void Dispose(bool disposing)
        {
            _closed();
            base.Dispose(disposing);
        }
    }

    /// <summary>Not all tasks let others go on on the thread that completes them.</summary>
    public static void LibrariesGoOnElsewhere()
    {
        const TaskCreationOptions elsewhere = TaskCreationOptions.RunContinuationsAsynchronously;
        var source = new TaskCompletionSource(elsewhere);
        var canceled = new TaskCompletionSource<int>("state", elsewhere);
        var failed = new TaskCompletionSource<int>(elsewhere);
        var semaphore = new SemaphoreSlim(0);
        var cancellation = new CancellationTokenSource();
        foreach (var (task, complete) in new (Task, Action)[]
        {
            (source.Task, () => source.SetResult()),
            (canceled.Task, () => Expect(canceled.TrySetCanceled() && !canceled.TrySetResult(1), "It is completed only once.")),
            (failed.Task, () =>
            {
                Throws<ArgumentNullException>(() => failed.SetException((Exception)null!));
                failed.SetException(new NotSupportedException());
            }),
            (semaphore.WaitAsync(), () => semaphore.Release()),
            (Task.Delay(Timeout.Infinite, cancellation.Token), cancellation.Cancel),
            (Task.Delay(1), () => Thread.Sleep(600)),
        })
        {
            var gate = new object();
            var isCompleting = false;
            var isClosed = false;
            var options = task.CreationOptions;
            var end = new StreamWriter(new FlushedStream(() => task, () =>
            {
                lock (gate)
                {
                    Expect(!isCompleting, "The library goes on before the end of the operation.");
                    isClosed = true;
                }
            })).DisposeAsync().AsTask();
            var watcher = Task.Run(async () =>
            {
                await Task.WhenAny(task);
                lock (gate)
                {
                    Expect(!isCompleting, "The test goes on before the end of the operation.");
                }
            });
            lock (gate)
            {
                isCompleting = true;
                complete();
                Expect(task.IsCompleted, "It should be completed now.");
                isCompleting = false;
            }
            Expect((task.CreationOptions & options) == options, "It does not lose its options.");
            Task.WhenAny(end).Wait();
            watcher.Wait();
            Expect(isClosed && end.Status == task.Status, "The library has not done everything.");
        }
    }

    public static void LibrariesGoOnAtOnce()
    {
        var source = new TaskCompletionSource();
        var isClosed = false;
        var end = new StreamWriter(new FlushedStream(() => source.Task, () => isClosed = true)).DisposeAsync().AsTask();
        source.SetResult();
        Expect(isClosed, "The library is called before the end of the operation.");
        end.Wait();
    }

    public static void AnAnswerTakesTenSeconds()
    {
        using var client = new HttpClient(new Handler(async _ =>
        {
            await Task.Delay(10_000);
            return "yes";
        }));
        Expect(client.GetStringAsync(Address).Result == "yes", "This is not the answer.");
    }

    /// <summary>The library calls the test, which takes ten seconds there.</summary>
    public static void ALibraryGoesOnInTheTest()
    {
        var source = new TaskCompletionSource();
        var stream = new FlushedStream(() => source.Task, () => Thread.Sleep(10_000));
        var end = new StreamWriter(stream).DisposeAsync().AsTask();
        _ = Task.Run(source.SetResult);
        end.Wait();
    }

    /// <summary>The library reads the items from a stream, which takes ten seconds every time.</summary>
    public static void ItemsTakeTenSeconds()
    {
        var items = JsonSerializer.DeserializeAsyncEnumerable<int>(new SlowStream("[1, 2, 3]", () => Task.Delay(10_000)));
        Expect(items.ToBlockingEnumerable().Sum() == 6, "Some numbers are missing.");
    }

    /// <summary>The library waits for the next item, which takes ten seconds.</summary>
    public static void ALibraryEnumeratesTheTest()
    {
        static async IAsyncEnumerable<int> Count()
        {
            yield return 1;
            await Task.Delay(10_000);
            yield return 2;
        }
        JsonSerializer.SerializeAsync(new MemoryStream(), Count()).Wait();
    }

    /// <summary>Somebody writes to the channel after ten seconds.</summary>
    public static void ALibraryReadsAChannel()
    {
        var channel = Channel.CreateUnbounded<int>();
        var end = JsonSerializer.SerializeAsync(new MemoryStream(), channel.Reader.ReadAllAsync());
        Thread.Sleep(10_000);
        channel.Writer.TryWrite(1);
        channel.Writer.Complete();
        end.Wait();
    }

    /// <summary>A stream of items that are the ticks of a timer.</summary>
    private sealed class Ticks : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        private readonly PeriodicTimer _timer;

        public Ticks(PeriodicTimer timer) => _timer = timer;

        public int Current => 1;

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;

        public ValueTask<bool> MoveNextAsync() => _timer.WaitForNextTickAsync();

        public ValueTask DisposeAsync() => default;
    }

    /// <summary>A deadlock, although the library goes on with every tick.</summary>
    public static void ALibraryCountsTheTicks()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        JsonSerializer.SerializeAsync(Stream.Null, new Ticks(timer)).Wait();
    }

    private sealed class WrittenStream : MemoryStream
    {
        private readonly Func<ValueTask> _write;

        public WrittenStream(Func<ValueTask> write) => _write = write;

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            _write();
    }

    /// <summary>The library writes to a stream with a source of its own, which takes ten seconds.</summary>
    public static void ALibraryAwaitsASource()
    {
        var written = new ValueTaskSourceTargets.Promise(isAsynchronous: false);
        var end = JsonSerializer.SerializeAsync(new WrittenStream(() => written.End), 1);
        Thread.Sleep(10_000);
        written.Complete(0);
        end.Wait();
    }

    private sealed class NoticingScheduler : TaskScheduler
    {
        private readonly Action _onQueue;

        public NoticingScheduler(Action onQueue) => _onQueue = onQueue;

        protected override void QueueTask(Task task)
        {
            _onQueue();
            new Thread(() => TryExecuteTask(task)).Start();
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

        protected override IEnumerable<Task> GetScheduledTasks() => Array.Empty<Task>();
    }

    /// <summary>The library goes on elsewhere, but whoever completes the task calls the scheduler.</summary>
    public static void ALibraryAndASchedulerWaitForTheTest()
    {
        var gate = new object();
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var end = new StreamWriter(new FlushedStream(() => source.Task, () => { })).DisposeAsync().AsTask();
        var next = source.Task.ContinueWith(_ => { }, new NoticingScheduler(
            () => Expect(Monitor.IsEntered(gate), "Another thread calls the scheduler.")));
        lock (gate)
        {
            source.SetResult();
        }
        Task.WaitAll(end, next);
    }

    /// <summary>The stream of items is not a part of the test, but what it reads is.</summary>
    public static void ItemsArriveOneAfterTheOther()
    {
        static SlowStream Open() => new("[1, 2, 3]", async () => await Task.Yield());
        static async Task<int> AddUp()
        {
            var sum = 0;
            await foreach (var number in JsonSerializer.DeserializeAsyncEnumerable<int>(Open()))
            {
                sum += number;
            }
            await foreach (var number in JsonSerializer.DeserializeAsyncEnumerable<int>(Open())
                .WithCancellation(CancellationToken.None).ConfigureAwait(false))
            {
                sum += number;
            }
            await using (new StreamWriter(Open()))
            {
            }
            await using (new StreamWriter(Open()).ConfigureAwait(false))
            {
            }
            return sum;
        }
        Expect(AddUp().Result == 12, "Some numbers are missing.");
        Expect(JsonSerializer.DeserializeAsyncEnumerable<int>(Open()).ToBlockingEnumerable().Sum() == 6,
            "Some numbers are missing.");
    }

    /// <summary>As <c>Assert.ThrowsAsync</c> does it, for example.</summary>
    /// <param name="catchFailure">Returns the exception with which the code fails, or null.</param>
    public static void ALibraryWaitsForTheTest(Func<Func<Task>, Task<Exception?>> catchFailure)
    {
        var failure = new NotSupportedException("This is how it ends.");
        async Task Fail(Task first, bool continueOnCapturedContext)
        {
            await first.ConfigureAwait(continueOnCapturedContext);
            throw failure;
        }
        var signal = new TaskCompletionSource();
        async Task<bool> Fails(Task first) =>
            await catchFailure(() => Fail(first, true)) == failure && await catchFailure(() => Fail(first, false)) == failure;
        Expect(Fails(Task.CompletedTask).Result, "The exception is lost.");
        Expect(Fails(Task.Run(() => { })).Result, "The exception is lost.");
        var fails = Fails(signal.Task);
        Expect(!fails.IsCompleted, "Nobody has given a signal.");
        signal.SetResult();
        Expect(fails.Result, "The exception is lost.");
        Expect(catchFailure(async () => await Task.Yield()).Result == null, "It does not fail.");
    }

    /// <param name="start">Nobody knows how long this takes.</param>
    public static void AssumesHowLongItTakes(Func<Task> start, bool isFast) =>
        Expect(start().IsCompleted == isFast, isFast ? "It has taken longer." : "It is already over.");

    /// <param name="currentTask">Whatever the library is doing.</param>
    public static void NothingStartsAgain(Func<Task> currentTask)
    {
        var isOver = currentTask().IsCompleted;
        Expect(currentTask().IsCompleted || !isOver, "It was over a moment ago.");
        currentTask().Wait();
        Expect(currentTask().IsCompleted, "Somebody has waited for it.");
    }

    /// <param name="start">It can end while another thread is in the middle of something.</param>
    public static void WorksInTheMeantime(Func<Task> start)
    {
        int first = 0, second = 0;
        async Task Compare()
        {
            await start();
            Expect(first == second, "The other thread is still at work.");
        }
        void Work()
        {
            for (var i = 0; i < 10; i++)
            {
                first++;
                second++;
            }
        }
        Task.WhenAll(Compare(), Task.Run(Work)).GetAwaiter().GetResult();
    }

    /// <param name="start">Takes less than a second.</param>
    public static void WaitsForASecond(Func<Task> start)
    {
        var end = start();
        Thread.Sleep(1000);
        Expect(end.IsCompleted, "It should have been fast enough.");
    }

    /// <param name="goOn">Waits for the value task, and takes less than a second afterwards.</param>
    public static void WaitsForASecondAfterTheSignal(Func<ValueTask<int>, Task> goOn)
    {
        var signal = new TaskCompletionSource<int>();
        var signalElsewhere = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = Channel.CreateUnbounded<int>();
        var promise = new ValueTaskSourceTargets.Promise(isAsynchronous: false);
        foreach (var (task, complete) in new (ValueTask<int>, Action)[]
        {
            (new(signal.Task), () => signal.SetResult(1)),
            (new(signalElsewhere.Task), () => signalElsewhere.SetResult(1)),
            (channel.Reader.ReadAsync(), () => channel.Writer.TryWrite(1)),
            (promise.Result, () => promise.Complete(1)),
        })
        {
            var end = goOn(task);
            complete();
            Expect(Task.WaitAny(end, Task.Delay(1000)) == 0, "It should have been fast enough.");
        }
    }

    /// <param name="waitFor">Returns false if it has given up.</param>
    public static void ALibraryGivesUp(Func<Task, Task<bool>> waitFor) =>
        Expect(!waitFor(new TaskCompletionSource().Task).Result, "Nobody has given a signal.");

    public static void AsksTwice()
    {
        var questions = 0;
        string? known = null;
        using var client = new HttpClient(new Handler(async _ =>
        {
            Interlocked.Increment(ref questions);
            await Task.Yield();
            return "yes";
        }));
        async Task Ask() => known ??= await client.GetStringAsync(Address);
        Task.WaitAll(Task.Run(Ask), Task.Run(Ask));
        Expect(questions == 1, "One answer would have been enough.");
    }

    public static void AssumesThatTheAnswerIsThere()
    {
        using var client = new HttpClient(new Handler(async _ =>
        {
            await Task.Yield();
            return "yes";
        }));
        var answer = client.GetStringAsync(Address);
        Thread.Yield();
        Expect(answer.IsCompleted, "The answer has not arrived yet.");
    }

    public static void NobodyAnswers()
    {
        using var client = new HttpClient(new Handler(_ => new TaskCompletionSource<string>().Task));
        client.GetStringAsync(Address).Wait();
    }

    // -----------------------------------------------------------------
    // .NET completes the tasks on its own threads
    // -----------------------------------------------------------------

    private static void WithFile(Func<string, Task> use)
    {
        var path = Path.GetTempFileName();
        try
        {
            use(path).Wait();
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// A small one can be read before the method returns, above all by .NET 11 on a busy machine. Then, nobody has to
    /// wait for it.
    /// </summary>
    private static void WithLargeFile(Func<string, Task> use) => WithFile(path =>
    {
        File.WriteAllText(path, new string('x', LargeLength));
        return use(path);
    });

    public static void ReadsWhatItHasWritten() => WithFile(async path =>
    {
        await File.WriteAllTextAsync(path, "one\ntwo");
        Expect(await File.ReadAllTextAsync(path) == "one\ntwo", "This is not what the file contains.");
        var lines = new List<string>();
        await foreach (var line in File.ReadLinesAsync(path))
        {
            lines.Add(line);
        }
        Expect(lines.Count == 2, "A line is missing.");
        var buffer = new byte[3];
        await using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, useAsync: true))
        {
            var read = file.ReadAsync(buffer);
            Expect(await read == 3 && buffer[0] == 'o', "This is not what the file starts with.");
            await file.WriteAsync(buffer);
        }
        Expect(await File.ReadAllTextAsync(path) == "oneoneo", "This is not what the file contains now.");
    });

    public static void TalksToItself()
    {
        static async Task Talk()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var accepted = listener.AcceptTcpClientAsync();
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            using var server = await accepted;
            var buffer = new byte[1];
            var received = client.GetStream().ReadAsync(buffer);
            var isLate = Task.Delay(200);
            Expect(await Task.WhenAny(received.AsTask(), isLate) == isLate, "Nobody has sent anything yet.");
            await server.GetStream().WriteAsync(new byte[] { 42 });
            await client.GetStream().ReadExactlyAsync(new byte[0]);
            listener.Stop();
        }
        Talk().Wait();
    }

    public static void AFileIsFasterThanASecond() => WithFile(async path =>
    {
        var content = File.ReadAllTextAsync(path);
        var second = Task.Delay(1000);
        Expect(await Task.WhenAny(second, content) == content, "This cannot take a second.");
    });

    /// <summary>Time also passes for what nobody waits for.</summary>
    public static void ASecondIsEnoughForAFile() => WithFile(async path =>
    {
        var written = File.WriteAllTextAsync(path, "content");
        Thread.Sleep(1000);
        Expect(new FileInfo(path).Length > 0, "It cannot take that long.");
        await written;

        var read = File.ReadAllTextAsync(path);
        Thread.Sleep(1000);
        Expect(read.IsCompleted && read.Result == "content", "It cannot take that long.");

        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, useAsync: true);
        var some = file.ReadAsync(new byte[4]);
        await Task.Delay(1000);
        Expect(some.IsCompleted && some.Result == 4, "It cannot take that long.");
    });

    public static void AsksWhetherAFileIsThere() => WithFile(async path =>
    {
        var content = File.ReadAllTextAsync(path);
        while (!content.IsCompleted)
        {
            Thread.Sleep(1);
        }
        await content;
    });

    public static void AssumesThatAFileIsFaster() => WithLargeFile(async path =>
    {
        var content = File.ReadAllTextAsync(path);
        var moment = Task.Delay(100);
        var isFaster = await Task.WhenAny(moment, content) == content;
        // Windows does not delete files that are still being read.
        await content;
        Expect(isFaster, "It has taken longer.");
    });

    public static void AssumesThatFilesKeepTheirOrder() => WithLargeFile(async path =>
    {
        var first = File.ReadAllTextAsync(path);
        var second = File.ReadAllTextAsync(path);
        var isFaster = await Task.WhenAny(first, second) == first;
        await Task.WhenAll(first, second);
        Expect(isFaster, "The second one was faster.");
    });

    /// <summary>The sum can change while one of the methods waits for the file.</summary>
    public static void AddsUpTheLengthsOfFiles() => WithLargeFile(async path =>
    {
        var sum = 0;
        async Task Add()
        {
            var before = sum;
            sum = before + (await File.ReadAllTextAsync(path)).Length;
        }
        await Task.WhenAll(Add(), Add());
        Expect(sum == 2 * LargeLength, "A file is missing.");
    });

    /// <param name="start">What it returns decides where the code goes on.</param>
    /// <param name="goesOnHere">Whether that is the same thread.</param>
    public static void CountsAfterAwaiting(Func<Awaitable> start, bool goesOnHere)
    {
        var count = 0;
        async Task Count()
        {
            await start();
            count++;
        }
        var counts = new[] { Count(), Count() };
        Expect(!goesOnHere || counts.All(task => task.IsCompleted), "The code goes on elsewhere.");
        Task.WaitAll(counts);
        Expect(count == 2, "Both have waited.");
    }

    /// <param name="cancel">Returns once the token is canceled.</param>
    public static void WaitsUntilItIsCanceled(CancellationToken token, Action cancel)
    {
        var waiting = Task.Run(() => token.WaitHandle.WaitOne());
        Thread.Sleep(1000);
        cancel();
        waiting.Wait();
    }

    private sealed class One : IValueTaskSource<int>
    {
        public int GetResult(short token) => 1;

        public ValueTaskSourceStatus GetStatus(short token) => ValueTaskSourceStatus.Succeeded;

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) => throw new NotSupportedException();
    }

    /// <param name="answer">Always returns 1, sooner or later.</param>
    public static void AddsUpAnswers(Func<ValueTask<int>> answer)
    {
        // .NET uses the same task for the same result, here and in a library.
        var sum = new ValueTask<int>(new One(), 0).AsTask().Result - 1;
        async Task Add()
        {
            var before = sum;
            sum = before + await answer();
        }
        Task.WaitAll(Task.Run(Add), Task.Run(Add));
        Expect(sum == 2, "An answer is missing.");
    }

    /// <summary>A library can decide about a result as late as somebody asks for it.</summary>
    public static void NoLetterGetsLost()
    {
        foreach (var open in new Func<ValueTask<int>, int>[]
        {
            letters => letters.Result,
            letters => letters.GetAwaiter().GetResult(),
            letters => letters.ConfigureAwait(false).GetAwaiter().GetResult(),
            letters => letters.Preserve().Result,
            letters => letters.AsTask().Result,
            letters => Task.WhenAll(letters.AsTask()).Result[0],
            letters => Task.Run(async () => await letters).Result,
        })
        {
            var mailbox = new Mailbox();
            var letters = mailbox.WaitForLettersAsync();
            mailbox.AddLater(delayMs: 0);
            while (!letters.IsCompleted)
            {
                Thread.Yield();
            }
            mailbox.Add();
            Expect(open(letters) == 2, "Both were there before anybody looked.");
        }
    }

    /// <summary>These sources let nobody go on on the thread that completes them. But it sees that it has done so.</summary>
    public static void SeesAtOnceThatALetterHasArrived()
    {
        var mailbox = new Mailbox();
        var letters = mailbox.WaitForLettersAsync();
        Expect(!letters.IsCompleted, "Nobody has written anything yet.");
        mailbox.Add();
        Expect(letters.IsCompletedSuccessfully && letters.Result == 1, "The letter is in the mailbox.");

        var inbox = new Inbox();
        var letter = inbox.TakeAsync();
        Expect(!letter.IsCompleted, "Nobody has written anything yet.");
        inbox.Add(5);
        Expect(letter.IsCompletedSuccessfully && letter.Result == 5, "The letter is in the inbox.");
    }

    /// <summary>Whatever Fray does to notice the letter, the thread that waits for it does not see any of that.</summary>
    public static void WaitingForALetterHasNoSideEffects()
    {
        void Wait(bool isFlowSuppressed, SynchronizationContext? context)
        {
            var letters = new Mailbox().WaitForLettersAsync();
            Expect(!letters.IsCompleted, "Nobody has written anything yet.");
            Expect(ExecutionContext.IsFlowSuppressed() == isFlowSuppressed, "The context goes elsewhere.");
            Expect(SynchronizationContext.Current == context, "The context is another one.");
        }
        Wait(isFlowSuppressed: false, context: null);
        var context = new SynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(context);
        using (ExecutionContext.SuppressFlow())
        {
            Wait(isFlowSuppressed: true, context);
        }
        Wait(isFlowSuppressed: false, context);
        SynchronizationContext.SetSynchronizationContext(null);
    }

    /// <param name="failBefore">An async iterator of a library that does not wait for anything.</param>
    /// <param name="failAfter">This one returns an item before it fails.</param>
    public static void SeesAtOnceThatALibraryFails(Func<IAsyncEnumerable<int>> failBefore, Func<IAsyncEnumerable<int>> failAfter)
    {
        var next = failBefore().GetAsyncEnumerator().MoveNextAsync();
        Expect(next.IsFaulted, "It has failed before it returned.");
        Throws<FormatException>(() => next.GetAwaiter().GetResult());

        var items = failAfter().GetAsyncEnumerator();
        Expect(items.MoveNextAsync().Result, "There is an item.");
        var end = items.DisposeAsync();
        Expect(end.IsFaulted, "It has failed before it returned.");
        Throws<FormatException>(() => end.GetAwaiter().GetResult());
    }

    public static void OpensLettersElsewhere()
    {
        var gate = new object();
        async Task Open<T>(ValueTask<T> letters)
        {
            await letters;
            Expect(!Monitor.IsEntered(gate), "Somebody else goes on here.");
        }
        var mailbox = new Mailbox();
        var inbox = new Inbox();
        var opened = Task.WhenAll(Open(mailbox.WaitForLettersAsync()), Open(inbox.TakeAsync()));
        lock (gate)
        {
            mailbox.Add();
            inbox.Add(5);
        }
        opened.Wait();
    }

    /// <summary>A value task may only be awaited once, and this is a way to do it.</summary>
    public static void ALetterIsOnlyForOne()
    {
        var mailbox = new Mailbox();
        var letters = mailbox.WaitForLettersAsync();
        var first = letters.AsTask();
        Throws<InvalidOperationException>(() => letters.AsTask());
        mailbox.Add();
        Expect(first.Result == 1, "The first one still gets it.");
    }

    /// <summary>The library always returns a value task that somebody may have to wait for.</summary>
    public static void AssumesHowLongALetterTakes(bool isFast)
    {
        var mailbox = new Mailbox();
        mailbox.Add();
        var letters = mailbox.WaitForLettersAsync();
        Expect(letters.IsCompleted == isFast, isFast ? "It has taken longer." : "It is already over.");
    }

    public static void AssumesHowManyLettersAreThere(int count)
    {
        var mailbox = new Mailbox();
        async Task<int> Open() => await mailbox.WaitForLettersAsync();
        var letters = Open();
        mailbox.Add();
        Thread.Yield();
        mailbox.Add();
        Expect(letters.Result == count, $"There are {letters.Result} letters.");
    }

    private static bool CanOpen(ValueTask<int> letters)
    {
        try
        {
            return letters.Result > 0;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <param name="pause">Takes some time that Fray does not know about.</param>
    public static void AssumesWhetherALetterIsThere(bool isThere, bool triesToOpenIt, int delayMs, Action pause)
    {
        var mailbox = new Mailbox();
        var letters = mailbox.WaitForLettersAsync();
        mailbox.AddLater(delayMs);
        pause();
        Thread.Yield();
        Expect((triesToOpenIt ? CanOpen(letters) : letters.IsCompleted) == isThere,
            isThere ? "There is no letter." : "There is a letter.");
    }

    /// <summary>An async iterator only remembers a result until it has something else to do.</summary>
    /// <param name="itemsAfter">Belongs to a library. It waits for the task before it returns the first item.</param>
    public static void LooksAtAnItemTooLate(Func<Task, IAsyncEnumerable<int>> itemsAfter)
    {
        var start = new TaskCompletionSource();
        var enumerator = itemsAfter(start.Task).GetAsyncEnumerator();
        var next = enumerator.MoveNextAsync();
        Expect(!next.IsCompleted, "It waits for the start.");
        start.SetResult();
        while (!next.IsCompleted)
        {
            Thread.Yield();
        }
        Expect(next.Result && next.Result, "There is an item.");
        enumerator.DisposeAsync().AsTask().Wait();
        Throws<InvalidOperationException>(() => _ = next.IsCompleted);
        Throws<InvalidOperationException>(() => _ = next.Result);
        Throws<InvalidOperationException>(() => next.AsTask().Wait());
    }

    /// <summary>Nobody will ever know whether a letter has arrived.</summary>
    public static void SleepsAfterItHasReplacedAMailbox()
    {
        var mailbox = new Mailbox();
        var letters = mailbox.WaitForLettersAsync();
        Expect(!letters.IsCompleted, "Nobody has written yet.");
        mailbox.Replace();
        for (var i = 0; i < 10; i++)
        {
            Thread.Sleep(1000);
        }
        Throws<InvalidOperationException>(() => _ = letters.IsCompleted);
    }

    /// <summary>Nothing depends on what the server does.</summary>
    public static void SleepsWhileAServerWaits()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = listener.AcceptTcpClientAsync();
        for (var i = 0; i < 5; i++)
        {
            Thread.Sleep(10);
        }
        Expect(!client.IsCompleted, "Nobody has connected.");
        listener.Stop();
        Expect(Throws<AggregateException>(client.Wait).InnerException is SocketException or ObjectDisposedException or OperationCanceledException,
            "Nobody will connect anymore.");
    }

    public static void NobodyWrites() => new Mailbox().WaitForLettersAsync().AsTask().Wait();

    public static void NobodyWritesToTheOldMailbox()
    {
        var mailbox = new Mailbox();
        var letters = mailbox.WaitForLettersAsync().AsTask();
        mailbox.Replace();
        mailbox.Add();
        letters.Wait();
    }

    public static void NobodyWritesAnyLetters() =>
        new Inbox().TakeAllAsync().GetAsyncEnumerator().MoveNextAsync().AsTask().Wait();

    public static void NobodyConnects()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            listener.AcceptTcpClientAsync().Wait();
        }
        finally
        {
            listener.Stop();
        }
    }
}
