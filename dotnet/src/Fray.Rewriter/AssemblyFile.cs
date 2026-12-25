using System.Reflection;
using System.Runtime.InteropServices;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Fray.Rewriter;

/// <summary>Reads and writes assemblies together with their debug symbols.</summary>
internal static class AssemblyFile
{
    private const int MaxAttempts = 20;
    private const int RetryDelayMs = 100;

    public static AssemblyDefinition Read(string path)
    {
        if (!File.Exists(path))
        {
            throw new RewriteException($"{path} does not exist.");
        }
        try
        {
            return Insist(() => Read(path, withSymbols: true));
        }
        catch (Exception e) when (!IsAccessError(e))
        {
            // Unusable symbols are no reason to give up on the assembly.
        }
        try
        {
            return Insist(() => Read(path, withSymbols: false));
        }
        catch (Exception e) when (!IsAccessError(e))
        {
            throw new RewriteException($"{path} is not a valid .NET assembly.", e);
        }
    }

    private static AssemblyDefinition Read(string path, bool withSymbols)
    {
        var symbols = Path.ChangeExtension(path, ".pdb");
        return AssemblyDefinition.ReadAssembly(path, new ReaderParameters
        {
            AssemblyResolver = new Resolver(Path.GetDirectoryName(Path.GetFullPath(path))!),
            // Closes both files right away: they may be the ones to be replaced.
            InMemory = true,
            SymbolStream = withSymbols && File.Exists(symbols) ? new MemoryStream(File.ReadAllBytes(symbols)) : null,
            ReadSymbols = withSymbols,
            SymbolReaderProvider = withSymbols ? new DefaultSymbolReaderProvider(throwIfNoSymbol: false) : null,
            ThrowIfSymbolsAreNotMatching = false,
        });
    }

    /// <summary>
    /// Finds references next to the assembly and in the installed frameworks (such as ASP.NET Core), but
    /// not in the current directory.
    /// </summary>
    private sealed class Resolver : DefaultAssemblyResolver
    {
        private readonly string[] _frameworks;

        public Resolver(string directory)
        {
            foreach (var other in GetSearchDirectories())
            {
                RemoveSearchDirectory(other);
            }
            AddSearchDirectory(directory);
            var frameworks = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", ".."));
            _frameworks = Directory.GetDirectories(frameworks).SelectMany(Directory.GetDirectories)
                .OrderByDescending(VersionOf).ToArray();
        }

        /// <summary>Of a framework directory such as <c>10.0.1</c> or <c>11.0.0-preview.1</c>.</summary>
        private static Version? VersionOf(string directory) =>
            Version.TryParse(Path.GetFileName(directory).Split('-')[0], out var version) ? version : null;

        public override AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
        {
            // Closes files right away, too: they may be the next ones to be replaced.
            parameters.InMemory = true;
            return base.Resolve(name, parameters);
        }

        /// <summary>
        /// Several frameworks can have an assembly with the same name. In that of WPF, for example, there are the
        /// classes that are missing in the WindowsBase.dll of every other one. .NET takes the newest one as well.
        /// </summary>
        protected override AssemblyDefinition? SearchDirectory(AssemblyNameReference name,
            IEnumerable<string> directories, ReaderParameters parameters) =>
            base.SearchDirectory(name, directories, parameters) ??
            base.SearchDirectory(name, _frameworks.OrderByDescending(directory =>
            {
                var file = Path.Combine(directory, name.Name + ".dll");
                return File.Exists(file) ? AssemblyName.GetAssemblyName(file).Version : null;
            }), parameters);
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
            Replace(path, written);
            var writtenSymbols = Path.ChangeExtension(written, ".pdb");
            if (File.Exists(writtenSymbols))
            {
                Replace(Path.ChangeExtension(path, ".pdb"), writtenSymbols);
            }
        }
        catch (AssemblyResolutionException e)
        {
            throw new RewriteException(
                $"{module.FileName} uses {e.AssemblyReference.Name}.dll, which is not next to it. Rewrite the " +
                "copy in a directory with all its dependencies, such as the output directory of the test project.", e);
        }
        catch (ResolutionException e)
        {
            throw new RewriteException(
                $"{module.FileName} uses {e.Member.FullName}, but the {e.Scope.Name}.dll found here does not contain " +
                "it. Rewrite the assembly where it can also run.", e);
        }
        finally
        {
            Insist(() =>
            {
                Directory.Delete(temporaryDirectory, recursive: true);
                return true;
            });
        }
    }

    private static void Replace(string path, string written)
    {
        try
        {
            Insist(() =>
            {
                File.Move(written, path, overwrite: true);
                return true;
            });
        }
        catch (Exception e) when (IsAccessError(e))
        {
            // The message of .NET does not say which file it is.
            throw new RewriteException($"{path} cannot be replaced. Is another program using it? {e.Message}", e);
        }
    }

    /// <summary>
    /// Tries again for a while if another program uses the file. That can be the build of another
    /// project with the same output directory. On Windows, a virus scanner often looks at a file just
    /// after a build has written it, and nobody can replace or delete it in the meantime.
    /// </summary>
    public static T Insist<T>(Func<T> access)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return access();
            }
            catch (Exception e) when (attempt < MaxAttempts && IsAccessError(e) &&
                (OperatingSystem.IsWindows() || e is not UnauthorizedAccessException))
            {
                Thread.Sleep(RetryDelayMs);
            }
        }
    }

    /// <summary>Unlike an error in the content of the file, such as an <see cref="EndOfStreamException"/>.</summary>
    private static bool IsAccessError(Exception e) =>
        e is UnauthorizedAccessException or FileLoadException || e.GetType() == typeof(IOException);
}
