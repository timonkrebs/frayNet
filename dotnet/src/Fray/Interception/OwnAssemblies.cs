using System.Text.Json;

namespace Fray.Interception;

/// <summary>
/// Tells assemblies that were built from source from packages. Fray only gets to
/// see the plain threads and locks of the former if they are rewritten.
/// </summary>
internal static class OwnAssemblies
{
    /// <summary>
    /// Full paths of the assemblies in <paramref name="directory"/> that are a
    /// project according to a .deps.json file there or have symbols next to them.
    /// Packages have neither.
    /// </summary>
    public static IReadOnlySet<string> In(string directory)
    {
        directory = Path.GetFullPath(directory);
        var projects = Directory.GetFiles(directory, "*.deps.json").SelectMany(ProjectsIn)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Directory.GetFiles(directory, "*.dll")
            .Where(file => projects.Contains(Path.GetFileName(file)) || File.Exists(Path.ChangeExtension(file, ".pdb")))
            .Where(file => Path.GetFileNameWithoutExtension(file) is not ("Fray" or "Fray.Xunit" or "Fray.Rewriter"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static List<string> ProjectsIn(string dependencyFile)
    {
        var projects = new List<string>();
        try
        {
            using var dependencies = JsonDocument.Parse(File.ReadAllBytes(dependencyFile));
            var libraries = dependencies.RootElement.GetProperty("libraries");
            foreach (var target in dependencies.RootElement.GetProperty("targets").EnumerateObject())
            {
                foreach (var library in target.Value.EnumerateObject())
                {
                    if (libraries.GetProperty(library.Name).GetProperty("type").ValueEquals("project") &&
                        library.Value.TryGetProperty("runtime", out var files))
                    {
                        projects.AddRange(files.EnumerateObject().Select(file => file.Name));
                    }
                }
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            // Not what the SDK writes. The symbols still tell.
        }
        return projects;
    }
}
