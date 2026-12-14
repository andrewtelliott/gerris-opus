using System.Text;
using System.Text.RegularExpressions;
using Gerris.Core.Paths;

namespace Gerris.Core.Workspaces;

/// <summary>
/// Workspace exclusion patterns (a gitignore-style subset) applied to listing, search and pickers; never to explicit
/// opens. Per pattern: a trailing <c>/</c> matches directories only; a pattern without <c>/</c> matches a single
/// name at any depth; a pattern containing <c>/</c> is anchored at the root; <c>*</c> and <c>?</c> stay within a
/// segment and <c>**</c> spans segments. Anything below an excluded directory is excluded. Blank lines and
/// <c>#</c> comments are ignored. Case follows the volume's <see cref="PathRules"/>.
/// </summary>
public sealed class IgnoreRules
{
    /// <summary>Version control metadata, dependency trees and .NET build output.</summary>
    public static readonly IReadOnlyList<string> DefaultPatterns = [".git/", "node_modules/", "bin/", "obj/", ".vs/"];

    private readonly Pattern[] _patterns;

    private IgnoreRules(IReadOnlyList<string> source, Pattern[] patterns)
    {
        Source = source;
        _patterns = patterns;
    }

    public static IgnoreRules None { get; } = new([], []);

    public IReadOnlyList<string> Source { get; }

    public static IgnoreRules Default(PathRules rules) => Create(DefaultPatterns, rules);

    public static IgnoreRules Create(IReadOnlyList<string> patterns, PathRules rules)
    {
        var options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking
            | (rules.Case == PathCaseSensitivity.Insensitive ? RegexOptions.IgnoreCase : RegexOptions.None);
        var compiled = new List<Pattern>();
        foreach (var raw in patterns)
        {
            var text = raw.Trim();
            if (text.Length == 0 || text.StartsWith('#'))
            {
                continue;
            }

            var directoryOnly = text.EndsWith('/');
            text = text.TrimEnd('/');
            var anchored = text.Contains('/', StringComparison.Ordinal);
            text = text.TrimStart('/');
            if (text.Length > 0)
            {
                compiled.Add(new Pattern(new Regex("^" + GlobToRegex(text) + "$", options), directoryOnly, anchored));
            }
        }

        return new IgnoreRules(patterns, [.. compiled]);
    }

    /// <summary>True when <paramref name="path"/> or one of its ancestor directories matches a pattern.</summary>
    public bool IsExcluded(WorkspacePath path, bool isDirectory)
    {
        if (_patterns.Length == 0 || path.IsRoot)
        {
            return false;
        }

        var segments = path.Segments;
        foreach (var pattern in _patterns)
        {
            if (pattern.Anchored)
            {
                var prefix = new StringBuilder();
                for (var i = 0; i < segments.Count; i++)
                {
                    if (i > 0)
                    {
                        prefix.Append('/');
                    }

                    prefix.Append(segments[i]);
                    var segmentIsDirectory = i < segments.Count - 1 || isDirectory;
                    if ((!pattern.DirectoryOnly || segmentIsDirectory) && pattern.Regex.IsMatch(prefix.ToString()))
                    {
                        return true;
                    }
                }
            }
            else
            {
                for (var i = 0; i < segments.Count; i++)
                {
                    var segmentIsDirectory = i < segments.Count - 1 || isDirectory;
                    if ((!pattern.DirectoryOnly || segmentIsDirectory) && pattern.Regex.IsMatch(segments[i]))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static string GlobToRegex(string glob)
    {
        var regex = new StringBuilder();
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                var slashAfter = i + 2 < glob.Length && glob[i + 2] == '/';
                regex.Append(slashAfter ? "(?:.*/)?" : ".*");
                i += slashAfter ? 2 : 1;
            }
            else if (c == '*')
            {
                regex.Append("[^/]*");
            }
            else if (c == '?')
            {
                regex.Append("[^/]");
            }
            else
            {
                regex.Append(Regex.Escape(c.ToString()));
            }
        }

        return regex.ToString();
    }

    private sealed record Pattern(Regex Regex, bool DirectoryOnly, bool Anchored);
}
