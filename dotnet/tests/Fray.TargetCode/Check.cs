namespace Fray.TargetCode;

internal static class Check
{
    public static void Expect(bool condition, string failure)
    {
        if (!condition)
        {
            throw new InvalidOperationException(failure);
        }
    }

    /// <summary>Returns the exception, which must be exactly of this type.</summary>
    public static TException Throws<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException e) when (e.GetType() == typeof(TException))
        {
            return e;
        }
        throw new InvalidOperationException($"{typeof(TException).Name} was not thrown.");
    }

    /// <summary>Lets two threads do the same at the same time.</summary>
    public static void Both(Action action)
    {
        var threads = new[] { new Thread(() => action()), new Thread(() => action()) };
        foreach (var thread in threads)
        {
            thread.Start();
        }
        foreach (var thread in threads)
        {
            thread.Join();
        }
    }
}
