using System.Collections.Concurrent;
using System.Reflection;
using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// The tokens that one execution gets from code which was not rewritten can be canceled after some
/// time: an <c>HttpClient</c> passes such a token on to its handler, for example. .NET would do that
/// in real time, and on a thread that Fray does not control. Instead, Fray stops the timer of the
/// source, and cancels it when the time has come in the model.
/// </summary>
internal sealed class ForeignTimeouts
{
    /// <summary>
    /// The period of a timer that Fray has stopped. It is of no use for one that does not run, but
    /// tells whether anybody else has changed it since.
    /// </summary>
    private const uint Stopped = 4_123_456_789;

    private static readonly FieldInfo? TimerField = FieldOf(typeof(CancellationTokenSource), "_timer");
    private static readonly Type? TimerType = typeof(CancellationTokenSource).Assembly.GetType("System.Threading.TimerQueueTimer");
    private static readonly FieldInfo? DueTimeField = FieldOf(TimerType, "_dueTime");
    private static readonly FieldInfo? PeriodField = FieldOf(TimerType, "_period");
    private static readonly FieldInfo? HasElapsedField = FieldOf(TimerType, "_everQueued");

    /// <summary>Where a source keeps what it is linked to.</summary>
    private static readonly ConcurrentDictionary<Type, FieldInfo[]> LinkFields = new();

    private sealed class Entry
    {
        public Entry(CancellationTokenSource source) => Source = source;

        public CancellationTokenSource Source { get; }

        /// <summary>Stands in for the timer of the source.</summary>
        public ModelTimer? Timer { get; set; }
    }

    private readonly RunContext _runContext;
    private readonly HashSet<CancellationTokenSource> _known = new();
    private readonly List<Entry> _entries = new();

    public ForeignTimeouts(RunContext runContext) => _runContext = runContext;

    private static FieldInfo? FieldOf(Type? type, string name) =>
        type?.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>Has to be called when the test gets to know the token, or uses it.</summary>
    public void LookAt(CancellationToken token)
    {
        if (CancellationCallbacks.SourceOf(token) is CancellationTokenSource source)
        {
            LookAt(source);
        }
    }

    /// <inheritdoc cref="LookAt(CancellationToken)"/>
    public void LookAt(CancellationTokenSource source)
    {
        using var call = RunContext.BeginCall();
        if (source.IsCancellationRequested || !_known.Add(source))
        {
            return;
        }
        var entry = new Entry(source);
        TakeOver(entry);
        _entries.Add(entry);
        foreach (var field in LinkFields.GetOrAdd(source.GetType(), FindLinks))
        {
            switch (field.GetValue(source))
            {
                case CancellationTokenRegistration link:
                    LookAt(link.Token);
                    break;
                case CancellationTokenRegistration[] links:
                    Array.ForEach(links, link => LookAt(link.Token));
                    break;
            }
        }
    }

    /// <summary>
    /// Has to be called before any time passes in the model, because the sources may have been given more
    /// or less time since.
    /// </summary>
    public void Update()
    {
        if (_entries.Count > 0)
        {
            _entries.RemoveAll(entry => !TakeOver(entry));
        }
    }

    /// <summary>Returns whether the source can still be canceled.</summary>
    private bool TakeOver(Entry entry)
    {
        var timer = entry.Source.IsCancellationRequested ? null : TimerField?.GetValue(entry.Source) as ITimer;
        if (timer == null)
        {
            // If there was one, the source is disposed.
            var isOver = entry.Timer != null || entry.Source.IsCancellationRequested;
            entry.Timer?.Stop();
            return !isOver;
        }
        if (timer.GetType() != TimerType || DueTimeField == null || PeriodField == null)
        {
            // It belongs to a TimeProvider with a time of its own.
            return true;
        }
        if ((uint)DueTimeField.GetValue(timer)! is var dueTime and not uint.MaxValue)
        {
            // Stopping it also resets its period.
            timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            timer.Change(Timeout.InfiniteTimeSpan, TimeSpan.FromMilliseconds(Stopped));
            entry.Timer?.Stop();
            entry.Timer = ControlledCarrier.StartAt(_runContext, _runContext.DeadlineFor(dueTime), () =>
            {
                // As in .NET, it is too late now to reset the source.
                HasElapsedField?.SetValue(timer, true);
                return true;
            }, () => ControlledCancellationTokenSource.CancelUnlessDisposed(entry.Source), "cancellation-timer");
        }
        else if ((uint)PeriodField.GetValue(timer)! != Stopped)
        {
            entry.Timer?.Stop();
        }
        return true;
    }

    private static FieldInfo[] FindLinks(Type type)
    {
        var fields = new List<FieldInfo>();
        for (; type != typeof(CancellationTokenSource); type = type.BaseType!)
        {
            fields.AddRange(type
                .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Where(field => field.FieldType == typeof(CancellationTokenRegistration) ||
                                field.FieldType == typeof(CancellationTokenRegistration[])));
        }
        return fields.ToArray();
    }
}
