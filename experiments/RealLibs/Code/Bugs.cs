using System.Reactive.Linq; using System.Reactive.Subjects;
using Microsoft.Extensions.Caching.Memory; using Microsoft.Extensions.DependencyInjection;
using Autofac; using Moq; using Polly;
namespace RealLibs;

/// <summary>The part after the last underscore says what Fray has to find.</summary>
public static class Bugs
{
    private sealed class Unsafe { private int _value; public void Add() => _value++; public int Value => _value; }

    public static void MsDi_Deadlock() { var gate = new object(); using var p = new ServiceCollection().AddSingleton(_ => { lock (gate) return new Counter(); }).BuildServiceProvider(); Use.Run(() => p.GetRequiredService<Counter>(), () => { lock (gate) p.GetRequiredService<Counter>(); }); }
    public static void MsDiAndTask_Deadlock() { ServiceProvider? p = null; using var q = p = new ServiceCollection().AddSingleton<Counter>().AddSingleton(s => { var t = new Thread(() => p!.GetRequiredService<List<int>>()); t.Start(); t.Join(); return new List<int>(); }).BuildServiceProvider(); q.GetRequiredService<List<int>>(); }
    public static void Autofac_Deadlock() { var gate = new object(); var b = new ContainerBuilder(); b.Register(_ => { lock (gate) return new Counter(); }).SingleInstance(); using var c = b.Build(); Use.Run(() => c.Resolve<Counter>(), () => { lock (gate) c.Resolve<Counter>(); }); }
    public static void Rx_Deadlock() { var gate = new object(); var subject = new Subject<int>(); using var s = subject.Synchronize().Subscribe(_ => { lock (gate) { } }); Use.Run(() => subject.OnNext(1), () => { lock (gate) subject.OnNext(2); }); }
    private sealed class Account { private readonly object _gate = new(); private int _balance; private readonly log4net.ILog _log; public Account(log4net.ILog log) => _log = log; public void Add() { lock (_gate) { _balance++; _log.Info("added"); } } public override string ToString() { lock (_gate) return $"{_balance}"; } public void Show() => _log.InfoFormat("{0}", this); }
    private sealed class Appender : log4net.Appender.AppenderSkeleton { public string? Line; protected override void Append(log4net.Core.LoggingEvent e) => Line = e.RenderedMessage; }
    public static void Log4Net_Deadlock() { var repository = log4net.LogManager.CreateRepository(Guid.NewGuid().ToString()); log4net.Config.BasicConfigurator.Configure(repository, new Appender()); var account = new Account(log4net.LogManager.GetLogger(repository.Name, "x")); Use.Run(account.Show, account.Add); }
    private sealed class Target : NLog.Targets.TargetWithLayout { public object Gate = new(); protected override void Write(NLog.LogEventInfo e) { lock (Gate) { } } }
    public static void NLog_Deadlock() { var target = new Target(); var config = new NLog.Config.LoggingConfiguration(); config.AddRuleForAllLevels(target); using var factory = new NLog.LogFactory(); factory.Configuration = config; var log = factory.GetLogger("x"); Use.Run(() => log.Info("a"), () => { lock (target.Gate) log.Info("b"); }); }
    public static void Polly_Deadlock() { var gate = new object(); var policy = Policy.Handle<FormatException>().CircuitBreaker(1, TimeSpan.FromMinutes(1), (_, _) => { lock (gate) { } }, () => { }); void Fail() { try { policy.Execute(() => throw new FormatException()); } catch (FormatException) { } catch (Polly.CircuitBreaker.BrokenCircuitException) { } } Use.Run(Fail, () => { lock (gate) Fail(); }); }

    public static void MsCache_CreatedTwice() { using var cache = new MemoryCache(new MemoryCacheOptions()); var counter = new Counter(); Use.Both(() => cache.GetOrCreate("a", _ => counter.Next())); Use.Expect(counter.Next() == 2, "CreatedTwice"); }
    public static void MsDi_Lost() { using var p = new ServiceCollection().AddSingleton<Unsafe>().BuildServiceProvider(); Use.Both(() => p.GetRequiredService<Unsafe>().Add()); Use.Expect(p.GetRequiredService<Unsafe>().Value == 2, "Lost"); }
    public static void MsDiFactory_Lost() { var count = 0; using var p = new ServiceCollection().AddSingleton<Counter>().AddTransient(s => { s.GetRequiredService<Counter>(); count++; return new Settings(); }).BuildServiceProvider(); Use.Both(() => p.GetRequiredService<Settings>()); Use.Expect(count == 2, "Lost"); }
    public static void Autofac_Lost() { var b = new ContainerBuilder(); b.RegisterType<Unsafe>().SingleInstance(); using var c = b.Build(); Use.Both(() => c.Resolve<Unsafe>().Add()); Use.Expect(c.Resolve<Unsafe>().Value == 2, "Lost"); }
    public static void Rx_Lost() { var subject = new Subject<int>(); var sum = 0; using var s = subject.Subscribe(n => sum += n); Use.Both(() => subject.OnNext(1)); Use.Expect(sum == 2, "Lost"); }
    public static void Moq_Lost() { var sum = 0; var mock = new Mock<Correct.IStore>(); mock.Setup(m => m.Save(It.IsAny<string>(), It.IsAny<int>())).Callback(() => sum++); Use.Both(() => mock.Object.Save("a", 1)); Use.Expect(sum == 2, "Lost"); }
    /// <summary>The other thread only sees the first object if it gets in after the lock of the library, but before the end.</summary>
    public static void MsDi_InTheMiddle() { var done = false; var seen = false; using var p = new ServiceCollection().AddSingleton<Counter>().BuildServiceProvider(); Use.Run(() => { p.GetRequiredService<Counter>(); done = true; }, () => { p.GetRequiredService<Counter>(); seen = !done; }); Use.Expect(!seen, "InTheMiddle"); }
}
