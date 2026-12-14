using System.ComponentModel;
using System.Diagnostics;
using Gerris.Core.Results;

namespace Gerris.Platform.Processes;

/// <summary>Starts child processes from argument arrays with all three standard streams redirected.</summary>
public static class ProcessLauncher
{
    public static OperationResult<OwnedProcess> Start(ProcessSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var executable = ExecutableLocator.Resolve(spec.Executable, spec.Environment);
        if (executable is null)
        {
            return OperationResult<OwnedProcess>.Failure(ErrorCodes.NotFound, $"Executable '{spec.Executable}' was not found.");
        }

        if (spec.WorkingDirectory is not null && !Directory.Exists(spec.WorkingDirectory))
        {
            return OperationResult<OwnedProcess>.Failure(ErrorCodes.NotFound, $"Working directory '{spec.WorkingDirectory}' does not exist.");
        }

        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = spec.WorkingDirectory ?? string.Empty,
        };
        foreach (var argument in spec.Arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        if (spec.Environment is not null)
        {
            foreach (var (name, value) in spec.Environment)
            {
                if (value is null)
                {
                    psi.Environment.Remove(name);
                }
                else
                {
                    psi.Environment[name] = value;
                }
            }
        }

        try
        {
            var process = Process.Start(psi);
            return process is null
                ? OperationResult<OwnedProcess>.Failure(ErrorCodes.Internal, $"'{executable}' did not start.")
                : OperationResult.Success(new OwnedProcess(process, executable));
        }
        catch (Win32Exception exception)
        {
            return OperationResult<OwnedProcess>.Failure(ErrorCodes.PermissionDenied, $"'{executable}' could not be started: {exception.Message}");
        }
    }
}

/// <summary>Resolves bare program names through PATH (and PATHEXT on Windows) explicitly, without a shell.</summary>
public static class ExecutableLocator
{
    public static string? Resolve(string executable, IReadOnlyDictionary<string, string?>? environment = null)
    {
        if (string.IsNullOrWhiteSpace(executable))
        {
            return null;
        }

        if (Path.IsPathRooted(executable) || executable.Contains(Path.DirectorySeparatorChar) || executable.Contains(Path.AltDirectorySeparatorChar))
        {
            var full = Path.GetFullPath(executable);
            return File.Exists(full) ? full : null;
        }

        var path = environment is not null && environment.TryGetValue("PATH", out var overridden) ? overridden : Environment.GetEnvironmentVariable("PATH");
        string[] extensions = OperatingSystem.IsWindows()
            ? ["", .. (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries)]
            : [""];
        foreach (var directory in (path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory, executable + extension);
                if (File.Exists(candidate) && (OperatingSystem.IsWindows() || IsExecutable(candidate)))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static bool IsExecutable(string path) =>
        (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
}
