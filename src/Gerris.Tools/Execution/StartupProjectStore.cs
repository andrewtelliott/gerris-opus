using System.Text.Json;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;

namespace Gerris.Tools.Execution;

/// <summary>
/// The startup project of a workspace now. <see cref="Invalidated"/> names a stored selection that was dropped because
/// its project no longer exists; it is null otherwise.
/// </summary>
public sealed record StartupProjectStatus(WorkspacePath? Project, WorkspacePath? Invalidated);

/// <summary>
/// The startup project per workspace: the one project that build, run and debug act on. Selections live in a single
/// file the host chooses (outside any workspace) and are keyed by the canonical workspace root, so nothing inside a
/// workspace can select its own project. A solution is never a startup project and nothing falls back to one: without
/// a valid selection the answer is "none". Saves are atomic, as in <c>SettingsStore</c>.
/// </summary>
public sealed class StartupProjectStore
{
    /// <summary>The file holds one short entry per workspace; a larger file is refused, never rewritten.</summary>
    public const int MaxFileBytes = 256 * 1024;

    private const int FormatVersion = 1;

    private readonly Lock _gate = new();
    private readonly string _filePath;

    /// <param name="filePath">The host's selection file. Its directory is created on the first save.</param>
    public StartupProjectStore(string filePath) => _filePath = Path.GetFullPath(filePath);

    /// <summary>
    /// The selection of <paramref name="root"/>. A selected project that is gone (deleted, moved, or no longer a file)
    /// is removed from the store and reported in <see cref="StartupProjectStatus.Invalidated"/>, so it does not come back
    /// when a file of the same name reappears. Errors: <c>invalid_state</c> (the file is damaged or stores a solution),
    /// <c>limit_exceeded</c>, and I/O codes.
    /// </summary>
    public OperationResult<StartupProjectStatus> Get(WorkspaceRoot root)
    {
        ArgumentNullException.ThrowIfNull(root);
        lock (_gate)
        {
            var loaded = Read();
            if (!loaded.IsSuccess)
            {
                return OperationResult<StartupProjectStatus>.Failure(loaded.Error);
            }

            var selections = loaded.Value;
            var key = root.Rules.Key(root.Path);
            if (!selections.TryGetValue(key, out var stored))
            {
                return OperationResult.Success(new StartupProjectStatus(null, null));
            }

            if (!WorkspacePath.TryParse(stored, root.Rules, out var project, out var error))
            {
                return OperationResult<StartupProjectStatus>.Failure(ErrorCodes.InvalidState, $"The startup project stored for this workspace is not a valid path: {error}");
            }

            if (IsSolutionName(project.Value))
            {
                return OperationResult<StartupProjectStatus>.Failure(
                    ErrorCodes.InvalidState, $"The startup project stored for this workspace is the solution '{project.Value}'. Select a project file instead.");
            }

            if (IsExistingFile(root, project))
            {
                return OperationResult.Success(new StartupProjectStatus(project, null));
            }

            selections.Remove(key);
            var written = Write(selections);
            return written.IsSuccess
                ? OperationResult.Success(new StartupProjectStatus(null, project))
                : OperationResult<StartupProjectStatus>.Failure(written.Error!);
        }
    }

