using System.Collections;
using Gerris.Core.Results;
using Gerris.Platform.Processes;

namespace Gerris.Platform.Terminals;

/// <summary>Starts programs attached to a pseudo-terminal of the current OS.</summary>
public static class PseudoTerminal
{
    /// <summary>
    /// Starts <paramref name="spec"/> as the session leader of a new pseudo-terminal of the given size. The caller
    /// owns the result and must dispose it. <c>not_found</c> for a missing executable or working directory,
    /// <c>invalid_argument</c> for an invalid size, <c>unsupported</c> on an OS without an adapter.
    /// </summary>
    public static OperationResult<IPseudoTerminal> Start(ProcessSpec spec, TerminalSize size)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (!size.IsValid)
        {
            return OperationResult<IPseudoTerminal>.Failure(
                ErrorCodes.InvalidArgument, $"Terminal size {size} is outside 1..{TerminalSize.MaxDimension} columns and rows.");
        }

        var executable = ExecutableLocator.Resolve(spec.Executable, spec.Environment);
        if (executable is null)
        {
            return OperationResult<IPseudoTerminal>.Failure(ErrorCodes.NotFound, $"Executable '{spec.Executable}' was not found.");
        }

        if (spec.WorkingDirectory is not null && !Directory.Exists(spec.WorkingDirectory))
        {
            return OperationResult<IPseudoTerminal>.Failure(ErrorCodes.NotFound, $"Working directory '{spec.WorkingDirectory}' does not exist.");
        }

        if (OperatingSystem.IsMacOS())
        {
            return MacPseudoTerminal.Start(executable, spec, size);
        }

        if (OperatingSystem.IsWindows())
        {
            return WindowsPseudoTerminal.Start(executable, spec, size);
        }

        return OperationResult<IPseudoTerminal>.Failure(
            ErrorCodes.Unsupported, "Pseudo-terminals are implemented for macOS and Windows only.");
    }

    /// <summary>The user's interactive shell: <c>$SHELL</c> (else <c>/bin/zsh</c>) as a login shell on macOS, <c>%ComSpec%</c> on Windows.</summary>
    public static ProcessSpec DefaultShell() =>
        OperatingSystem.IsWindows()
            ? ProcessSpec.Create(Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } comSpec ? comSpec : "cmd.exe")
            : ProcessSpec.Create(UnixShell(Environment.GetEnvironmentVariable("SHELL"), File.Exists), "-l");

    internal static string UnixShell(string? shellVariable, Func<string, bool> exists) =>
        shellVariable is { Length: > 0 } && Path.IsPathRooted(shellVariable) && exists(shellVariable) ? shellVariable : "/bin/zsh";

    /// <summary>The parent environment with the spec's overrides applied (a null value removes the variable).</summary>
    internal static Dictionary<string, string> MergedEnvironment(ProcessSpec spec, StringComparer names)
    {
        var merged = new Dictionary<string, string>(names);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            merged[(string)entry.Key] = (string?)entry.Value ?? string.Empty;
        }

        foreach (var (name, value) in spec.Environment ?? new Dictionary<string, string?>())
        {
            if (value is null)
            {
                merged.Remove(name);
            }
            else
            {
                merged[name] = value;
            }
        }

        return merged;
    }
}
