namespace Fray.TargetLibrary;

/// <summary>Creates an object as soon as somebody needs it, like a library for dependency injection.</summary>
public sealed class Singleton<T> where T : class
{
    private readonly object _gate = new();
    private readonly Func<T> _create;
    private T? _value;

    public Singleton(Func<T> create) => _create = create;

    public T Value
    {
        get
        {
            lock (_gate)
            {
                return _value ??= _create();
            }
        }
    }
}
