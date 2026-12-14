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
    public string Key(WorkspacePath path)
    {
        var value = path.Value;
        if (UnicodeNormalizationInsensitive && !value.IsNormalized(NormalizationForm.FormC))
        {
            value = value.Normalize(NormalizationForm.FormC);
        }

        return Case == PathCaseSensitivity.Insensitive ? value.ToUpperInvariant() : value;
    }

    public bool SameFile(WorkspacePath a, WorkspacePath b) => string.Equals(Key(a), Key(b), StringComparison.Ordinal);

    internal bool IsSeparator(char c) => c == '/' || (BackslashIsSeparator && c == '\\');
}
