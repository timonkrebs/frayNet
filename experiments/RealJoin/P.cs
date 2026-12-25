// What an interrupt does to Thread.Join: before, during and after the wait.
using System.Runtime.InteropServices;

Console.WriteLine($"# {RuntimeInformation.FrameworkDescription} {RuntimeInformation.RuntimeIdentifier}");
var ended = new Thread(() => { });
ended.Start();
ended.Join();
var waits = new (string Name, Func<Thread, bool> Join)[]
{
    ("Join()", t => { t.Join(); return true; }),
    ("Join(300)", t => t.Join(300)),
    ("Join(300 ms)", t => t.Join(TimeSpan.FromMilliseconds(300))),
    ("Join(1)", t => t.Join(1)),
    ("Join(0)", t => t.Join(0)),
    ("Join(0 ms)", t => t.Join(TimeSpan.Zero)),
};
foreach (var (name, join) in waits)
{
    Console.WriteLine($"{name} of an ended thread, interrupted before: {InThread(() => { Thread.CurrentThread.Interrupt(); return join(ended); })}");
    Console.WriteLine($"{name} of a running thread, interrupted before: {WithRunning(t => InThread(() => { Thread.CurrentThread.Interrupt(); return join(t); }))}");
    Console.WriteLine($"{name} of a running thread, interrupted during: {WithRunning(t => InThread(() => join(t), thread => { Thread.Sleep(100); thread.Interrupt(); }))}");
}
Console.WriteLine($"Join() of itself, interrupted: {InThread(() => Thread.CurrentThread.Join(100), thread => { Thread.Sleep(30); thread.Interrupt(); })}");
Console.WriteLine($"Join() of a thread that was not started, interrupted before: {InThread(() => { Thread.CurrentThread.Interrupt(); return new Thread(() => { }).Join(1); })}");

string WithRunning(Func<Thread, string> test)
{
    var other = new Thread(() => Thread.Sleep(600));
    other.Start();
    var result = test(other);
    other.Join();
    return result;
}

string InThread(Func<bool> wait, Action<Thread>? then = null)
{
    var result = "";
    var thread = new Thread(() =>
    {
        try
        {
            result = $"returns {wait()}";
        }
        catch (Exception e)
        {
            result = e.GetType().Name;
        }
        try
        {
            Thread.Sleep(0);
            result += ", no interrupt left";
        }
        catch (ThreadInterruptedException)
        {
            result += ", still interrupted";
        }
    });
    thread.Start();
    then?.Invoke(thread);
    thread.Join();
    return result;
}
