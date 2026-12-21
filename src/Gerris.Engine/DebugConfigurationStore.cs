using System.Text.Json;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Debugging;

namespace Gerris.Engine;

/// <summary>One entry of <c>.gerris/debug.json</c>: a launch or attach configuration, or a compound of them. Exactly one of the two is set.</summary>
public sealed record DebugConfigurationEntry(string Name, DebugConfiguration? Configuration, CompoundDebugConfiguration? Compound);

/// <summary>One problem in <c>.gerris/debug.json</c>. <see cref="Path"/> is a JSON path such as <c>$.configurations[1]</c>.</summary>
public sealed record DebugConfigurationDiagnostic(string Path, string Message);

/// <summary>
/// What the file yielded: the entries that passed every check, and one diagnostic per problem. An entry with a problem is
/// left out, so a non-empty <see cref="Diagnostics"/> means the list is incomplete.
/// </summary>
public sealed record DebugConfigurationResult(IReadOnlyList<DebugConfigurationEntry> Entries, IReadOnlyList<DebugConfigurationDiagnostic> Diagnostics);

/// <summary>
/// Reads <c>.gerris/debug.json</c> of the open workspace (<see cref="GerrisEngine.DebugConfigurations"/>). The file is
/// untrusted input: reading it never runs anything, and listing it does not depend on trust; launching a listed
/// configuration is still refused without trust by <see cref="DebugSessionManager"/>. The file is reparsed only when its
/// path, size or write time changes. Reading never throws for bad input.
/// </summary>
public sealed class DebugConfigurationStore
{
    /// <summary>Where the file lives, relative to the workspace root.</summary>
    public const string FilePath = ".gerris/debug.json";

    /// <summary>Configuration files are small; anything larger is rejected unread.</summary>
    public const int MaxFileBytes = 256 * 1024;

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
        AllowDuplicateProperties = false,
    };

    private static readonly DebugConfigurationResult NothingConfigured = new([], []);

    private readonly Func<Workspace?> _workspace;
    private readonly DebugAdapterCatalog _catalog;
    private readonly object _gate = new();
    private string? _loadedPath;
    private DateTime _loadedWriteUtc;
    private long _loadedLength;
    private DebugConfigurationResult _current = NothingConfigured;

    internal DebugConfigurationStore(Func<Workspace?> workspace, DebugAdapterCatalog catalog)
    {
        _workspace = workspace;
        _catalog = catalog;
    }

    /// <summary>
    /// The configurations of the open workspace. Empty with no open workspace or no file. Always returns the latest file
    /// contents, reparsing if the file changed since the last call.
    /// </summary>
    public DebugConfigurationResult Current
    {
        get
        {
            lock (_gate)
            {
                return Refresh();
            }
        }
    }

    private DebugConfigurationResult Refresh()
    {
        if (_workspace() is not { } workspace)
        {
            return ForgetAndReturn(NothingConfigured);
        }

        var file = workspace.Root.Resolve(FilePath);
        if (!file.IsSuccess)
        {
            return ForgetAndReturn(Failed("$", file.Error.Message));
        }

        if (!file.Value.Exists)
        {
            return ForgetAndReturn(NothingConfigured);
        }

        var path = file.Value.Absolute.Value;
        FileInfo info;
        try
        {
            info = new FileInfo(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return ForgetAndReturn(Failed("$", OperationError.FromException(exception).Message));
        }

        if (path == _loadedPath && info.LastWriteTimeUtc == _loadedWriteUtc && info.Length == _loadedLength)
        {
            return _current;
        }

        _loadedPath = path;
        _loadedWriteUtc = info.LastWriteTimeUtc;
        _loadedLength = info.Length;
        _current = Load(path, info.Length);
        return _current;
    }

    private DebugConfigurationResult ForgetAndReturn(DebugConfigurationResult result)
    {
        _loadedPath = null;
        _current = result;
        return result;
    }

    private DebugConfigurationResult Load(string path, long length)
    {
        if (length > MaxFileBytes)
        {
            return Failed("$", $"The configuration file is {length} bytes; the limit is {MaxFileBytes}.");
        }

        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Failed("$", OperationError.FromException(exception).Message);
        }

        return Parse(text);
    }

    private DebugConfigurationResult Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return NothingConfigured;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text, DocumentOptions);
        }
        catch (JsonException exception)
        {
            return Failed("$", exception.Message);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("configurations", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                return Failed("$", "The file must be an object with a 'configurations' array.");
            }

            var entries = new List<DebugConfigurationEntry>();
            var diagnostics = new List<DebugConfigurationDiagnostic>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            var index = 0;
            foreach (var element in list.EnumerateArray())
            {
                var path = $"$.configurations[{index++}]";
                var entry = ParseEntry(element, path, diagnostics);
                if (entry is null)
                {
                    continue;
                }

                if (!names.Add(entry.Name))
                {
                    diagnostics.Add(new DebugConfigurationDiagnostic(path, $"Duplicate configuration name '{entry.Name}'."));
                    continue;
                }

                entries.Add(entry);
            }

            return new DebugConfigurationResult(entries, diagnostics);
        }
    }

    private DebugConfigurationEntry? ParseEntry(JsonElement element, string path, List<DebugConfigurationDiagnostic> diagnostics)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("configurations", out _))
        {
            var compound = CompoundDebugConfiguration.Parse(element);
            if (!compound.IsSuccess)
            {
                diagnostics.Add(new DebugConfigurationDiagnostic(path, compound.Error.Message));
                return null;
            }

            return new DebugConfigurationEntry(compound.Value.Name, null, compound.Value);
        }

        var configuration = IsUnregisteredType(element)
            ? DebugConfiguration.ParseUnregistered(element)
            : DebugConfiguration.Parse(element, _catalog);
        if (!configuration.IsSuccess)
        {
            diagnostics.Add(new DebugConfigurationDiagnostic(path, configuration.Error.Message));
            return null;
        }

        return new DebugConfigurationEntry(configuration.Value.Name, configuration.Value, null);
    }

    /// <summary>
    /// True when the entry names a type with no adapter in the catalog. Such an entry is still listed, and starting it
    /// fails with ProviderUnavailable. A missing or non-string type is left to the full parse to report.
    /// </summary>
    private bool IsUnregisteredType(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty("type", out var type)
        && type.ValueKind == JsonValueKind.String
        && _catalog.Find(type.GetString()!) is null;

    private static DebugConfigurationResult Failed(string path, string message) =>
        new([], [new DebugConfigurationDiagnostic(path, message)]);
}
