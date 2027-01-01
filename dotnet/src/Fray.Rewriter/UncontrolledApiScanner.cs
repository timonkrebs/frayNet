using System.Text.RegularExpressions;
using Fray.Interception;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Fray.Rewriter;

/// <summary>
/// Finds the concurrency APIs that are left in an assembly after its calls were
/// redirected. Everything in the concurrency namespaces counts unless it is
/// known to be harmless, so APIs nobody has thought of are reported as well.
/// </summary>
internal sealed class UncontrolledApiScanner
{
    private const string Threading = "System.Threading.";
    private const string Tasks = "System.Threading.Tasks.";
    private const string CompilerServices = "System.Runtime.CompilerServices.";
    private const string AsyncLinq = "System.Linq.AsyncEnumerable";

    /// <summary>Members that neither wait, nor run code on other threads, nor show their progress.</summary>
    private static readonly Dictionary<string, string> Harmless = new()
    {
        [Threading + "Thread"] =
            "CurrentThread ManagedThreadId Name IsBackground Priority CurrentCulture " +
            "CurrentUICulture CurrentPrincipal ExecutionContext ApartmentState GetApartmentState SetApartmentState " +
            "TrySetApartmentState AllocateDataSlot AllocateNamedDataSlot GetNamedDataSlot FreeNamedDataSlot GetData " +
            "SetData GetHashCode GetCurrentProcessorId GetDomain GetDomainID MemoryBarrier BeginCriticalRegion " +
            "EndCriticalRegion BeginThreadAffinity EndThreadAffinity DisableComObjectEagerCleanup",
        [Threading + "Monitor"] = "LockContentionCount",
        [Threading + "Interlocked"] = "MemoryBarrier MemoryBarrierProcessWide",
        [Threading + "Volatile"] = "ReadBarrier WriteBarrier",
        [Threading + "SpinWait"] = "Count NextSpinWillYield Reset",
        [Threading + "ThreadPool"] =
            "SetMinThreads SetMaxThreads GetMinThreads GetMaxThreads GetAvailableThreads ThreadCount " +
            "PendingWorkItemCount CompletedWorkItemCount",
        [Threading + "CancellationToken"] = "None CanBeCanceled Equals GetHashCode op_Equality op_Inequality",
        [Threading + "CancellationTokenSource"] = "Token",
        [Threading + "CancellationTokenRegistration"] = "Token Equals GetHashCode op_Equality op_Inequality",
        [Threading + "SynchronizationContext"] =
            "Current SetSynchronizationContext CreateCopy OperationStarted OperationCompleted Send " +
            "IsWaitNotificationRequired SetWaitNotificationRequired",
        [Threading + "WaitHandle"] = "Handle SafeWaitHandle",
        [Threading + "ManualResetEventSlim"] = "SpinCount",
        [Threading + "ReaderWriterLockSlim"] = "RecursionPolicy",
        [Tasks + "Task"] =
            "CompletedTask FromResult FromException FromCanceled Id CurrentId AsyncState CreationOptions Factory " +
            "ConfigureAwait GetAwaiter Yield",
        [Tasks + "ValueTask"] =
            "CompletedTask FromResult FromException FromCanceled AsTask Preserve ConfigureAwait GetAwaiter Equals " +
            "GetHashCode ToString op_Equality op_Inequality",
        [Tasks + "TaskFactory"] = "CancellationToken ContinuationOptions CreationOptions Scheduler",
        [Tasks + "ConcurrentExclusiveSchedulerPair"] = "ConcurrentScheduler ExclusiveScheduler",
        [Tasks + "TaskAsyncEnumerableExtensions"] = "ConfigureAwait WithCancellation",
        [Threading + "Channels.Channel"] = "Reader Writer op_Implicit",
        ["System.Collections.Concurrent.BlockingCollection"] = "BoundedCapacity",
        ["System.IAsyncResult"] = "AsyncState CompletedSynchronously",
        ["System.Lazy"] = "ToString Metadata",
        ["System.TimeProvider"] =
            "System GetUtcNow GetLocalNow GetTimestamp TimestampFrequency LocalTimeZone GetElapsedTime",
        ["System.Timers.Timer"] = "Site SynchronizingObject",
        ["System.ComponentModel.BackgroundWorker"] =
            "DoWork ProgressChanged RunWorkerCompleted WorkerReportsProgress WorkerSupportsCancellation",
        [CompilerServices + "PoolingAsyncValueTaskMethodBuilder"] =
            "Create Start SetStateMachine SetResult SetException Task",
    };

