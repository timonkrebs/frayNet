using System.Diagnostics;

namespace Fray.Core;

internal static class TestStackTrace
{
    /// <summary>What .NET describes in several lines looks the same in a report on every operating system.</summary>
    public static string WithUnixLineEndings(this string text) => text.Replace(Environment.NewLine, "\n");

    /// <summary>Where the current thread is in the code of the test, without the frames of Fray around it.</summary>
    public static string OfCurrentThread()
    {
        var frames = new StackTrace(fNeedFileInfo: true).GetFrames();
        var first = Array.FindIndex(frames, frame => !IsPartOfFray(frame));
        var last = Array.FindLastIndex(frames, frame =>
            !IsPartOfFray(frame) && frame.GetMethod()?.DeclaringType?.Assembly != typeof(object).Assembly);
        return new StackTrace(frames.Take(last + 1).Skip(first)).ToString().TrimEnd().WithUnixLineEndings();
    }

    /// <summary>The rewriter also adds classes to the assemblies of the test.</summary>
    private static bool IsPartOfFray(StackFrame frame) => frame.GetMethod()?.DeclaringType is { } type &&
        (type.Assembly == typeof(TestStackTrace).Assembly || type.Namespace == "Fray.Generated");
}
