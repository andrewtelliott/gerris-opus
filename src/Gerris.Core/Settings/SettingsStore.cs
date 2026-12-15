using Gerris.Core.Results;

namespace Gerris.Core.Settings;

/// <summary>
/// What <see cref="SettingsStore.Load"/> produced: usable settings, plus one diagnostic for every value (or whole
/// file) that was rejected and replaced by its default.
/// </summary>
public sealed record SettingsLoad(EditorSettings Settings, IReadOnlyList<SettingsDiagnostic> Diagnostics);

/// <summary>
/// The user settings file at a host-chosen path. Loading never fails: a missing or empty file means defaults, and
/// unusable content means defaults plus diagnostics. Saving is atomic, as in <c>DocumentSaver</c>: the JSON is written
/// to a temporary file in the same directory, flushed to disk, and renamed over the target, so a failure at any point
/// leaves the previous file untouched. One instance serializes its own loads and saves; a file that is a symbolic
/// link is written through to its target.
/// </summary>
public sealed class SettingsStore
{
    /// <summary>Larger files are not read, and larger settings are not written.</summary>
    public const int MaxFileBytes = 1024 * 1024;

    private readonly Lock _gate = new();
    private readonly Func<string, FileStream> _createTemp;

    public SettingsStore(string path)
        : this(path, static temp => new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 12))
    {
    }

    /// <param name="createTemp">Opens the temporary file for writing; tests substitute a stream that fails.</param>
    internal SettingsStore(string path, Func<string, FileStream> createTemp)
    {
        FilePath = Path.GetFullPath(path);
        _createTemp = createTemp;
    }

    public string FilePath { get; }

    public SettingsLoad Load()
    {
        var diagnostics = new List<SettingsDiagnostic>();
        return new SettingsLoad(Read(diagnostics), diagnostics);
    }

    /// <summary>
    /// Replaces the file with <paramref name="settings"/>, creating its directory if needed. Invalid settings
    /// (<see cref="EditorSettings.Validate"/>) are refused with <c>invalid_argument</c> before anything is written.
    /// </summary>
    public OperationResult<Unit> Save(EditorSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var problems = settings.Validate();
        if (problems.Count > 0)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidArgument, $"Settings were not saved: {string.Join("; ", problems)}.");
        }

        ArraySegment<byte> json;
        try
        {
            json = EditorSettingsJson.Serialize(settings);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.InvalidArgument, "Settings were not saved: an extra field holds a value that cannot be written as JSON.");
        }

        if (json.Count > MaxFileBytes)
        {
            return OperationResult<Unit>.Failure(ErrorCodes.LimitExceeded, $"Settings were not saved: they need {json.Count} bytes, more than the {MaxFileBytes} allowed.");
        }

        lock (_gate)
        {
            string? temp = null;
            try
            {
                var target = File.Exists(FilePath) ? File.ResolveLinkTarget(FilePath, returnFinalTarget: true)?.FullName ?? FilePath : FilePath;
                var directory = Path.GetDirectoryName(target)!;
                Directory.CreateDirectory(directory);
                temp = Path.Combine(directory, $".{Path.GetFileName(target)}.gerris-{Guid.NewGuid():N}.tmp");
                using (var stream = _createTemp(temp))
                {
                    stream.Write(json.Array!, json.Offset, json.Count);
                    stream.Flush(flushToDisk: true);
                }

                if (!OperatingSystem.IsWindows() && File.Exists(target))
                {
                    File.SetUnixFileMode(temp, File.GetUnixFileMode(target));
                }

                File.Move(temp, target, overwrite: true);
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
    }

    private EditorSettings Read(List<SettingsDiagnostic> diagnostics)
    {
        byte[] bytes;
        try
        {
            lock (_gate)
            {
                using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
                if (stream.Length > MaxFileBytes)
                {
                    diagnostics.Add(new SettingsDiagnostic(null, $"The settings file is larger than {MaxFileBytes} bytes and was not read; defaults are used."));
                    return EditorSettings.Default;
                }

                bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
            }
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return EditorSettings.Default;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(new SettingsDiagnostic(null, $"The settings file could not be read ({OperationError.FromException(exception).Message}); defaults are used."));
            return EditorSettings.Default;
        }

        return EditorSettingsJson.Parse(bytes, diagnostics);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The temporary file could not be created or is already gone; nothing else to clean up.
        }
    }
}