    /// <summary>Types without any member that matters.</summary>
    private static readonly HashSet<string> HarmlessTypes = new()
    {
        Threading + "ThreadLocal", Threading + "AsyncLocal", Threading + "AsyncLocalValueChangedArgs",
        Threading + "ExecutionContext", Threading + "AsyncFlowControl", Threading + "HostExecutionContext",
        Threading + "HostExecutionContextManager", Threading + "CompressedStack",
        // Where the test implements one itself, Fray controls what it does.
        Tasks + "TaskScheduler",
        // Fray controls those that the test implements.
        Tasks + "Sources.IValueTaskSource",
        // Fray implements those of the channels that rewritten code creates.
        Threading + "Channels.ChannelReader", Threading + "Channels.ChannelWriter",
        Tasks + "ParallelLoopResult",
        // Redirected as far as necessary.
        CompilerServices + "AsyncTaskMethodBuilder", CompilerServices + "AsyncValueTaskMethodBuilder",
        CompilerServices + "AsyncVoidMethodBuilder", CompilerServices + "AsyncIteratorMethodBuilder",
        CompilerServices + "ConfiguredAsyncDisposable", Tasks + "Sources.ManualResetValueTaskSourceCore",
        // Only pass on what the stream does.
        CompilerServices + "ConfiguredCancelableAsyncEnumerable",
        CompilerServices + "ConfiguredCancelableAsyncEnumerable/Enumerator",
    };

    /// <summary>Members that work but give other threads no turn; "*" stands for all others.</summary>
    private static readonly Dictionary<string, string> NoSchedulingPoint = new()
    {
        [Threading + "Thread"] = "VolatileRead VolatileWrite",
        [Threading + "Interlocked"] = "*",
        [Threading + "Volatile"] = "*",
        // Only what a delegate refers to: it cannot be redirected, because the struct is boxed then.
        [Threading + "CancellationToken"] =
            "IsCancellationRequested ThrowIfCancellationRequested Register UnsafeRegister",
        [Threading + "CancellationTokenRegistration"] = "Unregister",
        ["System.IAsyncResult"] = "IsCompleted",
        ["System.ComponentModel.BackgroundWorker"] = "CancellationPending IsBusy CancelAsync",
    };

    /// <summary>
    /// The members of WPF and Windows Forms that read the messages of a thread's windows, or that let such a
    /// thread run code.
    /// </summary>
    private static readonly Dictionary<string, string> WindowMessages = new()
    {
        ["System.Windows.Application"] = "Run",
        ["System.Windows.Window"] = "ShowDialog",
        ["System.Windows.Threading.Dispatcher"] =
            "BeginInvoke BeginInvokeShutdown Invoke InvokeAsync InvokeShutdown PushFrame Run Yield",
        ["System.Windows.Threading.DispatcherExtensions"] = "BeginInvoke Invoke",
        ["System.Windows.Threading.DispatcherOperation"] = "Wait",
        ["System.Windows.Threading.DispatcherSynchronizationContext"] = ".ctor",
        ["System.Windows.Threading.DispatcherTimer"] = "IsEnabled Start",
        ["System.Windows.Forms.Application"] = "DoEvents Run",
        ["System.Windows.Forms.Control"] = "BeginInvoke EndInvoke Invoke InvokeAsync",
        ["System.Windows.Forms.Form"] = "ShowDialog ShowDialogAsync",
        ["System.Windows.Forms.Timer"] = "Enabled Start",
        ["System.Windows.Forms.WindowsFormsSynchronizationContext"] = ".ctor",
    };

    private static readonly HashSet<string> OtherConcurrencyTypes = new()
    {
        "System.Lazy", "System.TimeProvider", "System.Timers.Timer", "System.ComponentModel.BackgroundWorker",
        "System.Linq.ParallelEnumerable", AsyncLinq, "System.IAsyncResult",
        "System.Collections.Concurrent.BlockingCollection",
    };

    private sealed record Use(UncontrolledApiKind Kind, string Name, string Member, MethodDefinition Method,
        Instruction? Instruction);

    private readonly Redirections _redirections;
    private readonly List<Use> _uses = new();

    /// <summary>The places in the scanned module that use something unsupported, and what it is.</summary>
    public IEnumerable<(MethodDefinition Method, Instruction Instruction, string Api)> Unsupported => _uses
        .Where(use => use is { Kind: UncontrolledApiKind.Unsupported, Instruction: not null })
        .Select(use => (use.Method, use.Instruction!, $"{use.Name} ({use.Member})"));

    public UncontrolledApiScanner(Redirections redirections) => _redirections = redirections;

