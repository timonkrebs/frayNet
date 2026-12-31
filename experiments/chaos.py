#!/usr/bin/env python3
"""chaos.py patch <dotnet dir>: adds random delays to the engine in place, wherever a thread may lose the processor. Only for copies.
chaos.py run <dotnet dir> <version> <minutes> <one delay per so many places> [like|replay|<part of a name>|…]: runs tests again and again with delays, several processes at once.
If a test fails, its message also tells where threads have lost their turn because of a delay, and where they have noticed it."""
import os,re,subprocess,sys,time
from concurrent.futures import ThreadPoolExecutor
mode,R=sys.argv[1],os.path.abspath(sys.argv[2])
CHAOS='''using System.Collections.Concurrent;
using System.Diagnostics;
namespace Fray.Core;
/// <summary>Only for experiments: delays at places where a thread may lose the processor.</summary>
internal static class Chaos
{
    private static int Of(string name, int normal) => int.Parse(Environment.GetEnvironmentVariable(name) ?? $"{normal}");
    private static readonly int N = Of("CHAOS", 0), Ms = Of("CHAOS_MS", 30), Sleeps = Of("CHAOS_SLEEPS", 0);
    public static readonly bool IsOn = N > 0;
    /// <summary>After so many milliseconds without a sign, others go on without a thread.</summary>
    public static readonly double LimitMs = Of("CHAOS_LIMIT", 20);
    public static int Count;
    /// <summary>Whether the thread is about to really read or write. In reality, this only takes some nanoseconds.</summary>
    [ThreadStatic] public static bool IsBeforeAccess;
    private static readonly ConcurrentQueue<string> Lost = new();
    public static void Begin() => Lost.Clear();
    public static string Report() => string.Concat(Lost.TakeLast(12).Select(text => $"\\n-- A delay was too long here:\\n{text}"));
    /// <summary>What must be true whatever happens. Otherwise, two threads soon run at the same time.</summary>
    public static void Verify(bool condition, string message)
    {
        if (!condition) Environment.FailFast($"CHAOS: {message}\\n{new StackTrace(1, fNeedFileInfo: true)}{Report()}");
    }
    public static void Delay()
    {
        if (N == 0 || Random.Shared.Next(N) != 0) return;
        if (FrayRuntime.CurrentThreadContext is not { } thread || thread.Thread != Thread.CurrentThread) return;
        Interlocked.Increment(ref Count);
        if (Sleeps > 0 && Random.Shared.Next(100) < Sleeps)
        {
            try { Thread.Sleep(Random.Shared.Next(1, 4)); } catch (ThreadInterruptedException) { RealWait.OnInterrupt(); }
        }
        else
        {
            var start = Stopwatch.GetTimestamp();
            var ms = Ms * (0.5 + Random.Shared.NextDouble());
            while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < ms) Thread.SpinWait(200);
        }
        if (thread.Presence.IsAway)
        {
            var frames = new StackTrace(1, fNeedFileInfo: true).ToString().Split('\\n').Where(line => line.Length > 0).Take(14)
                .Select(line => System.Text.RegularExpressions.Regex.Replace(line, @" in .*[/\\\\]", " in "));
            Lost.Enqueue($"thread {thread.Index}\\n{string.Join('\\n', frames)}");
        }
    }
}
'''
def edit(p,*pairs):
    p=f'{R}/src/Fray/{p}'; s=open(p,encoding='utf-8',newline='').read()
    for a,b in pairs:
        assert s.count(a)==1,(p,s.count(a),a[:90]); s=s.replace(a,b)
    open(p,'w',encoding='utf-8',newline='').write(s)
