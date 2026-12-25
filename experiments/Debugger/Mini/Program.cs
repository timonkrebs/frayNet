// Mini <getters, separated by commas> <notifications: 0 = unknown, 1 = respected, 2 = ignored, and all threads may run> <hold in ms> <program and its arguments>
// Stops in Account.Inspect, shows properties of the account like the window "Locals" of an IDE, holds the program for a while, and continues.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using ClrDebug;

var getters = args[0].Split(',', StringSplitOptions.RemoveEmptyEntries); var notifications = args[1] != "0"; var force = args[1] == "2"; var hold = int.Parse(args[2]);
var commandLine = $"\"{Environment.ProcessPath}\" " + string.Join(" ", args.Skip(3).Select(a => $"\"{a}\"")); // Both are started with "dotnet".
const int Patience = 1500;
var watch = Stopwatch.StartNew();
void Log(string text) => Console.WriteLine($"{watch.ElapsedMilliseconds,6} {text}");
var shim = new DbgShim(NativeLibrary.Load(Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier), "*dbgshim*", SearchOption.AllDirectories).Single()));
var launched = shim.CreateProcessForLaunch(commandLine, true);
var started = new BlockingCollection<(CorDebug?, HRESULT)>();
PSTARTUP_CALLBACK callback = (pCordb, _, hr) => started.Add(pCordb == 0 ? (null, hr) : (new CorDebug((ICorDebug)new StrategyBasedComWrappers().GetOrCreateObjectForComInstance(pCordb, CreateObjectFlags.None)), hr));
var token = shim.RegisterForRuntimeStartup(launched.ProcessId, callback);
shim.ResumeProcess(launched.ResumeHandle);
var (debugger, error) = started.Take();
if (debugger == null) { Log($"cannot debug: {error}"); return 1; }
debugger.Initialize();
var events = new BlockingCollection<CorDebugManagedCallbackEventArgs>();
var handler = new CorDebugManagedCallback();
handler.OnAnyEvent += (_, e) => { e.Continue = false; events.Add(e); };
debugger.SetManagedHandler(handler);
var process = debugger.DebugActiveProcess(launched.ProcessId, false);
GC.KeepAlive(callback);

CorDebugModule? target = null;
var functions = new Dictionary<string, CorDebugFunction>();
var hits = 0;
var outcomes = new SortedDictionary<string, int>();

CorDebugFunction Find(string method)
{
    if (functions.TryGetValue(method, out var known)) return known;
    var import = target!.GetMetaDataInterface<MetaDataImport>();
    var type = import.FindTypeDefByName("Account", default);
    return functions[method] = target.GetFunctionFromToken(import.FindMethod(type, method, 0, 0));
}

unsafe int ReadInt(CorDebugValue value) { int result; ((CorDebugGenericValue)value).GetValue((nint)(&result)); return result; }

string Evaluate(CorDebugThread thread, string getter)
{
    var self = ((CorDebugILFrame)thread.ActiveFrame).GetArgument(0);
    if (!force) process.SetAllThreadsDebugState(CorDebugThreadState.THREAD_SUSPEND, thread.Raw);
    var eval = thread.CreateEval();
    eval.CallFunction(Find("get_" + getter).Raw, 1, [self.Raw]);
    process.Continue(false);
    var reason = "";
    for (var attempt = 0; ;)
    {
        if (!events.TryTake(out var e, Patience))
        {
            if (attempt++ > 2) return "LOST: the evaluation does not end";
            process.Stop(0);
            Log($"   {getter}: timed out, abort number {attempt}");
            reason = "timed out";
            if (attempt == 1) eval.Abort(); else eval.RudeAbort();
            process.Continue(false);
            continue;
        }
        switch (e)
        {
            case EvalCompleteCorDebugManagedCallbackEventArgs:
                var hr = eval.TryGetResult(out var value);
                process.SetAllThreadsDebugState(CorDebugThreadState.THREAD_RUN, null!);
                return hr == HRESULT.CORDBG_S_FUNC_EVAL_ABORTED ? reason : hr != HRESULT.S_OK ? hr.ToString() : $"= {ReadInt(value)}" + (reason == "" ? "" : $" ({reason})");
            case EvalExceptionCorDebugManagedCallbackEventArgs:
                process.SetAllThreadsDebugState(CorDebugThreadState.THREAD_RUN, null!);
                return reason == "" ? "exception" : reason;
            case CustomNotificationCorDebugManagedCallbackEventArgs when !force:
                reason = "needs all threads";
                eval.Abort();
                break;
            case ExitProcessCorDebugManagedCallbackEventArgs:
                return "THE PROCESS HAS ENDED";
        }
        process.Continue(false);
    }
}

while (true)
{
    if (!events.TryTake(out var e, 90000)) { Log("NOTHING HAPPENS ANY MORE"); try { process.Stop(0); process.Terminate(1); } catch (Exception x) { Log(x.Message); } return 2; }
    switch (e)
    {
        case LoadModuleCorDebugManagedCallbackEventArgs m when Path.GetFileName(m.Module.Name) == "Debug.Target.dll":
            target = m.Module;
            Find("Inspect").CreateBreakpoint();
            break;
        case LoadModuleCorDebugManagedCallbackEventArgs m when Path.GetFileName(m.Module.Name) == "System.Private.CoreLib.dll" && notifications:
            var import = m.Module.GetMetaDataInterface<MetaDataImport>();
            var outer = import.FindTypeDefByName("System.Diagnostics.Debugger", default);
            process.SetEnableCustomNotification(m.Module.GetClassFromToken(import.FindTypeDefByName("CrossThreadDependencyNotification", (mdToken)(int)outer)).Raw, true);
            break;
        case BreakpointCorDebugManagedCallbackEventArgs b:
            hits++;
            if (hold > 0 && hits == 1) { Log($"holding for {hold} ms"); Thread.Sleep(hold); }
            foreach (var getter in getters)
            {
                var text = Evaluate(b.Thread, getter);
                Log($"hit {hits}, thread {b.Thread.Id}: {getter} {text}");
                if (text.StartsWith("LOST")) { process.Terminate(1); return 3; }
            }
            break;
        case ExitProcessCorDebugManagedCallbackEventArgs:
            Log($"the program has ended after {hits} hits");
            return 0;
    }
    process.Continue(false);
}