    /// <summary>
    /// Makes <paramref name="projectPath"/> (workspace-relative) the startup project of <paramref name="root"/>. The path must be
    /// a project that <see cref="ProjectDiscovery"/> finds, so excluded folders and links are never selected. Errors:
    /// <c>invalid_argument</c> (not a workspace-relative path, or a solution), <c>not_found</c> (not a discovered project),
    /// and the store's errors.
    /// </summary>
    public OperationResult<Unit> Select(WorkspaceRoot root, string projectPath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(projectPath);
        if (!WorkspacePath.TryParse(projectPath, root.Rules, out var path, out var error))
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidArgument, error!);
        }

        var discovered = ProjectDiscovery.Discover(root, IgnoreRules.Default(root.Rules), int.MaxValue, cancellationToken);
        if (!discovered.IsSuccess)
        {
            return OperationResult<Unit>.Failure(discovered.Error);
        }

        DiscoveredProject? match = null;
        foreach (var project in discovered.Value.Projects)
        {
            if (root.Rules.SameFile(project.Path, path))
            {
                match = project;
                break;
            }
        }

        if (match is not { } found)
        {
            return OperationResult<Unit>.Failure(
                ErrorCodes.NotFound,
                $"'{projectPath}' is not a project in this workspace: it is missing, excluded (such as bin, obj or node_modules) or not a project file.");
        }

        if (found.Kind == ProjectKind.Solution)
        {
            return OperationResult<Unit>.Failure(
                ErrorCodes.InvalidArgument,
                $"'{projectPath}' is a solution. A startup project must be a .csproj, .fsproj, .vbproj or package.json, because a solution would start every project it contains.");
        }

        lock (_gate)
        {
            var loaded = Read();
            if (!loaded.IsSuccess)
            {
                return OperationResult<Unit>.Failure(loaded.Error);
            }

            loaded.Value[root.Rules.Key(root.Path)] = found.Path.Value;
            return Write(loaded.Value);
        }
    }

    /// <summary>Removes the selection of <paramref name="root"/>; clearing a workspace with no selection succeeds.</summary>
    public OperationResult<Unit> Clear(WorkspaceRoot root)
    {
        ArgumentNullException.ThrowIfNull(root);
        lock (_gate)
        {
            var loaded = Read();
            if (!loaded.IsSuccess)
            {
                return OperationResult<Unit>.Failure(loaded.Error);
            }

            loaded.Value.Remove(root.Rules.Key(root.Path));
            return Write(loaded.Value);
        }
    }

    private static bool IsSolutionName(string path) =>
        path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase);

    /// <summary>Follows links, as the launch will; a link out of the workspace counts as missing.</summary>
    private static bool IsExistingFile(WorkspaceRoot root, WorkspacePath project)
    {
        var resolved = root.Resolve(project.Value);
        return resolved.IsSuccess && File.Exists(resolved.Value.Absolute.Value);
    }

    /// <summary>The entries by workspace key; a missing file is empty. The file is never rewritten when it cannot be parsed.</summary>
    private OperationResult<Dictionary<string, string>> Read()
    {
        byte[] bytes;
        try
        {
            using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
            if (stream.Length > MaxFileBytes)
            {
                return OperationResult<Dictionary<string, string>>.Failure(
                    ErrorCodes.LimitExceeded, $"The startup project file is {stream.Length} bytes; the limit is {MaxFileBytes}.");
            }

            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return OperationResult.Success(new Dictionary<string, string>(StringComparer.Ordinal));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return OperationResult<Dictionary<string, string>>.Failure(OperationError.FromException(exception));
        }

        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("version", out var version)
                || !version.TryGetInt32(out var number)
                || number != FormatVersion
                || !root.TryGetProperty("workspaces", out var workspaces)
                || workspaces.ValueKind != JsonValueKind.Object)
            {
                return OperationResult<Dictionary<string, string>>.Failure(
                    ErrorCodes.InvalidState, "The startup project file does not have the expected shape: {\"version\":1,\"workspaces\":{...}}.");
            }

            var selections = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in workspaces.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.String)
                {
                    return OperationResult<Dictionary<string, string>>.Failure(ErrorCodes.InvalidState, $"The startup project entry for '{entry.Name}' is not a string.");
                }

                selections.Add(entry.Name, entry.Value.GetString()!);
            }

            return OperationResult.Success(selections);
        }
        catch (JsonException exception)
        {
            return OperationResult<Dictionary<string, string>>.Failure(ErrorCodes.InvalidState, $"The startup project file is not valid JSON: {exception.Message}");
        }
    }

    /// <summary>Writes the whole file through a temporary file in the same directory, flushed before the rename.</summary>
    private OperationResult<Unit> Write(Dictionary<string, string> selections)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", FormatVersion);
            writer.WriteStartObject("workspaces");
            foreach (var (key, value) in selections.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                writer.WriteString(key, value);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        if (buffer.Length > MaxFileBytes)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.LimitExceeded, $"The startup project file would be {buffer.Length} bytes; the limit is {MaxFileBytes}.");
        }

        string? temp = null;
        try
        {
            var directory = Path.GetDirectoryName(_filePath)!;
            Directory.CreateDirectory(directory);
            temp = Path.Combine(directory, $".{Path.GetFileName(_filePath)}.gerris-{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 12))
            {
                stream.Write(buffer.GetBuffer(), 0, (int)buffer.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, _filePath, overwrite: true);
            return OperationResult.Success();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (temp is not null)
            {
                TryDelete(temp);
            }

            return OperationResult<Unit>.Failure(OperationError.FromException(exception));
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The temporary file could not be created or is already gone; the original file is untouched.
        }
    }
}