if mode=='patch':
    open(R+'/src/Fray/Core/Chaos.cs','w',encoding='utf-8').write(CHAOS)
    edit('FrayRuntime.cs',('        threadContext.Presence.Arrive();\n        return active;','        threadContext.Presence.Arrive();\n        Chaos.Delay();\n        return active;'))
    edit('Core/ThreadContext.cs',('        Interlocked.Increment(ref _turns);\n        _signal.Release();','        Chaos.Verify(Interlocked.Increment(ref _turns) == 1, $"Thread {Index} has two turns.");\n        _signal.Release();'))
    edit('Core/RunContext.cs',('        nextThread.IsCalledByLibrary = null;\n        _runningThread = nextThread;\n','        Chaos.Verify(!Absences.Contains(nextThread), $"Thread {nextThread.Index} is away, and cannot have its turn.");\n        nextThread.IsCalledByLibrary = null;\n        _runningThread = nextThread;\n'),
     ('        var currentThread = _registeredThreads[_currentThreadIndex];\n        VerifyOrReport(','        var currentThread = _registeredThreads[_currentThreadIndex];\n        Chaos.Verify(currentThread.Thread == Thread.CurrentThread, $"{Thread.CurrentThread.Name} goes on although it is the turn of thread {currentThread.Index}.");\n        VerifyOrReport('))
    edit('Core/RunContext.cs',('            presence.ArriveInFray();','            Chaos.Delay();\n            presence.ArriveInFray();\n            Chaos.Delay();'),
     ('        public void Dispose() => _presence?.LeaveFray();','        public void Dispose()\n        {\n            Chaos.Delay();\n            _presence?.LeaveFray();\n            if (!Chaos.IsBeforeAccess) Chaos.Delay();\n            Chaos.IsBeforeAccess = false;\n        }'),
     ('        if (FindUnknownLock(context))\n        {\n            return;\n        }\n        context.PendingOperation = new MemoryOperation(resourceId, type);\n        context.State = FrayThreadState.Runnable;\n        ScheduleNextOperation(true);\n','        if (FindUnknownLock(context))\n        {\n            Chaos.IsBeforeAccess = true;\n            return;\n        }\n        context.PendingOperation = new MemoryOperation(resourceId, type);\n        context.State = FrayThreadState.Runnable;\n        ScheduleNextOperation(true);\n        Chaos.IsBeforeAccess = true;\n'),
     ('        Step = 0;\n        BugFound = null;\n','        Step = 0;\n        Chaos.Begin();\n        BugFound = null;\n'),
     ('        ErrorReport = report.ToString();','        ErrorReport = report.Append(Chaos.Report()).ToString();'))
    edit('Primitives/ControlledThreadLifecycle.cs',('        if (!context.Presence.TryArriveInFray())\n','        Chaos.Delay();\n        var isHere = context.Presence.TryArriveInFray();\n        Chaos.Delay();\n        if (!isHere)\n'))
    edit('Core/Presence.cs',('        Volatile.Write(ref _depthInFray, 0);\n        return depth;','        Volatile.Write(ref _depthInFray, 0);\n        if (depth > 0) Chaos.Delay();\n        return depth;'),
     ('        // In this order: see TryArriveInFray.\n        Volatile.Write(ref _depthInFray, depth);\n','        Chaos.Delay();\n        // In this order: see TryArriveInFray.\n        Volatile.Write(ref _depthInFray, depth);\n'))
    edit('Core/Lookout.cs',('        WithWork = new(maxMs: LimitTo(5000), minMs: LimitTo(500));\n','        WithWork = Chaos.IsOn ? new(Chaos.LimitMs, Chaos.LimitMs) : new(maxMs: LimitTo(5000), minMs: LimitTo(500));\n'),
     ('        WithSpinning = new(maxMs: LimitTo(500), minMs: LimitTo(100));','        WithSpinning = Chaos.IsOn ? new(Chaos.LimitMs / 2, Chaos.LimitMs / 2) : new(maxMs: LimitTo(500), minMs: LimitTo(100));'),
     ('execution.IsRecorded ? WithWork.MaxMilliseconds : ','execution.IsRecorded ? 5000 : '),
     ('private const double MinWorkMs = 20;','private static readonly double MinWorkMs = Chaos.IsOn ? Chaos.LimitMs / 2 : 20;'))
    print('patched',R); sys.exit()
V,MIN,N=sys.argv[3],float(sys.argv[4]),sys.argv[5]; F='|'.join('FullyQualifiedName~'+n for n in (sys.argv[6] if len(sys.argv)>6 else 'like').replace('like','BehavesLikeInDotNet|LibraryLockTests').replace('replay','EveryFailureReplaysExactly|FailuresReplayExactly|RepeatsWho|BugsCanBeReplayed|RacesCanBeReplayed|CallbackTests.Replays|RewrittenLostUpdate|SavedFailing|ReportWithoutSaved|DeadlockReplays|RepeatsWhatItHasFound|RepeatsHowFast|LibraryLockTests').split('|'))
OUT=os.environ.get('OUT',os.path.dirname(os.path.abspath(__file__))+'/out/chaos'); os.makedirs(OUT,exist_ok=True); start=time.time(); end=start+60*MIN
dll=f'{R}/tests/Fray.Tests/bin/Release/net{V}.0/Fray.Tests.dll'; env={**os.environ,'CHAOS':N,'TZ':'Asia/Kathmandu'}
for k,v in (('CHAOS_LIMIT','6'),('CHAOS_MS','10'),('CHAOS_SLEEPS','10')): env.setdefault(k,v)
l=subprocess.run(['dotnet','vstest',dll,'--ListTests'],capture_output=True,text=True).stdout
classes=sorted({m[1] for m in re.finditer(r'^\s+Fray\.Tests\.(\w+)\.(?:BehavesLikeInDotNet|\w+)',l,re.M) if any(x.split('~')[1] in m[0] for x in F.split('|'))})
print(f'{len(classes)} classes, one delay per {N} places, .NET {V}',flush=True); passed={}; failed={}
def run(job):
    r,c=job; left=end-time.time()
    if left<20: return
    o=f'{OUT}/{V}-{r}-{c}.txt'
    with open(o,'w') as f:
        p=subprocess.Popen(['dotnet','vstest',dll,f'--TestCaseFilter:(FullyQualifiedName~Fray.Tests.{c}.)&({F})','--logger:console;verbosity=normal'],stdout=f,stderr=subprocess.STDOUT,env=env)
        try: p.wait(left)
        except subprocess.TimeoutExpired: p.kill(); p.wait()
    t=open(o,errors='replace').read(); passed[c]=passed.get(c,0)+len(re.findall(r'^  Passed ',t,re.M))
    for m in re.finditer(r'^  Failed Fray\.Tests\.(.*?) \[[^\n]*\n(.*?)(?=^  (?:Passed|Failed|Skipped) |^\[xUnit|^Test Run|\Z)',t,re.M|re.S):
        failed[m[1]]=failed.get(m[1],0)+1; print(f'== {time.time()-start:.0f} s, round {r}: FAILED {m[1]}\n{m[2][:9000]}',flush=True)
    if 'crashed' in t or 'Test Run Aborted' in t: failed[c+' (crashed)']=1; i=max(0,t.find('CHAOS: ')); print(f'== round {r}: {c} CRASHED\n{t[i:i+9000] if i else t[-4000:]}',flush=True)
with ThreadPoolExecutor(int(os.environ.get('WORKERS','4'))) as p: list(p.map(run,((r,c) for r in range(1,100) for c in classes)))
print(f'CHAOS .NET {V}: {sum(passed.values())} passed, {sum(failed.values())} failed after {time.time()-start:.0f} s'); [print(f'  {n}x {k}') for k,n in sorted(failed.items())]; sys.exit(bool(failed))
