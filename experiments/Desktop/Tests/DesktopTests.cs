using System.Diagnostics; using System.Runtime.InteropServices; using System.Windows; using System.Windows.Threading;
using Fray; using Fray.Xunit; using Xunit; using Xunit.Abstractions; using Point = System.Windows.Point; using Size = System.Windows.Size;
[assembly: CollectionBehavior(DisableTestParallelization = true)]
namespace Desktop;
public class DesktopTests(ITestOutputHelper output)
{
    private static Thread OnUiThread(Action action) { var thread = new Thread(() => action()) { IsBackground = true }; thread.SetApartmentState(ApartmentState.STA); thread.Start(); return thread; }
    private FrayResult Explore(Action test, int iterations = 100, int timeoutMs = 60_000)
    {
        var clock = Stopwatch.StartNew(); var result = FrayTestRunner.Run(test, new FrayConfiguration { Iterations = iterations, Seed = 1, IterationTimeoutMs = timeoutMs });
        output.WriteLine($"{result.Iterations} iterations in {clock.ElapsedMilliseconds} ms: {result.ErrorReport ?? "correct"}"); return result;
    }
    /// <summary>Both in reality and with Fray.</summary>
    private void IsCorrect(Action test, int iterations = 100) { test(); var result = Explore(test, iterations); Assert.True(result.BugFound == null, result.ErrorReport); }
    private static void Both(Action action) { var threads = new[] { new Thread(() => action()), new Thread(() => action()) }; foreach (var t in threads) t.Start(); foreach (var t in threads) t.Join(); }

    [FrayFact] public void TheModelNeverSellsTooMuch() { var model = new StockModel(1); Both(model.TakeOne); Assert.Equal(0, model.Count); }
    [Fact] public void FindsTheRaceInTheModel() => Assert.Contains("-1", Explore(() => { var model = new StockModel(1); Both(model.TakeOneOfTheLast); Assert.Equal(0, model.Count); }).BugFound?.Message);
    [Fact] public void FindsTwoThreadsInACollection() => Assert.NotNull(Explore(() => { var model = new StockModel(1); Task.WaitAll(model.LoadAsync(() => Task.Run(() => 1)), model.LoadAsync(() => Task.Run(() => 2))); }).BugFound);

    private static void UseWindow()
    {
        var window = new MainWindow(); window.Take.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal((1, 2), (window.Clicks, window.Model.Count)); window.Level.Raise(); window.Level.InvalidateMeasure(); window.Level.Measure(new Size(100, 50));
        Assert.Equal((4.0, 2, new Point(100, 50)), (window.Level.Value, window.Level.State.Item1, window.Level.State.Item2)); Assert.Equal(50, window.Level.State.Item3.Width);
    }
    [Fact] public void AWindowWorks() => IsCorrect(() => OnUiThread(UseWindow).Join(), 20);
    [Fact] public void TwoWindowsWork() => IsCorrect(() => { var first = OnUiThread(UseWindow); var second = OnUiThread(UseWindow); first.Join(); second.Join(); }, 20);
    [Fact] public void AFormWorks() => IsCorrect(() => OnUiThread(() => { using var form = new StockForm(); form.Show(7); Assert.Equal(("7", 0, 1, 1), form.State); }).Join(), 20);

    [Fact] public void TheDispatcherRunsWhatItsThreadHasPosted() => IsCorrect(() => OnUiThread(() =>
    {
        var dispatcher = Dispatcher.CurrentDispatcher; var steps = new List<int>();
        dispatcher.InvokeAsync(() => steps.Add(1)); dispatcher.BeginInvoke(() => { steps.Add(2); dispatcher.InvokeShutdown(); }); dispatcher.Invoke(() => steps.Add(0)); Dispatcher.Run(); Assert.Equal(new[] { 0, 1, 2 }, steps);
    }).Join(), 20);
    [Fact] public void AsyncCodeGoesOnInTheDispatcher() => IsCorrect(() => OnUiThread(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext()); var frame = new DispatcherFrame(); var me = Environment.CurrentManagedThreadId; var threads = new List<int>();
        async void Work() { for (var i = 0; i < 3; i++) { await Task.Yield(); threads.Add(Environment.CurrentManagedThreadId); } await Dispatcher.Yield(); frame.Continue = false; }
        Work(); Dispatcher.PushFrame(frame); Assert.Equal(new[] { me, me, me }, threads);
    }).Join(), 20);
    [Fact] public void AsyncCodeGoesOnInAForm() => IsCorrect(() => OnUiThread(() =>
    {
        using var form = new StockForm(); _ = form.Handle; Assert.IsType<WindowsFormsSynchronizationContext>(SynchronizationContext.Current); var me = Environment.CurrentManagedThreadId; var threads = new List<int>();
        async Task Work() { for (var i = 0; i < 3; i++) { await Task.Yield(); threads.Add(Environment.CurrentManagedThreadId); } }
        var work = Work(); while (!work.IsCompleted) System.Windows.Forms.Application.DoEvents(); Assert.Equal(new[] { me, me, me }, threads);
    }).Join(), 20);

    /// <summary>The context of WPF takes part whenever .NET lets such a thread wait.</summary>
    [Fact] public void ThreadsWithADispatcherWaitForEachOther() => IsCorrect(() =>
    {
        var model = new StockModel(4); var ready = new AutoResetEvent(false);
        void Work() { SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher)); model.TakeOne(); model.TakeOne(); }
        var first = OnUiThread(() => { Work(); ready.WaitOne(); }); var second = OnUiThread(() => { Work(); Task.Run(() => ready.Set()).Wait(); }); first.Join(); second.Join(); Assert.Equal(0, model.Count);
    });

    private sealed class Receiver : Form { public int Received; protected override void WndProc(ref Message m) { if (m.Msg == 0x401) { Received++; m.Result = Received; } else base.WndProc(ref m); } }
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern nint SendMessage(nint window, int message, nint a, nint b);
    /// <summary>.NET lets a thread with windows handle such messages while it waits, so also while Fray has parked it. Only Thread.Join no longer does so in .NET 11.</summary>
    [Fact] public void AParkedWindowGetsMessages() => IsCorrect(() => OnUiThread(() =>
    {
        using var receiver = new Receiver(); using var done = new ManualResetEvent(false); var handle = receiver.Handle; nint answer = 0; var other = new Thread(() => { SendMessage(handle, 0x401, 0, 0); answer = SendMessage(handle, 0x401, 0, 0); done.Set(); }) { IsBackground = true };
        other.Start(); done.WaitOne(); Assert.Equal((2, 2), (answer, receiver.Received)); other.Join();
    }).Join(), 50);

    [Fact] public void SaysWhyATestHangs()
    {
        var result = Explore(() =>
        {
            Dispatcher? dispatcher = null; var ready = new ManualResetEventSlim(); var ui = OnUiThread(() => { dispatcher = Dispatcher.CurrentDispatcher; ready.Set(); Dispatcher.Run(); }); ready.Wait();
            var clicks = 0; for (var i = 0; i < 3; i++) dispatcher!.Invoke(() => clicks++); dispatcher!.InvokeShutdown(); ui.Join(); Assert.Equal(3, clicks);
        }, 1, 5000);
        Assert.Contains("did not finish", result.ErrorReport); Assert.Contains("System.Windows.Threading.Dispatcher", result.ErrorReport);
    }
}
