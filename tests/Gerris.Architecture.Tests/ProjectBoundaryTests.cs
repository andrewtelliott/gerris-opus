using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;

namespace Gerris.Architecture.Tests;

[TestClass]
public sealed class ProjectBoundaryTests
{
    /// <summary>Allowed project references; anything else is a layering violation.</summary>
    private static readonly Dictionary<string, string[]> AllowedReferences = new()
    {
        ["Gerris.Core"] = [],
        ["Gerris.Platform"] = ["Gerris.Core"],
        ["Gerris.Languages"] = ["Gerris.Core", "Gerris.Platform"],
        ["Gerris.Debugging"] = ["Gerris.Core", "Gerris.Platform"],
        ["Gerris.Tools"] = ["Gerris.Core", "Gerris.Platform"],
        ["Gerris.Engine"] = ["Gerris.Core", "Gerris.Platform", "Gerris.Languages", "Gerris.Debugging", "Gerris.Tools"],
        ["Gerris.Mcp"] = ["Gerris.Engine"],
        ["Gerris.Headless"] = ["Gerris.Engine", "Gerris.Mcp"],
        ["Gerris.Desktop"] = ["Gerris.Engine", "Gerris.Mcp"],
    };

    [TestMethod]
    [DataRow("Gerris.Core")]
    [DataRow("gerris-headless")]
    public void AssemblyReferenceClosure_CoreAndHeadless_ExcludesAvalonia(string assemblyName)
    {
        var closure = ReferenceClosure(Assembly.Load(assemblyName));

        var ui = closure.Where(n => n.StartsWith("Avalonia", StringComparison.Ordinal)).ToList();
        Assert.IsEmpty(ui, $"{assemblyName} transitively references UI assemblies: {string.Join(", ", ui)}");
    }

    [TestMethod]
    public void AssemblyReferenceClosure_Desktop_IncludesAvalonia()
    {
        // Proves the closure walk detects UI references when they exist.
        var closure = ReferenceClosure(Assembly.Load("Gerris"));

        Assert.Contains("Avalonia.Controls", closure);
    }

    [TestMethod]
    [DataRow("Gerris.Core", "Gerris.Core")]
    [DataRow("Gerris.Headless", "gerris-headless")]
    public void DependencyManifest_CoreAndHeadless_HasNoAvaloniaPackages(string project, string assemblyName)
    {
        var depsPath = Path.Combine(Repo.Root, "src", project, "bin", Repo.Configuration, "net10.0", assemblyName + ".deps.json");
        using var deps = JsonDocument.Parse(File.ReadAllText(depsPath));

        var libraries = deps.RootElement.GetProperty("libraries").EnumerateObject().Select(p => p.Name).ToList();
        Assert.IsNotEmpty(libraries);
        Assert.IsEmpty(libraries.Where(l => l.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase)).ToList());
    }

    [TestMethod]
    public void ProjectReferences_AllSourceProjects_FollowAllowedLayering()
    {
        var projects = Directory.GetFiles(Path.Combine(Repo.Root, "src"), "*.csproj", SearchOption.AllDirectories);
        CollectionAssert.AreEquivalent(AllowedReferences.Keys.ToList(), projects.Select(Path.GetFileNameWithoutExtension).ToList());

        foreach (var project in projects)
        {
            var name = Path.GetFileNameWithoutExtension(project);
            var document = XDocument.Load(project);
            var references = document.Descendants("ProjectReference")
                .Select(e => Path.GetFileNameWithoutExtension(e.Attribute("Include")!.Value.Replace('\\', '/')))
                .ToList();
            var forbidden = references.Except(AllowedReferences[name]).ToList();
            Assert.IsEmpty(forbidden, $"{name} has forbidden project references: {string.Join(", ", forbidden)}");

            var avalonia = document.Descendants("PackageReference")
                .Select(e => e.Attribute("Include")!.Value)
                .Where(p => p.StartsWith("Avalonia", StringComparison.Ordinal))
                .ToList();
            if (name != "Gerris.Desktop")
            {
                Assert.IsEmpty(avalonia, $"{name} must not reference Avalonia packages: {string.Join(", ", avalonia)}");
            }
        }
    }

    private static HashSet<string> ReferenceClosure(Assembly root)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { root.GetName().Name! };
        var pending = new Queue<Assembly>([root]);
        while (pending.Count > 0)
        {
            foreach (var reference in pending.Dequeue().GetReferencedAssemblies())
            {
                if (reference.Name is null || !seen.Add(reference.Name) || IsFramework(reference.Name))
                {
                    continue;
                }

                pending.Enqueue(Assembly.Load(reference));
            }
        }

        return seen;
    }

    private static bool IsFramework(string name) =>
        name is "netstandard" or "mscorlib" || name.StartsWith("System", StringComparison.Ordinal) || name.StartsWith("Microsoft.", StringComparison.Ordinal);
}

internal static class Repo
{
    public static string Root { get; } = FindRoot();

    public static string Configuration { get; } =
        new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)).Parent!.Name;

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Gerris.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root (Gerris.slnx) not found.");
    }
}
