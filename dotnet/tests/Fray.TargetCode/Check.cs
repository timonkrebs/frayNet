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
    public static void Both(Action action) => Run(() => action(), () => action());

    /// <summary>Lets one thread per argument run at the same time and waits for them.</summary>
    public static void Run(params ThreadStart[] bodies)
    {
        var threads = bodies.Select(body => new Thread(body)).ToArray();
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
