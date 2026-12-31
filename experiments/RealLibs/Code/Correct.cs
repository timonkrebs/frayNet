using System.Reactive.Concurrency; using System.Reactive.Linq; using System.Reactive.Subjects; using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory; using Microsoft.Extensions.DependencyInjection; using Microsoft.Extensions.Logging; using Microsoft.Extensions.Options;
using Autofac; using Moq; using NSubstitute; using Nito.AsyncEx; using Polly; using System.Threading.RateLimiting;
namespace RealLibs;

public sealed class Counter
{
    private readonly object _gate = new(); private int _value;
    public Counter() { lock (_gate) { _value = 1; } }
    public int Next() { lock (_gate) { return _value++; } }
}
public sealed class Clocked { public DateTime Created { get; } = DateTime.UtcNow; }
public sealed class Settings { private static int _created; public Settings() => Interlocked.Increment(ref _created); public string Name => "x"; }
public sealed class Slow { public Slow() => Thread.Sleep(200); public int Value => 1; }
public sealed class Async { public Async() => Value = LoadAsync().GetAwaiter().GetResult(); public int Value { get; } private static async Task<int> LoadAsync() { await Task.Delay(50); return 7; } }
public sealed class Session : IDisposable { private readonly Counter _counter; public Session(Counter counter) { _counter = counter; Number = counter.Next(); } public int Number { get; } public void Dispose() => _counter.Next(); }
public sealed class Shop { public Shop(Counter counter, Clocked clocked, Async loaded) { counter.Next(); Clocked = clocked; Loaded = loaded; } public Clocked Clocked { get; } public Async Loaded { get; } }

