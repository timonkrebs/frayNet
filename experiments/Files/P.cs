using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using Fray;
using Fray.Rewriter;

// Files <Fray.TargetCode.dll>: whether .NET reads files at once or later, whether pipes wait for a reader, and what Fray makes of it.
if (args is ["busy"])
{
    // Ends together with the process that has started it, or after a while.
    var end = Stopwatch.StartNew();
    for (var i = 0; i < Environment.ProcessorCount; i++)
    {
        new Thread(() => { var x = 0; while (true) { x++; } }) { IsBackground = true }.Start();
    }
    Console.In.ReadToEndAsync().Wait(TimeSpan.FromMinutes(5));
    return;
}
var busy = new List<Process>();
if (args is [_, "busy", ..])
{
    for (var i = 0; i < 2; i++)
    {
        busy.Add(Process.Start(new ProcessStartInfo(Environment.ProcessPath!, [typeof(Program).Assembly.Location, "busy"]) { RedirectStandardInput = true })!);
    }
    Thread.Sleep(1000);
}
Console.WriteLine($"== .NET {Environment.Version} on {Environment.OSVersion}, {Environment.ProcessorCount} processors, {(busy.Count > 0 ? "busy" : "idle")}");

// How many of 100 reads have completed by the time the method returns, and how many methods have never waited.
void Reads(string name, string? content, bool isFresh)
{
    var line = new List<string>();
    var types = new Dictionary<string, int>();
    var shared = Path.GetTempFileName();
    if (content != null)
    {
        File.WriteAllText(shared, content);
    }
    for (var block = 0; block < 20; block++)
    {
        var completed = 0;
        for (var i = 0; i < 100; i++)
        {
            var path = shared;
            if (isFresh)
            {
                path = Path.GetTempFileName();
                if (content != null)
                {
                    File.WriteAllText(path, content);
                }
            }
            var task = File.ReadAllTextAsync(path);
            completed += task.IsCompleted ? 1 : 0;
            var type = task.GetType().Name;
            types[type] = types.GetValueOrDefault(type) + 1;
            task.Wait();
            if (isFresh)
            {
                File.Delete(path);
            }
        }
        line.Add(completed.ToString());
    }
    File.Delete(shared);
    Console.WriteLine($"{name}: {string.Join(' ', line)}; {string.Join(", ", types.Select(type => $"{type.Value} x {type.Key}"))}");
}
Reads("empty, new files", null, true);
Reads("empty, same file", null, false);
Reads("7 bytes, new files", "content", true);
Reads("7 bytes, same file", "content", false);

string Pipe(int size, bool fromServer)
{
    var name = $"fray-{Guid.NewGuid():N}"[..16];
    using var server = size < 0
        ? new NamedPipeServerStream(name, PipeDirection.InOut)
        : new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.None, size, size);
    using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut);
    client.Connect();
    server.WaitForConnection();
    PipeStream from = fromServer ? server : client, to = fromServer ? client : server;
    var write = Task.Run(() => from.WriteByte(1));
    var isBlocked = !write.Wait(1000);
    to.ReadByte();
    write.Wait();
    return isBlocked ? "waits" : "returns";
}
Console.WriteLine($"pipe: default {Pipe(-1, true)}/{Pipe(-1, false)}, size 0 {Pipe(0, true)}/{Pipe(0, false)}, size 64 {Pipe(64, true)}/{Pipe(64, false)}");

if (args.Length > 0)
{
    var dll = Path.Combine(Path.GetTempPath(), $"Rewritten{Environment.ProcessId}.dll");
    AssemblyRewriter.Rewrite(new RewriterOptions { InputPath = args[0], OutputPath = dll, NewAssemblyName = "Rewritten" });
    var assembly = Assembly.LoadFrom(dll);
    foreach (var name in new[] { "AssumesThatAFileIsFaster", "AssumesThatFilesKeepTheirOrder", "AddsUpTheLengthsOfFiles" })
    {
        var target = assembly.GetType("Fray.TargetCode.LibraryTaskTargets")!.GetMethod(name)!.CreateDelegate<Action>();
        var iterations = new List<int>();
        var missed = 0;
        var watch = Stopwatch.StartNew();
        for (var seed = 0; seed < 150 && watch.Elapsed.TotalSeconds < 45; seed++)
        {
            var result = FrayTestRunner.Run(target, new FrayConfiguration { Iterations = 1000, Seed = seed, AllowUncontrolledThreads = true });
            iterations.Add(result.Iterations);
            missed += result.BugFound == null ? 1 : 0;
        }
        Console.WriteLine($"{name}: missed {missed} of {iterations.Count}, iterations {string.Join(' ', iterations)}");
    }
}
foreach (var process in busy)
{
    process.StandardInput.Close();
    process.WaitForExit();
}
