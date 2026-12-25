using System.Threading.Channels;
using System.Threading.Tasks.Sources;
#if NET10_0_OR_GREATER
using System.IO.Pipelines;
#endif
namespace Diff7.Library;

/// Stays as it is: nobody rewrites this one.
public sealed class Box
{
    readonly Channel<int> c;
    public Box(int v) => c = (v % 7) switch
    {
        0 => Channel.CreateUnbounded<int>(),
        1 => Channel.CreateUnbounded<int>(new UnboundedChannelOptions { AllowSynchronousContinuations = true }),
        2 => Channel.CreateUnbounded<int>(new UnboundedChannelOptions { SingleReader = true }),
        3 => Channel.CreateBounded<int>(2),
        4 => Channel.CreateBounded<int>(new BoundedChannelOptions(1) { AllowSynchronousContinuations = true }),
        5 => Channel.CreateBounded<int>(1),
        _ => Channel.CreateBounded<int>(new BoundedChannelOptions(2) { FullMode = BoundedChannelFullMode.DropOldest }),
    };
    public ValueTask<int> Take(CancellationToken t) => c.Reader.ReadAsync(t);
    public ValueTask<bool> Wait(CancellationToken t) => c.Reader.WaitToReadAsync(t);
    public ValueTask<bool> WaitForRoom(CancellationToken t) => c.Writer.WaitToWriteAsync(t);
    public ValueTask PutAsync(int x, CancellationToken t) => c.Writer.WriteAsync(x, t);
    public bool Put(int x) => c.Writer.TryWrite(x);
    public string TryTake() => c.Reader.TryRead(out var x) ? x + "" : "none";
    public bool End(Exception e) => c.Writer.TryComplete(e);
    public Task Completion => c.Reader.Completion;
    /// An async method that waits for another one.
    public async ValueTask<int> TakeTwo(CancellationToken t) { var a = await Take(t).ConfigureAwait(false); return a * 1000 + await Take(t).ConfigureAwait(false); }
    public async IAsyncEnumerable<int> All([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken t) { while (await Wait(t)) { while (c.Reader.TryRead(out var x)) yield return x; } }
}

/// A source that only one can use at a time.
public sealed class Source : IValueTaskSource<int>, IValueTaskSource
{
    ManualResetValueTaskSourceCore<int> core; readonly object sync = new(); bool taken, done;
    public Source(int v) => core.RunContinuationsAsynchronously = v % 2 == 0;
    public ValueTask<int> Take() { lock (sync) { if (taken) throw new InvalidOperationException("taken"); taken = true; return new ValueTask<int>(this, core.Version); } }
    public ValueTask Wait() { lock (sync) { if (taken) throw new InvalidOperationException("taken"); taken = true; return new ValueTask(this, core.Version); } }
    public bool Put(int x) { lock (sync) { if (done) return false; done = true; } core.SetResult(x); return true; }
    public bool Fail(Exception e) { lock (sync) { if (done) return false; done = true; } core.SetException(e); return true; }
    ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => core.GetStatus(token);
    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => core.GetStatus(token);
    int IValueTaskSource<int>.GetResult(short token) => End(token);
    void IValueTaskSource.GetResult(short token) => End(token);
    int End(short token) { try { return core.GetResult(token); } finally { lock (sync) { if (done && token == core.Version) { core.Reset(); taken = done = false; } } } }
    void IValueTaskSource<int>.OnCompleted(Action<object> c, object s, short token, ValueTaskSourceOnCompletedFlags flags) => core.OnCompleted(c, s, token, flags);
    void IValueTaskSource.OnCompleted(Action<object> c, object s, short token, ValueTaskSourceOnCompletedFlags flags) => core.OnCompleted(c, s, token, flags);
}

public sealed class Tube
{
#if NET10_0_OR_GREATER
    readonly Pipe p;
    public Tube(int v) => p = new Pipe(new PipeOptions(pauseWriterThreshold: 8, resumeWriterThreshold: 4, useSynchronizationContext: v % 3 != 0,
        readerScheduler: v % 2 == 0 ? PipeScheduler.Inline : null, writerScheduler: v % 5 == 0 ? PipeScheduler.Inline : null));
    public ValueTask<string> Read(CancellationToken t) => Text(p.Reader.ReadAsync(t));
    public ValueTask<ReadResult> ReadRaw(CancellationToken t) => p.Reader.ReadAsync(t);
    static async ValueTask<string> Text(ValueTask<ReadResult> r) => Describe(await r.ConfigureAwait(false));
    public static string Describe(object r) => r is ReadResult x ? $"{x.Buffer.Length}{(x.IsCompleted ? "c" : "")}{(x.IsCanceled ? "x" : "")}" : r is FlushResult f ? $"f{(f.IsCompleted ? "c" : "")}{(f.IsCanceled ? "x" : "")}" : r + "";
    public ValueTask<FlushResult> Write(int n, CancellationToken t) => p.Writer.WriteAsync(new byte[n], t);
    public string TryRead() => p.Reader.TryRead(out var r) ? Describe(r) : "none";
    public void Advance(int n) { var ok = p.Reader.TryRead(out var r); if (!ok) return; p.Reader.AdvanceTo(r.Buffer.GetPosition(Math.Min(n, r.Buffer.Length))); }
    public void CancelRead() => p.Reader.CancelPendingRead();
    public void CancelFlush() => p.Writer.CancelPendingFlush();
    public void EndWriting(Exception e) => p.Writer.Complete(e);
    public void EndReading(Exception e) => p.Reader.Complete(e);
#else
    public Tube(int v) { }
#endif
}
