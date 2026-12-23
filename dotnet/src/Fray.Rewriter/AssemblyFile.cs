using System.Runtime.InteropServices;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Fray.Rewriter;

/// <summary>Reads and writes assemblies together with their debug symbols.</summary>
internal static class AssemblyFile
{
    public static AssemblyDefinition Read(string path)
    {
        if (!File.Exists(path))
        {
            throw new RewriteException($"{path} does not exist.");
        }
        try
        {
            return Read(path, withSymbols: true);
        }
        catch (Exception e) when (e is not UnauthorizedAccessException)
        {
            // Unusable symbols are no reason to give up on the assembly.
        }
        try
        {
            return Read(path, withSymbols: false);
        }
        catch (Exception e) when (e is not UnauthorizedAccessException)
        {
            throw new RewriteException($"{path} is not a valid .NET assembly.", e);
        }
    }

    private static AssemblyDefinition Read(string path, bool withSymbols)
    {
        // References are searched next to the assembly and in the installed
        // frameworks (such as ASP.NET Core), not in the current directory.
        var resolver = new InMemoryResolver();
        foreach (var directory in resolver.GetSearchDirectories())
        {
            resolver.RemoveSearchDirectory(directory);
        }
        resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
        // Newer versions contain everything of the older ones, so they go first.
        var frameworks = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", ".."));
        foreach (var directory in Directory.GetDirectories(frameworks).SelectMany(Directory.GetDirectories)
            .OrderByDescending(VersionOf))
        {
            resolver.AddSearchDirectory(directory);
        }
        return AssemblyDefinition.ReadAssembly(path, new ReaderParameters
        {
            AssemblyResolver = resolver,
            // Closes the file right away: it may be the one to be replaced.
            InMemory = true,
            ReadSymbols = withSymbols,
            SymbolReaderProvider = withSymbols ? new DefaultSymbolReaderProvider(throwIfNoSymbol: false) : null,
            ThrowIfSymbolsAreNotMatching = false,
        });
    }

    /// <summary>Closes files right away, too: they may be the next ones to be replaced.</summary>
    private sealed class InMemoryResolver : DefaultAssemblyResolver
    {
        public override AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
        {
            parameters.InMemory = true;
            return base.Resolve(name, parameters);
        }
    }

    /// <summary>Of a framework directory such as <c>10.0.1</c> or <c>11.0.0-preview.1</c>.</summary>
    private static Version? VersionOf(string directory) =>
        Version.TryParse(Path.GetFileName(directory).Split('-')[0], out var version) ? version : null;

    /// <summary>
    /// Writes to a temporary directory first and then replaces
    /// <paramref name="path"/>, which may be the file the assembly was read
    /// from: a failure leaves an existing file untouched.
    /// </summary>
    public static void Write(AssemblyDefinition assembly, string path)
    {
        var module = assembly.MainModule;
        path = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(path)!;
        var temporaryDirectory = Path.Combine(directory, $".fray-rewrite-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporaryDirectory);
        try
        {
            // The assembly refers to its symbols by file name, so both are
            // written under their final names.
            var written = Path.Combine(temporaryDirectory, Path.GetFileName(path));
            assembly.Write(written, new WriterParameters
            {
                WriteSymbols = module.HasSymbols,
                SymbolWriterProvider = !module.HasSymbols ? null
                    : module.SymbolReader is EmbeddedPortablePdbReader ? new EmbeddedPortablePdbWriterProvider()
                    : new PortablePdbWriterProvider(),
            });
            File.Move(written, path, overwrite: true);
            var writtenSymbols = Path.ChangeExtension(written, ".pdb");
            if (File.Exists(writtenSymbols))
            {
                File.Move(writtenSymbols, Path.ChangeExtension(path, ".pdb"), overwrite: true);
            }
        }
        catch (AssemblyResolutionException e)
        {
            throw new RewriteException(
                $"{module.FileName} uses {e.AssemblyReference.Name}.dll, which is not next to it. Rewrite the " +
                "copy in a directory with all its dependencies, such as the output directory of the test project.", e);
        }
        finally
        {
            Directory.Delete(temporaryDirectory, recursive: true);
        }
    }
}
