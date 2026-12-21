using Gerris.Core.Results;

namespace Gerris.Core.Paths;

/// <summary>
/// Canonical workspace-relative path: '/'-separated segments with no empty, "." or ".." segments and no
/// leading or trailing separator. The empty value is the workspace root. Letter case and Unicode form are
/// preserved for display; identity comparisons go through <see cref="PathRules.Key"/>.
/// </summary>
public readonly record struct WorkspacePath : IComparable<WorkspacePath>
{
    private static readonly char[] WindowsInvalid = ['<', '>', ':', '"', '|', '?', '*'];

    private readonly string? _value;

    private WorkspacePath(string value) => _value = value;

    public static WorkspacePath Root { get; } = new(string.Empty);

    /// <summary>Canonical text ("" for the root; also for <c>default</c>).</summary>
    public string Value => _value ?? string.Empty;

    public bool IsRoot => Value.Length == 0;

    /// <summary>Last segment ("" for the root).</summary>
    public string Name => Value[(Value.LastIndexOf('/') + 1)..];

    public WorkspacePath Parent => IsRoot ? this : new(Value[..Math.Max(Value.LastIndexOf('/'), 0)]);

    /// <summary>
    /// Refusal for writing this path through Gerris when it is, or lies inside, a `.git` directory. Compared ignoring
    /// case and the trailing dots and spaces Windows drops. Null when the path is not repository metadata.
    /// </summary>
    public OperationError? GitMetadataProblem() =>
        Segments.Any(IsGitMetadataName)
            ? new OperationError(ErrorCodes.PermissionDenied, $"'{Value}' is inside .git; Gerris does not write repository metadata.")
            : null;

    /// <summary>True for a name that Windows or Linux resolve to `.git`: any letter case, trailing dots and spaces ignored.</summary>
    public static bool IsGitMetadataName(string name) =>
        string.Equals(name.TrimEnd('.', ' '), ".git", StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<string> Segments => IsRoot ? [] : Value.Split('/');

    public static WorkspacePath Parse(string input, PathRules rules) =>
        TryParse(input, rules, out var path, out var error) ? path : throw new ArgumentException(error, nameof(input));

    /// <summary>Normalizes <paramref name="input"/>; fails for rooted paths, root escapes and invalid characters.</summary>
    public static bool TryParse(string? input, PathRules rules, out WorkspacePath path, out string? error)
    {
        path = Root;
        if (input is null)
        {
            error = "Path is required.";
            return false;
        }

        if (input.Contains('\0', StringComparison.Ordinal))
        {
            error = "Path contains a NUL character.";
            return false;
        }

        if (input.Length > 0 && (rules.IsSeparator(input[0]) || HasDriveOrUncPrefix(input, rules)))
        {
            error = $"'{input}' is rooted; a workspace-relative path is required.";
            return false;
        }

        var segments = new List<string>();
        var start = 0;
        for (var i = 0; i <= input.Length; i++)
        {
            if (i < input.Length && !rules.IsSeparator(input[i]))
            {
                continue;
            }

            var segment = input[start..i];
            start = i + 1;
            switch (segment)
            {
                case "":
                case ".":
                    continue;
                case "..":
                    if (segments.Count == 0)
                    {
                        error = $"'{input}' escapes the workspace root.";
                        return false;
                    }

                    segments.RemoveAt(segments.Count - 1);
                    continue;
            }

            if (rules.BackslashIsSeparator && (segment.IndexOfAny(WindowsInvalid) >= 0 || segment.Any(char.IsControl) || segment.EndsWith(' ') || segment.EndsWith('.')))
            {
                error = $"Segment '{segment}' is not a valid file name on this platform.";
                return false;
            }

            segments.Add(segment);
        }

        path = new WorkspacePath(string.Join('/', segments));
        error = null;
        return true;
    }

    public WorkspacePath Combine(string relative, PathRules rules) =>
        Parse(IsRoot ? relative : Value + "/" + relative, rules);

    /// <summary>True when this path is <paramref name="ancestor"/> or lies below it (segment-wise, not prefix-wise).</summary>
    public bool IsWithin(WorkspacePath ancestor, PathRules rules)
    {
        if (ancestor.IsRoot)
        {
            return true;
        }

        var key = rules.Key(this);
        var ancestorKey = rules.Key(ancestor);
        return key.Length == ancestorKey.Length
            ? string.Equals(key, ancestorKey, StringComparison.Ordinal)
            : key.Length > ancestorKey.Length && key[ancestorKey.Length] == '/' && key.StartsWith(ancestorKey, StringComparison.Ordinal);
    }

    public int CompareTo(WorkspacePath other) => string.CompareOrdinal(Value, other.Value);

    public override string ToString() => Value;

    private static bool HasDriveOrUncPrefix(string input, PathRules rules) =>
        rules.BackslashIsSeparator && input.Length >= 2 && input[1] == ':' && char.IsAsciiLetter(input[0]);
}
