namespace Fray.Interception;

/// <summary>
/// Marks an assembly that <c>fray-rewrite</c> has redirected to Fray. The
/// rewriter adds it, so that no assembly is instrumented twice and a test run
/// can tell when rewriting was forgotten.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class FrayRewrittenAttribute : Attribute
{
}
