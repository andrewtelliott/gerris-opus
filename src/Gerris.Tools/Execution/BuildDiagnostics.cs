namespace Gerris.Tools.Execution;

/// <summary>The output format a build line was recognised as.</summary>
public enum BuildDiagnosticSource
{
    /// <summary>No known format matches; the line is kept verbatim.</summary>
    Unrecognized,

    /// <summary>MSBuild / <c>dotnet build</c> canonical lines (<c>file(line,col): error CODE: message [project]</c>).</summary>
    MSBuild,

    /// <summary>tsc, both the plain (<c>file.ts(1,2): error TS...</c>) and the pretty (<c>file.ts:1:2 - error TS...</c>) form.</summary>
    TypeScript,

    /// <summary>GCC and Clang style (<c>file.c:10:5: error: message</c>).</summary>
    Compiler,

    /// <summary>npm's <c>npm ERR!</c> / <c>npm error</c> and <c>npm WARN</c> lines.</summary>
    Npm,
}

public enum BuildDiagnosticSeverity
{
    Error,
    Warning,
}

/// <summary>
/// One build output line in normalised form. A recognised problem has a <see cref="Severity"/>; an unrecognised line
/// has a null severity and keeps its text in <see cref="Message"/> with every other field null, so no output is lost.
/// </summary>
/// <param name="File">The path as the tool printed it (not resolved); null when the line names no file.</param>
/// <param name="Line">1-based line number; null when the line has no position.</param>
/// <param name="Column">1-based column number; null when absent.</param>
/// <param name="Code">The diagnostic code (<c>CS0103</c>, <c>TS2322</c>, <c>MSB1009</c>, <c>E404</c>); null when absent.</param>
/// <param name="Project">The project named in MSBuild's trailing <c>[project]</c>; null otherwise.</param>
public sealed record BuildDiagnostic(
    BuildDiagnosticSource Source,
    BuildDiagnosticSeverity? Severity,
    string? File,
    int? Line,
    int? Column,
    string? Code,
    string Message,
    string? Project);
