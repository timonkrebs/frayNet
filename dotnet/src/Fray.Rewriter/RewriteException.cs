namespace Fray.Rewriter;

/// <summary>
/// An assembly cannot be rewritten; the message says why. Existing files are
/// left as they were.
/// </summary>
public sealed class RewriteException : Exception
{
    public RewriteException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
