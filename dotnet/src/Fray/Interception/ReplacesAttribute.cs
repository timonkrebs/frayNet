namespace Fray.Interception;

/// <summary>
/// Names the .NET types a class stands in for. <c>fray-rewrite</c> redirects
/// every call to a method of those types to the method here with the same name
/// and parameters, which takes the instance, if there is one, as its first
/// parameter. A constructor is called <c>Create</c> here, the accessors of a
/// property <c>X</c> are called <c>GetX</c> and <c>SetX</c>, and those of an event
/// <c>AddX</c> and <c>RemoveX</c>. <c>BaseX</c> stands in for the method <c>X</c>
/// itself, where a derived class calls <c>base.X()</c>. The type arguments of the
/// instance come before those of the method.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class ReplacesAttribute : Attribute
{
    /// <param name="types">Static methods and constructors belong to the first one.</param>
    public ReplacesAttribute(params Type[] types)
    {
    }
}
