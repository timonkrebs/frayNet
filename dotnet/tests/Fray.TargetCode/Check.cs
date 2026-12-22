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
}
