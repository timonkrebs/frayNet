using Fray.Core;

namespace Fray.Interception;

/// <summary>
/// Called by rewritten code before it uses an API that Fray does not support.
/// If the test fails, the report names it as a possible reason.
/// </summary>
public static class UncontrolledApiHooks
{
    public static void OnUse(string api) => UncontrolledCode.OnUse(api);
}
