#if NET10_0_OR_GREATER
using Xunit;

namespace Fray.Tests;

/// <summary>Rewritten code with what C# 13 and 14 have added to the language.</summary>
public class LanguageTests : IClassFixture<RewrittenAssemblyFixture>
{
    private readonly RewrittenAssemblyFixture _fixture;

    public LanguageTests(RewrittenAssemblyFixture fixture) => _fixture = fixture;

    private FrayResult Explore(string method, string feature)
    {
        var target = _fixture.Assembly.GetType("Fray.TargetCode.LanguageTargets")!.GetMethod(method)!
            .CreateDelegate<Action<string>>();
        return FrayTestRunner.Run(() => target(feature), new FrayConfiguration { Iterations = 300, Seed = 42 });
    }

    [Theory]
    [InlineData("compound assignment operator")]
    [InlineData("conditional assignment")]
    [InlineData("extension property")]
    [InlineData("ref struct as type argument")]
    [InlineData("params span")]
    public void FindsRaces(string feature)
    {
        Assert.Contains("Lost update", Explore("Unlocked", feature).BugFound?.Message);

        var result = Explore("Locked", feature);
        Assert.True(result.BugFound == null, result.ErrorReport);
    }
}
#endif