    public IReadOnlyList<UncontrolledApi> Scan(ModuleDefinition module)
    {
        foreach (var method in module.GetTypes().SelectMany(type => type.Methods))
        {
            if (method.IsSynchronized)
            {
                Report(UncontrolledApiKind.Unsupported, "[MethodImpl(MethodImplOptions.Synchronized)]",
                    DisplayName(method), method, null);
            }
            if (!method.HasBody)
            {
                continue;
            }
            foreach (var instruction in method.Body.Instructions)
            {
                if (instruction.Operand is MethodReference target)
                {
                    Inspect(method, instruction, target);
                }
            }
        }
        return _uses
            .GroupBy(use => (use.Kind, use.Name))
            .OrderBy(group => group.Key.Kind).ThenBy(group => group.Key.Name, StringComparer.Ordinal)
            .Select(group => new UncontrolledApi
            {
                Kind = group.Key.Kind,
                Name = group.Key.Name,
                Members = group.Select(use => use.Member).Distinct().Order(StringComparer.Ordinal).ToArray(),
                Count = group.Count(),
                Location = FindLocation(group.First().Method, group.First().Instruction),
                Caller = DisplayName(group.First().Method),
            })
            .ToArray();
    }

    private void Report(UncontrolledApiKind kind, string name, string member, MethodDefinition method,
        Instruction? instruction) => _uses.Add(new Use(kind, name, member, method, instruction));

    private void Inspect(MethodDefinition method, Instruction instruction, MethodReference target)
    {
        // The assembly's own types may live in these namespaces, too.
        if (target.DeclaringType.GetElementType().Scope == method.Module)
        {
            return;
        }
        var type = WithoutArity(target.DeclaringType.GetElementType().FullName);
        if (IsAwaiter(type) || type == typeof(ControlledAwaiter).FullName)
        {
            InspectAwaiter(method, instruction, type, target.Name);
            return;
        }
        if (instruction.OpCode.Code == Code.Call && target.Name is ".ctor" or "WaitOne" &&
            type is Threading + "WaitHandle" or Threading + "EventWaitHandle")
        {
            // Only a derived class calls these directly. One report per class is enough.
            if (target.Name == ".ctor")
            {
                Report(UncontrolledApiKind.Unsupported, $"class derived from {type}",
                    WithoutArity(method.DeclaringType.Name), method, instruction);
            }
            return;
        }
        if (instruction.OpCode.Code == Code.Call && MemoryInstrumenter.IsVolatileAccess(target))
        {
            // Fray switches threads there, like at any other access to a field.
            return;
        }
        var member = MemberName(target);
        if (WindowMessages.TryGetValue(type, out var relevant))
        {
            // No test calls the method that starts the application.
            if (Contains(relevant, member) && method != method.Module.EntryPoint)
            {
                Report(UncontrolledApiKind.Unsupported, type, Signature(member, target), method, instruction);
            }
            return;
        }
        if (!IsConcurrencyType(type) || !Matters(type, member, target))
        {
            return;
        }
        var kind = NoSchedulingPoint.TryGetValue(type, out var members) && Contains(members, member)
            ? UncontrolledApiKind.NoSchedulingPoint
            : UncontrolledApiKind.Unsupported;
        Report(kind, type, Signature(member, target), method, instruction);
    }

    private static bool IsConcurrencyType(string type) =>
        type.StartsWith(Threading, StringComparison.Ordinal) ||
        (type.StartsWith(CompilerServices, StringComparison.Ordinal) &&
            (type.Contains("Async") || type.Contains("Await"))) ||
        OtherConcurrencyTypes.Contains(type);

    private static bool Matters(string type, string member, MethodReference target)
    {
        if (target.Name is "set_SafeWaitHandle" or "set_Handle")
        {
            // Lets others signal it, the operating system for example.
            return true;
        }
        if (HarmlessTypes.Contains(type) ||
            (Harmless.TryGetValue(type, out var members) && Contains(members, member)) ||
            // Cleaning up does not wait, except for running cancellation callbacks.
            (member is "Dispose" or "Close" && type != Threading + "CancellationTokenRegistration") ||
            // Delegates run where they are called.
            member is "Invoke" or "GetAwaiter" ||
            // No other method blocks, and this one is only part of a package for older versions of .NET.
            (type == AsyncLinq && member != "ToEnumerable") ||
            type.EndsWith("Exception") || type.EndsWith("EventArgs") || type.EndsWith("Options"))
        {
            return false;
        }
        return member != ".ctor" || type switch
        {
            // These start something by themselves.
            Threading + "Timer" => true,
            Threading + "CancellationTokenSource" => target.Parameters.Count > 0,
            // Fray only knows the handles that it creates. An event or a
            // semaphore with a name belongs to all processes.
            Threading + "Mutex" or Threading + "EventWaitHandle" or Threading + "AutoResetEvent" or
                Threading + "ManualResetEvent" or Threading + "Semaphore" => true,
            _ => false,
        };
    }

