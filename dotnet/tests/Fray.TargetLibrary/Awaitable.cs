using System.Runtime.CompilerServices;

namespace Fray.TargetLibrary;

/// <summary>Decides itself where the code that awaits it goes on.</summary>
public sealed class Awaitable : INotifyCompletion
{
    private readonly Action<Action> _continue;

    /// <summary>The code just goes on.</summary>
    public Awaitable() : this(continuation => continuation())
    {
    }

    public Awaitable(Action<Action> continueWith) => _continue = continueWith;

    public bool IsCompleted => false;

    public Awaitable GetAwaiter() => this;

    public void OnCompleted(Action continuation) => _continue(continuation);

    public void GetResult()
    {
    }
}
