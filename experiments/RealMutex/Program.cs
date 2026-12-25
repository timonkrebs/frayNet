using System.Runtime.InteropServices;
string N() => "fray-probe-" + Guid.NewGuid().ToString("N");
string Try(Func<object?> f) { try { return f()?.ToString() ?? "null"; } catch (AbandonedMutexException e) { return $"AbandonedMutexException(index {e.MutexIndex}, mutex {(e.Mutex == null ? "null" : "set")})"; } catch (Exception e) { return $"{e.GetType().Name}: {e.Message.Replace("\r", "").Replace("\n", "|")}"; } }
string Do(Action a) => Try(() => { a(); return "fine"; });
void P(string name, Func<object?> f) => Console.WriteLine($"{name}: {Try(f)}");
T On<T>(Func<T> f, bool sta = false) { T r = default!; Exception? e = null; var t = new Thread(() => { try { r = f(); } catch (Exception x) { e = x; } }) { IsBackground = true }; if (sta && OperatingSystem.IsWindows()) t.SetApartmentState(ApartmentState.STA); t.Start(); if (!t.Join(3000)) throw new Exception("HANG"); if (e != null) throw e; return r; }
Mutex Abandoned() { var m = new Mutex(); On(() => m.WaitOne()); return m; }
Console.WriteLine($"# {RuntimeInformation.FrameworkDescription} {RuntimeInformation.RuntimeIdentifier}");
Console.WriteLine("== somebody else has abandoned it");
P("release", () => { var m = Abandoned(); return $"{Do(m.ReleaseMutex)}, again: {Do(m.ReleaseMutex)}, then wait: {Try(() => m.WaitOne(0))}, wait again: {Try(() => m.WaitOne(0))}, release: {Do(m.ReleaseMutex)} {Do(m.ReleaseMutex)} {Do(m.ReleaseMutex)}"; });
P("release after it was taken over", () => { var m = Abandoned(); try { m.WaitOne(); } catch (AbandonedMutexException) { } m.ReleaseMutex(); return Do(m.ReleaseMutex); });
P("release while another one has taken it over", () => { var m = Abandoned(); using var go = new ManualResetEvent(false); using var took = new ManualResetEvent(false); var t = new Thread(() => { try { m.WaitOne(); } catch (AbandonedMutexException) { } took.Set(); go.WaitOne(); m.ReleaseMutex(); }); t.Start(); took.WaitOne(); var r = Do(m.ReleaseMutex); go.Set(); t.Join(); return r; });
P("not owned", () => Do(new Mutex().ReleaseMutex));
P("signal it and wait for a set event", () => { var m = Abandoned(); var e = new AutoResetEvent(true); return $"{Try(() => WaitHandle.SignalAndWait(m, e))}, event still set: {e.WaitOne(0)}, then wait: {Try(() => m.WaitOne(0))}"; });
P("signal it and wait for an unset event", () => { var m = Abandoned(); var e = new AutoResetEvent(false); return $"{Try(() => WaitHandle.SignalAndWait(m, e, 0, false))}, then wait: {Try(() => m.WaitOne(0))}"; });
P("signal it and wait for it", () => { var m = Abandoned(); return $"{Try(() => WaitHandle.SignalAndWait(m, m, 0, false))}, then wait: {Try(() => m.WaitOne(0))}"; });
P("signal a mutex that nobody owns", () => { var m = new Mutex(); var e = new AutoResetEvent(true); return $"{Try(() => WaitHandle.SignalAndWait(m, e))}, event still set: {e.WaitOne(0)}"; });
P("signal a full semaphore", () => { var s = new Semaphore(1, 1); var e = new AutoResetEvent(true); return $"{Try(() => WaitHandle.SignalAndWait(s, e))}, event still set: {e.WaitOne(0)}"; });
P("signal an own mutex, wait for an abandoned one", () => { var m = new Mutex(true); var other = Abandoned(); return $"{Try(() => WaitHandle.SignalAndWait(m, other))}, other thread gets the first: {On(() => m.WaitOne(0))}, the second: {On(() => other.WaitOne(0))}"; });
P("signal and wait for the same own mutex", () => { var m = new Mutex(true); return $"{Try(() => WaitHandle.SignalAndWait(m, m, 0, false))}, release: {Do(m.ReleaseMutex)} {Do(m.ReleaseMutex)}"; });
Console.WriteLine("== single-threaded apartments");
P("state", () => On(() => Thread.CurrentThread.GetApartmentState(), sta: true));
P("WaitAll 1", () => On(() => WaitHandle.WaitAll(new WaitHandle[] { new AutoResetEvent(true) }), sta: true));
P("WaitAll 2", () => On(() => WaitHandle.WaitAll(new WaitHandle[] { new AutoResetEvent(true), new AutoResetEvent(true) }), sta: true));
P("WaitAll 2, invalid timeout", () => On(() => WaitHandle.WaitAll(new WaitHandle[] { new AutoResetEvent(true), new AutoResetEvent(true) }, -2), sta: true));
P("WaitAll 2, one is null", () => On(() => WaitHandle.WaitAll(new WaitHandle[] { new AutoResetEvent(true), null! }), sta: true));
P("WaitAny 63", () => On(() => WaitHandle.WaitAny(Enumerable.Range(0, 63).Select(_ => (WaitHandle)new AutoResetEvent(true)).ToArray()), sta: true));
P("WaitAny 64", () => On(() => WaitHandle.WaitAny(Enumerable.Range(0, 64).Select(_ => (WaitHandle)new AutoResetEvent(true)).ToArray()), sta: true));
P("WaitAny 64 without sta", () => On(() => WaitHandle.WaitAny(Enumerable.Range(0, 64).Select(_ => (WaitHandle)new AutoResetEvent(true)).ToArray())));
P("SignalAndWait", () => On(() => WaitHandle.SignalAndWait(new AutoResetEvent(false), new AutoResetEvent(true)), sta: true));
P("Task.WaitAll 2", () => On(() => { Task.WaitAll(Task.Delay(10), Task.Delay(20)); return "fine"; }, sta: true));
P("CountdownEvent etc.", () => On(() => { using var c = new CountdownEvent(1); c.Signal(); c.Wait(); using var s = new SemaphoreSlim(1); s.Wait(); return "fine"; }, sta: true));
Console.WriteLine("== duplicates");
P("WaitAll with the same twice", () => { var e = new AutoResetEvent(true); return WaitHandle.WaitAll(new WaitHandle[] { e, e }); });
P("WaitAny with the same twice", () => { var e = new AutoResetEvent(true); return WaitHandle.WaitAny(new WaitHandle[] { e, e }); });
Console.WriteLine("== names");
foreach (var name in new[] { "", "a/b", "a\\b", "Local\\a\\b", "Global\\" + N(), "global\\" + N(), "local\\" + N(), "Local\\", "Global\\", "Session\\1\\x", new string('x', 255), new string('x', 261), new string('x', 40000), "with space", "ümlaut" })
{
    P($"'{(name.Length > 40 ? name.Length + " times x" : name)}' create", () => { using var m = new Mutex(false, name, out var created); return $"created {created}"; });
    P("  open", () => Mutex.TryOpenExisting(name, out _));
}
{ var n = N(); using var m = new Mutex(false, n); P("other case", () => Mutex.TryOpenExisting(n.ToUpperInvariant(), out _)); P("Local prefix", () => Mutex.TryOpenExisting("Local\\" + n, out _)); P("Global prefix", () => Mutex.TryOpenExisting("Global\\" + n, out _)); }
if (OperatingSystem.IsWindows())
{
    Console.WriteLine("== named events and semaphores");
    var n = N(); using var e = new EventWaitHandle(true, EventResetMode.AutoReset, n, out var created); Console.WriteLine($"event created {created}");
    P("another event", () => { using var again = new EventWaitHandle(false, EventResetMode.ManualReset, n, out var c); return $"created {c}, set: {again.WaitOne(0)}, then {e.WaitOne(0)}"; });
    P("mutex of that name", () => new Mutex(false, n)); P("open mutex of that name", () => Mutex.TryOpenExisting(n, out _)); P("open existing mutex of that name", () => Mutex.OpenExisting(n));
    P("semaphore of that name", () => new Semaphore(0, 1, n));
    var s = N(); using var first = new Semaphore(1, 3, s, out created); P("another semaphore", () => { using var again = new Semaphore(0, 9, s, out var c); return $"created {c}, count {again.Release()}"; });
}
#if NET10_0_OR_GREATER
Console.WriteLine("== scopes");
var all = new (string Name, NamedWaitHandleOptions? Options)[] { ("none", null), ("user+session", new()), ("user", new() { CurrentSessionOnly = false }), ("session", new() { CurrentUserOnly = false }), ("neither", new() { CurrentUserOnly = false, CurrentSessionOnly = false }) };
Mutex Create(bool owned, string name, NamedWaitHandleOptions? options, out bool created) => options is { } o ? new Mutex(owned, name, o, out created) : new Mutex(owned, name, out created);
foreach (var prefix in new[] { "", "Local\\", "Global\\" })
foreach (var (first, options) in all)
{
    Console.WriteLine($"-- '{prefix}' created with {first}");
    var n = prefix + N(); Mutex? m = null;
    P("  itself", () => { m = Create(true, n, options, out var created); return $"created {created}"; });
    if (m == null) continue;
    foreach (var (second, others) in all)
    {
        P($"  open with {second}", () => { Mutex? o; var found = others is { } x ? Mutex.TryOpenExisting(n, x, out o) : Mutex.TryOpenExisting(n, out o); return $"{found}, same one: {(o == null ? "-" : !On(() => o.WaitOne(0)))}"; });
        P($"  OpenExisting with {second}", () => { var o = others is { } x ? Mutex.OpenExisting(n, x) : Mutex.OpenExisting(n); o.Dispose(); return "fine"; });
        P($"  create with {second}", () => { var o = Create(false, n, others, out var created); var same = !On(() => o.WaitOne(0)); o.Dispose(); return $"created {created}, same one: {same}"; });
    }
    m.ReleaseMutex(); m.Dispose();
}
#endif
