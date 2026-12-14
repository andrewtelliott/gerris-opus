namespace Gerris.Platform.Processes;

/// <summary>
/// What to run. Arguments are an array passed to the OS verbatim (never through a shell), so spaces, quotes and
/// shell metacharacters reach the child literally. Environment overrides are merged onto the parent environment;
/// a null value removes the variable.
/// </summary>
public sealed record ProcessSpec(
    string Executable,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string?>? Environment = null)
{
    public static ProcessSpec Create(string executable, params string[] arguments) => new(executable, arguments);
}
