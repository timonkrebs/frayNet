#if NET11_0_OR_GREATER
namespace System.Runtime.CompilerServices;

/// <summary>Known to the compiler by its name: uses the runtime-async feature for a single method.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class RuntimeAsyncMethodGenerationAttribute : Attribute
{
    public RuntimeAsyncMethodGenerationAttribute(bool runtimeAsync)
    {
    }
}
#endif
