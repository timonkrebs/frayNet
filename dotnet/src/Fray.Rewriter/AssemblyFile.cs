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
        var resolver = new DefaultAssemblyResolver();
        foreach (var directory in resolver.GetSearchDirectories())
        {
            resolver.RemoveSearchDirectory(directory);
        }
        resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
        var frameworks = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", ".."));
        foreach (var directory in Directory.GetDirectories(frameworks).SelectMany(Directory.GetDirectories))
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
