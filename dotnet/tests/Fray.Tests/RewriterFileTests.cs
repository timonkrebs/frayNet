using System.Runtime.Loader;
using System.Text.RegularExpressions;
using Fray.Rewriter;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

namespace Fray.Tests;

/// <summary>Which files the rewriter reads and writes, and what it does to them.</summary>
public sealed class RewriterFileTests : IDisposable
{
    private readonly string _directory =
        Directory.CreateTempSubdirectory("fray-rewriter-files-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (UnauthorizedAccessException)
        {
            // Windows does not delete assemblies that are loaded.
        }
    }

    /// <summary>Copies the plain target assembly and its symbols into the test's directory.</summary>
    private string CopyTarget()
    {
        foreach (var extension in new[] { ".dll", ".pdb" })
        {
            var file = "Fray.TargetCode" + extension;
            File.Copy(Path.Combine(AppContext.BaseDirectory, file), Path.Combine(_directory, file), overwrite: true);
        }
        return Path.Combine(_directory, "Fray.TargetCode.dll");
    }

    private static RewriteResult Rewrite(string input, string output) =>
        AssemblyRewriter.Rewrite(new RewriterOptions { InputPath = input, OutputPath = output });

    /// <summary>Loads the file in its own context: the test process knows the original by the same name.</summary>
    private static Action LoadTarget(string path, string methodName) =>
        (Action)new AssemblyLoadContext(methodName).LoadFromAssemblyPath(path)
            .GetType("Fray.TargetCode.PlainTargets")!.GetMethod(methodName)!.CreateDelegate(typeof(Action));

    [Fact]
    public void RewritesAnAssemblyInPlace()
    {
        var path = CopyTarget();

        Assert.False(Rewrite(path, path).AlreadyRewritten);

        var result = FrayTestRunner.Run(LoadTarget(path, "LostUpdate"),
            new FrayConfiguration { Iterations = 500, Seed = 42 });
        Assert.Contains("Lost update", result.BugFound?.Message);
        // The symbols still belong to the assembly.
        Assert.Contains("PlainTargets.cs:line ", result.BugFound!.StackTrace);
        Assert.Equal(new[] { "Fray.TargetCode.dll", "Fray.TargetCode.pdb" },
            Directory.GetFileSystemEntries(_directory).Select(Path.GetFileName).Order());
    }

    [Theory]
    [InlineData(SchedulerKind.Random)]
    [InlineData(SchedulerKind.Pct)]
    [InlineData(SchedulerKind.Pos)]
    [InlineData(SchedulerKind.Surw)]
    public void FailuresReplayWhereTheCodeHasNotRunBefore(SchedulerKind scheduler)
    {
        var path = CopyTarget();
        Rewrite(path, path);
        var laterFailures = 0;
        for (var seed = 0; seed < 10; seed++)
        {
            // Static fields are new in every copy, as they are in a new process.
            var failure = FrayTestRunner.Run(LoadTarget(path, "LostUpdateInStaticCode"), new FrayConfiguration
            {
                Scheduler = scheduler,
                Iterations = 500,
                Seed = seed,
                ReportDirectory = Path.Combine(_directory, $"report-{seed}"),
            });
            Assert.True(failure.ReportPath != null, $"seed {seed}: no failure found");
            laterFailures += failure.Iterations > 1 ? 1 : 0;

            var replay = FrayTestRunner.Run(LoadTarget(path, "LostUpdateInStaticCode"),
                FrayConfiguration.Replay(failure.ReportPath!));

            Assert.True(replay.ReplayDivergence == null, $"seed {seed}: {replay.ReplayDivergence}");
            Assert.Equal(failure.BugFound!.Message, replay.BugFound?.Message);
        }
        Assert.True(laterFailures > 0, "Every failure occurred the first time the code ran.");
    }

    [Fact]
    public void DoesNotInstrumentAnAssemblyTwice()
    {
        var path = CopyTarget();
        Rewrite(path, path);
        var rewritten = File.ReadAllBytes(path);

        var second = Rewrite(path, path);
        Assert.True(second.AlreadyRewritten);
        Assert.Equal((0, 0), (second.RedirectedCalls, second.InstrumentedMemoryAccesses));
        Assert.Equal(rewritten, File.ReadAllBytes(path));

        // A copy is still written where one was asked for.
        var copy = Path.Combine(_directory, "copy", "Fray.TargetCode.dll");
        Assert.True(Rewrite(path, copy).AlreadyRewritten);
        Assert.Equal(CountInstructions(path), CountInstructions(copy));
    }

