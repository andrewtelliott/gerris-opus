using System.Text;

namespace Gerris.Core.Paths;

public enum PathCaseSensitivity
{
    Sensitive,
    Insensitive,
}

/// <summary>
/// How a file system names files: which characters separate segments, whether letter case distinguishes
/// names, and whether Unicode-equivalent names (NFC/NFD) denote the same file.
/// </summary>
public sealed record PathRules(PathCaseSensitivity Case, bool UnicodeNormalizationInsensitive, bool BackslashIsSeparator)
{
    /// <summary>NTFS defaults: case-insensitive, normalization-sensitive, '\' and '/' separate.</summary>
    public static PathRules Windows { get; } = new(PathCaseSensitivity.Insensitive, false, true);

    /// <summary>APFS/HFS+ defaults: case-insensitive and normalization-insensitive; '\' is an ordinary character.</summary>
    public static PathRules MacOS { get; } = new(PathCaseSensitivity.Insensitive, true, false);

    /// <summary>Typical Linux file systems: everything is significant.</summary>
    public static PathRules Linux { get; } = new(PathCaseSensitivity.Sensitive, false, false);

    /// <summary>The platform default (volume-specific probing refines this: see <c>PathRules.Probe</c>).</summary>
    public static PathRules Default { get; } =
        OperatingSystem.IsWindows() ? Windows : OperatingSystem.IsMacOS() ? MacOS : Linux;

    /// <summary>Comparison key: two workspace paths denote the same file exactly when their keys are equal (ordinal).</summary>
    public string Key(WorkspacePath path) => Key(path.Value);

    /// <summary>Comparison key for an absolute path on a volume with these rules.</summary>
    public string Key(AbsolutePath path) => Key(path.Value);

    private string Key(string value)
    {
        if (UnicodeNormalizationInsensitive && !value.IsNormalized(NormalizationForm.FormC))
        {
            value = value.Normalize(NormalizationForm.FormC);
        }

        return Case == PathCaseSensitivity.Insensitive ? value.ToUpperInvariant() : value;
    }

    public bool SameFile(WorkspacePath a, WorkspacePath b) => string.Equals(Key(a), Key(b), StringComparison.Ordinal);

    /// <summary>Absolute-path syntax that goes with these rules.</summary>
    public PathStyle Style => BackslashIsSeparator ? PathStyle.Windows : PathStyle.Unix;

    /// <summary>
    /// Platform defaults refined by observing the volume that holds <paramref name="existingDirectory"/>: the case rule
    /// comes from whether a case-flipped spelling of the nearest cased ancestor name resolves to an existing entry that
    /// is not a separate, exactly-named sibling. Never writes to the file system.
    /// </summary>
    public static PathRules Probe(string existingDirectory)
    {
        for (var directory = new DirectoryInfo(Path.GetFullPath(existingDirectory)); directory?.Parent is not null; directory = directory.Parent)
        {
            var flipped = FlipCase(directory.Name);
            if (string.Equals(flipped, directory.Name, StringComparison.Ordinal))
            {
                continue;
            }

            var resolves = Directory.Exists(Path.Combine(directory.Parent.FullName, flipped));
            var separateSibling = resolves && directory.Parent.EnumerateFileSystemInfos()
                .Any(entry => string.Equals(entry.Name, flipped, StringComparison.Ordinal));
            return Default with { Case = resolves && !separateSibling ? PathCaseSensitivity.Insensitive : PathCaseSensitivity.Sensitive };
        }

        return Default;
    }

    private static string FlipCase(string name) =>
        string.Create(name.Length, name, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                var c = source[i];
                span[i] = char.IsUpper(c) ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c);
            }
        });

    internal bool IsSeparator(char c) => c == '/' || (BackslashIsSeparator && c == '\\');
}
