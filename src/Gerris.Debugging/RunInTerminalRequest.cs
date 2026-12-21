namespace Gerris.Debugging;

/// <summary>
/// An adapter's <c>runInTerminal</c> reverse request, parsed. <see cref="Arguments"/> is the program's argv vector
/// (its first element is the program); it is never a shell string. Entries of <see cref="Environment"/> with a null
/// value are unset in the launched program.
/// </summary>
public sealed record RunInTerminalRequest(
    string Cwd,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string?> Environment,
    string? Title);
