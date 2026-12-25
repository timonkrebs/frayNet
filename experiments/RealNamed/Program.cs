using System.Runtime.InteropServices;
string N() => "fray-probe-" + Guid.NewGuid().ToString("N");
string Try(Func<object?> f) { try { return f()?.ToString() ?? "null"; } catch (Exception e) { return $"{e.GetType().Name}: {e.Message.Replace("\n", "|")}"; } }
T On<T>(Func<T> f) { T r = default!; Exception? e = null; var t = new Thread(() => { try { r = f(); } catch (Exception x) { e = x; } }); t.Start(); if (!t.Join(3000)) throw new Exception("HANG"); if (e != null) throw e; return r; }
Console.WriteLine($"# {RuntimeInformation.FrameworkDescription}");
{ var n = N(); var a = new Mutex(false, n); a.WaitOne(); a.Dispose(); var b = new Mutex(false, n, out var c); Console.WriteLine($"only instance disposed while held: new one createdNew={c}, other thread gets it: {Try(() => On(() => b.WaitOne(0)))}, same thread: {Try(() => b.WaitOne(0))}"); b.Dispose(); }
{ var n = N(); var a = new Mutex(true, n); a.Dispose(); Console.WriteLine($"held and disposed: TryOpenExisting={Mutex.TryOpenExisting(n, out _)}"); }
{ var n = N(); var a = new Mutex(false, n); Console.WriteLine($"open twice: {Mutex.TryOpenExisting(n, out var b)}, same object {ReferenceEquals(a, b)}, held through the other: {b!.WaitOne()} {Try(() => On(() => a.WaitOne(0)))} released through the first: {Try(() => { a.ReleaseMutex(); return "ok"; })}"); }
{ var n = N(); var a = new Mutex(false, n); var t = On(() => { var m = new Mutex(false, n); m.WaitOne(); m.Dispose(); return 1; }); Console.WriteLine($"owner disposed its instance and ended: {Try(() => a.WaitOne(0))}"); }
{ var n = N(); var a = new Mutex(true, n, out var c1); var b = new Mutex(true, n, out var c2); Console.WriteLine($"twice initially owned by the same thread: {c1} {c2}"); a.ReleaseMutex(); Console.WriteLine($"  after one release another thread gets it: {Try(() => On(() => b.WaitOne(0)))}"); }
{ var a = new Mutex(false, N()); var b = new Mutex(false); a.WaitOne(); Console.WriteLine($"WaitAll with a named one: {Try(() => WaitHandle.WaitAll(new WaitHandle[] { a, b }))}"); Console.WriteLine($"WaitAny with a named one: {Try(() => WaitHandle.WaitAny(new WaitHandle[] { new ManualResetEvent(false), a }))}"); }
Console.WriteLine($"name with slash: {Try(() => new Mutex(false, "a/b"))} | open: {Try(() => Mutex.TryOpenExisting("a/b", out _))}");
Console.WriteLine($"name with other prefix: {Try(() => new Mutex(false, "Foo\\b"))} | open: {Try(() => Mutex.TryOpenExisting("Foo\\b", out _))}");
Console.WriteLine($"long name: {Try(() => new Mutex(false, new string('x', 300)))} | open: {Try(() => Mutex.TryOpenExisting(new string('x', 300), out _))}");
