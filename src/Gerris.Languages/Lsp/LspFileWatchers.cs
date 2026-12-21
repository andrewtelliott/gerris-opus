using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gerris.Core.Paths;
using Gerris.Core.Results;

namespace Gerris.Languages.Lsp;

/// <summary>The LSP <c>FileChangeType</c> values.</summary>
internal enum LspFileChangeType
{
    Created = 1,
    Changed = 2,
    Deleted = 3,
}

/// <summary>A file change to report with <c>workspace/didChangeWatchedFiles</c>.</summary>
internal readonly record struct WatchedFileChange(AbsolutePath Path, LspFileChangeType Type);

/// <summary>
/// The watchers a server registered through <c>client/registerCapability</c> for <c>workspace/didChangeWatchedFiles</c>.
/// A change is reported when a registered watcher accepts both its kind and its path. Glob patterns are compiled once,
/// at registration, into non-backtracking regular expressions, so a hostile pattern cannot stall the client.
/// </summary>
internal sealed class LspFileWatchers
{
    /// <summary>The only registration method this client supports.</summary>
    public const string Method = "workspace/didChangeWatchedFiles";

    private const int MaxRegistrations = 64;
    private const int MaxWatchersPerRegistration = 256;
    private const int MaxPatternLength = 1024;
    private const int AllKinds = 7;

    private readonly object _gate = new();
    private readonly Dictionary<string, List<Watcher>> _registrations = new(StringComparer.Ordinal);

    /// <summary>One compiled watcher. <c>Prefix</c> is the base directory with a trailing '/', or null for absolute globs.</summary>
    private sealed record Watcher(string? Prefix, Regex Pattern, int Kinds);

    /// <summary>
    /// Applies <c>client/registerCapability</c> params. Fails without registering anything when any entry is invalid,
    /// so the server's view and the client's view never differ by a partial batch.
    /// </summary>
    public OperationResult<Unit> Register(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("registrations", out var registrations) || registrations.ValueKind != JsonValueKind.Array)
        {
            return Invalid("client/registerCapability needs a registrations array.");
        }

        var parsed = new List<(string Id, List<Watcher> Watchers)>();
        foreach (var registration in registrations.EnumerateArray())
        {
            if (!ReadString(registration, "id", out var id) || !ReadString(registration, "method", out var method))
            {
                return Invalid("Each registration needs string id and method.");
            }

            if (method != Method)
            {
                return Invalid($"Unsupported registration method '{method}'.");
            }

            if (!registration.TryGetProperty("registerOptions", out var options) || options.ValueKind != JsonValueKind.Object
                || !options.TryGetProperty("watchers", out var watchers) || watchers.ValueKind != JsonValueKind.Array)
            {
                return Invalid("The file watcher registration needs registerOptions.watchers.");
            }

            if (watchers.GetArrayLength() > MaxWatchersPerRegistration)
            {
                return Invalid($"A registration may hold at most {MaxWatchersPerRegistration} file watchers.");
            }

            var compiled = new List<Watcher>(watchers.GetArrayLength());
            foreach (var watcher in watchers.EnumerateArray())
            {
                if (ParseWatcher(watcher) is not { } parsedWatcher)
                {
                    return Invalid("A file watcher is not valid.");
                }

                compiled.Add(parsedWatcher);
            }

            parsed.Add((id, compiled));
        }

        lock (_gate)
        {
            var added = parsed.Count(entry => !_registrations.ContainsKey(entry.Id));
            if (_registrations.Count + added > MaxRegistrations)
            {
                return Invalid($"The client holds at most {MaxRegistrations} file watcher registrations.");
            }

            foreach (var (id, watchers) in parsed)
            {
                _registrations[id] = watchers;
            }
        }

