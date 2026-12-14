using System.Text;

namespace Gerris.Core.Paths;

public enum PathStyle
{
    Unix,
    Windows,
}

/// <summary>
/// A normalized absolute path in Unix or Windows style, parsed without touching the file system so both styles can be
/// handled (and tested) on any OS. Windows roots: <c>C:\</c>, <c>\\server\share\</c>, and the extended forms
/// <c>\\?\C:\</c> and <c>\\?\UNC\server\share\</c> (normalized to the plain forms). "." segments are dropped and ".."
/// never climbs above the root.
/// </summary>
public readonly record struct AbsolutePath
{
    private readonly string[]? _segments;

    private AbsolutePath(PathStyle style, string root, string[] segments)
    {
        Style = style;
        Root = root;
        _segments = segments;
    }

    public PathStyle Style { get; }

    /// <summary>"/" for Unix; <c>C:\</c> (upper-case drive) or <c>\\server\share\</c> for Windows.</summary>
    public string Root { get; } = string.Empty;

    public IReadOnlyList<string> Segments => _segments ?? [];

    public string Value => Root + string.Join(Style == PathStyle.Windows ? '\\' : '/', Segments);

    public static AbsolutePath Parse(string input, PathStyle style) =>
        TryParse(input, style, out var path, out var error) ? path : throw new ArgumentException(error, nameof(input));

    /// <summary>Normalizes an absolute OS path for the current platform (relative inputs are rejected, not resolved).</summary>
    public static AbsolutePath FromOs(string path) => Parse(path, OperatingSystem.IsWindows() ? PathStyle.Windows : PathStyle.Unix);

    public static bool TryParse(string? input, PathStyle style, out AbsolutePath path, out string? error)
    {
        path = default;
        if (string.IsNullOrEmpty(input) || input.Contains('\0', StringComparison.Ordinal))
        {
            error = "An absolute path without NUL characters is required.";
            return false;
        }

        return style == PathStyle.Unix ? TryParseUnix(input, out path, out error) : TryParseWindows(input, out path, out error);
    }

    /// <summary>
    /// Path of this location relative to <paramref name="root"/> when it is the root itself or lies below it
    /// (segment boundaries, so <c>/w/project</c> is not inside <c>/w/proj</c>), compared under <paramref name="rules"/>.
    /// </summary>
    public bool TryGetRelativeTo(AbsolutePath root, PathRules rules, out WorkspacePath relative)
    {
        relative = WorkspacePath.Root;
        if (Style != root.Style || !string.Equals(root.Root, Root, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = Segments;
        var rootSegments = root.Segments;
        if (segments.Count < rootSegments.Count)
        {
            return false;
        }

        for (var i = 0; i < rootSegments.Count; i++)
        {
            if (!SegmentEquals(segments[i], rootSegments[i], rules))
            {
                return false;
            }
        }

        if (segments.Count == rootSegments.Count)
        {
            return true;
        }

        return WorkspacePath.TryParse(string.Join('/', segments.Skip(rootSegments.Count)), rules with { BackslashIsSeparator = false }, out relative, out _);
    }

    /// <summary>Appends a workspace-relative path.</summary>
    public AbsolutePath Append(WorkspacePath relative) =>
        relative.IsRoot ? this : new AbsolutePath(Style, Root, [.. Segments, .. relative.Segments]);

    internal AbsolutePath AppendSegment(string segment) => new(Style, Root, [.. Segments, segment]);

    /// <summary>The containing directory; the root is its own parent.</summary>
    public AbsolutePath Parent => Segments.Count == 0 ? this : new AbsolutePath(Style, Root, [.. Segments.Take(Segments.Count - 1)]);

    internal AbsolutePath RootOnly => new(Style, Root, []);

    /// <summary>Exact (ordinal) equality of style, root and segments. Use <see cref="TryGetRelativeTo"/> for file identity.</summary>
    public bool Equals(AbsolutePath other) =>
        Style == other.Style && string.Equals(Root, other.Root, StringComparison.Ordinal) && Segments.SequenceEqual(other.Segments, StringComparer.Ordinal);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Style);
        hash.Add(Root, StringComparer.Ordinal);
        foreach (var segment in Segments)
        {
            hash.Add(segment, StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }

    public override string ToString() => Value;

    private static bool SegmentEquals(string a, string b, PathRules rules)
    {
        if (rules.UnicodeNormalizationInsensitive)
        {
            a = a.Normalize(NormalizationForm.FormC);
            b = b.Normalize(NormalizationForm.FormC);
        }

        return string.Equals(a, b, rules.Case == PathCaseSensitivity.Insensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static bool TryParseUnix(string input, out AbsolutePath path, out string? error)
    {
        path = default;
        if (input[0] != '/')
        {
            error = $"'{input}' is not an absolute Unix path.";
            return false;
        }

        path = new AbsolutePath(PathStyle.Unix, "/", Normalize(input.Split('/')));
        error = null;
        return true;
    }

    private static bool TryParseWindows(string input, out AbsolutePath path, out string? error)
    {
        path = default;
        error = null;
        var text = input.Replace('/', '\\');
        if (text.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            text = @"\\" + text[8..];
        }
        else if (text.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            text = text[4..];
        }
        else if (text.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            error = $"Device path '{input}' is not supported.";
            return false;
        }

        if (text.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var parts = text[2..].Split('\\');
            if (parts.Length < 2 || parts[0].Length == 0 || parts[1].Length == 0)
            {
                error = $"UNC path '{input}' needs both a server and a share.";
                return false;
            }

            path = new AbsolutePath(PathStyle.Windows, $@"\\{parts[0]}\{parts[1]}\", Normalize(parts[2..]));
            return true;
        }

        if (text.Length >= 3 && char.IsAsciiLetter(text[0]) && text[1] == ':' && text[2] == '\\')
        {
            path = new AbsolutePath(PathStyle.Windows, $@"{char.ToUpperInvariant(text[0])}:\", Normalize(text[3..].Split('\\')));
            return true;
        }

        error = text.Length >= 2 && text[1] == ':'
            ? $"'{input}' is drive-relative; a fully qualified path is required."
            : $"'{input}' is not a fully qualified Windows path.";
        return false;
    }

    private static string[] Normalize(IEnumerable<string> raw)
    {
        var segments = new List<string>();
        foreach (var segment in raw)
        {
            switch (segment)
            {
                case "":
                case ".":
                    break;
                case "..":
                    if (segments.Count > 0)
                    {
                        segments.RemoveAt(segments.Count - 1);
                    }

                    break;
                default:
                    segments.Add(segment);
                    break;
            }
        }

        return [.. segments];
    }
}
