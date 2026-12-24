using System.Runtime.CompilerServices;

namespace Fray.TargetLibrary;

/// <summary>The code that awaits it just goes on.</summary>
public sealed class Awaitable : INotifyCompletion
{
    public bool IsCompleted => false;

    public Awaitable GetAwaiter() => this;

    public void OnCompleted(Action continuation) => continuation();

    public void GetResult()
    {
    }
}