    private static int CountInstructions(string path)
    {
        using var assembly = AssemblyDefinition.ReadAssembly(path);
        return assembly.MainModule.GetTypes().SelectMany(type => type.Methods).Where(method => method.HasBody)
            .Sum(method => method.Body.Instructions.Count);
    }

    [Fact]
    public void LoadingTheRewrittenAssemblyNeverYieldsTheOriginal()
    {
        var original = CopyTarget();
        var rewritten = Path.Combine(_directory, "rewritten", "Fray.TargetCode.dll");
        Rewrite(original, rewritten);

        var context = new AssemblyLoadContext("original first");
        context.LoadFromAssemblyPath(original);
        Assert.Throws<FileLoadException>(() => context.LoadFromAssemblyPath(rewritten));

        // Rewriting once more in the same way yields the same assembly, which
        // may be loaded again.
        var again = Path.Combine(_directory, "again", "Fray.TargetCode.dll");
        Rewrite(original, again);
        context = new AssemblyLoadContext("rewritten first");
        Assert.Same(context.LoadFromAssemblyPath(rewritten), context.LoadFromAssemblyPath(again));
    }

    [Fact]
    public void KeepsTheExistingFilesWhenItFails()
    {
        var path = CopyTarget();
        var occupied = Path.Combine(_directory, "occupied.dll");
        Directory.CreateDirectory(occupied);
        var before = Directory.GetFileSystemEntries(_directory).Order().ToArray();
        var bytes = File.ReadAllBytes(path);

        var error = Assert.Throws<RewriteException>(() => Rewrite(path, occupied));
        Assert.StartsWith($"{occupied} cannot be replaced.", error.Message);

        Assert.Equal(before, Directory.GetFileSystemEntries(_directory).Order());
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void FindsDependenciesNextToTheAssembly()
    {
        var (library, dependency) = CreateLibraryWithDependency();
        var alone = Path.Combine(_directory, "alone", "Library.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(alone)!);
        File.Copy(library, alone);

        // The field belongs to the dependency.
        Assert.Equal(1, Rewrite(library, library).InstrumentedMemoryAccesses);

        var error = Assert.Throws<RewriteException>(() => Rewrite(alone, alone));
        Assert.Contains($"{alone} uses {Path.GetFileName(dependency)}, which is not next to it", error.Message);
    }

    /// <summary>
    /// Creates <c>static int Read(Mode mode = (Mode)1) => Holder.Value</c>, where
    /// the enum and the field are declared in another assembly.
    /// </summary>
    private (string Library, string Dependency) CreateLibraryWithDependency()
    {
        // Keeps the files open that it finds.
        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(_directory);
        AssemblyDefinition Create(string name) => AssemblyDefinition.CreateAssembly(
            new AssemblyNameDefinition(name, new Version(1, 0)), name,
            new ModuleParameters { Kind = ModuleKind.Dll, AssemblyResolver = resolver });

        var dependencyPath = Path.Combine(_directory, "Dependency.dll");
        using var dependency = Create("Dependency");
        var types = dependency.MainModule.TypeSystem;
        var mode = new TypeDefinition("", "Mode", TypeAttributes.Public | TypeAttributes.Sealed,
            dependency.MainModule.ImportReference(typeof(Enum)));
        mode.Fields.Add(new FieldDefinition("value__",
            FieldAttributes.Public | FieldAttributes.SpecialName | FieldAttributes.RTSpecialName, types.Int32));
        dependency.MainModule.Types.Add(mode);
        var holder = new TypeDefinition("", "Holder", TypeAttributes.Public, types.Object);
        var value = new FieldDefinition("Value", FieldAttributes.Public | FieldAttributes.Static, types.Int32);
        holder.Fields.Add(value);
        dependency.MainModule.Types.Add(holder);
        dependency.Write(dependencyPath);

        var libraryPath = Path.Combine(_directory, "Library.dll");
        using var library = Create("Library");
        var module = library.MainModule;
        var reader = new TypeDefinition("", "Reader", TypeAttributes.Public, module.TypeSystem.Object);
        module.Types.Add(reader);
        var read = new MethodDefinition("Read", MethodAttributes.Public | MethodAttributes.Static,
            module.TypeSystem.Int32);
        read.Parameters.Add(new ParameterDefinition("mode",
            ParameterAttributes.Optional | ParameterAttributes.HasDefault, module.ImportReference(mode)) { Constant = 1 });
        var il = read.Body.GetILProcessor();
        il.Emit(OpCodes.Ldsfld, module.ImportReference(value));
        il.Emit(OpCodes.Ret);
        reader.Methods.Add(read);
        library.Write(libraryPath);
        return (libraryPath, dependencyPath);
    }

    /// <summary>The tool is built for the oldest version of .NET, which is not installed everywhere.</summary>
    [Fact]
    public void TheToolAlsoRunsOnNewerVersionsOfDotNet() =>
        Assert.Contains("\"rollForward\": \"Major\"",
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fray.Rewriter.runtimeconfig.json")));

    [Fact]
    public void RefusesWhatItCannotRewrite()
    {
        var text = Path.Combine(_directory, "text.dll");
        File.WriteAllText(text, "not an assembly");
        Assert.Contains("not a valid .NET assembly",
            Assert.Throws<RewriteException>(() => Rewrite(text, text)).Message);
        Assert.Equal("not an assembly", File.ReadAllText(text));

        Assert.Contains("does not exist",
            Assert.Throws<RewriteException>(() => Rewrite(Path.Combine(_directory, "no.dll"), text)).Message);

        // The framework's own assemblies are compiled to native code.
        Assert.Contains("native code",
            Assert.Throws<RewriteException>(() => Rewrite(typeof(object).Assembly.Location, text)).Message);

        // Fray's shims would end up calling themselves.
        Assert.Contains("Fray itself",
            Assert.Throws<RewriteException>(() => Rewrite(typeof(FrayRuntime).Assembly.Location, text)).Message);
    }

    [Fact]
    public void CommandRewritesSeveralAssembliesInPlace()
    {
        var first = CopyTarget();
        var second = Path.Combine(_directory, "second.dll");
        File.Copy(first, second);

        var (exitCode, output, error) = RunCommand("--in-place", first, second);

        Assert.Equal((0, ""), (exitCode, error));
        Assert.Contains($"Rewrote {first}", output);
        Assert.Contains($"Rewrote {second}", output);
        Assert.Contains($"{second} has already been rewritten", RunCommand("--in-place", second).Output);
    }

    [Fact]
    public void CommandWaitsForFilesThatAreInUse()
    {
        var path = CopyTarget();
        var file = File.OpenRead(path);
        var (exitCode, _, error) = RunCommand("--in-place", path);
        // Elsewhere, this does not matter.
        Assert.Equal(OperatingSystem.IsWindows() ? 1 : 0, exitCode);
        Assert.Equal(OperatingSystem.IsWindows(), error.Contains($"FRAY000: {path} cannot be replaced."));
        file.Dispose();

        CopyTarget();
        file = File.OpenRead(path);
        using var end = new Timer(_ => file.Dispose(), null, dueTime: 500, Timeout.Infinite);
        (exitCode, var output, error) = RunCommand("--in-place", path);
        Assert.Equal((0, ""), (exitCode, error));
        Assert.Contains($"Rewrote {path}", output);
    }

    [Fact]
    public void CommandWarnsThatACopyWithTheSameNameIsNotUsed()
    {
        var path = CopyTarget();

        var (exitCode, output, _) = RunCommand(path);
        Assert.Equal(0, exitCode);
        Assert.True(File.Exists(Path.Combine(_directory, "Fray.TargetCode.fray.dll")));
        Assert.Contains("--in-place", output);

        Assert.DoesNotContain("--in-place", RunCommand(path, "--name", "Other").Output);
    }

    [Fact]
    public void CommandListsUncontrolledApisAsWarnings()
    {
        var path = CopyTarget();
        var output = RunCommand("--in-place", path).Output;
        // The format in which MSBuild recognizes a warning.
        Assert.Matches(@"(?m)^\S+UncontrolledTargets\.cs\(\d+\): warning FRAY001: " +
            @"System\.IAsyncResult is not controlled by Fray \(AsyncWaitHandle; 1 place\)\.", output);
        Assert.Matches(@"(?m)^\S+UncontrolledTargets\.cs\(\d+\): warning FRAY002: System\.Threading\.Thread ", output);

        File.Delete(Path.ChangeExtension(path, ".pdb"));
        Assert.Contains($"{path}: warning FRAY001: System.IAsyncResult is not controlled by " +
            "Fray (AsyncWaitHandle; 1 place, first in UncontrolledTargets.BlocksForReal).", RunCommand(path).Output);
    }

    [Fact]
    public void CommandWarnsAboutForgottenReferences()
    {
        var (library, dependency) = CreateLibraryWithDependency();
        // Assemblies without symbols are taken for packages.
        Assert.DoesNotContain("FRAY003", RunCommand("--in-place", library).Output);

        File.WriteAllText(Path.ChangeExtension(dependency, ".pdb"), "");
        Assert.Contains($"{library}: warning FRAY003: Dependency.dll is used here but has not been rewritten.",
            RunCommand("--in-place", library).Output);

        Assert.DoesNotContain("FRAY003", RunCommand("--in-place", library, dependency).Output);
    }

    [Fact]
    public void CommandRewritesTheOwnAssembliesOfADirectory()
    {
        var (library, dependency) = CreateLibraryWithDependency();
        var directory = Path.GetDirectoryName(library)!;
        string PathOf(string file) => Path.Combine(directory, file);
        File.Copy(dependency, PathOf("Package.dll"));
        File.Copy(typeof(FrayRuntime).Assembly.Location, PathOf("Fray.dll"));
        File.WriteAllText(PathOf("Native.dll"), "not a .NET assembly");

        // So far, everything looks like a package.
        var (exitCode, _, error) = RunCommand("--in-place", directory);
        Assert.Equal(1, exitCode);
        Assert.Contains("contains no assembly that was built from source", error);

        File.WriteAllText(PathOf("Library.pdb"), "");
        File.WriteAllText(PathOf("Fray.pdb"), "");
        File.WriteAllText(PathOf("Native.pdb"), "");
        File.WriteAllText(PathOf("Other.deps.json"), "{}");
        File.WriteAllText(PathOf("Library.deps.json"), """
            {
              "targets": {
                ".NETCoreApp,Version=v8.0": {
                  "Dependency/1.0.0": { "runtime": { "Dependency.dll": {} } },
                  "Package/1.0.0": { "runtime": { "Package.dll": {} } },
                  "WithoutAssembly/1.0.0": {}
                }
              },
              "libraries": {
                "Dependency/1.0.0": { "type": "project" },
                "Package/1.0.0": { "type": "package" },
                "WithoutAssembly/1.0.0": { "type": "project" }
              }
            }
            """);
        Assert.Contains("FRAY003: Dependency.dll is used here", RunCommand("--in-place", library).Output);

        (exitCode, var output, error) = RunCommand("--in-place", directory, dependency);
        Assert.Equal("", error);
        Assert.Equal(0, exitCode);
        Assert.Contains($"Rewrote {dependency}", output);
        Assert.DoesNotContain($"{dependency} has already been rewritten", output);
        Assert.Contains($"{library} has already been rewritten", output);
        Assert.DoesNotContain("Package.dll", output);
        Assert.DoesNotContain("FRAY003", output);

        Assert.Contains("only be rewritten with --in-place", RunCommand(directory).Error);
    }

    [Theory]
    [InlineData("--output needs a value", "a.dll", "--output")]
    [InlineData("--name needs a value", "a.dll", "--name")]
    [InlineData("Unknown option --in-plce", "a.dll", "--in-plce")]
    [InlineData("exclude each other", "a.dll", "--in-place", "-o", "b.dll")]
    [InlineData("single assembly", "a.dll", "b.dll", "--name", "c")]
    [InlineData("missing.dll does not exist", "missing.dll")]
    public void CommandExplainsWhatIsWrong(string message, params string[] arguments)
    {
        var (exitCode, _, error) = RunCommand(arguments);
        Assert.Equal(1, exitCode);
        Assert.Contains(message, error);
        // The format in which MSBuild recognizes an error.
        Assert.StartsWith("fray-rewrite : error FRAY000: ", error);
    }

    private static (int ExitCode, string Output, string Error) RunCommand(params string[] arguments)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        return (RewriterCommand.Run(arguments, output, error), output.ToString(), error.ToString());
    }
}
