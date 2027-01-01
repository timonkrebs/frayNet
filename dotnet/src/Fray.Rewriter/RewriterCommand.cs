namespace Fray.Rewriter;

/// <summary>
/// The <c>fray-rewrite</c> command line. Problems are printed in the format
/// MSBuild recognizes, so they show up when the tool runs in a build.
/// </summary>
public static class RewriterCommand
{
    private const string Usage = """
        Usage: fray-rewrite <assembly.dll or directory>... [options]

        Redirects threads, locks, tasks and memory accesses of the assemblies to Fray,
        so that plain .NET code can be tested. The rewritten assemblies need Fray.dll
        next to them at run time. A directory stands for all assemblies in it that
        were built from source, but not for packages.

          --in-place         Replace the assemblies themselves. Use this for the copies
                             in the output directory of the test project.
          -o, --output FILE  Where to write the result (default: <assembly>.fray.dll).
          --name NAME        Give the rewritten assembly a new name, so that it can be
                             loaded next to the original.
          --no-memory        Do not add scheduling points before accesses to fields,
                             arrays and other memory, nor before calls on collections
                             and other objects that are not thread-safe.
          -h, --help         Show this help.
        """;

    private const int MaxMembers = 5;

    /// <returns>The exit code: 0 if every assembly was rewritten.</returns>
    public static int Run(IReadOnlyList<string> arguments, TextWriter output, TextWriter error)
    {
        int Fail(string message)
        {
            error.WriteLine($"fray-rewrite : error FRAY000: {message}");
            return 1;
        }

        try
        {
            return Run(arguments, output, error, Fail);
        }
        catch (Exception e) when (IsExplained(e))
        {
            return Fail(e.Message);
        }
    }

    /// <summary>Whether the message says everything that a user has to know.</summary>
    private static bool IsExplained(Exception e) =>
        e is RewriteException or IOException or UnauthorizedAccessException;

    private static int Run(IReadOnlyList<string> arguments, TextWriter output, TextWriter error,
        Func<string, int> fail)
    {
        var inputs = new List<string>();
        string? outputPath = null;
        string? name = null;
        var inPlace = false;
        var instrumentMemory = true;

        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i];
            switch (argument)
            {
                case "-h" or "--help":
                    output.WriteLine(Usage);
                    return 0;
                case "--in-place":
                    inPlace = true;
                    break;
                case "--no-memory":
                    instrumentMemory = false;
                    break;
                case "-o" or "--output" or "--name":
                    if (i + 1 == arguments.Count)
                    {
                        return fail($"{argument} needs a value.");
                    }
                    i++;
                    if (argument == "--name")
                    {
                        name = arguments[i];
                    }
                    else
                    {
                        outputPath = arguments[i];
                    }
                    break;
                default:
                    if (argument.StartsWith('-'))
                    {
                        return fail($"Unknown option {argument}. See fray-rewrite --help.");
                    }
                    inputs.Add(argument);
                    break;
            }
        }
        if (inputs.Count == 0)
        {
            error.WriteLine(Usage);
            return 1;
        }
        if (inPlace && outputPath != null)
        {
            return fail("--in-place and --output exclude each other.");
        }
        foreach (var directory in inputs.Where(Directory.Exists).ToArray())
        {
            if (!inPlace)
            {
                return fail("A directory can only be rewritten with --in-place.");
            }
            var assemblies = AssemblyRewriter.FindOwnAssemblies(directory);
            if (assemblies.Count == 0)
            {
                return fail($"{directory} contains no assembly that was built from source: no project in a .deps.json " +
                    "file and none with symbols (.pdb) next to it. Name the assemblies instead.");
            }
            inputs.Remove(directory);
            inputs.AddRange(assemblies);
        }
        if (inputs.Count > 1 && (outputPath ?? name) != null)
        {
            return fail("--output and --name can only be used with a single assembly.");
        }

        var exitCode = 0;
        var rewritten = new List<string>();
        foreach (var input in inputs.DistinctBy(Path.GetFullPath))
        {
            try
            {
                var result = AssemblyRewriter.Rewrite(new RewriterOptions
                {
                    InputPath = input,
                    OutputPath = inPlace ? input : outputPath ?? Path.ChangeExtension(input, ".fray.dll"),
                    NewAssemblyName = name,
                    InstrumentMemoryAccesses = instrumentMemory,
                });
                Report(input, result, renamed: name != null, output);
                rewritten.Add(input);
            }
            catch (Exception e) when (IsExplained(e))
            {
                exitCode = fail(e.Message);
            }
        }
        // Only now, so that the order of the assemblies does not matter.
        foreach (var input in rewritten)
        {
            foreach (var reference in AssemblyRewriter.FindForgottenReferences(input))
            {
                output.WriteLine($"{input}: warning FRAY003: {Path.GetFileName(reference)} is used here but has not " +
                    "been rewritten. Fray does not see its threads, locks and fields. Add it to the command.");
            }
        }
        return exitCode;
    }

    private static void Report(string input, RewriteResult result, bool renamed, TextWriter output)
    {
        output.WriteLine(result.AlreadyRewritten
            ? $"{input} has already been rewritten."
            : $"Rewrote {input} ({result.RedirectedCalls} calls redirected, " +
              $"{result.InstrumentedMemoryAccesses} memory accesses instrumented).");
        foreach (var api in result.UncontrolledApis)
        {
            output.WriteLine(Describe(input, api));
        }
        if (Path.GetFullPath(result.OutputPath) == Path.GetFullPath(input))
        {
            return;
        }
        output.WriteLine($"  -> {result.OutputPath}");
        if (!renamed)
        {
            output.WriteLine("  The assembly name is unchanged, so tests that find the original keep using it. " +
                "Replace the original (--in-place) or choose a new name (--name).");
        }
    }

    private static string Describe(string input, UncontrolledApi api)
    {
        var (code, problem, consequence) = api.Kind == UncontrolledApiKind.Unsupported
            ? ("FRAY001", "is not controlled by Fray", "Tests that use it can take long, fail for no reason or miss bugs.")
            : ("FRAY002", "works, but Fray does not switch threads there",
                "Bugs around it can be missed, and a loop that waits for a change can take long.");
        var members = string.Join(", ", api.Members.Take(MaxMembers));
        if (api.Members.Count > MaxMembers)
        {
            members += $" and {api.Members.Count - MaxMembers} more";
        }
        var places = api.Count == 1 ? "1 place" : $"{api.Count} places";
        var first = api.Location == null ? $", first in {api.Caller}" : "";
        return $"{api.Location ?? input}: warning {code}: {api.Name} {problem} " +
            $"({members}; {places}{first}). {consequence}";
    }
}