        return OperationResult<Unit>.Success(Unit.Value);
    }

    /// <summary>Applies <c>client/unregisterCapability</c> params. Unknown ids are ignored; an invalid entry changes nothing.</summary>
    public OperationResult<Unit> Unregister(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("unregisterations", out var unregisterations) || unregisterations.ValueKind != JsonValueKind.Array)
        {
            return Invalid("client/unregisterCapability needs an unregisterations array.");
        }

        var ids = new List<string>();
        foreach (var entry in unregisterations.EnumerateArray())
        {
            if (!ReadString(entry, "id", out var id) || !ReadString(entry, "method", out var method))
            {
                return Invalid("Each unregistration needs string id and method.");
            }

            if (method != Method)
            {
                return Invalid($"Unsupported unregistration method '{method}'.");
            }

            ids.Add(id);
        }

        lock (_gate)
        {
            foreach (var id in ids)
            {
                _registrations.Remove(id);
            }
        }

        return OperationResult<Unit>.Success(Unit.Value);
    }

    /// <summary>Returns the changes that at least one registered watcher accepts, in input order.</summary>
    public List<WatchedFileChange> Matching(IReadOnlyList<WatchedFileChange> changes)
    {
        var matched = new List<WatchedFileChange>();
        lock (_gate)
        {
            if (_registrations.Count == 0)
            {
                return matched;
            }

            foreach (var change in changes)
            {
                var kind = change.Type switch
                {
                    LspFileChangeType.Created => 1,
                    LspFileChangeType.Changed => 2,
                    _ => 4,
                };
                var path = Normalize(LspFileUri.ToUri(change.Path).LocalPath);
                if (_registrations.Values.Any(watchers => watchers.Any(watcher => (watcher.Kinds & kind) != 0 && Accepts(watcher, path))))
                {
                    matched.Add(change);
                }
            }
        }

        return matched;
    }

    private static bool Accepts(Watcher watcher, string path)
    {
        if (watcher.Prefix is null)
        {
            return watcher.Pattern.IsMatch(path);
        }

        return path.StartsWith(watcher.Prefix, StringComparison.Ordinal) && watcher.Pattern.IsMatch(path.AsSpan(watcher.Prefix.Length));
    }

    /// <summary>Parses one <c>FileSystemWatcher</c>: a string glob or a relative pattern, with an optional kind bit set.</summary>
    private static Watcher? ParseWatcher(JsonElement watcher)
    {
        if (watcher.ValueKind != JsonValueKind.Object || !watcher.TryGetProperty("globPattern", out var glob))
        {
            return null;
        }

        var kinds = AllKinds;
        if (watcher.TryGetProperty("kind", out var kindValue)
            && (kindValue.ValueKind != JsonValueKind.Number || !kindValue.TryGetInt32(out kinds) || kinds is < 1 or > AllKinds))
        {
            return null;
        }

        if (glob.ValueKind == JsonValueKind.String)
        {
            return Compile(null, glob.GetString()!, kinds);
        }

        if (glob.ValueKind == JsonValueKind.Object
            && glob.TryGetProperty("baseUri", out var baseUri)
            && glob.TryGetProperty("pattern", out var pattern) && pattern.ValueKind == JsonValueKind.String
            && BasePrefix(baseUri) is { } prefix)
        {
            return Compile(prefix, pattern.GetString()!, kinds);
        }

        return null;
    }

    /// <summary>The base directory of a relative pattern as a normalized prefix ending in '/'; null when it is not a file URI.</summary>
    private static string? BasePrefix(JsonElement baseUri)
    {
        var text = baseUri.ValueKind switch
        {
            JsonValueKind.String => baseUri.GetString(),
            JsonValueKind.Object when baseUri.TryGetProperty("uri", out var uri) && uri.ValueKind == JsonValueKind.String => uri.GetString(),
            _ => null,
        };
        return text is not null && Uri.TryCreate(text, UriKind.Absolute, out var parsed) && parsed.IsFile
            ? Normalize(parsed.LocalPath) + "/"
            : null;
    }

    private static Watcher? Compile(string? prefix, string glob, int kinds)
    {
        if (glob.Length > MaxPatternLength || GlobToPattern(glob) is not { } source)
        {
            return null;
        }

        try
        {
            return new Watcher(prefix, new Regex(source, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking), kinds);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Translates the LSP glob syntax (<c>**</c>, <c>*</c>, <c>?</c>, <c>{a,b}</c>, <c>[...]</c> and <c>[!...]</c>) into an
    /// anchored regular expression over '/'-separated paths. Returns null for unbalanced braces.
    /// </summary>
    private static string? GlobToPattern(string glob)
    {
        var source = new StringBuilder("^");
        var depth = 0;
        for (var i = 0; i < glob.Length; i++)
        {
            switch (glob[i])
            {
                case '*' when i + 1 < glob.Length && glob[i + 1] == '*':
                    if (i + 2 < glob.Length && glob[i + 2] == '/')
                    {
                        source.Append("(?:.*/)?");
                        i += 2;
                    }
                    else
                    {
                        source.Append(".*");
                        i++;
                    }

                    break;
                case '*':
                    source.Append("[^/]*");
                    break;
                case '?':
                    source.Append("[^/]");
                    break;
                case '{' when glob.IndexOf('}', i) > i:
                    depth++;
                    source.Append("(?:");
                    break;
                case '}' when depth > 0:
                    depth--;
                    source.Append(')');
                    break;
                case ',' when depth > 0:
                    source.Append('|');
                    break;
                case '[' when glob.IndexOf(']', i + 1) > i + 1:
                    var end = glob.IndexOf(']', i + 1);
                    var start = i + 1;
                    source.Append('[');
                    if (glob[start] == '!')
                    {
                        source.Append('^');
                        start++;
                    }

                    for (var j = start; j < end; j++)
                    {
                        if (glob[j] is '\\' or '[' or ']' or '^')
                        {
                            source.Append('\\');
                        }

                        source.Append(glob[j]);
                    }

                    source.Append(']');
                    i = end;
                    break;
                default:
                    source.Append(Regex.Escape(glob[i].ToString()));
                    break;
            }
        }

        if (depth != 0)
        {
            return null;
        }

        source.Append('$');
        return source.ToString();
    }

    /// <summary>Normalizes separators and drops a trailing '/', so prefixes and patterns compare on '/'-separated text.</summary>
    private static string Normalize(string path) => path.Replace('\\', '/').TrimEnd('/');

    private static bool ReadString(JsonElement element, string name, out string value)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString()!;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static OperationResult<Unit> Invalid(string message) =>
        OperationResult<Unit>.Failure(ErrorCodes.InvalidArgument, message);
}
