using System.Runtime.InteropServices;
string N() => "fray-probe-" + Guid.NewGuid().ToString("N");
string Try(Func<object?> f) { try { return f()?.ToString() ?? "null"; } catch (AbandonedMutexException e) { return $"AbandonedMutexException(index {e.MutexIndex}, mutex {(e.Mutex == null ? "null" : "set")})"; } catch (Exception e) { return $"{e.GetType().Name}: {e.Message.Replace("\r", "").Replace("\n", "|")}"; } }
void P(string name, Func<object?> f) => Console.WriteLine($"{name}: {Try(f)}");
T On<T>(Func<T> f) { T r = default!; Exception? e = null; var t = new Thread(() => { try { r = f(); } catch (Exception x) { e = x; } }) { IsBackground = true }; t.Start(); if (!t.Join(3000)) throw new Exception("HANG"); if (e != null) throw e; return r; }
Mutex Named(bool owned = false) => new(owned, N());
Mutex AbandonedNamed() { var m = Named(); On(() => m.WaitOne()); return m; }
Console.WriteLine($"# {RuntimeInformation.FrameworkDescription} {RuntimeInformation.RuntimeIdentifier}");
P("WaitAny named", () => WaitHandle.WaitAny(new WaitHandle[] { Named() }));
P("WaitAll named", () => WaitHandle.WaitAll(new WaitHandle[] { Named() }));
P("WaitAny named, named", () => WaitHandle.WaitAny(new WaitHandle[] { Named(), Named() }));
P("WaitAny set event, named", () => WaitHandle.WaitAny(new WaitHandle[] { new ManualResetEvent(true), Named() }));
P("WaitAny set event, named, 0 ms", () => WaitHandle.WaitAny(new WaitHandle[] { new ManualResetEvent(true), Named() }, 0));
P("WaitAny event, named, null", () => WaitHandle.WaitAny(new WaitHandle[] { new ManualResetEvent(true), Named(), null! }));
P("WaitAll event, named, -2 ms", () => WaitHandle.WaitAll(new WaitHandle[] { new ManualResetEvent(true), Named() }, -2));
P("WaitAny event, disposed named", () => { var m = Named(); m.Dispose(); return WaitHandle.WaitAny(new WaitHandle[] { new ManualResetEvent(true), m }); });
P("WaitAny disposed event, named", () => { var e = new ManualResetEvent(true); e.Dispose(); return WaitHandle.WaitAny(new WaitHandle[] { e, Named() }); });
P("WaitAll named twice", () => { var m = Named(); return WaitHandle.WaitAll(new WaitHandle[] { m, m }); });
P("WaitAll two instances of one", () => { var n = N(); return WaitHandle.WaitAll(new WaitHandle[] { new Mutex(false, n), new Mutex(false, n) }); });
P("WaitAny two instances of one", () => { var n = N(); return WaitHandle.WaitAny(new WaitHandle[] { new Mutex(false, n), new Mutex(false, n) }); });
P("interrupted WaitAny event, named", () => { Thread.CurrentThread.Interrupt(); string r = Try(() => WaitHandle.WaitAny(new WaitHandle[] { new ManualResetEvent(true), Named() })); return r + " / still interrupted: " + Try(() => { Thread.Sleep(0); Thread.Sleep(1); return false; }); });
P("SignalAndWait event, named", () => { var e = new ManualResetEvent(false); return $"{Try(() => WaitHandle.SignalAndWait(e, Named()))}, signaled: {e.WaitOne(0)}"; });
P("SignalAndWait event, named, 0 ms", () => { var e = new ManualResetEvent(false); return $"{Try(() => WaitHandle.SignalAndWait(e, Named(), 0, false))}, signaled: {e.WaitOne(0)}"; });
P("SignalAndWait own named, set event", () => { var m = Named(true); return $"{Try(() => WaitHandle.SignalAndWait(m, new AutoResetEvent(true)))}, released: {On(() => m.WaitOne(0))}"; });
P("SignalAndWait named, set event", () => { var m = Named(); var e = new AutoResetEvent(true); return $"{Try(() => WaitHandle.SignalAndWait(m, e))}, event still set: {e.WaitOne(0)}"; });
P("SignalAndWait own named, named", () => { var m = Named(true); return $"{Try(() => WaitHandle.SignalAndWait(m, Named()))}, released: {On(() => m.WaitOne(0))}"; });
P("SignalAndWait abandoned named, set event", () => { var m = AbandonedNamed(); var e = new AutoResetEvent(true); return $"{Try(() => WaitHandle.SignalAndWait(m, e))}, event still set: {e.WaitOne(0)}"; });
P("release abandoned named", () => { var m = AbandonedNamed(); return Try(() => { m.ReleaseMutex(); return "fine"; }) + ", then wait: " + Try(() => m.WaitOne(0)); });
P("held, all instances disposed: open", () => { var n = N(); var m = new Mutex(true, n); m.Dispose(); return $"{Mutex.TryOpenExisting(n, out var o)}, other thread gets it: {Try(() => On(() => o?.WaitOne(0)))}, this one: {Try(() => o?.WaitOne(0))}, twice released: {Try(() => { o!.ReleaseMutex(); o.ReleaseMutex(); return "fine"; })}"; });
P("held by a thread that ends, all instances disposed: open", () => { var n = N(); On(() => { var m = new Mutex(true, n); m.Dispose(); return 1; }); return $"{Mutex.TryOpenExisting(n, out var o)}, {Try(() => o?.WaitOne(0))}"; });
P("held by a waiting thread, all instances disposed: open", () => { var n = N(); using var go = new ManualResetEvent(false); using var done = new ManualResetEvent(false); var t = new Thread(() => { var m = new Mutex(true, n); m.Dispose(); done.Set(); go.WaitOne(); }); t.Start(); done.WaitOne(); var found = Mutex.TryOpenExisting(n, out var o); var free = Try(() => o?.WaitOne(0)); go.Set(); t.Join(); return $"{found}, free: {free}, after the end: {Try(() => o?.WaitOne(0))}"; });
P("held, disposed, collected: open", () => { var n = N(); void Hold() { var m = new Mutex(true, n); m.Dispose(); } Hold(); GC.Collect(); GC.WaitForPendingFinalizers(); return Mutex.TryOpenExisting(n, out _); });
P("disposed in the end: release by SafeWaitHandle", () => { var m = Named(true); var h = m.SafeWaitHandle; return $"{h.IsInvalid} {h.IsClosed}"; });