    private static bool IsAwaiter(string type) =>
        type.StartsWith(CompilerServices, StringComparison.Ordinal) && type.EndsWith("Awaiter");

    /// <summary>Awaiters are fine where the compiler uses them for <c>await</c>.</summary>
    private void InspectAwaiter(MethodDefinition method, Instruction instruction, string type, string member)
    {
        var isAwait = method.Name == "MoveNext" && method.DeclaringType.Interfaces.Any(i =>
            i.InterfaceType.FullName == CompilerServices + "IAsyncStateMachine");
        switch (member)
        {
            // What Fray controls is redirected already, and the result of Task.Yield() is always there.
            case "GetResult" when IsAwaiter(type) && type != CompilerServices + "YieldAwaitable/YieldAwaiter":
                Report(UncontrolledApiKind.Unsupported, "GetAwaiter().GetResult()", DisplayName(method), method,
                    instruction);
                break;
            case "get_IsCompleted" or nameof(ControlledAwaiter.GetIsCompleted) when !isAwait:
                Report(UncontrolledApiKind.NoSchedulingPoint, "GetAwaiter().IsCompleted", DisplayName(method), method,
                    instruction);
                break;
            case "OnCompleted" or "UnsafeOnCompleted" when IsAwaiter(type):
                Report(UncontrolledApiKind.Unsupported, "GetAwaiter().OnCompleted()", DisplayName(method), method,
                    instruction);
                break;
        }
    }

    private static bool Contains(string members, string member) =>
        members == "*" || members.Split(' ').Contains(member);

    private static string MemberName(MethodReference method) => Regex.Replace(method.Name, "^(get|set|add|remove)_", "");

    /// <summary>Only names the parameters where they matter: Fray controls other overloads.</summary>
    private string Signature(string member, MethodReference target)
    {
        if (member == ".ctor")
        {
            member = "constructor";
        }
        return _redirections.ReplacesAnOverloadOf(target)
            ? $"{member}({string.Join(", ", target.GetElementMethod().Parameters.Select(p => ShortName(p.ParameterType)))})"
            : member;
    }

    private static string ShortName(TypeReference type) => type switch
    {
        ByReferenceType reference => "ref " + ShortName(reference.ElementType),
        ArrayType array => ShortName(array.ElementType) + "[]",
        GenericInstanceType generic =>
            $"{WithoutArity(generic.Name)}<{string.Join(", ", generic.GenericArguments.Select(ShortName))}>",
        GenericParameter => "T",
        _ => type.FullName switch
        {
            "System.Boolean" => "bool",
            "System.Int32" => "int",
            "System.UInt32" => "uint",
            "System.Int64" => "long",
            "System.UInt64" => "ulong",
            "System.Single" => "float",
            "System.Double" => "double",
            "System.Object" => "object",
            "System.String" => "string",
            _ => type.Name,
        },
    };

    private static string WithoutArity(string name) => Regex.Replace(name, @"`\d+", "");

    /// <summary>The method as written in the source, also for lambdas and async methods.</summary>
    private static string DisplayName(MethodDefinition method)
    {
        var name = method.Name;
        var type = method.DeclaringType;
        while (type.DeclaringType != null && type.Name.StartsWith('<'))
        {
            if (Regex.Match(type.Name, "^<+([^<>]+)>") is { Success: true } generated)
            {
                name = generated.Groups[1].Value;
            }
            type = type.DeclaringType;
        }
        if (Regex.Match(name, "^<+([^<>]+)>") is { Success: true } lambda)
        {
            name = lambda.Groups[1].Value;
        }
        // Explicitly implemented interface members carry the interface's name.
        if (name.LastIndexOf('.') is > 0 and var dot)
        {
            name = name[(dot + 1)..];
        }
        return $"{WithoutArity(type.Name)}.{name}";
    }

    private static string? FindLocation(MethodDefinition method, Instruction? instruction)
    {
        var points = method.DebugInformation.GetSequencePointMapping();
        instruction ??= method.HasBody ? method.Body.Instructions.FirstOrDefault(points.ContainsKey) : null;
        for (; instruction != null; instruction = instruction.Previous)
        {
            if (points.TryGetValue(instruction, out var point) && !point.IsHidden)
            {
                return $"{point.Document.Url}({point.StartLine})";
            }
        }
        return null;
    }
}