internal static class Use
{
    public static void Both(Action action) => Run(action, action);
    public static void Run(params Action[] actions) { var threads = actions.Select(a => new Thread(() => a())).ToArray(); foreach (var t in threads) t.Start(); foreach (var t in threads) t.Join(); }
    public static void Expect(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    public static void Equal<T>(T expected, T actual) => Expect(EqualityComparer<T>.Default.Equals(expected, actual), $"{actual} instead of {expected}.");
}

/// <summary>Correct uses of libraries that are not rewritten. Fray must not find anything.</summary>
public static class Correct
{
    // ---- Microsoft DI
    public static void MsSingletonWithALock() { using var p = new ServiceCollection().AddSingleton<Counter>().BuildServiceProvider(); Use.Both(() => p.GetRequiredService<Counter>().Next()); Use.Equal(3, p.GetRequiredService<Counter>().Next()); }
    public static void MsSingletonWithInterlocked() { using var p = new ServiceCollection().AddSingleton<Settings>().BuildServiceProvider(); Use.Both(() => Use.Equal("x", p.GetRequiredService<Settings>().Name)); }
    public static void MsSingletonWithAClock() { using var p = new ServiceCollection().AddSingleton<Clocked>().BuildServiceProvider(); var times = new DateTime[2]; Use.Run(() => times[0] = p.GetRequiredService<Clocked>().Created, () => times[1] = p.GetRequiredService<Clocked>().Created); Use.Equal(times[0], times[1]); }
    public static void MsSingletonFromAFactory() { using var p = new ServiceCollection().AddSingleton<Counter>().AddSingleton(s => new List<int> { s.GetRequiredService<Counter>().Next() }).BuildServiceProvider(); Use.Both(() => Use.Equal(1, p.GetRequiredService<List<int>>().Count)); }
    public static void MsSlowSingleton() { using var p = new ServiceCollection().AddSingleton<Slow>().BuildServiceProvider(); Use.Both(() => Use.Equal(1, p.GetRequiredService<Slow>().Value)); }
    public static void MsAsyncSingleton() { using var p = new ServiceCollection().AddSingleton<Async>().BuildServiceProvider(); Use.Both(() => Use.Equal(7, p.GetRequiredService<Async>().Value)); }
    public static void MsGraph() { using var p = new ServiceCollection().AddSingleton<Counter>().AddSingleton<Clocked>().AddSingleton<Async>().AddSingleton<Shop>().BuildServiceProvider(); Use.Run(() => p.GetRequiredService<Shop>(), () => p.GetRequiredService<Async>(), () => p.GetRequiredService<Counter>().Next()); Use.Equal(3, p.GetRequiredService<Counter>().Next()); }
    public static void MsScopes()
    {
        using var p = new ServiceCollection().AddSingleton<Counter>().AddScoped<Session>().BuildServiceProvider();
        Use.Both(() => { using var scope = p.CreateScope(); var session = scope.ServiceProvider.GetRequiredService<Session>(); Use.Expect(ReferenceEquals(session, scope.ServiceProvider.GetRequiredService<Session>()), "Two sessions."); });
        Use.Equal(5, p.GetRequiredService<Counter>().Next());
    }
    public static void MsSharedScope() { using var p = new ServiceCollection().AddSingleton<Counter>().AddScoped<Session>().BuildServiceProvider(); using (var scope = p.CreateScope()) { var s = scope.ServiceProvider; Use.Both(() => s.GetRequiredService<Session>()); } Use.Equal(3, p.GetRequiredService<Counter>().Next()); }
    public static void MsTasks() { using var p = new ServiceCollection().AddSingleton<Counter>().AddSingleton<Async>().BuildServiceProvider(); Task.WaitAll(Enumerable.Range(0, 4).Select(async i => { await Task.Yield(); if (i % 2 == 0) p.GetRequiredService<Counter>().Next(); else Use.Equal(7, p.GetRequiredService<Async>().Value); }).ToArray()); Use.Equal(3, p.GetRequiredService<Counter>().Next()); }
    public static void MsParallel() { using var p = new ServiceCollection().AddSingleton<Counter>().BuildServiceProvider(); Parallel.For(0, 6, _ => p.GetRequiredService<Counter>().Next()); Use.Equal(7, p.GetRequiredService<Counter>().Next()); }
    public static void MsKeyed() { using var p = new ServiceCollection().AddKeyedSingleton<Counter>("a").AddKeyedSingleton<Counter>("b").BuildServiceProvider(); Use.Both(() => { p.GetRequiredKeyedService<Counter>("a").Next(); p.GetRequiredKeyedService<Counter>("b").Next(); }); Use.Equal(3, p.GetRequiredKeyedService<Counter>("a").Next()); }
    // ---- other containers
    public static void AutofacSingleton() { var b = new ContainerBuilder(); b.RegisterType<Counter>().SingleInstance(); b.RegisterType<Clocked>().SingleInstance(); b.RegisterType<Async>().SingleInstance(); b.RegisterType<Shop>().SingleInstance(); using var c = b.Build(); Use.Run(() => c.Resolve<Shop>(), () => c.Resolve<Async>(), () => c.Resolve<Counter>().Next()); Use.Equal(3, c.Resolve<Counter>().Next()); }
    public static void AutofacScopes() { var b = new ContainerBuilder(); b.RegisterType<Counter>().SingleInstance(); b.RegisterType<Session>().InstancePerLifetimeScope(); using var c = b.Build(); Use.Both(() => { using var scope = c.BeginLifetimeScope(); var s = scope.Resolve<Session>(); Use.Expect(ReferenceEquals(s, scope.Resolve<Session>()), "Two sessions."); }); Use.Equal(5, c.Resolve<Counter>().Next()); }
    public static void AutofacFactory() { var b = new ContainerBuilder(); b.RegisterType<Counter>().SingleInstance(); b.Register(x => new List<int> { x.Resolve<Counter>().Next() }).SingleInstance(); using var c = b.Build(); Use.Both(() => Use.Equal(1, c.Resolve<List<int>>()[0])); }
    public static void SimpleInjectorSingleton() { using var c = new SimpleInjector.Container(); c.RegisterSingleton<Counter>(); c.RegisterSingleton<Clocked>(); c.RegisterSingleton<Async>(); c.RegisterSingleton<Shop>(); Use.Run(() => c.GetInstance<Shop>(), () => c.GetInstance<Async>(), () => c.GetInstance<Counter>().Next()); Use.Equal(3, c.GetInstance<Counter>().Next()); }
    public static void DryIocSingleton() { using var c = new DryIoc.Container(); DryIoc.Registrator.Register<Counter>(c, DryIoc.Reuse.Singleton); DryIoc.Registrator.Register<Async>(c, DryIoc.Reuse.Singleton); Use.Both(() => { DryIoc.Resolver.Resolve<Counter>(c).Next(); Use.Equal(7, DryIoc.Resolver.Resolve<Async>(c).Value); }); Use.Equal(3, DryIoc.Resolver.Resolve<Counter>(c).Next()); }
    public static void LamarSingleton() { using var c = new Lamar.Container(x => { x.AddSingleton<Counter>(); x.AddSingleton<Async>(); }); Use.Both(() => { c.GetInstance<Counter>().Next(); Use.Equal(7, c.GetInstance<Async>().Value); }); Use.Equal(3, c.GetInstance<Counter>().Next()); }
    public static void NinjectSingleton() { using var k = new Ninject.StandardKernel(); k.Bind<Counter>().ToSelf().InSingletonScope(); k.Bind<Async>().ToSelf().InSingletonScope(); Use.Both(() => { Ninject.ResolutionExtensions.Get<Counter>(k).Next(); Use.Equal(7, Ninject.ResolutionExtensions.Get<Async>(k).Value); }); Use.Equal(3, Ninject.ResolutionExtensions.Get<Counter>(k).Next()); }
    public static void WindsorSingleton() { using var c = new Castle.Windsor.WindsorContainer(); c.Register(Castle.MicroKernel.Registration.Component.For<Counter>().LifestyleSingleton(), Castle.MicroKernel.Registration.Component.For<Async>().LifestyleSingleton()); Use.Both(() => { c.Resolve<Counter>().Next(); Use.Equal(7, c.Resolve<Async>().Value); }); Use.Equal(3, c.Resolve<Counter>().Next()); }
    public static void UnitySingleton() { using var c = new Unity.UnityContainer(); Unity.UnityContainerExtensions.RegisterSingleton<Counter>(c); Unity.UnityContainerExtensions.RegisterSingleton<Async>(c); Use.Both(() => { Unity.UnityContainerExtensions.Resolve<Counter>(c).Next(); Use.Equal(7, Unity.UnityContainerExtensions.Resolve<Async>(c).Value); }); Use.Equal(3, Unity.UnityContainerExtensions.Resolve<Counter>(c).Next()); }
    // ---- options, logging, caches, http
    public sealed class Limits { public int Max { get; set; } }
    private sealed class ConfigureLimits : IConfigureOptions<Limits> { private readonly Counter _counter; public ConfigureLimits(Counter counter) => _counter = counter; public void Configure(Limits options) => options.Max = 10 + _counter.Next(); }
    public static void OptionsMonitor() { using var p = new ServiceCollection().AddSingleton<Counter>().AddSingleton<IConfigureOptions<Limits>, ConfigureLimits>().AddOptions().BuildServiceProvider(); Use.Both(() => Use.Equal(11, p.GetRequiredService<IOptionsMonitor<Limits>>().CurrentValue.Max)); }
    public static void OptionsValue() { using var p = new ServiceCollection().AddSingleton<Counter>().AddSingleton<IConfigureOptions<Limits>, ConfigureLimits>().AddOptions().BuildServiceProvider(); Use.Both(() => Use.Expect(p.GetRequiredService<IOptions<Limits>>().Value.Max is 11 or 12, "Wrong limit.")); }
    private sealed class Provider : ILoggerProvider, Microsoft.Extensions.Logging.ILogger
    {
        public readonly List<string> Lines = new(); public int Created;
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) { Interlocked.Increment(ref Created); return this; }
        public void Dispose() { } public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null; public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { lock (Lines) Lines.Add(formatter(state, exception)); }
    }
    public static void MsLogging() { var provider = new Provider(); using var factory = new LoggerFactory(new[] { provider }); Use.Both(() => factory.CreateLogger("Shop").LogInformation("Hello {Name}", "x")); Use.Equal(2, provider.Lines.Count); Use.Equal(1, provider.Created); }
    public static void MsMemoryCache() { using var cache = new MemoryCache(new MemoryCacheOptions()); var counter = new Counter(); Use.Both(() => Use.Expect(cache.GetOrCreate("a", _ => counter.Next()) is 1 or 2, "Wrong value.")); }
    public static void MsMemoryCacheEvicts() { var evicted = 0; using var cache = new MemoryCache(new MemoryCacheOptions()); Use.Run(() => cache.Set("a", 1, new MemoryCacheEntryOptions().RegisterPostEvictionCallback((_, _, _, _) => Interlocked.Increment(ref evicted))), () => cache.Remove("a")); }
    private sealed class Handler : HttpMessageHandler { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(new HttpResponseMessage { Content = new StringContent("ok") }); }
    public static void MsHttpFactory() { var services = new ServiceCollection(); services.AddHttpClient("a").ConfigurePrimaryHttpMessageHandler(() => new Handler()); using var p = services.BuildServiceProvider(); Use.Both(() => { using var client = p.GetRequiredService<IHttpClientFactory>().CreateClient("a"); Use.Equal("ok", client.GetStringAsync("http://localhost/").GetAwaiter().GetResult()); }); }
    // ---- loggers
    private sealed class Appender : log4net.Appender.AppenderSkeleton { public readonly List<string> Lines = new(); protected override void Append(log4net.Core.LoggingEvent e) { Lines.Add(e.RenderedMessage); Thread.Yield(); } }
    public sealed class Customer { private readonly object _gate = new(); private int _changes; public void Change() { lock (_gate) _changes++; } public override string ToString() { lock (_gate) return $"{_changes} changes"; } }
    public static void Log4Net() { var repository = log4net.LogManager.CreateRepository(Guid.NewGuid().ToString()); var appender = new Appender(); log4net.Config.BasicConfigurator.Configure(repository, appender); var log = log4net.LogManager.GetLogger(repository.Name, "x"); var customer = new Customer(); Use.Both(() => { customer.Change(); log.InfoFormat("a {0}", customer); }); Use.Equal(2, appender.Lines.Count); repository.Shutdown(); }
    private sealed class Target : NLog.Targets.TargetWithLayout { public readonly List<string> Lines = new(); protected override void Write(NLog.LogEventInfo e) { Lines.Add(Layout.Render(e)); Thread.Yield(); } }
    public static void NLogTarget() { var target = new Target { Layout = "${message}" }; var config = new NLog.Config.LoggingConfiguration(); config.AddRuleForAllLevels(target); using (var factory = new NLog.LogFactory()) { factory.Configuration = config; var log = factory.GetLogger("x"); var customer = new Customer(); Use.Both(() => { customer.Change(); log.Info("a {0}", customer); }); } Use.Equal(2, target.Lines.Count); }
    private sealed class Sink : Serilog.Core.ILogEventSink { public readonly List<string> Lines = new(); public void Emit(Serilog.Events.LogEvent e) { var line = e.RenderMessage(); lock (Lines) Lines.Add(line); } }
    public static void SerilogSink() { var sink = new Sink(); using (var log = new Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger()) { var customer = new Customer(); Use.Both(() => { customer.Change(); log.Information("a {Customer}", customer); }); } Use.Equal(2, sink.Lines.Count); }
    // ---- Rx
    public static void RxSynchronize() { var subject = new Subject<int>(); var sum = 0; using var s = subject.Synchronize().Subscribe(n => { var before = sum; Thread.Yield(); sum = before + n; }); Use.Both(() => subject.OnNext(1)); Use.Equal(2, sum); }
    public static void RxMerge() { var a = new Subject<int>(); var b = new Subject<int>(); var sum = 0; using var s = a.Merge(b).Subscribe(n => { var before = sum; Thread.Yield(); sum = before + n; }); Use.Run(() => a.OnNext(1), () => b.OnNext(2)); Use.Equal(3, sum); }
    public static void RxCombineLatest() { var a = new BehaviorSubject<int>(0); var b = new BehaviorSubject<int>(0); var last = 0; using var s = a.CombineLatest(b, (x, y) => x + y).Subscribe(n => { Thread.Yield(); last = n; }); Use.Run(() => a.OnNext(1), () => b.OnNext(2)); Use.Equal(3, last); }
    public static void RxReplay() { var subject = new ReplaySubject<int>(); var sum = 0; Use.Run(() => { subject.OnNext(1); subject.OnNext(2); }, () => { using var s = subject.Subscribe(n => Interlocked.Add(ref sum, n)); }); Use.Expect(sum is 0 or 1 or 3, $"The sum is {sum}."); }
    public static void RxEventLoop() { using var loop = new EventLoopScheduler(); var values = new BlockingCollection<int>(); using var s = Observable.Range(1, 3).ObserveOn(loop).Subscribe(values.Add); Use.Equal(1, values.Take()); Use.Equal(2, values.Take()); }
    // ---- Polly, Nito, rate limits
    public static void PollyCircuitBreaker() { var breaks = 0; var policy = Policy.Handle<FormatException>().CircuitBreaker(2, TimeSpan.FromMinutes(1), (_, _) => { breaks++; Thread.Yield(); }, () => { }); Use.Both(() => { try { policy.Execute(() => throw new FormatException()); } catch (FormatException) { } }); Use.Equal(1, breaks); }
    public static void PollyBulkhead() { var inside = 0; var policy = Policy.Bulkhead(1, 5); Use.Both(() => policy.Execute(() => { Use.Equal(1, Interlocked.Increment(ref inside)); Thread.Yield(); Interlocked.Decrement(ref inside); })); }
    public static void PollyRetry() { var attempts = 0; var policy = Policy.Handle<FormatException>().WaitAndRetry(3, _ => TimeSpan.FromMilliseconds(5)); Use.Both(() => policy.Execute(() => { if (Interlocked.Increment(ref attempts) == 1) throw new FormatException(); })); Use.Equal(3, attempts); }
    public static void NitoAsyncLock() { var mutex = new Nito.AsyncEx.AsyncLock(); var count = 0; Task.WaitAll(Enumerable.Range(0, 3).Select(async _ => { await Task.Yield(); using (await mutex.LockAsync()) { var before = count; await Task.Yield(); count = before + 1; } }).ToArray()); Use.Equal(3, count); }
    public static void NitoAsyncLockFromThreads() { var mutex = new Nito.AsyncEx.AsyncLock(); var count = 0; Use.Both(() => { using (mutex.Lock()) { var before = count; Thread.Yield(); count = before + 1; } }); Use.Equal(2, count); }
    public static void NitoMonitor() { var monitor = new AsyncMonitor(); var ready = false; Use.Run(() => { using (monitor.Enter()) { while (!ready) monitor.Wait(); } }, () => { using (monitor.Enter()) { ready = true; monitor.Pulse(); } }); }
    public static void NitoProducerConsumer() { var queue = new AsyncProducerConsumerQueue<int>(1); var sum = 0; Use.Run(() => { queue.Enqueue(1); queue.Enqueue(2); }, () => sum = queue.Dequeue() + queue.Dequeue()); Use.Equal(3, sum); }
    public static void RateLimiter() { using var limiter = new ConcurrencyLimiter(new ConcurrencyLimiterOptions { PermitLimit = 1, QueueLimit = 5 }); var inside = 0; Task.WaitAll(Enumerable.Range(0, 3).Select(async _ => { await Task.Yield(); using var lease = await limiter.AcquireAsync(); Use.Equal(1, Interlocked.Increment(ref inside)); await Task.Yield(); Interlocked.Decrement(ref inside); }).ToArray()); }
    // ---- mocks
    public interface IStore { int Load(string key); void Save(string key, int value); }
    public static void MoqCallbacks() { var data = new ConcurrentDictionary<string, int>(); var mock = new Mock<IStore>(); mock.Setup(m => m.Save(It.IsAny<string>(), It.IsAny<int>())).Callback<string, int>((k, v) => { Thread.Yield(); data[k] = v; }); mock.Setup(m => m.Load("a")).Returns(() => { Thread.Yield(); return 5; }); Use.Both(() => mock.Object.Save("a", mock.Object.Load("a"))); mock.Verify(m => m.Save("a", 5), Times.Exactly(2)); }
    public static void NSubstituteCallbacks() { var store = Substitute.For<IStore>(); store.Load("a").Returns(_ => { Thread.Yield(); return 5; }); Use.Both(() => store.Save("a", store.Load("a"))); store.Received(2).Save("a", 5); }
}
