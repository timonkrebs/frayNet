using Fray.Core;
using Fray.Core.Contexts;

namespace Fray.Interception;

/// <summary>
/// Replacements for the members of <see cref="EventWaitHandle"/>, used by the IL
/// rewriter. Events with a name are not supported.
/// </summary>
[Replaces(typeof(EventWaitHandle))]
public static class ControlledEventWaitHandle
{
    public static EventWaitHandle Create(bool initialState, EventResetMode mode) =>
        Register(new EventWaitHandle(initialState, mode), autoReset: mode == EventResetMode.AutoReset);

    public static bool Set(EventWaitHandle eventHandle)
    {
        using var call = RunContext.BeginCall();
        if (ControlledWaitHandle.Use(eventHandle) is not [EventHandleContext model])
        {
            return UncontrolledCode.Signal(() => eventHandle.Set());
        }
        model.Set();
        return true;
    }

    public static bool Reset(EventWaitHandle eventHandle)
    {
        using var call = RunContext.BeginCall();
        if (ControlledWaitHandle.Use(eventHandle) is not [EventHandleContext model])
        {
            return eventHandle.Reset();
        }
        model.Reset();
        return true;
    }

    internal static TEvent Register<TEvent>(TEvent eventHandle, bool autoReset) where TEvent : EventWaitHandle =>
        ControlledWaitHandle.Register(eventHandle,
            _ => new EventHandleContext(eventHandle, autoReset, IsSet(eventHandle, autoReset)));

    private static bool IsSet(EventWaitHandle eventHandle, bool autoReset)
    {
        var isSet = eventHandle.WaitOne(0);
        if (isSet && autoReset)
        {
            eventHandle.Set();
        }
        return isSet;
    }
}

/// <summary>Replacement for the constructor of <see cref="AutoResetEvent"/>.</summary>
[Replaces(typeof(AutoResetEvent))]
public static class ControlledAutoResetEvent
{
    public static AutoResetEvent Create(bool initialState) =>
        ControlledEventWaitHandle.Register(new AutoResetEvent(initialState), autoReset: true);
}

/// <summary>Replacement for the constructor of <see cref="ManualResetEvent"/>.</summary>
[Replaces(typeof(ManualResetEvent))]
public static class ControlledManualResetEvent
{
    public static ManualResetEvent Create(bool initialState) =>
        ControlledEventWaitHandle.Register(new ManualResetEvent(initialState), autoReset: false);
}
