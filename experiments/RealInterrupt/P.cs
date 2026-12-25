// Does Thread.Interrupt reach a thread that waits for a handle, or that is about to? Is the interrupt still there afterwards?
using System.Runtime.InteropServices;
Console.WriteLine($"# {RuntimeInformation.FrameworkDescription} {RuntimeInformation.RuntimeIdentifier}");
string Try(Func<object> f) { try { return f().ToString()!; } catch (AbandonedMutexException) { return "abandoned"; } catch (Exception e) { return e.GetType().Name; } }
string IsPending() => Try(() => { new ManualResetEvent(true).WaitOne(0); Thread.Sleep(0); return "no"; }) == "no" ? "gone" : "pending";
Mutex Named() => new(false, "fray-interrupt-" + Guid.NewGuid());
void Before(string name, Func<WaitHandle> create, int timeout)
{
    var result = ""; var t = new Thread(() => { var h = create(); Thread.CurrentThread.Interrupt(); result = Try(() => h.WaitOne(timeout)) + ", interrupt " + IsPending(); }) { IsBackground = true };
    t.Start(); Console.WriteLine($"interrupted before WaitOne({timeout}) of {name}: {(t.Join(1500) ? result : "hangs")}");
}
void During(string name, Func<WaitHandle, object> wait, Func<(WaitHandle, Action)> create)
{
    var result = ""; var (h, release) = create(); var t = new Thread(() => { result = Try(() => wait(h)) + ", interrupt " + IsPending(); }) { IsBackground = true };
    t.Start(); Thread.Sleep(150); var state = t.ThreadState; t.Interrupt(); var first = t.Join(400) ? "ends: " + result : "goes on waiting"; release();
    Console.WriteLine($"interrupted during {name} ({state}): {first}{(first[0] == 'g' ? ", then " + (t.Join(1500) ? result : "hangs") : "")}");
}
(WaitHandle, Action) Held(Func<Mutex> create) { var m = create(); var go = new ManualResetEventSlim(); var has = new ManualResetEventSlim(); new Thread(() => { m.WaitOne(); has.Set(); go.Wait(); m.ReleaseMutex(); }) { IsBackground = true }.Start(); has.Wait(); return (m, go.Set); }
foreach (var timeout in new[] { 0, 1, -1 })
{
    Before("a free mutex", () => new Mutex(), timeout); Before("a free named mutex", Named, timeout); Before("a set event", () => new AutoResetEvent(true), timeout);
}
foreach (var timeout in new[] { 0, 100 }) { Before("a held mutex", () => Held(() => new Mutex()).Item1, timeout); Before("a held named mutex", () => Held(Named).Item1, timeout); Before("an event", () => new AutoResetEvent(false), timeout); }
During("WaitOne of a mutex", h => h.WaitOne(), () => Held(() => new Mutex()));
During("WaitOne of a named mutex", h => h.WaitOne(), () => Held(Named));
During("WaitOne(1000) of a named mutex", h => h.WaitOne(1000), () => Held(Named));
During("WaitAny of a named mutex", h => WaitHandle.WaitAny(new[] { h }), () => Held(Named));
During("WaitAll of a named mutex", h => WaitHandle.WaitAll(new[] { h }), () => Held(Named));
During("SignalAndWait with a named mutex", h => WaitHandle.SignalAndWait(new AutoResetEvent(false), h), () => Held(Named));
